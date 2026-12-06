using HandleGC.LAS;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;
using HandleGC.UAS;

namespace HandleGC.Tests;

/// <summary>
/// Order of the region evacuation: from the edge of the allocation heap, so evacuation does not use up the free space
/// </summary>
public sealed unsafe class EvacuationOrderTests : IDisposable
{
    private const ulong RegionSize = 4096UL * 16;
    private const ulong RegionCount = 16;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static int CountRetired()
    {
        int retired = 0;
        for(ulong index = 1; index <= AllocationHeap.PageCount; index++)
        {
            retired += AllocationRegionHeader.ReadState(AllocationHeap.GetRegion(index)) is AllocationRegionState.Retired ? 1 : 0;
        }
        return retired;
    }

    [Fact]
    public void CollectAllocationHeap_GapOfOneRegion_FreesEveryRetiredRegion()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, AllocationRegionSize = RegionSize, LowerSpaceSize = RegionSize * RegionCount });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);

        //Fill the space with regions that keep every 10th object alive, until one free region is left between the heaps:
        //the state a mutator leaves when it retires its region and waits for the GC (backpressure keeps one region free)
        long index = 0;
        while(true)
        {
            AllocationRegionHeader* region = hthread->allocationRegion.regionHeader;
            bool full = RegionSize - region->allocatedSize < 64;
            if(full && LowerAddressSpace.FreeSpace < 2 * RegionSize)
            {
                AllocationRegionHeader.WriteState(region, AllocationRegionState.Retired);
                hthread->allocationRegion = default;
                break;
            }
            ulong* handle = hthread->GCNew(48, out bool success);
            Assert.True(success);
            if(index++ % 10 != 0)
            {
                ObjectAccessor.DeleteObject(hthread, handle);
            }
        }
        Assert.Equal(RegionSize, LowerAddressSpace.FreeSpace);
        Assert.Equal((int)RegionCount - 1, CountRetired());

        //Every region needs ~10% of a region in the gap. From the far end the gap is gone after ~10 regions and the rest
        //stay retired forever; from the edge each freed region is returned and the gap never shrinks
        GCThread.RunCycle(Runtime.Config!);

        Assert.Equal(0, CountRetired());
        Assert.Equal((long)RegionCount - 1, GCStatistics.RegionsFreed);
        Assert.Equal(0, GCStatistics.RegionReservationFailures);
        Assert.Equal(0UL, Volatile.Read(ref UpperAddressSpace.Globals->allocationHeapSize));
        Invariants.Check(quiescent: true);
    }
}
