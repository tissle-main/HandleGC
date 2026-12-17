using HandleGC.UAS;
using System.Numerics;
using System.Diagnostics;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;

namespace HandleGC.LAS.GarbageCollection;

/// <summary>
/// Provide methods to clear heaps and handle table
/// </summary>
internal static unsafe class GarbageCollector
{
    /// <summary>
    /// Managed id of the only thread allowed to run the GC. Zero until the first GC call after <see cref="Runtime.Init"/>
    /// </summary>
    private static int ownerThreadId;

    /// <summary>
    /// Count of reclaim events: a region freed or the global heap shrunk
    /// </summary>
    private static long reclaimCount;

    /// <summary>
    /// Grows each time the GC gives memory back. Backpressure waits for more cycles while it grows
    /// </summary>
    internal static long ReclaimCount => Interlocked.Read(ref reclaimCount);

    /// <summary>
    /// Count of chunks marked free by <see cref="CollectHandleTable"/>
    /// </summary>
    private static long freedChunkCount;

    /// <summary>
    /// Grows each time the GC marks a chunk free. Handle table backpressure waits for more cycles while it grows
    /// </summary>
    internal static long FreedChunkCount => Interlocked.Read(ref freedChunkCount);

    /// <summary>
    /// Total length of the dead objects removed from the global heap by <see cref="CollectGlobalHeap"/>. Written only by the GC thread
    /// </summary>
    private static ulong reclaimedDeadBytes;

    /// <summary>
    /// Bytes of dead objects in the global heap: deleted by the mutators (<see cref="HardwareThread.globalHeapDeadBytes"/>)
    /// minus removed by compaction. Replaces a walk of the whole heap in every cycle
    /// </summary>
    /// <remarks>
    /// The global heap has no other dead objects: evacuation and compaction place objects without holes.
    /// The value is exact when no mutator runs. While they run it is a hint: compaction may remove an object
    /// whose deleting thread has not published its counter yet, so the difference may briefly be negative
    /// (read as zero) and is corrected by the next read
    /// </remarks>
    internal static ulong GlobalHeapDeadBytes
    {
        get
        {
            Globals* globals = UpperAddressSpace.Globals;
            ulong deleted = 0;
            for(int index = 0; index < globals->mutatorThreadCount; index++)
            {
                deleted += Volatile.Read(ref globals->GetHardwareThread(index)->globalHeapDeadBytes);
            }
            ulong reclaimed = Volatile.Read(ref reclaimedDeadBytes);
            return deleted > reclaimed ? deleted - reclaimed : 0;
        }
    }

    /// <summary>
    /// Time each region was freed, in <see cref="Stopwatch"/> ticks, by region index. Read and written only by the GC thread
    /// </summary>
    private static long[] regionFreedTicks = [];

    /// <summary>
    /// Prepares the per-region state. Called by <see cref="Runtime.Init"/> after the configuration is applied
    /// </summary>
    internal static void Init(GCConfig config)
    {
        regionFreedTicks = new long[config.LowerSpaceSize / config.AllocationRegionSize + 1];
    }

    /// <summary>
    /// Window of <see cref="DecommitFreeSpace"/>: start time and the part of the lower space that has been free space
    /// all the time since then. GC thread only
    /// </summary>
    private static long freeSpaceWindowStart;
    private static byte* freeSpaceStableLow;
    private static byte* freeSpaceStableHigh;

    /// <summary>
    /// Forgets the GC thread and the reclaimed bytes. Called by <see cref="Runtime"/> on initialization and shutdown
    /// </summary>
    internal static void Reset()
    {
        Volatile.Write(ref ownerThreadId, 0);
        Volatile.Write(ref reclaimedDeadBytes, 0);
        freeSpaceWindowStart = 0;
    }

