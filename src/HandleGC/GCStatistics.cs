using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace HandleGC;

/// <summary>
/// Phases of a GC cycle, for <see cref="GCStatistics.GetPhaseTicks"/>
/// </summary>
internal enum GCPhase
{
    /// <summary>
    /// Evacuation of the retired regions (<see cref="LAS.GarbageCollection.GarbageCollector.CollectAllocationHeap"/>)
    /// </summary>
    AllocationHeap,

    /// <summary>
    /// Scan of the occupied chunks (<see cref="LAS.GarbageCollection.GarbageCollector.CollectHandleTable"/>)
    /// </summary>
    HandleTable,

    /// <summary>
    /// Check whether to compact the global heap (<see cref="LAS.GarbageCollection.GarbageCollector.GlobalHeapDeadBytes"/>).
    /// Was a walk of the whole heap before the dead bytes were counted by the mutators
    /// </summary>
    GlobalHeapCheck,

    /// <summary>
    /// Compaction of the global heap (<see cref="LAS.GarbageCollection.GarbageCollector.CollectGlobalHeap"/>)
    /// </summary>
    GlobalHeapCompaction,
}

/// <summary>
/// Counters for the measurements (stage 8). Always on: every counter costs a few instructions on a path that already waits
/// or copies memory, never on the object access path
/// </summary>
/// <remarks>
/// GC counters are written only by the GC thread (single writer) and read with <see cref="Volatile"/> by others.
/// Mutator counters use <see cref="Interlocked"/>. <see cref="Reset"/> is called by <see cref="Runtime.Init"/>
/// </remarks>
internal static class GCStatistics
{
    /// <summary>
    /// Count of buckets in <see cref="LatencyHistogram"/>
    /// </summary>
    internal const int HistogramBuckets = 48;

    private static long safePointWaits;
    private static long safePointWaitTicks;
    private static long safePointWaitMaxTicks;
    private static readonly LatencyHistogram safePointHistogram = new();
    private static long gcIdleTicks;
    private static readonly long[] phaseTicks = new long[Enum.GetValues<GCPhase>().Length];
    private static long movedObjects;
    private static long movedBytes;
    private static long backpressureWaits;
    private static long backpressureWaitTicks;
    private static long handleTableWaits;
    private static long retiredRegionWaits;
    private static long regionsFreed;
    private static long regionReservationFailures;
    private static long edgeRegionsReturned;
    private static long chunkReservations;
    private static long regionsDecommitted;
    private static long regionsRecommitted;
    private static long chunkReservationTicks;
    private static long reservedFreeHandles;

    /// <summary>
    /// Count of <see cref="UAS.Globals.WaitForSafePoints"/> calls
    /// </summary>
    internal static long SafePointWaits => Volatile.Read(ref safePointWaits);

    /// <summary>
    /// Total time of <see cref="UAS.Globals.WaitForSafePoints"/> calls, in <see cref="Stopwatch"/> ticks
    /// </summary>
    internal static long SafePointWaitTicks => Volatile.Read(ref safePointWaitTicks);

    /// <summary>
    /// The longest <see cref="UAS.Globals.WaitForSafePoints"/> call, in <see cref="Stopwatch"/> ticks
    /// </summary>
    internal static long SafePointWaitMaxTicks => Volatile.Read(ref safePointWaitMaxTicks);

    /// <summary>
    /// Distribution of <see cref="UAS.Globals.WaitForSafePoints"/> times
    /// </summary>
    internal static LatencyHistogram SafePointHistogram => safePointHistogram;

    /// <summary>
    /// Time the GC thread slept between cycles, in <see cref="Stopwatch"/> ticks. Busy time of a window is the window
    /// minus this. Sleeps are short (<see cref="GCConfig.GCIdleWaitMilliseconds"/>), unlike cycles, so a window
    /// boundary distorts the result by at most one sleep
    /// </summary>
    internal static long GCIdleTicks => Volatile.Read(ref gcIdleTicks);

    /// <summary>
    /// Count of objects moved by the GC (evacuation and compaction)
    /// </summary>
    internal static long MovedObjects => Volatile.Read(ref movedObjects);

