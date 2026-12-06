using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HandleGC.LAS;

/// <summary>
/// Provides low-level operations for acquiring and deleting objects using raw handles
/// </summary>
/// <remarks>Intended for internal use with unsafe code and direct memory manipulation. Not thread-safe unless used as designed</remarks>
internal static unsafe class ObjectAccessor
{
    /// <summary>
    /// Safely retrieves an address of the object that handle points to with shift to the data part
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    /// <param name="action">Any logic with data part of the object</param>
    /// <remarks>
    /// Method is thread-safe
    /// </remarks>
    internal static void AcquireObject(ulong* handle, delegate*<byte*, void> action)
    {
        while(true)
        {
            ulong value = Volatile.Read(ref *handle);
            if(!Handle.GetRSFlag(value))
            {
                //"Fast path"
                //GC is not planning to move this object. Address is valid until the next safepoint: after setting "RSFlag"
                //the GC waits for every mutator to reach a safepoint before locking the object
                action(Handle.GetObjectAddress(value) + ObjectHeader.Size);
                return;
            }
            if(Handle.GetGCLocked(value))
            {
                //GC is moving this object. Wait until it is done, then read the handle again:
                //the GC may set "RSFlag" again right after publishing, so the fast path is not guaranteed
                WaitForUnlock(handle);
                continue;
            }
            if(Handle.GetUsageCount(value) == Handle.MaxUsageCount)
            {
                //Overflow guard: incrementing would carry into "GCLocked"
                Thread.SpinWait(1);
                continue;
            }

            //"Slow path"
            //"RSFlag" is set, but "GCLocked" is not - GC is planning to move this object. Access it through the atomic counter.
            //CAS fails if anything changed (GC locked the handle, object was moved), then we start over.
            //After success the GC can still lock the handle, but it waits until the counter becomes zero before copying
            if(Interlocked.CompareExchange(ref *handle, value + Handle.UsageOne, value) != value)
            {
                continue;
            }
            action(Handle.GetObjectAddress(value) + ObjectHeader.Size);
            HandleOps.DecrementUsage(handle);
            return;
        }
    }

    /// <summary>
    /// Releases provided handle and marks underlying object as dead
    /// </summary>
    /// <param name="self">Hardware thread of the calling mutator: counts the dead bytes of the global heap</param>
    /// <param name="handle">Handle of the object</param>
    /// <remarks>
    /// Method is thread-safe, but handle must have no other mutators by the call of this method (guaranteed by ownership).
    /// The global heap check is exact: an object of a region is never below the top of the global heap while it is
    /// alive, and the GC lowers the top past a deleted object only after this thread reaches a safe point
    /// </remarks>
    internal static void DeleteObject(HardwareThread* self, ulong* handle)
    {
        while(true)
        {
            ulong value = Volatile.Read(ref *handle);
            if(Handle.GetGCLocked(value))
            {
                //GC is copying the object right now. After the unlock the handle has the new address
                WaitForUnlock(handle);
                continue;
            }
            Debug.Assert(Handle.GetUsageCount(value) == 0, "Object is deleted while other mutators use it");

            //Zero the handle first. After that the GC cannot lock the object: "TryLock" sees another address.
            //CAS fails if the GC set "RSFlag" or locked the handle in the meantime, then we read it again
            byte* address = Handle.GetObjectAddress(value);
            if(Interlocked.CompareExchange(ref *handle, 0, value) != value)
            {
                continue;
            }

            //Count before marking dead: after that the GC may reclaim the object
            ObjectHeader* header = (ObjectHeader*)address;
            if((ulong)(address - LowerAddressSpace.StartAddress) < Volatile.Read(ref UpperAddressSpace.Globals->globalHeapSize))
            {
                Volatile.Write(ref self->globalHeapDeadBytes, self->globalHeapDeadBytes + header->Length);
            }

            //Must be the last write of the mutator to the object memory
            header->Alive = false;
            return;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WaitForUnlock(ulong* handle)
    {
        while(Handle.GetGCLocked(Volatile.Read(ref *handle)))
        {
            Thread.SpinWait(10);
        }
    }
}