    /// <summary>
    /// Decommits the part of the free space between the heaps that has stayed free for <see cref="GCConfig.DecommitDelayMilliseconds"/>
    /// </summary>
    /// <returns>True if a decommit was made</returns>
    /// <remarks>
    /// Regions returned from the edge and the tail of the compacted global heap are not decommitted at once: under a steady
    /// load they are taken again within milliseconds, and a commit costs a page fault per page on the next use.
    /// The GC watches the free space every cycle and keeps the intersection of what it saw. After the delay that part is
    /// decommitted under the allocation heap lock, so no heap grows into it meanwhile; growth commits the memory again.
    /// Header pages of returned regions are decommitted too: every return is followed by a safe point wait
    /// (<see cref="CollectAllocationRegion"/>), so no mutator reads them with a stale region count any more
    /// </remarks>
    internal static bool DecommitFreeSpace(GCConfig config)
    {
        CheckGCThread();
        if(config.DecommitDelayMilliseconds == int.MaxValue)
        {
            return false;
        }

        //Only the GC changes the top of the global heap; the allocation heap may grow meanwhile, which only narrows the gap
        byte* low = GlobalHeap.TopAddress;
        byte* high = LowerAddressSpace.EndAddress - Volatile.Read(ref UpperAddressSpace.Globals->allocationHeapSize);
        long now = Stopwatch.GetTimestamp();
        if(freeSpaceWindowStart == 0)
        {
            StartFreeSpaceWindow(now, low, high);
            return false;
        }
        freeSpaceStableLow = (byte*)Math.Max((nuint)freeSpaceStableLow, (nuint)low);
        freeSpaceStableHigh = (byte*)Math.Min((nuint)freeSpaceStableHigh, (nuint)high);
        if(now - freeSpaceWindowStart < config.DecommitDelayMilliseconds * Stopwatch.Frequency / 1000)
        {
            return false;
        }

        bool decommitted = false;
        AllocationHeap.EnterLock();
        low = GlobalHeap.TopAddress;
        high = LowerAddressSpace.EndAddress - UpperAddressSpace.Globals->allocationHeapSize;
        byte* start = (byte*)Math.Max((nuint)freeSpaceStableLow, (nuint)low);
        byte* end = (byte*)Math.Min((nuint)freeSpaceStableHigh, (nuint)high);
        if(end > start)
        {
            LowerAddressSpace.DecommitFreeSpace(start, end);
            decommitted = true;
        }
        AllocationHeap.ExitLock();
        StartFreeSpaceWindow(now, low, high);
        return decommitted;
    }

    private static void StartFreeSpaceWindow(long now, byte* low, byte* high)
    {
        freeSpaceWindowStart = now;
        freeSpaceStableLow = low;
        freeSpaceStableHigh = high;
    }

    /// <summary>
    /// Main invariant: there is always only one GC thread. The first thread that runs the GC becomes its owner
    /// (normally <see cref="GCThread"/>), and any other thread is rejected
    /// </summary>
    /// <exception cref="InvalidOperationException">Throws if the calling thread is not the GC thread</exception>
    [Conditional("DEBUG")]
    internal static void CheckGCThread()
    {
        int current = Environment.CurrentManagedThreadId;
        int owner = Interlocked.CompareExchange(ref ownerThreadId, current, 0);
        if(owner != 0 && owner != current)
        {
            throw new InvalidOperationException($"GC is owned by thread {owner}, but was called from thread {current}");
        }
    }

    /// <summary>
    /// Clears global heap by placing all alive objects sequentially from left
    /// </summary>
    internal static void CollectGlobalHeap()
    {
        CheckGCThread();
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

        //Every byte left out was a dead object, counted by its deleting thread before "Alive = false".
        //A counter not visible yet only makes "GlobalHeapDeadBytes" low for a while (see there)
        Volatile.Write(ref reclaimedDeadBytes, reclaimedDeadBytes + (ulong)(endAddress - allocationAddress));

        //Only the GC thread writes the size. Shrinking only adds free space, so mutators may read a stale bigger value
        ulong newSize = (ulong)(allocationAddress - LowerAddressSpace.StartAddress);
        if(newSize < Volatile.Read(ref UpperAddressSpace.Globals->globalHeapSize))
        {
            Interlocked.Increment(ref reclaimCount);
        }
        Volatile.Write(ref UpperAddressSpace.Globals->globalHeapSize, newSize);
    }

