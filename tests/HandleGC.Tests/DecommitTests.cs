using HandleGC.LAS;
using HandleGC.UAS.Handles;
using HandleGC.UAS;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;
using System.Runtime.InteropServices;

namespace HandleGC.Tests;

/// <summary>
/// Decommit of free regions inside the allocation heap (stage 9)
/// </summary>
public sealed unsafe partial class DecommitTests : IDisposable
{
    private const ulong RegionSize = 4096UL * 4;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static Globals* Globals => UpperAddressSpace.Globals;

    private static GCConfig Init(int decommitDelayMilliseconds = 0)
    {
        GCConfig config = new()
        {
            AllocationRegionSize = RegionSize,
            MutatorThreadCount = 1,
            DecommitDelayMilliseconds = decommitDelayMilliseconds
        };
        Runtime.Init(config);
        return config;
    }

    private static AllocationRegionHeader* Take()
    {
        AllocationRegion region = AllocationHeap.TakeFreeRegion(out bool success);
        Assert.True(success);
        return region.regionHeader;
    }

    /// <summary>
    /// Frees a taken region inside the heap: retires it and runs the region phase of the GC
    /// </summary>
    private static void Free(AllocationRegionHeader* header)
    {
        AllocationRegionHeader.WriteState(header, AllocationRegionState.Retired);
        Assert.True(GarbageCollector.CollectAllocationHeap());
    }

    #region VirtualQuery
    private const uint MEM_COMMIT = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nuint VirtualQuery(nint address, out MemoryBasicInformation buffer, nuint length);

    /// <summary>
    /// Whether the page is committed. Always true outside of Windows, where decommit is a no-op
    /// </summary>
    private static bool IsCommitted(byte* address)
    {
        if(!OperatingSystem.IsWindows())
        {
            return true;
        }
        Assert.NotEqual(0u, (uint)VirtualQuery((nint)address, out MemoryBasicInformation info, (nuint)sizeof(MemoryBasicInformation)));
        return info.State == MEM_COMMIT;
    }
    #endregion

    [Fact]
    public void FreeRegionInsideHeap_IsDecommittedExceptHeaderPage()
    {
        GCConfig config = Init();
        AllocationRegionHeader* inner = Take();
        Take();
        Free(inner);
        Assert.Equal(AllocationRegionState.Free, inner->regionState);

        Assert.Equal(1, GarbageCollector.DecommitFreeRegions(config));
        Assert.Equal(AllocationRegionState.Decommitted, inner->regionState);
        Assert.Equal(1, GCStatistics.RegionsDecommitted);
        Assert.True(IsCommitted((byte*)inner));
        Assert.Equal(OperatingSystem.IsWindows(), !IsCommitted((byte*)inner + LowerAddressSpace.MemoryPageSize));
        Assert.Equal(OperatingSystem.IsWindows(), !IsCommitted((byte*)inner + RegionSize - 1));
        Invariants.Check(quiescent: true);

        //Nothing left to decommit
        Assert.Equal(0, GarbageCollector.DecommitFreeRegions(config));
    }

    [Fact]
    public void FreeRegion_YoungerThanDelay_StaysCommitted()
    {
        GCConfig config = Init(decommitDelayMilliseconds: 60_000);
        AllocationRegionHeader* inner = Take();
        Take();
        Free(inner);

        Assert.Equal(0, GarbageCollector.DecommitFreeRegions(config));
        Assert.Equal(AllocationRegionState.Free, inner->regionState);
        Assert.True(IsCommitted((byte*)inner + LowerAddressSpace.MemoryPageSize));
    }

    [Fact]
    public void Take_PrefersFreeRegion_ThenDecommittedOne_ThenGrowth()
    {
        GCConfig config = Init();
        AllocationRegionHeader* first = Take();
        AllocationRegionHeader* second = Take();
        Take();
        Free(first);
        Assert.Equal(1, GarbageCollector.DecommitFreeRegions(config));
        Free(second);
        ulong heapSize = Globals->allocationHeapSize;

        //The free region first: no commit needed
        Assert.Equal((nint)second, (nint)Take());
        Assert.Equal(0, GCStatistics.RegionsRecommitted);

        //Then the decommitted one, committed again: the whole body can be written
        AllocationRegionHeader* taken = Take();
        Assert.Equal((nint)first, (nint)taken);
        Assert.Equal(AllocationRegionState.Active, taken->regionState);
        Assert.Equal(1, GCStatistics.RegionsRecommitted);
        Assert.True(IsCommitted((byte*)taken + RegionSize - 1));
        new Span<byte>((byte*)taken + AllocationRegionHeader.Size, (int)(RegionSize - AllocationRegionHeader.Size)).Fill(0xAB);
        Assert.Equal(heapSize, Globals->allocationHeapSize);

        //Only then the heap grows
        Take();
        Assert.Equal(heapSize + RegionSize, Globals->allocationHeapSize);
    }

