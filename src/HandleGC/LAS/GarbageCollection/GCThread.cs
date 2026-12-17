using HandleGC.UAS;
using System.Diagnostics;

namespace HandleGC.LAS.GarbageCollection;

/// <summary>
/// The single GC thread of the runtime. It is not a mutator: it never allocates in the managed heap
/// and is not waited for in <see cref="Globals.WaitForSafePoints"/>
/// </summary>
/// <remarks>
/// Cycle: collect allocation heap, collect handle table, collect global heap if needed, then sleep until
/// a request (<see cref="RequestCycle"/>) or a timeout
/// </remarks>
internal static class GCThread
{
    private static readonly ManualResetEventSlim requestEvent = new(false);
    private static long startedCycles;
    private static long completedCycles;
    private static long globalHeapCollections;
    private static bool running;

    /// <summary>
    /// True from <see cref="Runtime.StartGCThread"/> until the loop exits. Set before the thread starts:
    /// a mutator that requests a cycle before the loop begins must wait for it, not fail
    /// </summary>
    internal static bool IsRunning => Volatile.Read(ref running);

    /// <summary>
    /// Count of the finished GC cycles
    /// </summary>
    internal static long CompletedCycles => Interlocked.Read(ref completedCycles);

    /// <summary>
    /// Count of the global heap collections
    /// </summary>
    internal static long GlobalHeapCollections => Interlocked.Read(ref globalHeapCollections);

    /// <summary>
    /// Resets counters. Called by <see cref="Runtime"/> before the thread starts
    /// </summary>
    internal static void Reset()
    {
        requestEvent.Reset();
        Volatile.Write(ref running, false);
        Interlocked.Exchange(ref startedCycles, 0);
        Interlocked.Exchange(ref completedCycles, 0);
        Interlocked.Exchange(ref globalHeapCollections, 0);
    }

    /// <summary>
    /// GC thread loop. Exits when <see cref="Runtime.GCStopRequested"/> becomes true
    /// </summary>
    internal static void Run()
    {
        GarbageCollector.CheckGCThread();
        GCConfig config = Runtime.Config!;
        try
        {
            while(!Runtime.GCStopRequested)
            {
                //Reset before the cycle starts: a request made after this point is served by this cycle or the next one
                requestEvent.Reset();
                Interlocked.Increment(ref startedCycles);
                RunCycle(config);
#if DEBUG
                //Between collections: no handle has flags, the GC-owned layout is consistent
                Invariants.Check(quiescent: false);
#endif
                Interlocked.Increment(ref completedCycles);
                long idleStart = Stopwatch.GetTimestamp();
                requestEvent.Wait(config.GCIdleWaitMilliseconds);
                GCStatistics.AddGCIdle(Stopwatch.GetTimestamp() - idleStart);
            }
        }
        finally
        {
            Volatile.Write(ref running, false);
        }
    }

    /// <summary>
    /// Marks the GC thread as running. Called by <see cref="Runtime.StartGCThread"/> before the thread starts
    /// </summary>
    internal static void MarkStarted()
    {
        Volatile.Write(ref running, true);
    }

    /// <summary>
    /// Wakes the GC thread and returns the number of a cycle that starts after this call
    /// </summary>
    /// <returns>Cycle number to pass to <see cref="IsCycleCompleted"/></returns>
    internal static long RequestCycle()
    {
        long target = Interlocked.Read(ref startedCycles) + 1;
        requestEvent.Set();
        return target;
    }

    /// <summary>
    /// Backpressure: waits parked until a GC cycle that starts after this call is finished, or the GC thread stops
    /// </summary>
    /// <param name="self">Hardware thread of the calling mutator. It must hold no raw object addresses</param>
    internal static unsafe void WaitForCycle(HardwareThread* self)
    {
        long start = Stopwatch.GetTimestamp();
        long cycle = RequestCycle();
        HardwareThread.Park(self);
        SpinWait spin = default;
        while(!IsCycleCompleted(cycle) && IsRunning)
        {
            spin.SpinOnce();
        }
        HardwareThread.Unpark(self);
        GCStatistics.AddBackpressureWait(Stopwatch.GetTimestamp() - start);
    }

