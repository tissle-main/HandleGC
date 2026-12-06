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
    /// <exception cref="OutOfMemoryException">Throws if the chunk is full and we can`t get a new one</exception>
    /// <remarks>
    /// Method is thread-safe. The full chunk is just left: its bit stays 0 (occupied) and its owner index moves
    /// to the new chunk, so the GC may scan it and mark it free when some of its handles are released
    /// </remarks>
    internal static uint Allocate(HardwareThread* self, byte* objAddress, out bool success)
    {
        HandleTableChunk* handleTableChunk = &self->handleTableChunk;
        while(true)
        {
            uint handleIndex = handleTableChunk->Allocate(objAddress, out success);
            if(success)
            {
                return handleIndex;
            }

            *handleTableChunk = HandleTableBitmap.ReserveFreeChunk(self, out success);
            if(!success)
            {
                throw new OutOfMemoryException("No free chunks available in handle table");
            }
        }
    }
}
