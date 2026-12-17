using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS.Handles;

/// <summary>
/// Controls handle table bitmap. Bit 1 = chunk is free (may be reserved by a thread), bit 0 = chunk is occupied
/// (owned by a hardware thread, or full and waiting for the GC to find freed handles in it)
/// </summary>
/// <remarks>
/// Only <see cref="ReserveFreeChunk"/> turns a bit from 1 to 0 and only the GC (<see cref="MarkFree"/>) turns it back.
/// A thread can get a chunk only by turning its bit from 1 to 0, so a chunk with bit 0 never gets a new owner
/// until the GC frees it
/// </remarks>
internal static unsafe class HandleTableBitmap
{
    internal const ulong ChunkCount = UpperAddressSpace.HandleTableBitmapSize * 8;
    internal const ulong WordCount = UpperAddressSpace.HandleTableBitmapSize / sizeof(ulong);
    internal const uint ChunksPerWord = 64;

    /// <summary>
    /// Spectre v1: chunk and word indexes are masked before every access, so even a mispredicted path reads only
    /// inside the bitmap. Both counts are powers of two
    /// </summary>
    internal const uint ChunkIndexMask = (uint)ChunkCount - 1;
    internal const uint WordIndexMask = (uint)WordCount - 1;

    //Compile-time check: the constant conversion overflows (CS0221) if a count is not a power of two
    private const byte CountsArePowersOfTwo = (byte)((ChunkCount & ChunkIndexMask) == 0 && (WordCount & WordIndexMask) == 0 ? 0 : 256);

    /// <summary>
    /// Returns the bitmap word that holds the bit of the chunk, and the mask of that bit
    /// </summary>
    /// <param name="chunkIndex">Chunk index. Must be less than <see cref="ChunkCount"/></param>
    /// <param name="mask">Mask of the chunk bit in the word</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong* GetWord(uint chunkIndex, out ulong mask)
    {
        Debug.Assert(chunkIndex < ChunkCount, "Chunk index is outside of the bitmap");
        chunkIndex &= ChunkIndexMask;
        mask = 1UL << (int)(chunkIndex % ChunksPerWord);
        return GetWordByIndex(chunkIndex / ChunksPerWord);
    }

    /// <summary>
    /// Returns the bitmap word by its index
    /// </summary>
    /// <param name="wordIndex">Word index. Must be less than <see cref="WordCount"/></param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong* GetWordByIndex(uint wordIndex)
    {
        Debug.Assert(wordIndex < WordCount, "Word index is outside of the bitmap");
        return (ulong*)UpperAddressSpace.HandleTableBitmap + (wordIndex & WordIndexMask);
    }

    /// <summary>
    /// Returns the chunk by its index, with an empty free-handle bitmap
    /// </summary>
    /// <param name="chunkIndex">Chunk index. Must be less than <see cref="ChunkCount"/></param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static HandleTableChunk GetChunk(uint chunkIndex)
    {
        Debug.Assert(chunkIndex < ChunkCount, "Chunk index is outside of the bitmap");
        uint firstHandleIndex = (chunkIndex & ChunkIndexMask) * HandleTableChunk.HandleCount;
        return new HandleTableChunk(HandleTable.GetHandle(firstHandleIndex), firstHandleIndex);
    }

    /// <summary>
    /// Marks the corresponding chunk as reserved
    /// </summary>
    /// <param name="chunkIndex">Chunk index</param>
    /// <returns>True if current call reserved a chunk. Otherwise another thread has already done it</returns>
    /// <remarks>
    /// Method is thread-safe. Full fence: writes before the call are visible to a thread that sees the bit cleared
    /// </remarks>
    internal static bool MarkOccupied(uint chunkIndex)
    {
        ulong* word = GetWord(chunkIndex, out ulong mask);
        ulong previous = Interlocked.And(ref *word, ~mask);
        return (previous & mask) != 0;
    }

    /// <summary>
    /// Marks the corresponding chunk as free
    /// </summary>
    /// <param name="chunkIndex">Chunk index</param>
    /// <remarks>
    /// Method is thread-safe. Atomic: <see cref="MarkOccupied"/> may change other bits of the same word at the same time
    /// </remarks>
    internal static void MarkFree(uint chunkIndex)
    {
        ulong* word = GetWord(chunkIndex, out ulong mask);
        Interlocked.Or(ref *word, mask);
    }

    /// <summary>
    /// Checks whether the chunk is marked as free
    /// </summary>
    /// <param name="chunkIndex">Chunk index</param>
    internal static bool IsFree(uint chunkIndex)
    {
        ulong* word = GetWord(chunkIndex, out ulong mask);
        return (Volatile.Read(ref *word) & mask) != 0;
    }

    /// <summary>
    /// Finds free chunk and reserves it for the hardware thread
    /// </summary>
    /// <param name="self">Hardware thread that will own the chunk</param>
    /// <param name="success">Contains true if chunk was reserved successfully. Otherwise, contains false</param>
    /// <returns>Reserved chunk of handles</returns>
    /// <remarks>
    /// Method is thread-safe. On failure <see cref="HardwareThread.ownedChunkIndex"/> is set to <see cref="HardwareThread.NoChunk"/>:
    /// the thread owns no chunk, and the GC may free any chunk, including the one the thread has just left. The candidate is published in <see cref="HardwareThread.ownedChunkIndex"/> before the bit
    /// is cleared. The GC frees only chunks with bit 0, and reads the owners after reading the bit, so it either sees
    /// the bit still free or sees the new owner (see <see cref="LAS.GarbageCollection.GarbageCollector.CollectHandleTable"/>)
    /// </remarks>
    internal static HandleTableChunk ReserveFreeChunk(HardwareThread* self, out bool success)
    {
        for(uint wordIndex = 0; wordIndex < WordCount; wordIndex++)
        {
            ulong* wordAddress = GetWordByIndex(wordIndex);
            ulong word = Volatile.Read(ref *wordAddress);
            while(word != 0)
            {
                uint localChunkIndex = (uint)BitOperations.TrailingZeroCount(word);
                uint globalChunkIndex = wordIndex * ChunksPerWord + localChunkIndex;

                //Publish ownership first. A failed attempt leaves a foreign chunk index here: the GC then only skips it
                Volatile.Write(ref self->ownedChunkIndex, globalChunkIndex);
                if(MarkOccupied(globalChunkIndex))
                {
                    //Commit before the first use. On failure give the chunk back before the owner index: the GC skips it meanwhile
                    try
                    {
                        HandleTable.EnsureCommitted(globalChunkIndex);
                    }
                    catch(OutOfMemoryException)
                    {
                        MarkFree(globalChunkIndex);
                        Volatile.Write(ref self->ownedChunkIndex, HardwareThread.NoChunk);
                        throw;
                    }
                    success = true;
                    return GetChunk(globalChunkIndex);
                }

                //Another thread took it: try other chunks of the same word
                word = Volatile.Read(ref *wordAddress);
            }
        }

        Volatile.Write(ref self->ownedChunkIndex, HardwareThread.NoChunk);
        success = false;
        return default;
    }
}
