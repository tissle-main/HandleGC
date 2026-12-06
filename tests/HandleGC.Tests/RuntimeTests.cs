using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;

namespace HandleGC.Tests;

public sealed unsafe class RuntimeTests : IDisposable
{
    public void Dispose()
    {
        Runtime.Shutdown();
    }

    [Fact]
    public void InitAndShutdown_CanBeRepeated()
    {
        for(int iteration = 0; iteration < 3; iteration++)
        {
            Runtime.Init(new GCConfig());
            Assert.True(Runtime.IsInitialized);
            Runtime.Shutdown();
            Assert.False(Runtime.IsInitialized);
            Assert.True(UpperAddressSpace.Globals is null);
        }
    }

    [Fact]
    public void Init_Twice_Throws()
    {
        Runtime.Init(new GCConfig());
        Assert.Throws<InvalidOperationException>(() => Runtime.Init(new GCConfig()));
    }

    [Fact]
    public void Init_AppliesConfig()
    {
        GCConfig config = new()
        {
            LowerSpaceSize = 4096UL * 1000,
            AllocationRegionSize = 4096UL * 10,
            MutatorThreadCount = 4
        };
        Runtime.Init(config);

        Globals* globals = UpperAddressSpace.Globals;
        Assert.Equal(config.LowerSpaceSize, LowerAddressSpace.Size);
        Assert.Equal(config.AllocationRegionSize, AllocationHeap.AllocationRegionSize);
        Assert.Equal(4, globals->mutatorThreadCount);
        Assert.Equal(4UL * config.AllocationRegionSize, globals->allocationHeapSize);

        //Hardware threads are placed after Globals, before the handle table bitmap, one cache line each
        Assert.True((byte*)globals->GetHardwareThread(0) >= (byte*)globals + sizeof(Globals));
        Assert.True((byte*)globals->GetHardwareThread(4) <= UpperAddressSpace.HandleTableBitmap);
        for(int index = 0; index < 4; index++)
        {
            HardwareThread* hthread = globals->GetHardwareThread(index);
            Assert.Equal((uint)index, hthread->handleTableChunk.ChunkIndex);
            Assert.True(globals->ContainsHandleTableChunk((uint)index));
            Assert.Equal(AllocationRegionState.Active, hthread->allocationRegion.regionHeader->regionState);
        }
        Assert.False(globals->ContainsHandleTableChunk(4));
    }

    [Fact]
    public void Allocate_HandlePointsToObject()
    {
        Runtime.Init(new GCConfig());
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);

        ulong* handle = hthread->GCNew(100, out bool success);

        Assert.True(success);
        ObjectHeader* header = (ObjectHeader*)Handle.GetObjectAddress(*handle);
        Assert.True(header->Alive);
        Assert.Equal(ObjectHeader.Size + 100, header->Length);
        Assert.Equal((ulong)(handle - UpperAddressSpace.HandleTable), header->HandleIndex);
    }

    [Fact]
    public void Validate_RejectsInvalidConfig()
    {
        Assert.Throws<ArgumentException>(() => Runtime.Init(new GCConfig { MutatorThreadCount = 0 }));
        Assert.Throws<ArgumentException>(() => Runtime.Init(new GCConfig { AllocationRegionSize = 1000 }));
        Assert.Throws<ArgumentException>(() => Runtime.Init(new GCConfig { UpperSpaceSize = 4096 }));
        Assert.False(Runtime.IsInitialized);
    }
}
