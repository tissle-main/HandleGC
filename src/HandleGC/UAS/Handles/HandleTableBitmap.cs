using System.Numerics;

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
    /// Marks the corresponding chunk as reserved
    /// </summary>
    /// <param name="chunkIndex">Chunk index</param>
    /// <returns>True if current call reserved a chunk. Otherwise another thread has already done it</returns>
    /// <remarks>
    /// Method is thread-safe. Full fence: writes before the call are visible to a thread that sees the bit cleared
    /// </remarks>
    internal static bool MarkOccupied(uint chunkIndex)
    {
        ulong* words = (ulong*)UpperAddressSpace.HandleTableBitmap;
        (ulong wordIndex, ulong bitIndex) = ulong.DivRem(chunkIndex, ChunksPerWord);

        ulong mask = 1UL << (int)bitIndex;
        ulong previous = Interlocked.And(ref words[wordIndex], ~mask);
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
        ulong* words = (ulong*)UpperAddressSpace.HandleTableBitmap;
        (ulong wordIndex, ulong bitIndex) = ulong.DivRem(chunkIndex, ChunksPerWord);
        Interlocked.Or(ref words[wordIndex], 1UL << (int)bitIndex);
    }

    /// <summary>
    /// Checks whether the chunk is marked as free
    /// </summary>
    /// <param name="chunkIndex">Chunk index</param>
    internal static bool IsFree(uint chunkIndex)
    {
        ulong* words = (ulong*)UpperAddressSpace.HandleTableBitmap;
        (ulong wordIndex, ulong bitIndex) = ulong.DivRem(chunkIndex, ChunksPerWord);
        return (Volatile.Read(ref words[wordIndex]) & (1UL << (int)bitIndex)) != 0;
    }

    /// <summary>
    /// Finds free chunk and reserves it for the hardware thread
    /// </summary>
    /// <param name="self">Hardware thread that will own the chunk</param>
    /// <param name="success">Contains true if chunk was reserved successfully. Otherwise, contains false</param>
    /// <returns>Reserved chunk of handles</returns>
    /// <remarks>
    /// Method is thread-safe. The candidate is published in <see cref="HardwareThread.ownedChunkIndex"/> before the bit
    /// is cleared. The GC frees only chunks with bit 0, and reads the owners after reading the bit, so it either sees
    /// the bit still free or sees the new owner (see <see cref="LAS.GarbageCollection.GarbageCollector.CollectHandleTable"/>)
    /// </remarks>
    internal static HandleTableChunk ReserveFreeChunk(HardwareThread* self, out bool success)
    {
        ulong* words = (ulong*)UpperAddressSpace.HandleTableBitmap;
        for(uint wordIndex = 0; wordIndex < WordCount; wordIndex++)
        {
            ulong word = Volatile.Read(ref words[wordIndex]);
            while(word != 0)
            {
                uint localChunkIndex = (uint)BitOperations.TrailingZeroCount(word);
                uint globalChunkIndex = wordIndex * ChunksPerWord + localChunkIndex;

                //Publish ownership first. A failed attempt leaves a foreign chunk index here: the GC then only skips it
                Volatile.Write(ref self->ownedChunkIndex, globalChunkIndex);
                if(MarkOccupied(globalChunkIndex))
                {
                    uint globalHandleIndex = globalChunkIndex * HandleTableChunk.HandleCount;
                    success = true;
                    return new HandleTableChunk(UpperAddressSpace.HandleTable + globalHandleIndex, globalHandleIndex);
                }

                //Another thread took it: try other chunks of the same word
                word = Volatile.Read(ref words[wordIndex]);
            }
        }

        success = false;
        return default;
    }
}
