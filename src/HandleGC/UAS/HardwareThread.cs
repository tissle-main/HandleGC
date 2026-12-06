using HandleGC.LAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS;

/// <summary>
/// Loop executed by a mutator hardware thread
/// </summary>
/// <param name="hthread">Hardware thread state</param>
internal unsafe delegate void MutatorBody(HardwareThread* hthread);

/// <summary>
/// State of the mutator hardware thread. Lives in the upper address space, one cache line per thread
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
internal unsafe struct HardwareThread
{
    #region Static
    /// <summary>
    /// Value of <see cref="ownedChunkIndex"/> when the thread owns no chunk. Never equal to a chunk index
    /// </summary>
    internal const uint NoChunk = uint.MaxValue;

    /// <summary>
    /// Safe point: the thread holds no raw object addresses obtained through the fast path
    /// </summary>
    /// <param name="self">Hardware thread of the calling thread</param>
    /// <remarks>
    /// Called by the owner thread only: at the end of each mutator loop iteration and before blocking waits.
    /// See <see cref="Globals.WaitForSafePoints"/> for the reasoning
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void SafePoint(HardwareThread* self)
    {
        Debug.Assert(ObjectAccessor.OpenAccesses == 0, "Safe point inside an object access: its address may be moved");
        //Acquire: later handle reads see every "RSFlag" set before the epoch increment
        ulong global = Volatile.Read(ref UpperAddressSpace.Globals->epoch.value);
        if(global != self->seenEpoch)
        {
            //Release: all earlier fast-path accesses are done before the GC sees the new value
            Volatile.Write(ref self->seenEpoch, global);
        }
    }

    /// <summary>
    /// Marks the thread as idle. The GC does not wait for a parked thread
    /// </summary>
    /// <param name="self">Hardware thread of the calling thread</param>
    /// <remarks>
    /// After this call the thread must not touch objects until <see cref="Unpark"/>
    /// </remarks>
    internal static void Park(HardwareThread* self)
    {
        SafePoint(self);
        Volatile.Write(ref self->parked, 1);
    }

    /// <summary>
    /// Marks the thread as running again
    /// </summary>
    /// <param name="self">Hardware thread of the calling thread</param>
    /// <remarks>
    /// Order is mandatory: full fence of <see cref="Interlocked.Exchange(ref int, int)"/> first, then the epoch read.
    /// If the GC saw the thread parked and moved on, this epoch read sees the new epoch and every "RSFlag" set before it
    /// </remarks>
    internal static void Unpark(HardwareThread* self)
    {
        Interlocked.Exchange(ref self->parked, 0);
        SafePoint(self);
    }
    #endregion

    #region Instance
    internal HandleTableChunk handleTableChunk;
    internal AllocationRegion allocationRegion;

    /// <summary>
    /// Last epoch observed at a safe point. Written only by the owner thread
    /// </summary>
    internal ulong seenEpoch;

    /// <summary>
    /// 1 = thread is idle and holds no raw object addresses
    /// </summary>
    internal int parked;

    /// <summary>
    /// Index of the handle table chunk owned by the thread. Written by the owner before it reserves a chunk,
    /// read by the GC to skip owned chunks. May briefly name a chunk the thread failed to reserve: that is safe.
    /// <see cref="NoChunk"/> while the thread waits for the GC to free a chunk
    /// </summary>
    internal uint ownedChunkIndex;

    /// <summary>
    /// Total length of the global heap objects deleted by this thread. Only grows; written only by the owner thread,
    /// so deletion needs no atomic operation. The GC sums it over all threads (<see cref="GarbageCollector.GlobalHeapDeadBytes"/>)
    /// </summary>
    internal ulong globalHeapDeadBytes;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong* GCNew(uint size, out bool success)
    {
        fixed(HardwareThread* self = &this)
        {
            return ObjectAllocator.Allocate(self, size, out success);
        }
    }
    #endregion
}
