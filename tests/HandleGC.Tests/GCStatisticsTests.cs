using HandleGC.LAS.GarbageCollection;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Diagnostics;

namespace HandleGC.Tests;

/// <summary>
/// Measurement counters (stage 8)
/// </summary>
public sealed unsafe class GCStatisticsTests : IDisposable
{
    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static long NanosecondsToTicks(double nanoseconds)
    {
        return (long)Math.Ceiling(nanoseconds * Stopwatch.Frequency / 1e9);
    }

    [Fact]
    public void Histogram_PutsDurationsInPowerOfTwoBuckets()
    {
        LatencyHistogram histogram = new();
        histogram.Add(0);
        histogram.Add(NanosecondsToTicks(1000));
        histogram.Add(NanosecondsToTicks(1000));
        histogram.Add(NanosecondsToTicks(1_000_000));

        long[] buckets = histogram.Snapshot();
        Assert.Equal(4, histogram.Count);
        Assert.Equal(1, buckets[0]);
        //1000 ns (rounded up to a whole tick) is in [512, 1024) or [1024, 2048), depending on the timer resolution
        int microsecondBucket = Array.FindIndex(buckets, 1, count => count == 2);
        Assert.InRange(LatencyHistogram.GetUpperBound(microsecondBucket), 1000, 4096);
        Assert.Equal(1, buckets.Skip(microsecondBucket + 1).Sum());
    }

    [Fact]
    public void Histogram_PercentilesAreUpperBoundsOfBuckets()
    {
        LatencyHistogram histogram = new();
        for(int index = 0; index < 99; index++)
        {
            histogram.Add(0);
        }
        histogram.Add(NanosecondsToTicks(1_000_000));

        Assert.Equal(1, histogram.GetPercentileUpperBound(50));
        Assert.Equal(1, histogram.GetPercentileUpperBound(99));
        Assert.InRange(histogram.GetPercentileUpperBound(100), 1_000_000, 2_097_152);
    }

    [Fact]
    public void Histogram_AddOtherAndClear()
    {
        LatencyHistogram first = new();
        LatencyHistogram second = new();
        first.Add(0);
        second.Add(0);
        second.Add(NanosecondsToTicks(5000));
        first.Add(second);
        Assert.Equal(3, first.Count);
        first.Clear();
        Assert.Equal(0, first.Count);
    }

    [Fact]
    public void Init_ResetsCounters()
    {
        Runtime.Init(new GCConfig());
        UpperAddressSpace.Globals->WaitForSafePoints();
        Assert.Equal(1, GCStatistics.SafePointWaits);
        Assert.Equal(1, GCStatistics.SafePointHistogram.Count);
        Runtime.Shutdown();

        Runtime.Init(new GCConfig());
        Assert.Equal(0, GCStatistics.SafePointWaits);
        Assert.Equal(0, GCStatistics.SafePointHistogram.Count);
        Assert.Equal(0, GCStatistics.MovedObjects);
    }

    [Fact]
    public void TakingChunk_CountsReservationAndFreeHandles()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);

        //The initial chunk is given by "Init"; the next handle takes a fresh chunk with all handles free
        for(uint index = 0; index <= HandleTableChunk.HandleCount; index++)
        {
            hthread->GCNew(16, out bool success);
            Assert.True(success);
        }
        Assert.Equal(1, GCStatistics.ChunkReservations);
        Assert.Equal((long)HandleTableChunk.HandleCount, GCStatistics.ReservedFreeHandles);
        Assert.True(GCStatistics.ChunkReservationTicks >= 0);
    }

    [Fact]
    public void GCCycle_CountsMovedObjects()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        ulong regionObjects = (Runtime.Config!.AllocationRegionSize - 8) / (16 + 48);

        //Fill more than one region: the first one is retired, its objects are evacuated to the global heap
        for(ulong index = 0; index < regionObjects + 10; index++)
        {
            hthread->GCNew(48, out bool success);
            Assert.True(success);
        }
        GCThread.RunCycle(Runtime.Config!);

        Assert.Equal((long)regionObjects, GCStatistics.MovedObjects);
        Assert.Equal((long)regionObjects * 64, GCStatistics.MovedBytes);
        Assert.True(GCStatistics.SafePointWaits > 0);
    }
}
