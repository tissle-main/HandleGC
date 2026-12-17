using HandleGC.Imports;
using System.Runtime.InteropServices;

namespace HandleGC.UAS;

/// <summary>
/// Upper address space layout: [Globals | HardwareThread[MutatorThreadCount]] [HandleTableBitmap] [HandleTable] [UnmanagedHeap]
/// </summary>
internal static unsafe class UpperAddressSpace
{
    internal const ulong MemoryPageSize = 4096;
    internal const ulong CacheLineSize = 64;
    internal const ulong HandleTableBitmapSize = MemoryPageSize * 1;
    internal const ulong HandleTableSize = HandleTableBitmapSize * MemoryPageSize;

    internal static ulong Size { get; private set; }

    /// <summary>
    /// Size of the area with <see cref="UAS.Globals"/> and hardware threads, rounded up to the page size
    /// </summary>
    internal static ulong GlobalsSize { get; private set; }
    internal static ulong UnmanagedHeapSize { get; private set; }

    internal static byte* StartAddress { get; private set; }
    internal static Globals* Globals { get; private set; }
    internal static HardwareThread* HardwareThreads { get; private set; }
    internal static byte* HandleTableBitmap { get; private set; }
    internal static ulong* HandleTable { get; private set; }
    internal static byte* UnmanagedHeap { get; private set; }

    /// <summary>
    /// Offset of the hardware thread array from the start of the space. Array starts on a separate cache line
    /// </summary>
    private static ulong HardwareThreadsOffset => AlignUp((ulong)sizeof(Globals), CacheLineSize);

    /// <summary>
    /// Calculates size of the area with <see cref="UAS.Globals"/> and hardware threads
    /// </summary>
    /// <param name="mutatorThreadCount">Count of the mutator hardware threads</param>
    internal static ulong GetGlobalsSize(int mutatorThreadCount)
    {
        return AlignUp(HardwareThreadsOffset + (ulong)mutatorThreadCount * (ulong)sizeof(HardwareThread), MemoryPageSize);
    }

    /// <summary>
    /// Calculates minimal size of the space that holds everything except the unmanaged heap
    /// </summary>
    /// <param name="mutatorThreadCount">Count of the mutator hardware threads</param>
    internal static ulong GetMinimalSize(int mutatorThreadCount)
    {
        return GetGlobalsSize(mutatorThreadCount) + HandleTableBitmapSize + HandleTableSize;
    }

    /// <summary>
    /// Reserves memory for the upper address space and initializes globals and hardware threads
    /// </summary>
    /// <param name="config">Runtime configuration</param>
    /// <remarks>
    /// Lower address space must be initialized before this call, because hardware threads take allocation regions.
    /// Only the globals, the hardware threads and the bitmap are committed here. The handle table is committed as chunks
    /// are taken (<see cref="Handles.HandleTable.EnsureCommitted"/>); the unmanaged heap is not used yet and stays reserved.
    /// Fresh committed memory is zero, so nothing is cleared
    /// </remarks>
    internal static void Init(GCConfig config)
    {
        Size = config.UpperSpaceSize;
        GlobalsSize = GetGlobalsSize(config.MutatorThreadCount);
        UnmanagedHeapSize = Size - GlobalsSize - HandleTableBitmapSize - HandleTableSize;

        StartAddress = VirtualMemory.Reserve(Size);
        VirtualMemory.Commit(StartAddress, GlobalsSize + HandleTableBitmapSize);
        Globals = (Globals*)StartAddress;
        HardwareThreads = (HardwareThread*)(StartAddress + HardwareThreadsOffset);
        HandleTableBitmap = StartAddress + GlobalsSize;
        HandleTable = (ulong*)(HandleTableBitmap + HandleTableBitmapSize);
        UnmanagedHeap = (byte*)HandleTable + HandleTableSize;

        NativeMemory.Fill(HandleTableBitmap, (nuint)HandleTableBitmapSize, byte.MaxValue);
        Handles.HandleTable.ResetCommitted();

        Globals->Init(HardwareThreads, config.MutatorThreadCount);
    }

    /// <summary>
    /// Frees memory of the upper address space. No thread may access it after this call
    /// </summary>
    internal static void Release()
    {
        if(StartAddress is not null)
        {
            VirtualMemory.Release(StartAddress, Size);
        }
        StartAddress = null;
        Globals = null;
        HardwareThreads = null;
        HandleTableBitmap = null;
        HandleTable = null;
        UnmanagedHeap = null;
        Handles.HandleTable.ResetCommitted();
        Size = 0;
        GlobalsSize = 0;
        UnmanagedHeapSize = 0;
    }

    private static ulong AlignUp(ulong value, ulong alignment)
    {
        return (value + alignment - 1) / alignment * alignment;
    }
}
