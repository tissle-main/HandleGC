using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;

namespace HandleGC.Tests;

public sealed unsafe class GlobalHeapTests : IDisposable
{
    private const ulong RegionSize = 4096UL * 16;

    [ThreadStatic]
    private static int expectedTag;
    private static int tagMismatches;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static Globals* Globals => UpperAddressSpace.Globals;

    private static ulong* New(HardwareThread* hthread, uint size, int tag)
    {
        ulong* handle = hthread->GCNew(size, out bool success);
        Assert.True(success);
        *(int*)(Handle.GetObjectAddress(*handle) + ObjectHeader.Size) = tag;
        return handle;
    }

    private static ObjectHeader* HeaderOf(ulong* handle)
    {
        return (ObjectHeader*)Handle.GetObjectAddress(*handle);
    }

    /// <summary>
    /// Checks heap invariants from a quiet state (no GC, no mutators). Subset of stage 6.3
    /// </summary>
    private static void CheckQuietInvariants()
    {
        Assert.True(Globals->globalHeapSize + Globals->allocationHeapSize <= LowerAddressSpace.Size);

        //Global heap is dense and every alive object is referenced by its handle
        byte* address = LowerAddressSpace.StartAddress;
        byte* top = GlobalHeap.TopAddress;
        while(address < top)
        {
            ObjectHeader* header = (ObjectHeader*)address;
            Assert.True(header->Length >= ObjectHeader.Size);
            if(header->Alive)
            {
                ulong value = UpperAddressSpace.HandleTable[header->HandleIndex];
                Assert.Equal((ulong)address, value & Handle.AddressMask);
                Assert.False(Handle.GetGCLocked(value));
                Assert.Equal(0UL, Handle.GetUsageCount(value));
            }
            address += header->Length;
        }
        Assert.Equal((nint)top, (nint)address);
    }

