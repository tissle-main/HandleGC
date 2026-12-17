using HandleGC.UAS;
using HandleGC.UAS.Handles;

namespace HandleGC.Tests;

public sealed unsafe class HandleTableChunkTests : IDisposable
{
    private const uint ChunkIndex = 100;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static ulong* FirstHandle => UpperAddressSpace.HandleTable + ChunkIndex * HandleTableChunk.HandleCount;

    private static HandleTableChunk NewChunk()
    {
        //The chunk is used without being reserved: commit it as the reservation would
        HandleTable.EnsureCommitted(ChunkIndex);
        return new HandleTableChunk(FirstHandle, ChunkIndex * HandleTableChunk.HandleCount);
    }

    [Fact]
    public void Allocate_FreshChunk_GivesAll64HandlesInOrderThenFails()
    {
        Runtime.Init(new GCConfig());
        HandleTableChunk chunk = NewChunk();
        for(uint slot = 0; slot < HandleTableChunk.HandleCount; slot++)
        {
            uint index = chunk.Allocate((byte*)(0x1000 + slot * 16), out bool success);
            Assert.True(success);
            Assert.Equal(ChunkIndex * HandleTableChunk.HandleCount + slot, index);
            Assert.Equal(0x1000UL + slot * 16, FirstHandle[slot]);
        }
        Assert.True(chunk.IsFull);
        chunk.Allocate((byte*)0x2000, out bool full);
        Assert.False(full);
    }

    [Fact]
    public void Allocate_AfterDeletion_RescansAndReusesFreedHandles()
    {
        Runtime.Init(new GCConfig());
        HandleTableChunk chunk = NewChunk();
        for(uint slot = 0; slot < HandleTableChunk.HandleCount; slot++)
        {
            chunk.Allocate((byte*)(0x1000 + slot * 16), out _);
        }

        //Deletion zeroes the handle: the chunk finds it on the next scan
        FirstHandle[5] = 0;
        FirstHandle[40] = 0;
        Assert.Equal(ChunkIndex * HandleTableChunk.HandleCount + 5, chunk.Allocate((byte*)0x3000, out bool first));
        Assert.Equal(ChunkIndex * HandleTableChunk.HandleCount + 40, chunk.Allocate((byte*)0x3010, out bool second));
        Assert.True(first && second);
        chunk.Allocate((byte*)0x3020, out bool full);
        Assert.False(full);
    }

    [Fact]
    public void Scan_FindsEveryZeroHandle()
    {
        Runtime.Init(new GCConfig());
        for(int slot = 0; slot < HandleTableChunk.HandleCount; slot++)
        {
            FirstHandle[slot] = slot % 3 == 0 ? 0 : 0x1000UL;
        }
        HandleTableChunk chunk = NewChunk();
        Assert.True(chunk.Scan());

        //Allocation order follows the found free handles
        for(uint slot = 0; slot < HandleTableChunk.HandleCount; slot += 3)
        {
            Assert.Equal(ChunkIndex * HandleTableChunk.HandleCount + slot, chunk.Allocate((byte*)0x2000, out bool success));
            Assert.True(success);
        }
        Assert.True(chunk.IsFull);
        Assert.False(chunk.Scan());
    }

    [Fact]
    public void Scan_FlagsOrCountAreNotFree()
    {
        //A handle with only flags or a usage count is not zero, so it is not free
        Runtime.Init(new GCConfig());
        for(int slot = 0; slot < HandleTableChunk.HandleCount; slot++)
        {
            FirstHandle[slot] = slot switch
            {
                0 => Handle.RSFlagMask,
                1 => Handle.GCLockedMask,
                2 => Handle.UsageOne,
                _ => 0x1000UL
            };
        }
        Assert.False(NewChunk().Scan());
    }
}
