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
    /// Reserves memory whose pages are committed later with <see cref="Commit"/>
    /// </summary>
    /// <param name="size">Size in bytes</param>
    /// <returns>Address of the memory</returns>
    /// <remarks>
    /// Windows: VirtualAlloc(MEM_RESERVE). Other systems: same as <see cref="ReserveAndCommit"/>, because commit and decommit
    /// are no-ops there. Free with <see cref="Release"/>
    /// </remarks>
    internal static byte* Reserve(ulong size)
    {
        return OperatingSystem.IsWindows() ? WinImports.Reserve(size) : ReserveAndCommit(size);
    }

    /// <summary>
    /// Commits reserved pages, or pages returned to the OS by <see cref="Decommit"/>. Committing a committed page changes nothing
    /// </summary>
    /// <param name="address">Start address (page-aligned)</param>
    /// <param name="size">Size in bytes</param>
    /// <exception cref="OutOfMemoryException">Throws if the system cannot commit the memory</exception>
    /// <remarks>
    /// Windows: VirtualAlloc(MEM_COMMIT). Other systems: no-op, because <see cref="Decommit"/> does nothing there
    /// </remarks>
    internal static void Commit(byte* address, ulong size)
    {
        if(OperatingSystem.IsWindows() && !WinImports.Commit(address, size))
        {
            throw new OutOfMemoryException($"Cannot commit {size} bytes: system commit limit reached");
        }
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
    /// Frees memory allocated by <see cref="ReserveAndCommit"/> or <see cref="Reserve"/>
    /// </summary>
    /// <param name="address">Address returned by <see cref="ReserveAndCommit"/> or <see cref="Reserve"/></param>
    /// <param name="size">Size passed to it</param>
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