    /// <summary>
    /// Frees allocation region by moving all alive objects to the global heap
    /// </summary>
    /// <param name="allocationRegion">Retired allocation region</param>
    /// <returns>False if there is no free space for the alive objects: the region stays retired</returns>
    internal static bool CollectAllocationRegion(AllocationRegionHeader* allocationRegion)
    {
        CheckGCThread();
        byte* startAddress = (byte*)allocationRegion + AllocationRegionHeader.Size;
        byte* endAddress = startAddress + allocationRegion->allocatedSize - AllocationRegionHeader.Size;

        //Count alive bytes. The region is retired: no new objects, "Alive" only goes from true to false,
        //so the real amount to move can only be smaller
        ulong liveBytes = CountLiveBytes(startAddress, endAddress);

        //Reserve space at the top of the global heap under the same lock as "TakeFreeRegion".
        //Check and growth are one operation for both heaps, so they never overlap
        Globals* globals = UpperAddressSpace.Globals;
        AllocationHeap.EnterLock();
        if(LowerAddressSpace.FreeSpace < liveBytes)
        {
            AllocationHeap.ExitLock();
            return false;
        }
        byte* reservationAddress = GlobalHeap.TopAddress;
        Volatile.Write(ref globals->globalHeapSize, globals->globalHeapSize + liveBytes);
        LowerAddressSpace.TakeUncommitted(reservationAddress, reservationAddress + liveBytes, out byte* commitStart, out byte* commitEnd);
        AllocationHeap.ExitLock();

        //The reservation is in the free space, which may be decommitted. It belongs to the GC now: commit outside of the lock.
        //Only the GC decommits free space, so nobody marks the taken part uncommitted again meanwhile
        try
        {
            LowerAddressSpace.Commit(commitStart, commitEnd);
        }
        catch(OutOfMemoryException)
        {
            //Only the GC grows the global heap, so the reservation is still at the top
            AllocationHeap.EnterLock();
            LowerAddressSpace.MarkUncommitted(commitStart, commitEnd);
            Volatile.Write(ref globals->globalHeapSize, globals->globalHeapSize - liveBytes);
            AllocationHeap.ExitLock();
            return false;
        }

        byte* allocationAddress = reservationAddress;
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
            }
        }

        //Give back the unused tail of the reservation (objects deleted meanwhile). There are no holes:
        //alive objects are copied one after another from the reservation address
        ulong movedBytes = (ulong)(allocationAddress - reservationAddress);
        Debug.Assert(movedBytes <= liveBytes, "Moved more bytes than were alive");
        if(movedBytes < liveBytes)
        {
            Volatile.Write(ref globals->globalHeapSize, globals->globalHeapSize - (liveBytes - movedBytes));
        }

        //Region memory is reused after this point
        WaitForPendingDeletion(ref pendingDeletion);

        //Mark region as free. "allocatedSize" first: a mutator that takes the region with CAS reads it right after
        regionFreedTicks[GetRegionIndex(allocationRegion)] = Stopwatch.GetTimestamp();
        allocationRegion->allocatedSize = AllocationRegionHeader.Size;
        AllocationRegionHeader.WriteState(allocationRegion, AllocationRegionState.Free);
        Interlocked.Increment(ref reclaimCount);
        Interlocked.Decrement(ref globals->retiredRegionCount);

        //Return free regions from the edge of the heap
        if(AllocationHeap.ReturnEdgeRegions())
        {
            //Mutators with a stale region count may still read headers of the returned regions
            UpperAddressSpace.Globals->WaitForSafePoints();
        }
        return true;
    }

    private static ulong GetRegionIndex(AllocationRegionHeader* header)
    {
        return (ulong)(LowerAddressSpace.EndAddress - (byte*)header) / AllocationHeap.AllocationRegionSize;
    }

    /// <summary>
    /// Decommits the regions that have stayed free for <see cref="GCConfig.DecommitDelayMilliseconds"/>
    /// </summary>
    /// <returns>Count of decommitted regions</returns>
    /// <remarks>
    /// A free region in the middle of the heap cannot go back to the free space between the heaps, but its pages can go
    /// back to the OS. The GC claims the region (Free -> Active) like <see cref="AllocationHeap.ReturnEdgeRegions"/>,
    /// so no mutator takes it meanwhile, then publishes it as <see cref="AllocationRegionState.Decommitted"/>.
    /// No safe point wait is needed: a free region holds no objects, and the header page stays committed
    /// </remarks>
    internal static int DecommitFreeRegions(GCConfig config)
    {
        CheckGCThread();
        if(config.DecommitDelayMilliseconds == int.MaxValue)
        {
            return 0;
        }
        long freedBefore = Stopwatch.GetTimestamp() - config.DecommitDelayMilliseconds * Stopwatch.Frequency / 1000;
        int decommitted = 0;
        for(ulong index = 1, pageCount = AllocationHeap.PageCount; index <= pageCount; index++)
        {
            AllocationRegionHeader* header = AllocationHeap.GetRegion(index);
            if(AllocationRegionHeader.ReadState(header) is not AllocationRegionState.Free || regionFreedTicks[index] > freedBefore)
            {
                continue;
            }
            if(Interlocked.CompareExchange(ref header->regionState, AllocationRegionState.Active, AllocationRegionState.Free) is not AllocationRegionState.Free)
            {
                continue;
            }
            AllocationHeap.DecommitBody(header);
            AllocationRegionHeader.WriteState(header, AllocationRegionState.Decommitted);
            GCStatistics.AddRegionDecommitted();
            decommitted++;
        }
        return decommitted;
    }

    /// <summary>
    /// Collect all retired allocation regions
    /// </summary>
    /// <returns>False if some region could not be collected because there is no space in the global heap</returns>
    /// <remarks>
    /// Regions are collected from the edge of the heap (the lowest one, next to the free space) inward.
    /// Evacuation takes the free space between the heaps (the global heap grows), and only a freed edge region gives it back
    /// (<see cref="AllocationHeap.ReturnEdgeRegions"/>): a region freed inside the heap is reused by mutators, but the gap
    /// stays smaller. Evacuating the edge region costs its alive bytes and returns a whole region, so walking from the edge
    /// keeps the gap. Walking from the far end spent the gap on inner regions; under overload the gap reached zero, every
    /// region failed its reservation, and the GC spun on them while mutators waited or got <see cref="OutOfMemoryException"/>
    /// (measured, docs/results). Mutators take free regions from the far end, which also leaves the edge to the GC.
    /// Regions added or returned during the walk are skipped: a returned region reads as Active
    /// </remarks>
    internal static bool CollectAllocationHeap()
    {
        CheckGCThread();
        bool success = true;
        for(ulong pageIndex = AllocationHeap.PageCount; pageIndex >= 1; pageIndex--)
        {
            //Acquire: objects and "allocatedSize" written before retiring are visible after reading the state
            AllocationRegionHeader* header = AllocationHeap.GetRegion(pageIndex);
            if(AllocationRegionHeader.ReadState(header) is AllocationRegionState.Retired)
            {
                bool freed = CollectAllocationRegion(header);
                GCStatistics.AddRegionCollection(freed);
                success &= freed;
            }
        }
        return success;
    }

    /// <summary>
    /// Sums the lengths of the alive objects in the sequence
    /// </summary>
    /// <param name="startAddress">Address of the first object header</param>
    /// <param name="endAddress">End of the object sequence</param>
    private static ulong CountLiveBytes(byte* startAddress, byte* endAddress)
    {
        ulong liveBytes = 0;
        while(startAddress < endAddress)
        {
            ObjectHeader* header = (ObjectHeader*)startAddress;
            uint length = header->Length;
            if(header->Alive)
            {
                liveBytes += length;
            }
            startAddress += length;
        }
        return liveBytes;
    }

    /// <summary>
    /// Marks as free every occupied chunk that has free handles and is not owned by a hardware thread
    /// </summary>
    /// <remarks>
    /// Why a chunk owned by a thread is never freed: a thread gets a chunk only in
    /// <see cref="HandleTableBitmap.ReserveFreeChunk"/>, which writes <see cref="HardwareThread.ownedChunkIndex"/>
    /// and only then clears the bit with a full fence. Here the bit is read first (acquire), the owners after it.
    /// If the bit is seen as 0 because of that reservation, the owner index is visible too. A chunk with bit 0
    /// cannot get a new owner until this method sets the bit, and the GC thread is the only one that sets it.
    /// A thread leaves a chunk only when it is full, so a chunk without an owner gets no new handles
    /// </remarks>
    internal static void CollectHandleTable()
    {
        CheckGCThread();
        Globals* globals = UpperAddressSpace.Globals;
        for(uint wordIndex = 0; wordIndex < HandleTableBitmap.WordCount; wordIndex++)
        {
            //Bits 0 are occupied chunks: walk all of them
            ulong occupied = ~Volatile.Read(ref *HandleTableBitmap.GetWordByIndex(wordIndex));
            while(occupied != 0)
            {
                uint localChunkIndex = (uint)BitOperations.TrailingZeroCount(occupied);
                occupied &= occupied - 1;

                uint globalChunkIndex = wordIndex * HandleTableBitmap.ChunksPerWord + localChunkIndex;
                if(globals->ContainsHandleTableChunk(globalChunkIndex))
                {
                    continue;
                }
                //An occupied chunk without an owner has been used, so it is committed
                Debug.Assert((globalChunkIndex + 1) * HandleTableChunk.HandleCount <= HandleTable.CommittedHandleCount, "Occupied chunk is not committed");
                HandleTableChunk chunk = HandleTableBitmap.GetChunk(globalChunkIndex);
                if(chunk.Scan())
                {
                    HandleTableBitmap.MarkFree(globalChunkIndex);
                    Interlocked.Increment(ref freedChunkCount);
                }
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
            if(HandleOps.TrySetRS(HandleTable.GetHandle(header->HandleIndex), (byte*)header))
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
    /// <remarks>
    /// The wait for pending deletions is made before locking, never while a handle is locked: a mutator that waits for
    /// the unlock (<c>BeginSlow</c>, <c>DeleteObject</c>) does not reach a safe point, so the GC and the mutator would wait
    /// for each other forever. Found by the protocol model (<c>tests/HandleGC.Tests/Model</c>, scenario "CompactionWithDeletion").
    /// Waiting before the lock is enough: only deletions that made an earlier <see cref="HandleOps.TryLock"/> fail can
    /// touch memory the GC overwrites, and they all started before this wait
    /// </remarks>
    /// <returns>True if the object was moved and is alive. False if it was deleted, so its memory is free</returns>
    private static bool TryMoveObject(ObjectHeader* header, byte* destination, ref bool pendingDeletion)
    {
        if(!header->Alive)
        {
            //Skip the object if it has already been deleted
            return false;
        }

        //Wait for pending deletions before locking, and only if the lock is likely to succeed:
        //a run of deleted objects costs one wait, not one per object
        ulong* handle = HandleTable.GetHandle(header->HandleIndex);
        if(pendingDeletion && HandleOps.IsMarked(handle, (byte*)header))
        {
            WaitForPendingDeletion(ref pendingDeletion);
        }

        //Lock the object with "GCLocked" flag. New threads can`t acquire the object no more.
        //Fails if the object was deleted: the mutator zeroes the handle before marking the header as dead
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
        Debug.Assert(!pendingDeletion, "Pending deletions must be waited for before the lock");
        uint length = header->Length;
        Buffer.MemoryCopy(header, destination, length, length);

        //Assign new address to the handle and reset all flags, opening the fast path
        if(!HandleOps.TryPublish(handle, (byte*)header, destination))
        {
            //Handle changed while locked: the copy is not referenced by anybody
            ((ObjectHeader*)destination)->Alive = false;
            return false;
        }
        GCStatistics.AddMovedObject(length);
        return true;
    }
}
