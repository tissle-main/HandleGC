using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS.Handles;

/// <summary>
/// Atomic operations of the GC on the handle word
/// </summary>
/// <remarks>
/// Every method is a CAS loop. Each one first checks that the address part still equals the expected address:
/// a handle that was deleted (zeroed) or deleted and given to another object (ABA) has a different address,
/// so the GC never changes a handle it does not own anymore
/// </remarks>
internal static unsafe class HandleOps
{
    /// <summary>
    /// Atomically sets "RSFlag" if the handle still points to <paramref name="expectedAddress"/>
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    /// <param name="expectedAddress">Address of the object header</param>
    /// <returns>True if the flag is set (or was already set). False if the handle was freed or reassigned (object deleted)</returns>
    internal static bool TrySetRS(ulong* handle, byte* expectedAddress)
    {
        while(true)
        {
            ulong value = Volatile.Read(ref *handle);
            if(!PointsTo(value, expectedAddress))
            {
                return false;
            }
            if(Handle.GetRSFlag(value))
            {
                return true;
            }
            if(Interlocked.CompareExchange(ref *handle, value | Handle.RSFlagMask, value) == value)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Atomically sets "GCLocked". "RSFlag" must already be set by <see cref="TrySetRS"/>
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    /// <param name="expectedAddress">Address of the object header</param>
    /// <returns>True if the handle is locked. False if the handle changed owner or lost "RSFlag" (object deleted)</returns>
    /// <remarks>
    /// After success new slow-path users wait for the unlock, but users that have already incremented the usage count
    /// are still inside: the caller must wait until the usage count becomes zero before copying
    /// </remarks>
    internal static bool TryLock(ulong* handle, byte* expectedAddress)
    {
        while(true)
        {
            ulong value = Volatile.Read(ref *handle);
            if(!PointsTo(value, expectedAddress) || !Handle.GetRSFlag(value))
            {
                //"RSFlag" can only be removed by the deletion (handle = 0) or by the GC itself, so the object is not ours
                return false;
            }
            Debug.Assert(!Handle.GetGCLocked(value), "Handle is already locked: there must be only one GC thread");
            if(Interlocked.CompareExchange(ref *handle, value | Handle.GCLockedMask, value) == value)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Publishes the new address and clears all flags, opening the fast path
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    /// <param name="oldAddress">Address of the object header before moving</param>
    /// <param name="newAddress">Address of the object header after moving</param>
    /// <returns>False if the handle is not the locked handle of the old object with zero usage count (the copy must be discarded)</returns>
    /// <remarks>
    /// While "GCLocked" is set nobody else changes the handle: slow path and deletion wait for the unlock.
    /// So the expected value is exact, and a failure means the protocol was broken somewhere else
    /// </remarks>
    internal static bool TryPublish(ulong* handle, byte* oldAddress, byte* newAddress)
    {
        ulong expected = Handle.RSFlagMask | Handle.GCLockedMask | ((ulong)oldAddress & Handle.AddressMask);
        ulong published = (ulong)newAddress & Handle.AddressMask;

        //Interlocked is a full fence: the copied bytes are visible before any thread reads the new address
        return Interlocked.CompareExchange(ref *handle, published, expected) == expected;
    }

    /// <summary>
    /// Clears "RSFlag" without moving (used when the GC gives up on an object)
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    /// <param name="expectedAddress">Address of the object header</param>
    /// <remarks>
    /// Does nothing if the handle was freed or reassigned. Usage count is kept: slow-path users release it as usual
    /// </remarks>
    internal static void ClearRS(ulong* handle, byte* expectedAddress)
    {
        while(true)
        {
            ulong value = Volatile.Read(ref *handle);
            if(!PointsTo(value, expectedAddress) || !Handle.GetRSFlag(value))
            {
                return;
            }
            Debug.Assert(!Handle.GetGCLocked(value), "Locked handle must be released with TryPublish");
            if(Interlocked.CompareExchange(ref *handle, value & ~Handle.RSFlagMask, value) == value)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Atomically decrements the usage count
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    internal static void DecrementUsage(ulong* handle)
    {
        while(true)
        {
            ulong value = Volatile.Read(ref *handle);
            Debug.Assert(Handle.GetUsageCount(value) > 0, "Usage count decremented below zero");
            if(Interlocked.CompareExchange(ref *handle, value - Handle.UsageOne, value) == value)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Whether the handle points to the object and has "RSFlag": a hint that <see cref="TryLock"/> will succeed.
    /// The object may still be deleted right after the read
    /// </summary>
    internal static bool IsMarked(ulong* handle, byte* expectedAddress)
    {
        ulong value = Volatile.Read(ref *handle);
        return PointsTo(value, expectedAddress) && Handle.GetRSFlag(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PointsTo(ulong value, byte* expectedAddress)
    {
        return (value & Handle.AddressMask) == ((ulong)expectedAddress & Handle.AddressMask) && expectedAddress is not null;
    }
}