    /// <summary>
    /// Backpressure on the backlog: waits parked until fewer than <paramref name="limit"/> regions wait for evacuation,
    /// or a GC cycle that starts after this call is finished, or the GC thread stops
    /// </summary>
    /// <param name="self">Hardware thread of the calling mutator. It must hold no raw object addresses</param>
    /// <param name="limit">Count of retired regions to wait below</param>
    /// <remarks>
    /// Returns as soon as the GC has freed enough regions: unlike <see cref="WaitForCycle"/>, the mutator does not wait for
    /// the rest of the cycle. The cycle bound keeps the wait finite when the GC cannot free regions
    /// </remarks>
    internal static unsafe void WaitForRetiredRegions(HardwareThread* self, long limit)
    {
        long start = Stopwatch.GetTimestamp();
        long cycle = RequestCycle();
        HardwareThread.Park(self);
        SpinWait spin = default;
        while(Volatile.Read(ref UpperAddressSpace.Globals->retiredRegionCount) >= limit && !IsCycleCompleted(cycle) && IsRunning)
        {
            //No Sleep(1): on Windows it sleeps a timer tick (~15.6 ms), many regions later. The wait is short: one region evacuation
            spin.SpinOnce(sleep1Threshold: -1);
        }
        HardwareThread.Unpark(self);
        GCStatistics.AddRetiredRegionWait();
        GCStatistics.AddBackpressureWait(Stopwatch.GetTimestamp() - start);
    }

    /// <summary>
    /// Checks whether the requested cycle is finished
    /// </summary>
    /// <param name="cycle">Value returned by <see cref="RequestCycle"/></param>
    internal static bool IsCycleCompleted(long cycle)
    {
        return Interlocked.Read(ref completedCycles) >= cycle;
    }

    /// <summary>
    /// One full GC cycle
    /// </summary>
    /// <param name="config">Runtime configuration</param>
    internal static void RunCycle(GCConfig config)
    {
        long time = Stopwatch.GetTimestamp();
        bool reserved = GarbageCollector.CollectAllocationHeap();
        GarbageCollector.DecommitFreeRegions(config);
        GarbageCollector.DecommitFreeSpace(config);
        time = GCStatistics.AddPhase(GCPhase.AllocationHeap, time);
        GarbageCollector.CollectHandleTable();
        time = GCStatistics.AddPhase(GCPhase.HandleTable, time);
        bool collectGlobalHeap = !reserved || ShouldCollectGlobalHeap(config);
        time = GCStatistics.AddPhase(GCPhase.GlobalHeapCheck, time);
        if(collectGlobalHeap)
        {
            GarbageCollector.CollectGlobalHeap();
            Interlocked.Increment(ref globalHeapCollections);
            time = GCStatistics.AddPhase(GCPhase.GlobalHeapCompaction, time);
            if(!reserved)
            {
                //Compaction freed space: retry regions that did not fit
                GarbageCollector.CollectAllocationHeap();
                GCStatistics.AddPhase(GCPhase.AllocationHeap, time);
            }
        }
    }

    /// <summary>
    /// Global heap is compacted when the share of dead bytes exceeds <see cref="GCConfig.GlobalHeapDeadRatio"/>
    /// </summary>
    /// <param name="config">Runtime configuration</param>
    private static unsafe bool ShouldCollectGlobalHeap(GCConfig config)
    {
        ulong size = Volatile.Read(ref UpperAddressSpace.Globals->globalHeapSize);
        if(size == 0)
        {
            return false;
        }
        ulong deadBytes = GarbageCollector.GlobalHeapDeadBytes;
        return deadBytes > size * config.GlobalHeapDeadRatio;
    }
}