    [Fact]
    public void CollectGlobalHeap_CompactsAndSetsSize()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, AllocationRegionSize = RegionSize });
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        const int count = 300;
        ulong*[] handles = new ulong*[count];
        for(int index = 0; index < count; index++)
        {
            handles[index] = New(hthread, (uint)(8 + index % 40), index);
        }

        //Move everything to the global heap
        AllocationRegionHeader.WriteState(hthread->allocationRegion.regionHeader, AllocationRegionState.Retired);
        hthread->allocationRegion = default;
        Assert.True(GarbageCollector.CollectAllocationHeap());
        ulong sizeBefore = Globals->globalHeapSize;

        ulong liveBytes = 0;
        for(int index = 0; index < count; index++)
        {
            if(index % 4 == 1)
            {
                ObjectAccessor.DeleteObject(hthread, handles[index]);
            }
            else
            {
                liveBytes += HeaderOf(handles[index])->Length;
            }
        }
        Assert.Equal(sizeBefore - liveBytes, GarbageCollector.GlobalHeapDeadBytes);

        GarbageCollector.CollectGlobalHeap();

        //Stage 4.1: size is measured from the start of the space, not from the end of the old heap
        Assert.Equal(liveBytes, Globals->globalHeapSize);
        Assert.Equal(0UL, GarbageCollector.GlobalHeapDeadBytes);
        CheckQuietInvariants();
        for(int index = 0; index < count; index++)
        {
            if(index % 4 != 1)
            {
                Assert.Equal(index, *(int*)((byte*)HeaderOf(handles[index]) + ObjectHeader.Size));
            }
        }
    }

    [Fact]
    public void CollectAllocationRegion_NoSpaceForLiveObjects_KeepsRegionAndSizes()
    {
        //Three regions fill the whole space: there is no room in the global heap for the alive objects
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, AllocationRegionSize = RegionSize, LowerSpaceSize = 3 * RegionSize });
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        AllocationRegionHeader* first = hthread->allocationRegion.regionHeader;
        List<nint> firstRegionObjects = [];
        while(hthread->allocationRegion.regionHeader == first)
        {
            firstRegionObjects.Add((nint)New(hthread, 1000, 0));
        }

        //The last object is already in the second region
        firstRegionObjects.RemoveAt(firstRegionObjects.Count - 1);
        while(Globals->allocationHeapSize < 3 * RegionSize)
        {
            New(hthread, 1000, 0);
        }
        Assert.Equal(0UL, LowerAddressSpace.FreeSpace);

        Assert.False(GarbageCollector.CollectAllocationHeap());
        Assert.Equal(AllocationRegionState.Retired, first->regionState);
        Assert.Equal(0UL, Globals->globalHeapSize);
        Assert.Equal(3 * RegionSize, Globals->allocationHeapSize);

        //Without alive objects the region needs no space and is freed
        foreach(nint handle in firstRegionObjects)
        {
            ObjectAccessor.DeleteObject(hthread, (ulong*)handle);
        }
        GarbageCollector.CollectAllocationHeap();
        Assert.Equal(AllocationRegionState.Free, first->regionState);
        Assert.Equal(0UL, Globals->globalHeapSize);
        CheckQuietInvariants();
    }

    [Fact]
    public void GCAndMutators_CompeteForLastMegabytes_InvariantsHoldAndNoOOM()
    {
        //Small space, high allocation rate, bounded live set: the GC thread and the mutators share the last megabytes.
        //Backpressure must keep mutators away from OOM, and the heaps must never overlap
        GCConfig config = new()
        {
            MutatorThreadCount = 3,
            LowerSpaceSize = 4096UL * 2048,
            AllocationRegionSize = RegionSize,
            MarkBatchBytes = 16 * 1024,
            GCIdleWaitMilliseconds = 1,
            //The space backpressure is tested here: the backlog limit would keep the heaps away from the last megabytes
            RetiredBacklogRegionsPerMutator = 0
        };
        Runtime.Init(config);
        const int liveObjects = 1500;
        const int allocationsPerThread = 120_000;
        int outOfMemory = 0;
        string? outOfMemoryState = null;
        int invariantViolations = 0;
        tagMismatches = 0;
        nint[][] liveHandles = new nint[config.MutatorThreadCount][];
        int[][] liveTags = new int[config.MutatorThreadCount][];
        int threadIndex = -1;
        using CountdownEvent finished = new(config.MutatorThreadCount);

        //GC first: mutators that run out of space before it starts have nobody to wait for
        Runtime.StartGCThread();
        Globals->RunAll(hthread =>
        {
            int index = Interlocked.Increment(ref threadIndex);
            nint[] handles = liveHandles[index] = new nint[liveObjects];
            int[] tags = liveTags[index] = new int[liveObjects];
            Random random = new(index);
            try
            {
                for(int iteration = 0; iteration < allocationsPerThread; iteration++)
                {
                    int tag = index * allocationsPerThread + iteration + 1;
                    ulong* handle = hthread->GCNew((uint)random.Next(8, 600), out _);
                    expectedTag = tag;
                    ObjectAccessor.AcquireObject(handle, &WriteTag);

                    int slot = random.Next(liveObjects);
                    if(handles[slot] != 0)
                    {
                        expectedTag = tags[slot];
                        ObjectAccessor.AcquireObject((ulong*)handles[slot], &CheckTag);
                        ObjectAccessor.DeleteObject(hthread, (ulong*)handles[slot]);
                    }
                    handles[slot] = (nint)handle;
                    tags[slot] = tag;
                    HardwareThread.SafePoint(hthread);
                }
            }
            catch(OutOfMemoryException exception)
            {
                if(Interlocked.Increment(ref outOfMemory) == 1)
                {
                    int retired = 0, free = 0, active = 0;
                    for(ulong region = 1; region <= AllocationHeap.PageCount; region++)
                    {
                        switch(AllocationHeap.GetRegion(region)->regionState)
                        {
                            case AllocationRegionState.Retired: retired++; break;
                            case AllocationRegionState.Free: free++; break;
                            default: active++; break;
                        }
                    }
                    outOfMemoryState = $"{exception.Message}; global heap {Globals->globalHeapSize}, allocation heap {Globals->allocationHeapSize}, " +
                        $"free space {LowerAddressSpace.FreeSpace}, regions: retired {retired}, free {free}, active {active}, " +
                        $"GC cycles {GCThread.CompletedCycles}, reclaims {GarbageCollector.ReclaimCount}, GC running {GCThread.IsRunning}";
                }
            }
            finally
            {
                finished.Signal();
            }
        });

        //Checker: both heaps grow only under the allocation lock, so under the lock the sizes are consistent
        bool stopChecker = false;
        Thread checker = new(() =>
        {
            while(!Volatile.Read(ref stopChecker))
            {
                AllocationHeap.EnterLock();
                ulong global = Globals->globalHeapSize;
                ulong allocation = Globals->allocationHeapSize;
                AllocationHeap.ExitLock();
                if(global + allocation > LowerAddressSpace.Size)
                {
                    Interlocked.Increment(ref invariantViolations);
                }
                Thread.Yield();
            }
        });
        checker.Start();

        //Wait for the mutators to finish their loops
        Assert.True(finished.Wait(TimeSpan.FromMinutes(2)));
        Volatile.Write(ref stopChecker, true);
        checker.Join();
        Runtime.StopGCThread();

        Assert.True(outOfMemory == 0, $"{outOfMemory} mutators got OOM: {outOfMemoryState}");
        Assert.Equal(0, invariantViolations);
        Assert.Equal(0, tagMismatches);
        Assert.True(GCThread.CompletedCycles > 0);
        Assert.True(GCThread.GlobalHeapCollections > 0);
        CheckQuietInvariants();

        //Every live object is intact and lies either in the global heap or in an allocation region
        byte* regionsStart = LowerAddressSpace.EndAddress - Globals->allocationHeapSize;
        for(int index = 0; index < config.MutatorThreadCount; index++)
        {
            for(int slot = 0; slot < liveObjects; slot++)
            {
                ulong* handle = (ulong*)liveHandles[index][slot];
                ObjectHeader* header = HeaderOf(handle);
                Assert.True(header->Alive);
                Assert.Equal((uint)(handle - UpperAddressSpace.HandleTable), header->HandleIndex);
                Assert.Equal(liveTags[index][slot], *(int*)((byte*)header + ObjectHeader.Size));
                Assert.True((byte*)header < GlobalHeap.TopAddress || (byte*)header >= regionsStart);
            }
        }
    }

    private static void WriteTag(byte* data)
    {
        *(int*)data = expectedTag;
    }

    private static void CheckTag(byte* data)
    {
        if(*(int*)data != expectedTag)
        {
            Interlocked.Increment(ref tagMismatches);
        }
    }

#if DEBUG
    [Fact]
    public void CheckGCThread_SecondThread_Throws()
    {
        Runtime.Init(new GCConfig());
        GarbageCollector.CollectHandleTable();
        Exception? error = null;
        Thread other = new(() => error = Record.Exception(GarbageCollector.CollectHandleTable));
        other.Start();
        other.Join();
        Assert.IsType<InvalidOperationException>(error);
    }
#endif
}
