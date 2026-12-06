using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;

namespace HandleGC.Tests;

public sealed unsafe class AllocationHeapTests : IDisposable
{
    private const ulong RegionSize = 4096UL * 4;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static Globals* Globals => UpperAddressSpace.Globals;

    private static void InitSmallRegions(ulong lowerSpaceSize = 4096UL * 25000)
    {
        Runtime.Init(new GCConfig
        {
            LowerSpaceSize = lowerSpaceSize,
            AllocationRegionSize = RegionSize,
            MutatorThreadCount = 1
        });
    }

    private static AllocationRegionHeader* Take()
    {
        AllocationRegion region = AllocationHeap.TakeFreeRegion(out bool success);
        Assert.True(success);
        return region.regionHeader;
    }

    private static void Retire(AllocationRegionHeader* header)
    {
        AllocationRegionHeader.WriteState(header, AllocationRegionState.Retired);
    }

    [Fact]
    public void TakeFreeRegion_ConcurrentGrowth_AllRegionsDistinct()
    {
        //No free regions: every call has to grow the heap under the lock
        InitSmallRegions();
        const int threadCount = 8;
        const int regionsPerThread = 200;
        nint[][] taken = new nint[threadCount][];
        using Barrier barrier = new(threadCount);
        Thread[] threads = new Thread[threadCount];
        for(int thread = 0; thread < threadCount; thread++)
        {
            int index = thread;
            threads[thread] = new Thread(() =>
            {
                taken[index] = new nint[regionsPerThread];
                barrier.SignalAndWait();
                for(int region = 0; region < regionsPerThread; region++)
                {
                    taken[index][region] = (nint)Take();
                }
            });
            threads[thread].Start();
        }
        foreach(Thread thread in threads)
        {
            thread.Join();
        }

        nint[] all = taken.SelectMany(regions => regions).ToArray();
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Equal((ulong)(1 + all.Length) * RegionSize, Globals->allocationHeapSize);
        foreach(nint address in all)
        {
            AllocationRegionHeader* header = (AllocationRegionHeader*)address;
            Assert.True((byte*)header >= LowerAddressSpace.EndAddress - Globals->allocationHeapSize);
            Assert.True((byte*)header < LowerAddressSpace.EndAddress);
            Assert.Equal(AllocationRegionState.Active, header->regionState);
            Assert.Equal(AllocationRegionHeader.Size, header->allocatedSize);
        }
    }

    [Fact]
    public void TakeFreeRegion_ConcurrentTakeAndCollect_NoRegionSharedByTwoThreads()
    {
        //Threads take regions, write their mark into the data, check it and retire the region,
        //while the GC frees retired regions and returns edge ones. A region given to two threads at once loses a mark
        InitSmallRegions();
        const int threadCount = 6;
        const int iterations = 5000;
        int conflicts = 0;
        bool stop = false;
        using Barrier barrier = new(threadCount + 1);

        Thread[] threads = new Thread[threadCount];
        for(int thread = 0; thread < threadCount; thread++)
        {
            long mark = thread + 1;
            threads[thread] = new Thread(() =>
            {
                barrier.SignalAndWait();
                for(int iteration = 0; iteration < iterations; iteration++)
                {
                    AllocationRegion region = AllocationHeap.TakeFreeRegion(out bool success);
                    if(!success)
                    {
                        Thread.Yield();
                        continue;
                    }
                    long* data = (long*)((byte*)region.regionHeader + AllocationRegionHeader.Size);
                    Volatile.Write(ref *data, mark);
                    Thread.SpinWait(50);
                    if(Volatile.Read(ref *data) != mark)
                    {
                        Interlocked.Increment(ref conflicts);
                    }
                    Retire(region.regionHeader);
                }
            });
            threads[thread].Start();
        }
        Thread gc = new(() =>
        {
            barrier.SignalAndWait();
            while(!Volatile.Read(ref stop))
            {
                GarbageCollector.CollectAllocationHeap();
            }

            //Final collection on the same thread: there is only one GC thread
            GarbageCollector.CollectAllocationHeap();
        });
        gc.Start();

        foreach(Thread thread in threads)
        {
            thread.Join();
        }
        Volatile.Write(ref stop, true);
        gc.Join();

        Assert.Equal(0, conflicts);

        //Everything except the region of hardware thread 0 is free, and the edge is returned
        for(ulong index = 1; index <= AllocationHeap.PageCount; index++)
        {
            AllocationRegionHeader* header = AllocationHeap.GetRegion(index);
            Assert.NotEqual(AllocationRegionState.Retired, header->regionState);
        }
        Assert.Equal(AllocationRegionState.Active, AllocationHeap.GetRegion(AllocationHeap.PageCount)->regionState);
    }

