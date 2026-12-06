using System.Runtime.InteropServices;

namespace HandleGC.Imports;

/// <summary>
/// Cross-platform allocation of the large memory areas (address spaces)
/// </summary>
internal static unsafe class VirtualMemory
{
    /// <summary>
    /// Alignment of the memory on non-Windows systems (huge page size)
    /// </summary>
    private const nuint Alignment = 2 * 1024 * 1024;

    /// <summary>
    /// Reserves and commits zeroed read-write memory
    /// </summary>
    /// <param name="size">Size in bytes</param>
    /// <returns>Address of the memory</returns>
    /// <remarks>
    /// Windows: VirtualAlloc. Other systems: aligned native allocation, cleared explicitly
    /// </remarks>
    internal static byte* ReserveAndCommit(ulong size)
    {
        if(OperatingSystem.IsWindows())
        {
            return WinImports.ReserveAndCommit(size);
        }

        byte* address = (byte*)NativeMemory.AlignedAlloc((nuint)size, Alignment);
        NativeMemory.Clear(address, (nuint)size);
        return address;
    }

    /// <summary>
    /// Returns physical pages of the memory to the OS, keeping the address range
    /// </summary>
    /// <param name="address">Start address (page-aligned)</param>
    /// <param name="size">Size in bytes</param>
    /// <remarks>
    /// Windows: VirtualFree(MEM_DECOMMIT). Other systems: no-op for now
    /// </remarks>
    internal static void Decommit(byte* address, ulong size)
    {
        if(OperatingSystem.IsWindows())
        {
            WinImports.Decommit(address, size);
        }
    }

    /// <summary>
    /// Frees memory allocated by <see cref="ReserveAndCommit"/>
    /// </summary>
    /// <param name="address">Address returned by <see cref="ReserveAndCommit"/></param>
    /// <param name="size">Size passed to <see cref="ReserveAndCommit"/></param>
    internal static void Release(byte* address, ulong size)
    {
        if(OperatingSystem.IsWindows())
        {
            WinImports.Release(address);
            return;
        }

        NativeMemory.AlignedFree(address);
    }
}