    /// <summary>
    /// Bytes of objects moved by the GC, headers included
    /// </summary>
    internal static long MovedBytes => Volatile.Read(ref movedBytes);

    /// <summary>
    /// Count of times a mutator waited for a GC cycle because of the backpressure
    /// </summary>
    internal static long BackpressureWaits => Interlocked.Read(ref backpressureWaits);

    /// <summary>
    /// Total time mutators waited because of the backpressure, in <see cref="Stopwatch"/> ticks
    /// </summary>
    internal static long BackpressureWaitTicks => Interlocked.Read(ref backpressureWaitTicks);

    /// <summary>
    /// Count of backpressure waits caused by the handle table: no free chunk. Included in <see cref="BackpressureWaits"/>
    /// </summary>
    internal static long HandleTableWaits => Interlocked.Read(ref handleTableWaits);

    /// <summary>
    /// Count of backpressure waits caused by the backlog of retired regions (<see cref="GCConfig.RetiredBacklogRegionsPerMutator"/>).
    /// Included in <see cref="BackpressureWaits"/>
    /// </summary>
    internal static long RetiredRegionWaits => Interlocked.Read(ref retiredRegionWaits);

    /// <summary>
    /// Count of retired regions evacuated and freed
    /// </summary>
    internal static long RegionsFreed => Volatile.Read(ref regionsFreed);

    /// <summary>
    /// Count of retired regions that were walked but not evacuated: the free space was smaller than their alive bytes
    /// </summary>
    internal static long RegionReservationFailures => Volatile.Read(ref regionReservationFailures);

    /// <summary>
    /// Count of free regions returned from the edge of the allocation heap to the free space
    /// </summary>
    internal static long EdgeRegionsReturned => Volatile.Read(ref edgeRegionsReturned);

    internal static void Reset()
    {
        Volatile.Write(ref safePointWaits, 0);
        Volatile.Write(ref safePointWaitTicks, 0);
        Volatile.Write(ref safePointWaitMaxTicks, 0);
        safePointHistogram.Clear();
        Volatile.Write(ref gcIdleTicks, 0);
        for(int phase = 0; phase < phaseTicks.Length; phase++)
        {
            Volatile.Write(ref phaseTicks[phase], 0);
        }
        Volatile.Write(ref movedObjects, 0);
        Volatile.Write(ref movedBytes, 0);
        Interlocked.Exchange(ref backpressureWaits, 0);
        Interlocked.Exchange(ref backpressureWaitTicks, 0);
        Interlocked.Exchange(ref handleTableWaits, 0);
        Interlocked.Exchange(ref retiredRegionWaits, 0);
        Interlocked.Exchange(ref chunkReservations, 0);
        Interlocked.Exchange(ref regionsDecommitted, 0);
        Interlocked.Exchange(ref regionsRecommitted, 0);
        Interlocked.Exchange(ref chunkReservationTicks, 0);
        Interlocked.Exchange(ref reservedFreeHandles, 0);
        Volatile.Write(ref regionsFreed, 0);
        Volatile.Write(ref regionReservationFailures, 0);
        Volatile.Write(ref edgeRegionsReturned, 0);
    }

    /// <summary>
    /// Records one <see cref="UAS.Globals.WaitForSafePoints"/> call. GC thread only
    /// </summary>
    /// <param name="ticks">Duration in <see cref="Stopwatch"/> ticks</param>
    internal static void AddSafePointWait(long ticks)
    {
        Volatile.Write(ref safePointWaits, safePointWaits + 1);
        Volatile.Write(ref safePointWaitTicks, safePointWaitTicks + ticks);
        if(ticks > safePointWaitMaxTicks)
        {
            Volatile.Write(ref safePointWaitMaxTicks, ticks);
        }
        safePointHistogram.Add(ticks);
    }

    /// <summary>
    /// Records one sleep of the GC thread between cycles. GC thread only
    /// </summary>
    /// <param name="ticks">Duration in <see cref="Stopwatch"/> ticks</param>
    internal static void AddGCIdle(long ticks)
    {
        Volatile.Write(ref gcIdleTicks, gcIdleTicks + ticks);
    }

