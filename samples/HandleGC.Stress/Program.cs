using HandleGC;
using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.LAS.GarbageCollection;
using System.Diagnostics;

//Usage: HandleGC.Stress [--threads N] [--duration SECONDS]
//Without --duration runs until Ctrl+C
GCConfig config = new();
double durationSeconds = double.PositiveInfinity;
for(int index = 0; index < args.Length; index++)
{
    switch(args[index])
    {
        case "--threads":
            config.MutatorThreadCount = int.Parse(args[++index]);
            break;
        case "--duration":
            durationSeconds = double.Parse(args[++index]);
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[index]}");
            Console.Error.WriteLine("Usage: HandleGC.Stress [--threads N] [--duration SECONDS]");
            return 1;
    }
}

using ManualResetEventSlim stopEvent = new(false);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopEvent.Set();
};

Runtime.Init(config);
unsafe
{
    UpperAddressSpace.Globals->RunAll(StressLoops.Mutator);
}
Runtime.StartGCThread(StressLoops.GC);

Console.WriteLine($"Mutators: {config.MutatorThreadCount}, duration: {(double.IsInfinity(durationSeconds) ? "until Ctrl+C" : $"{durationSeconds} s")}");
Stopwatch stopwatch = Stopwatch.StartNew();
while(!stopEvent.Wait(StressLoops.Failed ? 0 : 1000) && !StressLoops.Failed && stopwatch.Elapsed.TotalSeconds < durationSeconds)
{
    StressLoops.PrintStats(stopwatch.Elapsed);
}

StressLoops.PrintStats(stopwatch.Elapsed);
if(StressLoops.Failed)
{
    //After a failure the heap may be corrupted and the GC thread may never finish its cycle, so shutdown could hang.
    //Threads are background ones, so exiting the process stops them
    Console.WriteLine($"Failed after {stopwatch.Elapsed.TotalSeconds:F1} s");
    return 2;
}
Runtime.Shutdown();
Console.WriteLine($"Stopped after {stopwatch.Elapsed.TotalSeconds:F1} s");
return 0;

/// <summary>
/// Thread loops of the stress test
/// </summary>
internal static unsafe class StressLoops
{
    private static long allocationCount;
    private static long collectionCount;
    private static bool failed;

    /// <summary>
    /// True if any mutator failed (for example, ran out of memory)
    /// </summary>
    internal static bool Failed => Volatile.Read(ref failed);

    /// <summary>
    /// Allocates objects of random size, accesses and deletes some of them
    /// </summary>
    internal static void Mutator(HardwareThread* hthread)
    {
        try
        {
            while(!Runtime.MutatorStopRequested)
            {
                ulong* handle = hthread->GCNew((uint)Random.Shared.Next(0, 1024), out bool success);
                Interlocked.Increment(ref allocationCount);
                if(Random.Shared.NextDouble() > 0.5)
                {
                    ObjectAccessor.AcquireObject(handle, &ObjectAction);
                }
                if(Random.Shared.NextDouble() > 0.5)
                {
                    ObjectAccessor.DeleteObject(handle);
                }
                hthread->safePointReached = true;
            }
        }
        catch(OutOfMemoryException exception)
        {
            Console.WriteLine($"{Thread.CurrentThread.Name}: {exception.Message}");
            Volatile.Write(ref failed, true);

            //Keep reporting safe points without allocating, otherwise the GC thread waits forever and shutdown hangs
            while(!Runtime.MutatorStopRequested)
            {
                hthread->safePointReached = true;
                Thread.Sleep(1);
            }
        }

        static void ObjectAction(byte* obj)
        {

        }
    }

    /// <summary>
    /// Periodically collects allocation heap, handle table and global heap. Does not allocate
    /// </summary>
    internal static void GC()
    {
        for(long tick = 1; !Runtime.GCStopRequested; tick++)
        {
            if(tick % 2 == 0)
            {
                GarbageCollector.CollectAllocationHeap();
            }
            if(tick % 5 == 0)
            {
                GarbageCollector.CollectHandleTable();
            }
            if(tick % 10 == 0)
            {
                GarbageCollector.CollectGlobalHeap();
                Interlocked.Increment(ref collectionCount);
            }
            Thread.Sleep(1);
        }
    }

    internal static void PrintStats(TimeSpan elapsed)
    {
        Globals* globals = UpperAddressSpace.Globals;
        Console.WriteLine(
            $"[{elapsed.TotalSeconds,6:F1} s] allocations: {Interlocked.Read(ref allocationCount),12:N0}, " +
            $"global heap collections: {Interlocked.Read(ref collectionCount),6:N0}, " +
            $"global heap: {Volatile.Read(ref globals->globalHeapSize) / 1024,8:N0} KiB, " +
            $"allocation heap: {Volatile.Read(ref globals->allocationHeapSize) / 1024,8:N0} KiB, " +
            $"free: {LowerAddressSpace.FreeSpace / 1024,8:N0} KiB");
    }
}
