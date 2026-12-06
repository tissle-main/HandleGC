using HandleGC.LAS.GarbageCollection;
using System.Diagnostics;

namespace HandleGC.UAS.Handles;

/// <summary>
/// Provides way to reserve handles
/// </summary>
internal static unsafe class HandleAllocator
{
    /// <summary>
    /// Reserves a handle in the chunk of the hardware thread. If the chunk has no free handles, replaces it with a new one
    /// </summary>
    /// <param name="self">Hardware thread of the caller</param>
    /// <param name="objAddress">Address of the object</param>
    /// <param name="success">Contains true if handle was reserved successfully. Otherwise, contains false</param>
    /// <returns>Index of the reserved handle</returns>
    /// <exception cref="OutOfMemoryException">
    /// Throws if there is no free chunk and a full GC cycle freed none, or if no GC thread runs
    /// </exception>
    /// <remarks>
    /// Method is thread-safe. The full chunk is just left: its bit stays 0 (occupied) and its owner index moves
    /// to the new chunk, so the GC may scan it and mark it free when some of its handles are released.
    /// Backpressure: handles released in a left chunk come back only when the GC scans it
    /// (<see cref="GarbageCollector.CollectHandleTable"/>). If no chunk is free, the thread waits parked for a GC cycle,
    /// and keeps waiting while cycles free chunks: what one cycle frees may be taken by other threads.
    /// Taking a chunk is therefore a safe point: the caller must hold no raw object addresses
    /// </remarks>
    internal static uint Allocate(HardwareThread* self, byte* objAddress, out bool success)
    {
        HandleTableChunk* handleTableChunk = &self->handleTableChunk;
        bool waited = false;
        long freedMark = 0;
        while(true)
        {
            if(!handleTableChunk->IsNull)
            {
                uint handleIndex = handleTableChunk->Allocate(objAddress, out success);
                if(success)
                {
                    return handleIndex;
                }
            }

            long start = Stopwatch.GetTimestamp();
            HandleTableChunk chunk = HandleTableBitmap.ReserveFreeChunk(self, out success);
            if(success)
            {
                //A free chunk has at least one free handle: handles of an unowned chunk are only released
                chunk.Scan();
                GCStatistics.AddChunkReservation(Stopwatch.GetTimestamp() - start, chunk.FreeCount);
                *handleTableChunk = chunk;
                continue;
            }
            GCStatistics.AddChunkReservation(Stopwatch.GetTimestamp() - start, -1);

            //The thread owns no chunk now (see "ReserveFreeChunk"): the full one is left to the GC.
            //It must not be used again, because the GC may free it and another thread may take it
            *handleTableChunk = default;
            if(!GCThread.IsRunning || (waited && GarbageCollector.FreedChunkCount == freedMark))
            {
                //Either a full GC cycle freed no chunk, or nobody can free them
                throw new OutOfMemoryException("No free chunks available in handle table");
            }
            freedMark = GarbageCollector.FreedChunkCount;
            GCStatistics.AddHandleTableWait();
            GCThread.WaitForCycle(self);
            waited = true;
        }
    }
}
