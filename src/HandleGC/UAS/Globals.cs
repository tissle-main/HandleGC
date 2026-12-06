using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Globals
{
    #region Instance
    /// <summary>
    /// Array of the mutator hardware threads. Placed in the upper address space right after <see cref="Globals"/>
    /// </summary>
    internal HardwareThread* hardwareThreads;
    internal int mutatorThreadCount;
    internal ulong globalHeapSize;
    internal ulong allocationHeapSize;
    internal bool allocationHeapLock;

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
            uint firstHandleIndex = (uint)index * HandleTableChunk.HandleCount;
            hthread->handleTableChunk = new HandleTableChunk(UpperAddressSpace.HandleTable + firstHandleIndex, firstHandleIndex);
            HandleTableBitmap.MarkOccupied((uint)index);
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
    /// Waits until every mutator hardware thread reaches a safe point
    /// </summary>
    internal readonly void WaitForSafePoints()
    {
        for(int index = 0; index < mutatorThreadCount; index++)
        {
            GetHardwareThread(index)->safePointReached = false;
        }
        for(int index = 0; index < mutatorThreadCount; index++)
        {
            HardwareThread* hthread = GetHardwareThread(index);
            while(!hthread->safePointReached)
            {
                Thread.SpinWait(10);
            }
        }
    }

    /// <summary>
    /// Checks whether any mutator hardware thread owns the chunk
    /// </summary>
    /// <param name="chunkIndex">Chunk index</param>
    internal readonly bool ContainsHandleTableChunk(uint chunkIndex)
    {
        for(int index = 0; index < mutatorThreadCount; index++)
        {
            if(GetHardwareThread(index)->handleTableChunk.ChunkIndex == chunkIndex)
            {
                return true;
            }
        }
        return false;
    }
    #endregion
}