    [Fact]
    public void CollectAllocationHeap_ReturnsAllFreeEdgeRegions()
    {
        InitSmallRegions();
        AllocationRegionHeader* r1 = Take();
        AllocationRegionHeader* r2 = Take();
        AllocationRegionHeader* r3 = Take();
        Assert.Equal(4UL * RegionSize, Globals->allocationHeapSize);

        Retire(r2);
        Retire(r3);
        GarbageCollector.CollectAllocationHeap();

        //r3 and r2 are returned, r1 is active and stops the loop
        Assert.Equal(2UL * RegionSize, Globals->allocationHeapSize);
        Assert.Equal((nint)r1, (nint)AllocationHeap.GetRegion(AllocationHeap.PageCount));
    }

    [Fact]
    public void CollectAllocationHeap_FreeRegionInsideHeap_IsKeptAndReused()
    {
        InitSmallRegions();
        AllocationRegionHeader* r1 = Take();
        Take();

        Retire(r1);
        GarbageCollector.CollectAllocationHeap();

        //r1 is not at the edge: heap size is kept, the region is free and is taken again instead of growing
        Assert.Equal(3UL * RegionSize, Globals->allocationHeapSize);
        Assert.Equal(AllocationRegionState.Free, r1->regionState);
        Assert.Equal(AllocationRegionHeader.Size, r1->allocatedSize);
        Assert.Equal((nint)r1, (nint)Take());
        Assert.Equal(3UL * RegionSize, Globals->allocationHeapSize);
    }

    [Fact]
    public void TakeFreeRegion_NoSpace_FailsWithoutChangingHeap()
    {
        InitSmallRegions(lowerSpaceSize: 2 * RegionSize);
        Take();
        AllocationHeap.TakeFreeRegion(out bool success);
        Assert.False(success);
        Assert.Equal(2UL * RegionSize, Globals->allocationHeapSize);
        Assert.False(Globals->allocationHeapLock);
    }

    [Fact]
    public void Allocate_ObjectLargerThanRegion_Throws()
    {
        InitSmallRegions();
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        AllocationRegionHeader* region = hthread->allocationRegion.regionHeader;
        uint maxSize = (uint)(RegionSize - AllocationRegionHeader.Size - ObjectHeader.Size);

        Assert.Throws<ArgumentOutOfRangeException>(() => hthread->GCNew(maxSize + 1, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => hthread->GCNew(uint.MaxValue, out _));

        //Nothing changed: no region was retired
        Assert.Equal((nint)region, (nint)hthread->allocationRegion.regionHeader);
        Assert.Equal(RegionSize, Globals->allocationHeapSize);
    }

    [Fact]
    public void Allocate_ObjectOfWholeRegion_TakesNewRegion()
    {
        InitSmallRegions();
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        AllocationRegionHeader* first = hthread->allocationRegion.regionHeader;
        uint maxSize = (uint)(RegionSize - AllocationRegionHeader.Size - ObjectHeader.Size);

        hthread->GCNew(1, out _);
        ulong* handle = hthread->GCNew(maxSize, out bool success);

        Assert.True(success);
        AllocationRegionHeader* second = hthread->allocationRegion.regionHeader;
        Assert.NotEqual((nint)first, (nint)second);
        Assert.Equal(AllocationRegionState.Retired, first->regionState);
        Assert.Equal((uint)RegionSize, second->allocatedSize);
        Assert.Equal((nint)second + AllocationRegionHeader.Size, (nint)Handle.GetObjectAddress(*handle));
    }

    [Fact]
    public void Allocate_NoSpaceForNewRegion_ThrowsAndRecoversAfterCollection()
    {
        //No GC thread: the mutator does not wait for a cycle and gets OOM at once
        InitSmallRegions(lowerSpaceSize: RegionSize);
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        AllocationRegionHeader* region = hthread->allocationRegion.regionHeader;
        uint maxSize = (uint)(RegionSize - AllocationRegionHeader.Size - ObjectHeader.Size);

        ulong* small = hthread->GCNew(1, out _);
        Assert.Throws<OutOfMemoryException>(() => hthread->GCNew(maxSize, out _));

        //Full region is retired before taking a new one, so the GC can collect it while the mutator waits
        Assert.True(hthread->allocationRegion.regionHeader is null);
        Assert.Equal(AllocationRegionState.Retired, region->regionState);

        //Alive object does not fit in the free space: region stays retired
        Assert.False(GarbageCollector.CollectAllocationHeap());
        Assert.Equal(AllocationRegionState.Retired, region->regionState);

        //After the deletion the region is collected and the next allocation takes a region again
        ObjectAccessor.DeleteObject(hthread, small);
        Assert.True(GarbageCollector.CollectAllocationHeap());
        hthread->GCNew(1, out bool success);
        Assert.True(success);
        Assert.False(hthread->allocationRegion.regionHeader is null);
    }
}