    /// <summary>
    /// Time the GC thread spent in the phase, in <see cref="Stopwatch"/> ticks
    /// </summary>
    internal static long GetPhaseTicks(GCPhase phase)
    {
        return Volatile.Read(ref phaseTicks[(int)phase]);
    }

    /// <summary>
    /// Records the time of one phase. GC thread only
    /// </summary>
    /// <param name="phase">Phase of the cycle</param>
    /// <param name="start">Start of the phase, <see cref="Stopwatch.GetTimestamp"/></param>
    /// <returns>End of the phase, to be passed as the start of the next one</returns>
    internal static long AddPhase(GCPhase phase, long start)
    {
        long end = Stopwatch.GetTimestamp();
        Volatile.Write(ref phaseTicks[(int)phase], phaseTicks[(int)phase] + end - start);
        return end;
    }

    /// <summary>
    /// Records one moved object. GC thread only
    /// </summary>
    /// <param name="length">Length of the object with its header</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AddMovedObject(uint length)
    {
        Volatile.Write(ref movedObjects, movedObjects + 1);
        Volatile.Write(ref movedBytes, movedBytes + length);
    }

    /// <summary>
    /// Records one backpressure wait of a mutator. Thread-safe
    /// </summary>
    /// <param name="ticks">Duration in <see cref="Stopwatch"/> ticks</param>
    internal static void AddBackpressureWait(long ticks)
    {
        Interlocked.Increment(ref backpressureWaits);
        Interlocked.Add(ref backpressureWaitTicks, ticks);
    }

    /// <summary>
    /// Records the result of one attempt to collect a retired region. GC thread only
    /// </summary>
    /// <param name="freed">True if the region was evacuated and freed, false if there was no space for its alive objects</param>
    internal static void AddRegionCollection(bool freed)
    {
        if(freed)
        {
            Volatile.Write(ref regionsFreed, regionsFreed + 1);
        }
        else
        {
            Volatile.Write(ref regionReservationFailures, regionReservationFailures + 1);
        }
    }

    /// <summary>
    /// Records regions returned from the edge of the allocation heap. GC thread only
    /// </summary>
    internal static void AddEdgeRegionsReturned(long count)
    {
        Volatile.Write(ref edgeRegionsReturned, edgeRegionsReturned + count);
    }

    /// <summary>
    /// Count of free regions decommitted by the GC
    /// </summary>
    internal static long RegionsDecommitted => Interlocked.Read(ref regionsDecommitted);

    /// <summary>
    /// Count of decommitted regions committed again: taken by a mutator or returned from the edge of the heap
    /// </summary>
    internal static long RegionsRecommitted => Interlocked.Read(ref regionsRecommitted);

    /// <summary>
    /// Records a decommitted region. GC thread only
    /// </summary>
    internal static void AddRegionDecommitted()
    {
        Volatile.Write(ref regionsDecommitted, regionsDecommitted + 1);
    }

    /// <summary>
    /// Records a region committed again. Thread-safe
    /// </summary>
    internal static void AddRegionRecommitted()
    {
        Interlocked.Increment(ref regionsRecommitted);
    }

    /// <summary>
    /// Count of chunks taken by mutators (<see cref="UAS.Handles.HandleTableBitmap.ReserveFreeChunk"/> succeeded)
    /// </summary>
    internal static long ChunkReservations => Interlocked.Read(ref chunkReservations);

    /// <summary>
    /// Total time of <see cref="UAS.Handles.HandleTableBitmap.ReserveFreeChunk"/> calls, successful or not, in <see cref="Stopwatch"/> ticks
    /// </summary>
    internal static long ChunkReservationTicks => Interlocked.Read(ref chunkReservationTicks);

    /// <summary>
    /// Total count of free handles in the taken chunks: divided by <see cref="ChunkReservations"/> it is the allocations per chunk
    /// </summary>
    internal static long ReservedFreeHandles => Interlocked.Read(ref reservedFreeHandles);

