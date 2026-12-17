using HandleGC.LAS;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;
using HandleGC.UAS;

namespace HandleGC.Tests;

/// <summary>
/// Backpressure on the backlog of retired regions (<see cref="GCConfig.RetiredBacklogRegionsPerMutator"/>): a mutator that finds
/// no free region waits for the GC instead of growing the heap
/// </summary>
public sealed unsafe class RetiredBacklogTests : IDisposable
{
    private const ulong RegionSize = 4096UL * 4;
    private const int RegionsToFill = 64;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    /// <summary>
    /// One mutator allocates garbage for <see cref="RegionsToFill"/> regions. The GC runs cycles only on request
    /// </summary>
    /// <returns>Largest region count of the allocation heap seen by the mutator</returns>
    private static ulong FillWithIdleGC(int maxRetiredRegionsPerMutator)
    {
        Runtime.Init(new GCConfig
        {
            MutatorThreadCount = 1,
            AllocationRegionSize = RegionSize,
            GCIdleWaitMilliseconds = 60_000,
            RetiredBacklogRegionsPerMutator = maxRetiredRegionsPerMutator
        });
        Runtime.StartGCThread();
        Assert.True(SpinWait.SpinUntil(() => GCThread.CompletedCycles >= 1, TimeSpan.FromSeconds(10)));
        GCStatistics.Reset();

        ulong maxPages = 0;
        Exception? error = null;
        UpperAddressSpace.Globals->RunAll(hthread =>
        {
            HardwareThread* self = (HardwareThread*)hthread;
            try
            {
                const uint size = 1000;
                int objects = (int)(RegionsToFill * RegionSize / (size + ObjectHeader.Size));
                for(int index = 0; index < objects; index++)
                {
                    ulong* handle = self->GCNew(size, out bool success);
                    Assert.True(success);
                    ObjectAccessor.DeleteObject(self, handle);
                    HardwareThread.SafePoint(self);
                    maxPages = Math.Max(maxPages, AllocationHeap.PageCount);
                }
            }
            catch(Exception exception)
            {
                error = exception;
            }
        });
        Runtime.StopMutatorThreads();
        Assert.Null(error);
        return maxPages;
    }

    [Fact]
    public void Burst_WithBacklogLimit_WaitsForGCInsteadOfGrowing()
    {
        ulong maxPages = FillWithIdleGC(maxRetiredRegionsPerMutator: 2);

        //Two retired regions, the active one, and the free regions the GC has not returned to the edge yet
        Assert.True(maxPages <= 6, $"Heap grew to {maxPages} regions");
        Assert.True(GCStatistics.RetiredRegionWaits > 0);
        Assert.Equal(GCStatistics.RetiredRegionWaits, GCStatistics.BackpressureWaits);
    }

    [Fact]
    public void Burst_WithoutBacklogLimit_GrowsUntilGCRuns()
    {
        ulong maxPages = FillWithIdleGC(maxRetiredRegionsPerMutator: 0);

        //The idle GC never runs: every region stays retired
        Assert.True(maxPages >= RegionsToFill, $"Heap grew only to {maxPages} regions");
        Assert.Equal(0, GCStatistics.RetiredRegionWaits);
    }

    [Fact]
    public void RetiredLimit_IsRegionCountOrMultipleOfAliveData()
    {
        Runtime.Init(new GCConfig
        {
            MutatorThreadCount = 2,
            AllocationRegionSize = RegionSize,
            RetiredBacklogRegionsPerMutator = 3,
            RetiredBacklogLiveRatio = 2
        });
        GCConfig config = Runtime.Config!;

        //Empty global heap: the region count
        Assert.Equal(6, AllocationHeap.GetRetiredLimit(config));

        //Alive data of 10 regions: twice as much may wait for evacuation
        UpperAddressSpace.Globals->globalHeapSize = 10 * RegionSize;
        Assert.Equal(20, AllocationHeap.GetRetiredLimit(config));

        //Dead bytes do not count
        UpperAddressSpace.Globals->GetHardwareThread(0)->globalHeapDeadBytes = 5 * RegionSize;
        Assert.Equal(10, AllocationHeap.GetRetiredLimit(config));

        //Only the region count
        config.RetiredBacklogLiveRatio = 0;
        Assert.Equal(6, AllocationHeap.GetRetiredLimit(config));
        UpperAddressSpace.Globals->GetHardwareThread(0)->globalHeapDeadBytes = 0;
        UpperAddressSpace.Globals->globalHeapSize = 0;
    }

    [Fact]
    public void RetiredRegionCount_FollowsRetiringAndFreeing()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, AllocationRegionSize = RegionSize });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        for(int index = 0; index < 3 * (int)(RegionSize / 1016); index++)
        {
            ObjectAccessor.DeleteObject(hthread, hthread->GCNew(1000, out _));
        }
        Assert.Equal(2, UpperAddressSpace.Globals->retiredRegionCount);

        GarbageCollector.CollectAllocationHeap();
        Assert.Equal(0, UpperAddressSpace.Globals->retiredRegionCount);
    }
}
