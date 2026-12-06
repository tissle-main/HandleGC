using HandleGC.UAS;
using HandleGC.Imports;
using System.Runtime.CompilerServices;

namespace HandleGC.LAS;

internal static unsafe class LowerAddressSpace
{
    internal const ulong MemoryPageSize = 4096;
    internal const uint ObjectHeaderSize = 16;

    internal static ulong Size { get; private set; }
    internal static byte* StartAddress { get; private set; }
    internal static ulong FreeSpace
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            Globals* globals = UpperAddressSpace.Globals;
            //Both sizes grow only under "allocationHeapLock", so a check and a growth under the lock are exact.
            //Without the lock the value is a hint: the global heap may shrink and regions may be returned meanwhile
            return Size - Volatile.Read(ref globals->globalHeapSize) - Volatile.Read(ref globals->allocationHeapSize);
        }
    }
    internal static byte* EndAddress
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => StartAddress + Size;
    }

    /// <summary>
    /// Range that may hold uncommitted pages outside of decommitted regions: every page of the lower space outside of it
    /// is committed, except the bodies of decommitted regions. Empty when <c>uncommittedLow &gt;= uncommittedHigh</c>.
    /// Changed only under <see cref="Globals.allocationHeapLock"/>
    /// </summary>
    private static byte* uncommittedLow;
    private static byte* uncommittedHigh;

    /// <summary>
    /// Reserves memory for the lower address space. Pages are committed when a heap grows into them
    /// </summary>
    /// <param name="config">Runtime configuration</param>
    /// <remarks>
    /// Commit rules: memory inside the heaps is committed, except the bodies of decommitted regions. Memory of the free space
    /// between the heaps may be committed or not: whoever grows a heap takes the uncommitted part of the new memory under the
    /// allocation heap lock (<see cref="TakeUncommitted"/>) and commits it: <see cref="Allocations.AllocationHeap"/> on growth,
    /// the GC on the reservation for evacuation. Only the uncommitted part: a commit is a system call even for committed pages,
    /// and calling it on every growth costs 15–20% of the allocation rate.
    /// The GC decommits the part of the free space that has stayed free for <see cref="GCConfig.DecommitDelayMilliseconds"/>
    /// (<see cref="GarbageCollection.GarbageCollector.DecommitFreeSpace"/>), under the allocation heap lock
    /// </remarks>
    internal static void Init(GCConfig config)
    {
        Size = config.LowerSpaceSize;
        StartAddress = VirtualMemory.Reserve(Size);
        uncommittedLow = StartAddress;
        uncommittedHigh = EndAddress;
    }

    /// <summary>
    /// Marks the range as possibly uncommitted. Caller holds <see cref="Globals.allocationHeapLock"/>
    /// </summary>
    /// <remarks>
    /// The tracked range is one interval: it grows to cover both. Committed pages inside it are committed again on growth,
    /// which is correct, only slower; ranges are marked next to each other in the free space, so the cover is small
    /// </remarks>
    internal static void MarkUncommitted(byte* start, byte* end)
    {
        if(end <= start)
        {
            return;
        }
        if(uncommittedLow >= uncommittedHigh)
        {
            uncommittedLow = start;
            uncommittedHigh = end;
            return;
        }
        uncommittedLow = start < uncommittedLow ? start : uncommittedLow;
        uncommittedHigh = end > uncommittedHigh ? end : uncommittedHigh;
    }

    /// <summary>
    /// Takes the part of the range that may be uncommitted: it is no longer tracked, and the caller must commit it
    /// with <see cref="Commit"/> before use. Caller holds <see cref="Globals.allocationHeapLock"/>
    /// </summary>
    /// <param name="start">Start of the memory a heap grows into</param>
    /// <param name="end">End of the memory a heap grows into</param>
    /// <param name="commitStart">Start of the range to commit</param>
    /// <param name="commitEnd">End of the range to commit; equal to <paramref name="commitStart"/> when nothing is needed</param>
    /// <remarks>
    /// Heaps grow from the edges of the free space, so the taken part is cut from an end of the tracked range.
    /// A part in the middle leaves the range as it is: it stays tracked and is committed again later, which is correct.
    /// If the commit fails the caller marks the part again with <see cref="MarkUncommitted"/>
    /// </remarks>
    internal static void TakeUncommitted(byte* start, byte* end, out byte* commitStart, out byte* commitEnd)
    {
        commitStart = AlignDown(start > uncommittedLow ? start : uncommittedLow);
        commitEnd = AlignUp(end < uncommittedHigh ? end : uncommittedHigh);
        if(commitEnd <= commitStart)
        {
            commitEnd = commitStart;
            return;
        }
        if(commitStart <= uncommittedLow)
        {
            uncommittedLow = commitEnd;
        }
        else if(commitEnd >= uncommittedHigh)
        {
            uncommittedHigh = commitStart;
        }
    }

    /// <summary>
    /// Commits every page that touches the range
    /// </summary>
    /// <exception cref="OutOfMemoryException">Throws if the system cannot commit the memory</exception>
    internal static void Commit(byte* start, byte* end)
    {
        byte* first = AlignDown(start);
        byte* last = AlignUp(end);
        if(last > first)
        {
            VirtualMemory.Commit(first, (ulong)(last - first));
        }
    }

    /// <summary>
    /// Decommits every page of the free space that lies entirely inside the range and marks it uncommitted.
    /// Caller holds <see cref="Globals.allocationHeapLock"/>
    /// </summary>
    internal static void DecommitFreeSpace(byte* start, byte* end)
    {
        byte* first = AlignUp(start);
        byte* last = AlignDown(end);
        if(last > first)
        {
            VirtualMemory.Decommit(first, (ulong)(last - first));
            MarkUncommitted(first, last);
        }
    }

    private static byte* AlignDown(byte* address)
    {
        return (byte*)((ulong)address & ~(MemoryPageSize - 1));
    }

    private static byte* AlignUp(byte* address)
    {
        return AlignDown(address + MemoryPageSize - 1);
    }

    /// <summary>
    /// Frees memory of the lower address space. No thread may access it after this call
    /// </summary>
    internal static void Release()
    {
        if(StartAddress is not null)
        {
            VirtualMemory.Release(StartAddress, Size);
        }
        StartAddress = null;
        Size = 0;
        uncommittedLow = null;
        uncommittedHigh = null;
    }
}
