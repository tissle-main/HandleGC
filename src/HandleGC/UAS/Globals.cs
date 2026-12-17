using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS;

/// <summary>
/// Global epoch on its own cache line. Mutators read it at every safe point, so frequently written fields
/// (for example, <see cref="Globals.allocationHeapLock"/>) must not share the line with it
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 64)]
internal struct EpochLine
{
    [FieldOffset(0)]
    internal ulong value;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Globals
{
    #region Instance
    /// <summary>
    /// Safe point epoch. Only the GC thread increments it. Must stay the first field: <see cref="Globals"/>
    /// starts on a page boundary, so the epoch occupies the whole first cache line
    /// </summary>
    internal EpochLine epoch;

    /// <summary>
    /// Array of the mutator hardware threads. Placed in the upper address space right after <see cref="Globals"/>
    /// </summary>
    internal HardwareThread* hardwareThreads;
    internal int mutatorThreadCount;
    internal ulong globalHeapSize;
    internal ulong allocationHeapSize;
    internal bool allocationHeapLock;

    /// <summary>
    /// Regions retired by mutators and not yet freed by the GC. Mutators increment it when they retire a region, the GC decrements
    /// it when it frees one. Only a hint for the backpressure (<see cref="GCConfig.RetiredBacklogRegionsPerMutator"/>): a region
    /// retired by other code (tests) makes it drift low, which only delays the backpressure
    /// </summary>
    internal long retiredRegionCount;

    /// <summary>
    /// Returns the mutator hardware thread by its index
    /// </summary>
    /// <param name="index">Index in range [0, <see cref="mutatorThreadCount"/>)</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly HardwareThread* GetHardwareThread(int index)
    {
        return hardwareThreads + index;
    }

    /// <summary>
    /// Gives each mutator hardware thread its own handle table chunk and allocation region
    /// </summary>
    /// <param name="threads">Memory for the hardware thread array</param>
    /// <param name="threadCount">Count of the mutator hardware threads</param>
    /// <exception cref="OutOfMemoryException">Throws if there is no space for the allocation regions</exception>
    internal void Init(HardwareThread* threads, int threadCount)
    {
        hardwareThreads = threads;
        mutatorThreadCount = threadCount;
        for(int index = 0; index < threadCount; index++)
        {
            HardwareThread* hthread = GetHardwareThread(index);
            //Thread is parked until its managed thread starts: the GC must not wait for it
            hthread->parked = 1;
            hthread->seenEpoch = epoch.value;
            hthread->ownedChunkIndex = (uint)index;
            HandleTableBitmap.MarkOccupied((uint)index);
            HandleTable.EnsureCommitted((uint)index);
            hthread->handleTableChunk = HandleTableBitmap.GetChunk((uint)index);
            hthread->allocationRegion = AllocationHeap.TakeFreeRegion(out bool success);
            if(!success)
            {
                throw new OutOfMemoryException("No enough memory to allocate initial regions for hardware threads");
            }
        }
    }

    /// <summary>
    /// Starts a managed thread for each mutator hardware thread
    /// </summary>
    /// <param name="body">Mutator loop. Must exit when <see cref="Runtime.MutatorStopRequested"/> becomes true</param>
    internal readonly void RunAll(MutatorBody body)
    {
        for(int index = 0; index < mutatorThreadCount; index++)
        {
            Runtime.StartMutatorThread(GetHardwareThread(index), body);
        }
    }

    /// <summary>
    /// Starts a new epoch and waits until every mutator hardware thread reaches a safe point or is parked
    /// </summary>
    /// <remarks>
    /// Called only by the GC thread. Why it is correct:
    /// <list type="number">
    /// <item>The GC sets "RSFlag" with CAS, then increments the epoch with <see cref="Interlocked"/> (full fence).
    /// Every "RSFlag" set before the call is visible to a thread that sees the new epoch</item>
    /// <item>A mutator at a safe point reads the epoch (acquire), so all its later reads of handles see "RSFlag"
    /// and take the slow path</item>
    /// <item>The mutator publishes "seenEpoch" (release), so all its fast-path accesses before this safe point
    /// are finished: no raw object address obtained through the fast path is in use anymore</item>
    /// <item>If the GC reads "parked == 1", the <see cref="Interlocked.Exchange(ref int, int)"/> in
    /// <see cref="HardwareThread.Unpark"/> happens later, and the following epoch read of the mutator sees
    /// the new epoch together with "RSFlag". A parked thread holds no raw object addresses</item>
    /// </list>
    /// </remarks>
    internal void WaitForSafePoints()
    {
        long start = Stopwatch.GetTimestamp();
        ulong target = Interlocked.Increment(ref epoch.value);
        for(int index = 0; index < mutatorThreadCount; index++)
        {
            HardwareThread* hthread = GetHardwareThread(index);
            SpinWait spin = default;
            while(Volatile.Read(ref hthread->parked) == 0 && Volatile.Read(ref hthread->seenEpoch) < target)
            {
                spin.SpinOnce();
            }
        }
        GCStatistics.AddSafePointWait(Stopwatch.GetTimestamp() - start);
    }

    /// <summary>
    /// Checks whether any mutator hardware thread owns the chunk
    /// </summary>
    /// <param name="chunkIndex">Chunk index</param>
    internal readonly bool ContainsHandleTableChunk(uint chunkIndex)
    {
        for(int index = 0; index < mutatorThreadCount; index++)
        {
            if(Volatile.Read(ref GetHardwareThread(index)->ownedChunkIndex) == chunkIndex)
            {
                return true;
            }
        }
        return false;
    }
    #endregion
}
