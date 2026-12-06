using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HandleGC.LAS.Allocations;

[StructLayout(LayoutKind.Sequential)]
internal struct AllocationRegionHeader
{
    #region Static
    internal const uint Size = 8;

    /// <summary>
    /// Reads the region state with acquire semantics: data written before the state change is visible after it
    /// </summary>
    /// <param name="header">Region header</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe AllocationRegionState ReadState(AllocationRegionHeader* header)
    {
        return (AllocationRegionState)Volatile.Read(ref Unsafe.As<AllocationRegionState, uint>(ref header->regionState));
    }

    /// <summary>
    /// Writes the region state with release semantics: data written before is visible to a thread that reads the new state
    /// </summary>
    /// <param name="header">Region header</param>
    /// <param name="state">New state</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe void WriteState(AllocationRegionHeader* header, AllocationRegionState state)
    {
        Volatile.Write(ref Unsafe.As<AllocationRegionState, uint>(ref header->regionState), (uint)state);
    }
    #endregion

    #region Instance
    internal AllocationRegionState regionState;
    internal uint allocatedSize;
    #endregion
}