using HandleGC.UAS;
using System.Numerics;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;

namespace HandleGC.LAS.GarbageCollection;

/// <summary>
/// Provide methods to clear heaps and handle table
/// </summary>
internal static unsafe class GarbageCollector
{
    /// <summary>
    /// Clears global heap by placing all alive objects sequentially from left
    /// </summary>
    internal static void CollectGlobalHeap()
    {
        byte* startAddress = LowerAddressSpace.StartAddress;
        byte* endAddress = GlobalHeap.TopAddress;
        byte* allocationAddress = startAddress;
        bool pendingDeletion = false;
        while(allocationAddress == startAddress && startAddress < endAddress)
        {
            //Skip alive objects from start of the heap
            ObjectHeader* header = (ObjectHeader*)startAddress;
            startAddress += header->Length;
            if(header->Alive)
            {
                allocationAddress = startAddress;
            }
        }
        while(startAddress < endAddress)
        {
            //Set "RSFlag" to the next batch of objects, forcing other threads to access them through atomic counter
            byte* batchEndAddress = MarkBatch(startAddress, endAddress);

            //Wait for threads to reach safe points, ensuring that no threads contain direct address of the object and using slow path
            UpperAddressSpace.Globals->WaitForSafePoints();
            while(startAddress < batchEndAddress)
            {
                ObjectHeader* header = (ObjectHeader*)startAddress;
                uint length = header->Length;
                startAddress += length;

                //Destination is below the source, so the copy overwrites only the object itself and already processed memory
                if(TryMoveObject(header, allocationAddress, ref pendingDeletion))
                {
                    allocationAddress += length;
                }
            }
        }
        WaitForPendingDeletion(ref pendingDeletion);
        UpperAddressSpace.Globals->globalHeapSize = (ulong)(allocationAddress - startAddress);
    }

    /// <summary>
    /// Frees allocation region by moving all alive objects to the global heap
    /// </summary>
    /// <param name="allocationRegion">Retired allocation region</param>
    internal static void CollectAllocationRegion(AllocationRegionHeader* allocationRegion)
    {
        byte* startAddress = (byte*)allocationRegion + AllocationRegionHeader.Size;
        byte* endAddress = startAddress + allocationRegion->allocatedSize - AllocationRegionHeader.Size;
        byte* allocationAddress = GlobalHeap.TopAddress;
        bool pendingDeletion = false;
        while(startAddress < endAddress)
        {
            //Set "RSFlag" to the next batch of objects, forcing other threads to access them through atomic counter
            byte* batchEndAddress = MarkBatch(startAddress, endAddress);

            //Wait for threads to reach safe points, ensuring that no threads contain direct address of the object and using slow path
            UpperAddressSpace.Globals->WaitForSafePoints();
            while(startAddress < batchEndAddress)
            {
                ObjectHeader* header = (ObjectHeader*)startAddress;
                uint length = header->Length;
                startAddress += length;
                if(!TryMoveObject(header, allocationAddress, ref pendingDeletion))
                {
                    continue;
                }
                allocationAddress += length;

                //TODO: provide some way to sync access to the "LowerAddressSpace.FreeSpace"
                UpperAddressSpace.Globals->globalHeapSize += length;
            }
        }

        //Region memory is reused after this point
        WaitForPendingDeletion(ref pendingDeletion);

        //Mark region as free
        allocationRegion->regionState = AllocationRegionState.Free;
        allocationRegion->allocatedSize = AllocationRegionHeader.Size;
        if(LowerAddressSpace.EndAddress - AllocationHeap.PageCount * AllocationHeap.AllocationRegionSize != allocationRegion)
        {
            //If region is not the last in the heap, do nothing
            return;
        }

        //If region is the last in the heap, remove it with the lock
        WaitLock: while(UpperAddressSpace.Globals->allocationHeapLock)
        {
            Thread.SpinWait(100);
        }
        if(Interlocked.CompareExchange(ref UpperAddressSpace.Globals->allocationHeapLock, true, false))
        {
            goto WaitLock;
        }      
        if(LowerAddressSpace.EndAddress - AllocationHeap.PageCount * AllocationHeap.AllocationRegionSize == allocationRegion)
        {
            UpperAddressSpace.Globals->allocationHeapSize -= AllocationHeap.AllocationRegionSize;
        }
        UpperAddressSpace.Globals->allocationHeapLock = false;
    }

    /// <summary>
    /// Collect all retired allocation regions
    /// </summary>
    internal static void CollectAllocationHeap()
    {
        byte* endAddress = LowerAddressSpace.EndAddress;
        for(ulong pageIndex = 1, pageCount = AllocationHeap.PageCount; pageIndex <= pageCount; pageIndex++)
        {
            AllocationRegionHeader* header = (AllocationRegionHeader*)(endAddress - pageIndex * AllocationHeap.AllocationRegionSize);
            if(header->regionState is AllocationRegionState.Retired)
            {
                CollectAllocationRegion(header);
            }
        }
    }

