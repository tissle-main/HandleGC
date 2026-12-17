using HandleGC.Imports;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS.Handles;

/// <summary>
/// Read access to the handle table by index. Handles are changed only with CAS (<see cref="HandleOps"/>,
/// <see cref="LAS.ObjectAccessor"/>), except the initialization of a fresh slot
/// </summary>
/// <remarks>
/// Spectre v1: every access by index goes through <see cref="GetHandle"/>, which masks the index with <see cref="IndexMask"/>.
/// A bounds check can be bypassed speculatively, the mask cannot: even a mispredicted path reads only inside the table
/// </remarks>
internal static unsafe class HandleTable
{
    /// <summary>
    /// Count of handles in the table. A power of two, so <see cref="IndexMask"/> keeps every index inside the table
    /// </summary>
    internal const uint HandleCount = (uint)(UpperAddressSpace.HandleTableSize / sizeof(ulong));

    internal const uint IndexMask = HandleCount - 1;

    //Compile-time check: the constant conversion overflows (CS0221) if the count is not a power of two
    private const byte HandleCountIsPowerOfTwo = (byte)((HandleCount & IndexMask) == 0 ? 0 : 256);

    /// <summary>
    /// Returns the address of the handle by its index. The only way to turn a handle index into an address
    /// </summary>
    /// <param name="handleIndex">Handle index. Must be less than <see cref="HandleCount"/></param>
    /// <summary>
    /// The table is committed from its start in steps of this size (128 chunks): one system call per step
    /// </summary>
    internal const ulong CommitStep = 64 * 1024;

    /// <summary>
    /// Bytes committed from the start of the table. Only grows until <see cref="ResetCommitted"/>; changed under <see cref="commitLock"/>
    /// </summary>
    private static ulong committedBytes;
    private static readonly Lock commitLock = new();

    /// <summary>
    /// Handles in the committed part of the table. Every chunk a thread has taken is inside it
    /// </summary>
    internal static uint CommittedHandleCount => (uint)(Volatile.Read(ref committedBytes) / sizeof(ulong));

    /// <summary>
    /// Forgets the committed part: called when the upper address space is reserved or released
    /// </summary>
    internal static void ResetCommitted()
    {
        Volatile.Write(ref committedBytes, 0);
    }

    /// <summary>
    /// Commits the table up to the end of the chunk, if it is not committed yet
    /// </summary>
    /// <param name="chunkIndex">Chunk that is about to be used</param>
    /// <exception cref="OutOfMemoryException">Throws if the system cannot commit the memory</exception>
    /// <remarks>
    /// Chunks are taken lowest first (<see cref="HandleTableBitmap.ReserveFreeChunk"/>), so a committed prefix covers them with
    /// few commits. The table is never decommitted: it is small, and a decommit would race with readers of handles
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EnsureCommitted(uint chunkIndex)
    {
        ulong end = ((ulong)(chunkIndex & HandleTableBitmap.ChunkIndexMask) + 1) * HandleTableChunk.HandleCount * sizeof(ulong);
        if(Volatile.Read(ref committedBytes) < end)
        {
            CommitUpTo(end);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CommitUpTo(ulong end)
    {
        //A short lock: the holder makes one system call and never waits for the GC, so a mutator spinning here delays a safe point only briefly
        lock(commitLock)
        {
            ulong committed = committedBytes;
            if(committed >= end)
            {
                return;
            }
            ulong target = Math.Min((end + CommitStep - 1) / CommitStep * CommitStep, UpperAddressSpace.HandleTableSize);
            VirtualMemory.Commit((byte*)UpperAddressSpace.HandleTable + committed, target - committed);
            Volatile.Write(ref committedBytes, target);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong* GetHandle(uint handleIndex)
    {
        Debug.Assert(handleIndex < HandleCount, "Handle index is outside of the table");
        return UpperAddressSpace.HandleTable + (handleIndex & IndexMask);
    }

    /// <summary>
    /// Returns the index of the handle by its address
    /// </summary>
    /// <param name="handle">Address of a handle in the table</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint GetIndex(ulong* handle)
    {
        return (uint)(handle - UpperAddressSpace.HandleTable);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte* GetObjectAddress(uint handleIndex)
    {
        return Handle.GetObjectAddress(Volatile.Read(ref *GetHandle(handleIndex)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong GetUsageCount(uint handleIndex)
    {
        return Handle.GetUsageCount(Volatile.Read(ref *GetHandle(handleIndex)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool GetGCLocked(uint handleIndex)
    {
        return Handle.GetGCLocked(Volatile.Read(ref *GetHandle(handleIndex)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool GetRSFlag(uint handleIndex)
    {
        return Handle.GetRSFlag(Volatile.Read(ref *GetHandle(handleIndex)));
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
        ulong* handle = GetHandle(handleIndex);
        Debug.Assert(Volatile.Read(ref *handle) == 0, "Only a free slot can be initialized");
        Volatile.Write(ref *handle, Handle.SetObjectAddress(0, objAddress));
    }
}
