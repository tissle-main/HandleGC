using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;

namespace HandleGC.Tests;

/// <summary>
/// Dead bytes of the global heap are counted by the mutators on deletion instead of a GC walk of the heap (stage 9)
/// </summary>
public sealed unsafe class GlobalHeapDeadBytesTests : IDisposable
{
    private const ulong RegionSize = 4096UL * 16;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static uint LengthOf(ulong* handle)
    {
        return ((ObjectHeader*)Handle.GetObjectAddress(*handle))->Length;
    }

    /// <summary>
    /// Moves every object of the thread's region to the global heap
    /// </summary>
    private static void Evacuate(HardwareThread* hthread)
    {
        AllocationRegionHeader.WriteState(hthread->allocationRegion.regionHeader, AllocationRegionState.Retired);
        hthread->allocationRegion = default;
        Assert.True(GarbageCollector.CollectAllocationHeap());
    }

    [Fact]
    public void Delete_CountsOnlyObjectsOfGlobalHeap()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, AllocationRegionSize = RegionSize });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        ulong* inGlobalHeap = hthread->GCNew(100, out _);
        ulong* keptInGlobalHeap = hthread->GCNew(40, out _);
        Evacuate(hthread);
        ulong* inRegion = hthread->GCNew(200, out _);

        ObjectAccessor.DeleteObject(hthread, inRegion);
        Assert.Equal(0UL, GarbageCollector.GlobalHeapDeadBytes);

        uint length = LengthOf(inGlobalHeap);
        ObjectAccessor.DeleteObject(hthread, inGlobalHeap);
        Assert.Equal(length, GarbageCollector.GlobalHeapDeadBytes);
        Assert.Equal(length, hthread->globalHeapDeadBytes);
        Invariants.Check(quiescent: true);

        //Compaction removes the dead bytes: the thread counter keeps growing, the difference goes back to zero
        GarbageCollector.CollectGlobalHeap();
        Assert.Equal(0UL, GarbageCollector.GlobalHeapDeadBytes);
        Assert.Equal(length, hthread->globalHeapDeadBytes);
        Assert.Equal((ulong)LengthOf(keptInGlobalHeap), UpperAddressSpace.Globals->globalHeapSize);
        Invariants.Check(quiescent: true);
    }

    [Fact]
    public void RunCycle_CompactsWhenCounterExceedsRatio()
    {
        GCConfig config = new() { MutatorThreadCount = 1, AllocationRegionSize = RegionSize, GlobalHeapDeadRatio = 0.5 };
        Runtime.Init(config);
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        ulong*[] handles = new ulong*[100];
        for(int index = 0; index < handles.Length; index++)
        {
            handles[index] = hthread->GCNew(48, out _);
        }
        Evacuate(hthread);

        //Exactly half is dead: not above the ratio
        for(int index = 0; index < handles.Length; index += 2)
        {
            ObjectAccessor.DeleteObject(hthread, handles[index]);
        }
        GCThread.RunCycle(config);
        Assert.Equal(0, GCThread.GlobalHeapCollections);

        ObjectAccessor.DeleteObject(hthread, handles[1]);
        GCThread.RunCycle(config);
        Assert.Equal(1, GCThread.GlobalHeapCollections);
        Assert.Equal(0UL, GarbageCollector.GlobalHeapDeadBytes);
        Invariants.Check(quiescent: true);
    }

    [Fact]
    public void Init_ForgetsReclaimedBytes()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, AllocationRegionSize = RegionSize });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        ulong* handle = hthread->GCNew(100, out _);
        Evacuate(hthread);
        ObjectAccessor.DeleteObject(hthread, handle);
        GarbageCollector.CollectGlobalHeap();
        Runtime.Shutdown();

        //Thread counters start from zero again, so must the reclaimed bytes
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, AllocationRegionSize = RegionSize });
        hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        handle = hthread->GCNew(100, out _);
        Evacuate(hthread);
        uint length = LengthOf(handle);
        ObjectAccessor.DeleteObject(hthread, handle);
        Assert.Equal(length, GarbageCollector.GlobalHeapDeadBytes);
    }

    [Fact]
    public void ConcurrentChurn_CounterMatchesHeapAfterStop()
    {
        //Mutators delete objects while the GC evacuates and compacts. When everything stops the counter must be exact
        Runtime.Init(new GCConfig { MutatorThreadCount = 4, AllocationRegionSize = RegionSize, LowerSpaceSize = 64UL * 1024 * 1024 });
        Runtime.StartGCThread();
        Exception? error = null;
        UpperAddressSpace.Globals->RunAll(hthread =>
        {
            try
            {
                Random random = new((int)(nint)hthread);
                nint[] slots = new nint[2000];
                for(int iteration = 0; iteration < 200_000; iteration++)
                {
                    ulong* handle = hthread->GCNew((uint)random.Next(8, 300), out _);
                    int slot = random.Next(slots.Length);
                    if(slots[slot] != 0)
                    {
                        ObjectAccessor.DeleteObject(hthread, (ulong*)slots[slot]);
                    }
                    slots[slot] = (nint)handle;
                    HardwareThread.SafePoint(hthread);
                }
            }
            catch(Exception exception)
            {
                error = exception;
            }
        });
        Runtime.StopMutatorThreads();
        Runtime.StopGCThread();

        Assert.Null(error);
        Assert.True(GCThread.GlobalHeapCollections > 0, "The GC never compacted the global heap");
        Invariants.Check(quiescent: true);
    }
}