    [Fact]
    public void ReturnedEdgeRegions_AreDecommittedAfterDelay_AndCommittedOnGrowth()
    {
        GCConfig config = Init();
        AllocationRegionHeader* inner = Take();
        AllocationRegionHeader* edge = Take();
        Free(inner);
        Assert.Equal(1, GarbageCollector.DecommitFreeRegions(config));
        Assert.Equal(AllocationRegionState.Decommitted, inner->regionState);

        //Freeing the edge region returns it and then the decommitted one behind it, without committing it again
        ulong heapSize = Globals->allocationHeapSize;
        Free(edge);
        Assert.Equal(heapSize - 2 * RegionSize, Globals->allocationHeapSize);
        Assert.Equal(0, GCStatistics.RegionsRecommitted);
        Assert.True(IsCommitted((byte*)edge + LowerAddressSpace.MemoryPageSize));

        //The first call starts the window, the second one (delay 0) decommits what stayed free space, header pages too
        Assert.False(GarbageCollector.DecommitFreeSpace(config));
        Assert.True(GarbageCollector.DecommitFreeSpace(config));
        foreach(nint region in new[] { (nint)inner, (nint)edge })
        {
            Assert.Equal(OperatingSystem.IsWindows(), !IsCommitted((byte*)region));
            Assert.Equal(OperatingSystem.IsWindows(), !IsCommitted((byte*)region + LowerAddressSpace.MemoryPageSize));
        }

        //Growth takes the place next to the heap (where "inner" was) and commits it again: the whole of it can be written
        AllocationRegionHeader* grown = Take();
        Assert.Equal((nint)inner, (nint)grown);
        new Span<byte>((byte*)grown + AllocationRegionHeader.Size, (int)(RegionSize - AllocationRegionHeader.Size)).Fill(0xCD);
        Invariants.Check(quiescent: true);
    }

    [Fact]
    public void FreeSpace_YoungerThanDelay_StaysCommitted()
    {
        GCConfig config = Init(decommitDelayMilliseconds: 60_000);
        AllocationRegionHeader* edge = Take();
        Free(edge);
        Assert.False(GarbageCollector.DecommitFreeSpace(config));
        Assert.False(GarbageCollector.DecommitFreeSpace(config));
        Assert.True(IsCommitted((byte*)edge + LowerAddressSpace.MemoryPageSize));
    }

    [Fact]
    public void CompactedTailOfGlobalHeap_IsDecommitted()
    {
        GCConfig config = Init();
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        List<nint> handles = [];
        for(int index = 0; index < 400; index++)
        {
            handles.Add((nint)hthread->GCNew(100, out _));
        }
        AllocationRegionHeader.WriteState(hthread->allocationRegion.regionHeader, AllocationRegionState.Retired);
        hthread->allocationRegion = default;
        Assert.True(GarbageCollector.CollectAllocationHeap());
        byte* oldTop = GlobalHeap.TopAddress;
        Assert.True(IsCommitted(oldTop - 1));

        //Delete the last half: compaction cuts it off, then the free space decommit gives it back
        for(int index = 200; index < handles.Count; index++)
        {
            ObjectAccessor.DeleteObject(hthread, (ulong*)handles[index]);
        }
        GarbageCollector.CollectGlobalHeap();
        Assert.True(GlobalHeap.TopAddress + 2 * LowerAddressSpace.MemoryPageSize < oldTop);
        Assert.True(IsCommitted(oldTop - 1));

        //The tail must stay free space for the whole window: the first call starts it, the second one (delay 0) decommits
        Assert.False(GarbageCollector.DecommitFreeSpace(config));
        Assert.True(GarbageCollector.DecommitFreeSpace(config));
        Assert.Equal(OperatingSystem.IsWindows(), !IsCommitted(oldTop - 1));
        Assert.True(IsCommitted(GlobalHeap.TopAddress - 1));
        Invariants.Check(quiescent: true);
    }

    [Fact]
    public void FreeSpace_IsNotCommitted_AndGlobalHeapCommitsWhatItTakes()
    {
        Init();
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        byte* gapStart = LowerAddressSpace.StartAddress;
        Assert.Equal(OperatingSystem.IsWindows(), !IsCommitted(gapStart));

        //Evacuation commits the reservation in the global heap
        for(int index = 0; index < 400; index++)
        {
            hthread->GCNew(100, out bool success);
            Assert.True(success);
        }
        AllocationRegionHeader.WriteState(hthread->allocationRegion.regionHeader, AllocationRegionState.Retired);
        hthread->allocationRegion = default;
        Assert.True(GarbageCollector.CollectAllocationHeap());
        Assert.True(Globals->globalHeapSize > 4 * LowerAddressSpace.MemoryPageSize);
        Assert.True(IsCommitted(gapStart + Globals->globalHeapSize - 1));
        Invariants.Check(quiescent: true);
    }

    [Fact]
    public void ConcurrentChurn_WithImmediateDecommit_KeepsInvariants()
    {
        //Every free region is decommitted at the next cycle: mutators keep taking decommitted regions back
        Runtime.Init(new GCConfig
        {
            MutatorThreadCount = 4,
            AllocationRegionSize = RegionSize,
            LowerSpaceSize = 64UL * 1024 * 1024,
            DecommitDelayMilliseconds = 0
        });
        Runtime.StartGCThread();
        Exception? error = null;
        Globals->RunAll(hthread =>
        {
            try
            {
                Random random = new((int)(nint)hthread);
                nint[] slots = new nint[500];
                for(int iteration = 0; iteration < 200_000; iteration++)
                {
                    ulong* handle = hthread->GCNew((uint)random.Next(8, 300), out _);
                    using(ObjectAccess access = ObjectAccessor.Begin(handle))
                    {
                        *(long*)access.Data = iteration;
                    }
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
        Assert.True(GCStatistics.RegionsDecommitted > 0, "No region was decommitted");
        Assert.True(GCStatistics.RegionsRecommitted > 0, "No decommitted region was taken back");
        Invariants.Check(quiescent: true);
    }
}
