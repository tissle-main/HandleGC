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
    /// Count of accesses opened by <see cref="Begin"/> and not ended on this thread. Debug only: a safe point inside an access is a bug
    /// </summary>
    [ThreadStatic]
    private static int openAccesses;

    /// <summary>
    /// Count of accesses opened on the calling thread and not ended yet. Debug builds only, zero otherwise
    /// </summary>
    internal static int OpenAccesses => openAccesses;

    /// <summary>
    /// Starts an access to the object: the inline fast path that compiled code is meant to use
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    /// <returns>Access with the address of the data part. Must be ended with <see cref="ObjectAccess.End"/></returns>
    /// <remarks>
    /// The fast path is a volatile read of the handle and a check of "RSFlag", nothing else; the slow path is a separate call.
    /// <see cref="ObjectAccess.Data"/> stays valid until <see cref="ObjectAccess.End"/>, so a loop may keep the address
    /// instead of resolving the handle on every field read (address caching). Rules for the caller:
    /// <list type="bullet">
    /// <item>No safe point between <see cref="Begin"/> and <see cref="ObjectAccess.End"/>: no <see cref="HardwareThread.SafePoint"/>,
    /// no <see cref="HardwareThread.Park"/>, no allocation that may wait for the GC. After "RSFlag" is set the GC waits only
    /// for a safe point before it locks and copies the object, so a fast-path address is valid only until then.
    /// A slow-path access holds the usage count, and the GC waits for it to drop: waiting for the GC inside would deadlock.
    /// Debug builds check this in <see cref="HardwareThread.SafePoint"/></item>
    /// <item>The access is ended exactly once, on the thread that started it</item>
    /// </list>
    /// Method is thread-safe
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ObjectAccess Begin(ulong* handle)
    {
        ulong value = Volatile.Read(ref *handle);
        if(Handle.GetRSFlag(value))
        {
            //The slow path returns the handle word, not the struct: a struct returned from a call goes through memory,
            //and then the JIT keeps the fields of every access in memory, the fast path ones too (measured: up to +30%)
            value = BeginSlow(handle);
            return new ObjectAccess(Handle.GetObjectAddress(value) + ObjectHeader.Size, Handle.GetRSFlag(value) ? handle : null);
        }
        //"Fast path": the GC is not planning to move this object. The address is valid until the next safe point:
        //after setting "RSFlag" the GC waits for every mutator to reach a safe point before locking the object
        CountOpened();
        return new ObjectAccess(Handle.GetObjectAddress(value) + ObjectHeader.Size, null);
    }

    /// <summary>
    /// "RSFlag" is set: the GC plans to move the object or is moving it right now
    /// </summary>
    /// <returns>
    /// Handle word the access is based on: its address is the object. "RSFlag" is set if the access holds the usage count,
    /// clear if the fast path opened again
    /// </returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong BeginSlow(ulong* handle)
    {
        while(true)
        {
            ulong value = Volatile.Read(ref *handle);
            if(!Handle.GetRSFlag(value))
            {
                //The GC has published the object (or gave up): the fast path is open again
                CountOpened();
                return value;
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
            if(Interlocked.CompareExchange(ref *handle, value + Handle.UsageOne, value) == value)
            {
                CountOpened();
                return value;
            }
        }
    }

    /// <summary>
    /// Ends an access started on the slow path: releases the usage count
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void EndSlow(ulong* handle)
    {
        HandleOps.DecrementUsage(handle);
    }

    [Conditional("DEBUG")]
    private static void CountOpened()
    {
        openAccesses++;
    }

    [Conditional("DEBUG")]
    internal static void CountEnded()
    {
        Debug.Assert(openAccesses > 0, "Access ended twice or on another thread");
        openAccesses--;
    }

    /// <summary>
    /// Safely retrieves an address of the object that handle points to with shift to the data part
    /// </summary>
    /// <param name="handle">Handle of the object</param>
    /// <param name="action">Any logic with data part of the object. Must not reach a safe point</param>
    /// <remarks>
    /// Method is thread-safe. Compiled code should use <see cref="Begin"/> instead: this call is indirect for every object
    /// </remarks>
    internal static void AcquireObject(ulong* handle, delegate*<byte*, void> action)
    {
        ObjectAccess access = Begin(handle);
        try
        {
            action(access.Data);
        }
        finally
        {
            access.End();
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
