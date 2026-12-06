using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;

namespace HandleGC.Tests;

public sealed unsafe class InvariantsTests : IDisposable
{
    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static Globals* Globals => UpperAddressSpace.Globals;

    /// <summary>
    /// Some objects in the global heap (some dead) and some in the region of hardware thread 0
    /// </summary>
    private static nint[] BuildHeap()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 2, AllocationRegionSize = 4096 * 16 });
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        List<nint> handles = [];
        for(int index = 0; index < 100; index++)
        {
            handles.Add((nint)hthread->GCNew((uint)(index % 30), out _));
        }
        AllocationRegionHeader.WriteState(hthread->allocationRegion.regionHeader, AllocationRegionState.Retired);
        hthread->allocationRegion = default;
        GarbageCollector.CollectAllocationHeap();
        for(int index = 0; index < 100; index += 3)
        {
            ObjectAccessor.DeleteObject(hthread, (ulong*)handles[index]);
        }
        for(int index = 0; index < 50; index++)
        {
            handles.Add((nint)hthread->GCNew(8, out _));
        }
        return handles.Where((_, index) => index >= 100 || index % 3 != 0).ToArray();
    }

    [Fact]
    public void Check_ConsistentHeap_Passes()
    {
        BuildHeap();
        Invariants.Check(quiescent: true);
        Invariants.Check(quiescent: false);
    }

    [Fact]
    public void Check_HandleWithFlag_Fails()
    {
        nint[] handles = BuildHeap();
        *(ulong*)handles[0] |= Handle.RSFlagMask;
        Assert.Throws<InvariantViolationException>(() => Invariants.Check(quiescent: false));
    }

    [Fact]
    public void Check_HandleToDeadObject_Fails()
    {
        nint[] handles = BuildHeap();
        ((ObjectHeader*)Handle.GetObjectAddress(*(ulong*)handles[1]))->Alive = false;
        Assert.Throws<InvariantViolationException>(() => Invariants.Check(quiescent: true));
    }

    [Fact]
    public void Check_LostHandle_Fails()
    {
        //Object stays alive, but its handle is zero: count of handles and alive objects differ
        nint[] handles = BuildHeap();
        *(ulong*)handles[^1] = 0;
        Assert.Throws<InvariantViolationException>(() => Invariants.Check(quiescent: true));
    }

    [Fact]
    public void Check_BrokenGlobalHeapLayout_Fails()
    {
        BuildHeap();
        ((ObjectHeader*)LowerAddressSpace.StartAddress)->Length += 8;
        Assert.Throws<InvariantViolationException>(() => Invariants.Check(quiescent: false));
    }

    [Fact]
    public void Check_HandleOutsideHeaps_Fails()
    {
        nint[] handles = BuildHeap();
        *(ulong*)handles[2] = (ulong)(LowerAddressSpace.StartAddress + Globals->globalHeapSize + 64);
        Assert.Throws<InvariantViolationException>(() => Invariants.Check(quiescent: false));
    }

    [Fact]
    public void Check_OverlappingHeaps_Fails()
    {
        BuildHeap();
        Globals->globalHeapSize = LowerAddressSpace.Size;
        Assert.Throws<InvariantViolationException>(() => Invariants.Check(quiescent: false));
    }
}