    /// <summary>
    /// Records a search for a free chunk. Thread-safe. Called once per chunk, not per allocation
    /// </summary>
    /// <param name="ticks">Time of the search</param>
    /// <param name="freeHandles">Free handles of the taken chunk, or -1 if no chunk was found</param>
    internal static void AddChunkReservation(long ticks, int freeHandles)
    {
        Interlocked.Add(ref chunkReservationTicks, ticks);
        if(freeHandles >= 0)
        {
            Interlocked.Increment(ref chunkReservations);
            Interlocked.Add(ref reservedFreeHandles, freeHandles);
        }
    }

    /// <summary>
    /// Records that a mutator waits for the GC because no chunk of the handle table is free. Thread-safe
    /// </summary>
    internal static void AddHandleTableWait()
    {
        Interlocked.Increment(ref handleTableWaits);
    }

    /// <summary>
    /// Records that a mutator waits for the GC instead of growing the heap, because too many regions wait for evacuation. Thread-safe
    /// </summary>
    internal static void AddRetiredRegionWait()
    {
        Interlocked.Increment(ref retiredRegionWaits);
    }

    /// <summary>
    /// Converts <see cref="Stopwatch"/> ticks to nanoseconds
    /// </summary>
    internal static double TicksToNanoseconds(long ticks)
    {
        return ticks * 1e9 / Stopwatch.Frequency;
    }
}

/// <summary>
/// Histogram of durations with power-of-two buckets in nanoseconds: bucket 0 holds values below 1 ns,
/// bucket k holds [2^(k-1), 2^k) ns. Adding is thread-safe
/// </summary>
internal sealed class LatencyHistogram
{
    private readonly long[] counts = new long[GCStatistics.HistogramBuckets];

    /// <summary>
    /// Adds one duration
    /// </summary>
    /// <param name="ticks">Duration in <see cref="Stopwatch"/> ticks</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(long ticks)
    {
        Interlocked.Increment(ref counts[GetBucket(ticks)]);
    }

    /// <summary>
    /// Adds every count of another histogram
    /// </summary>
    internal void Add(LatencyHistogram other)
    {
        for(int bucket = 0; bucket < counts.Length; bucket++)
        {
            Interlocked.Add(ref counts[bucket], Interlocked.Read(ref other.counts[bucket]));
        }
    }

    internal void Clear()
    {
        for(int bucket = 0; bucket < counts.Length; bucket++)
        {
            Interlocked.Exchange(ref counts[bucket], 0);
        }
    }

    internal long Count
    {
        get
        {
            long total = 0;
            for(int bucket = 0; bucket < counts.Length; bucket++)
            {
                total += Interlocked.Read(ref counts[bucket]);
            }
            return total;
        }
    }

    /// <summary>
    /// Returns the upper bound in nanoseconds of the bucket that holds the given percentile
    /// </summary>
    /// <param name="percentile">Percentile in range (0, 100]</param>
    internal double GetPercentileUpperBound(double percentile)
    {
        long total = Count;
        if(total == 0)
        {
            return 0;
        }
        long rank = (long)Math.Ceiling(total * percentile / 100);
        long seen = 0;
        for(int bucket = 0; bucket < counts.Length; bucket++)
        {
            seen += Interlocked.Read(ref counts[bucket]);
            if(seen >= rank)
            {
                return GetUpperBound(bucket);
            }
        }
        return GetUpperBound(counts.Length - 1);
    }

    /// <summary>
    /// Returns the counts of the buckets
    /// </summary>
    internal long[] Snapshot()
    {
        long[] result = new long[counts.Length];
        for(int bucket = 0; bucket < counts.Length; bucket++)
        {
            result[bucket] = Interlocked.Read(ref counts[bucket]);
        }
        return result;
    }

    /// <summary>
    /// Upper bound of the bucket in nanoseconds (exclusive)
    /// </summary>
    internal static double GetUpperBound(int bucket)
    {
        return Math.Pow(2, bucket);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetBucket(long ticks)
    {
        //Integer nanoseconds: the Stopwatch frequency is usually 10 MHz or higher, so precision is not lost
        ulong nanoseconds = (ulong)(ticks * (1_000_000_000.0 / Stopwatch.Frequency));
        int bucket = nanoseconds == 0 ? 0 : 64 - BitOperations.LeadingZeroCount(nanoseconds);
        return Math.Min(bucket, GCStatistics.HistogramBuckets - 1);
    }
}