    /// <summary>
    /// Sync handle table bitmap with handle table state
    /// </summary>
    internal static void CollectHandleTable()
    {
        ulong* words = (ulong*)UpperAddressSpace.HandleTableBitmap;
        for(uint wordIndex = 0; wordIndex < HandleTableBitmap.WordCount; wordIndex++)
        {
            //TODO: finish this method
            ulong word = words[wordIndex];
            if(word == ulong.MaxValue)
            {
                continue;
            }

            //Get full chunk. Scan it. If chunk have free handles and not belong to any threads, mark it as free
            uint localChunkIndex = (uint)BitOperations.TrailingZeroCount(~word);
            uint globalChunkIndex = wordIndex * HandleTableBitmap.ChunksPerWord + localChunkIndex;
            uint globalHandleIndex = globalChunkIndex * HandleTableChunk.HandleCount;
            HandleTableChunk chunk = new(UpperAddressSpace.HandleTable + globalHandleIndex, globalHandleIndex);
            if(UpperAddressSpace.Globals->ContainsHandleTableChunk(globalChunkIndex))
            {
                continue;
            }
            if(chunk.Scan())
            {
                HandleTableBitmap.MarkFree(globalChunkIndex);
            }
        }
    }

    /// <summary>
    /// Sets "RSFlag" to the alive objects from the start address while their total size fits in
    /// <see cref="GCConfig.MarkBatchBytes"/>. At least one alive object is marked, even if it is larger than the batch
    /// </summary>
    /// <param name="startAddress">Address of the first object header</param>
    /// <param name="endAddress">End of the object sequence</param>
    /// <returns>End of the batch: every alive object before it is marked or has been deleted</returns>
    /// <remarks>
    /// One batch costs one <see cref="Globals.WaitForSafePoints"/>, which waits for the slowest mutator,
    /// so batches should be large
    /// </remarks>
    private static byte* MarkBatch(byte* startAddress, byte* endAddress)
    {
        ulong batchBytes = (ulong)Runtime.Config!.MarkBatchBytes;
        ulong markedBytes = 0;
        byte* markAddress = startAddress;
        while(markAddress < endAddress)
        {
            ObjectHeader* header = (ObjectHeader*)markAddress;
            uint length = header->Length;
            if(!header->Alive)
            {
                markAddress += length;
                continue;
            }
            if(markedBytes > 0 && markedBytes + length > batchBytes)
            {
                //Object does not fit: it starts the next batch
                break;
            }
            markAddress += length;

            //"TrySetRS" fails if the object was deleted after reading "Alive": the handle is zero or belongs to another object
            if(HandleOps.TrySetRS(UpperAddressSpace.HandleTable + header->HandleIndex, (byte*)header))
            {
                markedBytes += length;
            }
        }
        return markAddress;
    }

    /// <summary>
    /// Waits for the safe points if some object was deleted during the move phase
    /// </summary>
    /// <param name="pendingDeletion">Reset to false after waiting</param>
    /// <remarks>
    /// "DeleteObject" zeroes the handle and only then writes "Alive = false" to the header. Between these writes
    /// the GC already treats the object memory as free. A mutator finishes the deletion before its next safe point,
    /// so after waiting no late write can damage an object copied over that memory
    /// </remarks>
    private static void WaitForPendingDeletion(ref bool pendingDeletion)
    {
        if(pendingDeletion)
        {
            UpperAddressSpace.Globals->WaitForSafePoints();
            pendingDeletion = false;
        }
    }

    /// <summary>
    /// Moves one object marked by <see cref="MarkBatch"/>. Must be called after waiting for the safe points
    /// </summary>
    /// <param name="header">Header of the object</param>
    /// <param name="destination">New address of the object</param>
    /// <param name="pendingDeletion">
    /// Set to true if the object was deleted during the move phase: the mutator may still write "Alive = false" into it.
    /// Before the GC overwrites any memory it waits for the safe points (see <see cref="WaitForPendingDeletion"/>)
    /// </param>
    /// <returns>True if the object was moved and is alive. False if it was deleted, so its memory is free</returns>
    private static bool TryMoveObject(ObjectHeader* header, byte* destination, ref bool pendingDeletion)
    {
        if(!header->Alive)
        {
            //Skip the object if it has already been deleted
            return false;
        }

        //Lock the object with "GCLocked" flag. New threads can`t acquire the object no more.
        //Fails if the object was deleted: the mutator zeroes the handle before marking the header as dead
        ulong* handle = UpperAddressSpace.HandleTable + header->HandleIndex;
        if(!HandleOps.TryLock(handle, (byte*)header))
        {
            pendingDeletion = true;
            return false;
        }

        //Wait for slow-path users that incremented the counter before the lock. Fast-path users are gone after the safe points
        while(Handle.GetUsageCount(Volatile.Read(ref *handle)) > 0)
        {
            Thread.SpinWait(10);
        }

        //No mutators here. Can safely move the object. Read the length before copying: regions may overlap
        WaitForPendingDeletion(ref pendingDeletion);
        uint length = header->Length;
        Buffer.MemoryCopy(header, destination, length, length);

        //Assign new address to the handle and reset all flags, opening the fast path
        if(!HandleOps.TryPublish(handle, (byte*)header, destination))
        {
            //Handle changed while locked: the copy is not referenced by anybody
            ((ObjectHeader*)destination)->Alive = false;
            return false;
        }
        return true;
    }
}
