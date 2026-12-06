using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS.Handles;

/// <summary>
/// Read access to the handle table by index. Handles are changed only with CAS (<see cref="HandleOps"/>,
/// <see cref="LAS.ObjectAccessor"/>), except the initialization of a fresh slot
/// </summary>
internal static unsafe class HandleTable
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte* GetObjectAddress(uint handleIndex)
    {
        return Handle.GetObjectAddress(Volatile.Read(ref UpperAddressSpace.HandleTable[handleIndex]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong GetUsageCount(uint handleIndex)
    {
        return Handle.GetUsageCount(Volatile.Read(ref UpperAddressSpace.HandleTable[handleIndex]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool GetGCLocked(uint handleIndex)
    {
        return Handle.GetGCLocked(Volatile.Read(ref UpperAddressSpace.HandleTable[handleIndex]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool GetRSFlag(uint handleIndex)
    {
        return Handle.GetRSFlag(Volatile.Read(ref UpperAddressSpace.HandleTable[handleIndex]));
    }

    /// <summary>
    /// Writes the address of a new object into a fresh slot
    /// </summary>
    /// <param name="handleIndex">Handle index</param>
    /// <param name="objAddress">Address of the object header</param>
    /// <remarks>
    /// Plain write is safe: the slot is zero and belongs to the chunk of the calling thread, so nobody else writes it.
    /// The GC finds the object only by the header, which is published later, when the region is retired
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void InitSlot(uint handleIndex, byte* objAddress)
    {
        ulong* handle = UpperAddressSpace.HandleTable + handleIndex;
        Debug.Assert(Volatile.Read(ref *handle) == 0, "Only a free slot can be initialized");
        Volatile.Write(ref *handle, Handle.SetObjectAddress(0, objAddress));
    }
}
