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
    /// Allocates memory for the lower address space
    /// </summary>
    /// <param name="config">Runtime configuration</param>
    internal static void Init(GCConfig config)
    {
        Size = config.LowerSpaceSize;
        StartAddress = VirtualMemory.ReserveAndCommit(Size);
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
    }
}
