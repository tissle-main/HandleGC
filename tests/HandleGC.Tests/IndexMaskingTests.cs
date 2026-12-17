using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Numerics;

namespace HandleGC.Tests;

/// <summary>
/// Spectre v1 index masking of the handle table and the chunk bitmap (stage 7)
/// </summary>
public sealed unsafe class IndexMaskingTests : IDisposable
{
    public void Dispose()
    {
        Runtime.Shutdown();
    }

    [Fact]
    public void Sizes_ArePowersOfTwo_AndBitmapCoversTableExactly()
    {
        Assert.True(BitOperations.IsPow2(HandleTable.HandleCount));
        Assert.True(BitOperations.IsPow2(HandleTableBitmap.ChunkCount));
        Assert.True(BitOperations.IsPow2(HandleTableBitmap.WordCount));
        Assert.Equal(HandleTable.HandleCount - 1, HandleTable.IndexMask);
        Assert.Equal(UpperAddressSpace.HandleTableSize, (ulong)HandleTable.HandleCount * sizeof(ulong));
        Assert.Equal((ulong)HandleTable.HandleCount, HandleTableBitmap.ChunkCount * HandleTableChunk.HandleCount);
    }

    [Fact]
    public void GetHandle_ValidIndexes_AreInsideTableAndRoundTrip()
    {
        Runtime.Init(new GCConfig());
        uint[] indexes = [0, 1, HandleTableChunk.HandleCount, HandleTable.HandleCount / 2, HandleTable.HandleCount - 1];
        foreach(uint index in indexes)
        {
            ulong* handle = HandleTable.GetHandle(index);
            Assert.Equal((nint)(UpperAddressSpace.HandleTable + index), (nint)handle);
            Assert.Equal(index, HandleTable.GetIndex(handle));
        }
    }

    [Fact]
    public void GetChunk_ReturnsChunkOverItsHandles()
    {
        Runtime.Init(new GCConfig());
        uint lastChunk = (uint)HandleTableBitmap.ChunkCount - 1;
        HandleTable.EnsureCommitted(lastChunk);
        HandleTableChunk chunk = HandleTableBitmap.GetChunk(lastChunk);
        Assert.Equal(lastChunk, chunk.ChunkIndex);
        Assert.True(chunk.Scan());

        uint handleIndex = chunk.Allocate((byte*)0x1000, out bool success);
        Assert.True(success);
        Assert.Equal(lastChunk * HandleTableChunk.HandleCount, handleIndex);
        Assert.Equal(0x1000UL, *HandleTable.GetHandle(handleIndex));
    }

#if !DEBUG
    //In Debug an index outside of the table fails an assertion: masking is the protection of the Release build,
    //where a mispredicted or forged index must still stay inside the table

    [Fact]
    public void GetHandle_IndexOutsideTable_IsWrappedIntoTable()
    {
        Runtime.Init(new GCConfig());
        uint[] indexes = [HandleTable.HandleCount, HandleTable.HandleCount + 5, uint.MaxValue];
        foreach(uint index in indexes)
        {
            ulong* handle = HandleTable.GetHandle(index);
            Assert.Equal((nint)(UpperAddressSpace.HandleTable + (index & HandleTable.IndexMask)), (nint)handle);
        }
    }

    [Fact]
    public void Bitmap_ChunkIndexOutsideBitmap_IsWrappedIntoBitmap()
    {
        Runtime.Init(new GCConfig());
        uint chunkIndex = (uint)HandleTableBitmap.ChunkCount - 1;
        uint forged = chunkIndex + (uint)HandleTableBitmap.ChunkCount;

        Assert.True(HandleTableBitmap.IsFree(chunkIndex));
        Assert.True(HandleTableBitmap.MarkOccupied(forged));
        Assert.False(HandleTableBitmap.IsFree(chunkIndex));
        HandleTableBitmap.MarkFree(forged);
        Assert.True(HandleTableBitmap.IsFree(chunkIndex));

        Assert.Equal(chunkIndex, HandleTableBitmap.GetChunk(forged).ChunkIndex);
    }
#endif
}
