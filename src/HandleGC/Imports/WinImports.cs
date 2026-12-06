using System.Runtime.InteropServices;

namespace HandleGC.Imports;

/// <summary>
/// Raw Windows memory API. Use <see cref="VirtualMemory"/> instead of calling it directly
/// </summary>
internal static unsafe partial class WinImports
{
    private const uint MEM_COMMIT = 0x1000;
    private const uint MEM_RESERVE = 0x2000;
    private const uint MEM_DECOMMIT = 0x4000;
    private const uint MEM_RELEASE = 0x8000;
    private const uint PAGE_READWRITE = 0x04;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint VirtualAlloc(nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualFree(nint lpAddress, nuint dwSize, uint dwFreeType);

    /// <summary>
    /// Reserves and commits zeroed read-write memory
    /// </summary>
    /// <param name="size">Size in bytes</param>
    /// <returns>Address of the memory</returns>
    /// <exception cref="InvalidOperationException">Throws if VirtualAlloc failed</exception>
    internal static byte* ReserveAndCommit(ulong size)
    {
        nint address = VirtualAlloc(0, (nuint)size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if(address == 0)
        {
            throw new InvalidOperationException($"VirtualAlloc failed. Win32 error: {Marshal.GetLastPInvokeError()}");
        }
        return (byte*)address;
    }

    /// <summary>
    /// Reserves an address range without committing it
    /// </summary>
    /// <param name="size">Size in bytes</param>
    /// <returns>Address of the range</returns>
    /// <exception cref="InvalidOperationException">Throws if VirtualAlloc failed</exception>
    internal static byte* Reserve(ulong size)
    {
        nint address = VirtualAlloc(0, (nuint)size, MEM_RESERVE, PAGE_READWRITE);
        if(address == 0)
        {
            throw new InvalidOperationException($"VirtualAlloc(MEM_RESERVE) failed. Win32 error: {Marshal.GetLastPInvokeError()}");
        }
        return (byte*)address;
    }

    /// <summary>
    /// Commits pages of reserved memory. Pages that were decommitted read as zero
    /// </summary>
    /// <param name="address">Start address</param>
    /// <param name="size">Size in bytes</param>
    /// <returns>False if the system cannot commit the memory (commit limit reached)</returns>
    internal static bool Commit(byte* address, ulong size)
    {
        return VirtualAlloc((nint)address, (nuint)size, MEM_COMMIT, PAGE_READWRITE) != 0;
    }

    /// <summary>
    /// Decommits pages of the memory, keeping the address range reserved
    /// </summary>
    /// <param name="address">Start address</param>
    /// <param name="size">Size in bytes</param>
    /// <exception cref="InvalidOperationException">Throws if VirtualFree failed</exception>
    internal static void Decommit(byte* address, ulong size)
    {
        if(!VirtualFree((nint)address, (nuint)size, MEM_DECOMMIT))
        {
            throw new InvalidOperationException($"VirtualFree(MEM_DECOMMIT) failed. Win32 error: {Marshal.GetLastPInvokeError()}");
        }
    }

    /// <summary>
    /// Releases the whole reservation made by <see cref="ReserveAndCommit"/>
    /// </summary>
    /// <param name="address">Address returned by <see cref="ReserveAndCommit"/></param>
    /// <exception cref="InvalidOperationException">Throws if VirtualFree failed</exception>
    internal static void Release(byte* address)
    {
        //MEM_RELEASE requires size to be zero and frees the whole reservation
        if(!VirtualFree((nint)address, 0, MEM_RELEASE))
        {
            throw new InvalidOperationException($"VirtualFree(MEM_RELEASE) failed. Win32 error: {Marshal.GetLastPInvokeError()}");
        }
    }
}
