using HandleGC.LAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace HandleGC.UAS;

/// <summary>
/// Loop executed by a mutator hardware thread
/// </summary>
/// <param name="hthread">Hardware thread state</param>
internal unsafe delegate void MutatorBody(HardwareThread* hthread);

/// <summary>
/// State of the mutator hardware thread. Lives in the upper address space, one cache line per thread
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
internal unsafe struct HardwareThread
{
    #region Instance
    internal HandleTableChunk handleTableChunk;
    internal AllocationRegion allocationRegion;
    internal bool safePointReached;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong* GCNew(uint size, out bool success)
    {
        fixed(AllocationRegion* region = &allocationRegion)
        fixed(HandleTableChunk* chunk = &handleTableChunk)
        {
            return ObjectAllocator.Allocate(region, chunk, size, out success);
        }
    }
    #endregion
}
