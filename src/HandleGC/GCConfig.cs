namespace HandleGC;

/// <summary>
/// Runtime configuration. Passed to <see cref="Runtime.Init"/> and stays unchanged until <see cref="Runtime.Shutdown"/>
/// </summary>
internal sealed class GCConfig
{
    /// <summary>
    /// Size of the lower address space (global heap and allocation heap)
    /// </summary>
    public ulong LowerSpaceSize = 4096UL * 25000;

    /// <summary>
    /// Size of the upper address space (globals, hardware threads, handle table and unmanaged heap)
    /// </summary>
    public ulong UpperSpaceSize = 4096UL * 25000;

    /// <summary>
    /// Size of one allocation region, including <see cref="LAS.Allocations.AllocationRegionHeader"/>
    /// </summary>
    public ulong AllocationRegionSize = 4096UL * 250;

    /// <summary>
    /// Count of the mutator hardware threads. The GC thread is separate and is not counted here
    /// </summary>
    public int MutatorThreadCount = 2;

    /// <summary>
    /// Amount of the object bytes marked with "RSFlag" per one safepoint wait (stage 2)
    /// </summary>
    public int MarkBatchBytes = 64 * 1024;

    /// <summary>
    /// Objects larger than this threshold are allocated outside of the allocation regions (stage 3)
    /// </summary>
    public ulong LargeObjectThreshold = 256 * 1024;

    /// <summary>
    /// Checks that values are consistent with each other and with the memory layout
    /// </summary>
    /// <exception cref="ArgumentException">Throws if configuration is invalid</exception>
    internal void Validate()
    {
        const ulong pageSize = LAS.LowerAddressSpace.MemoryPageSize;
        if(MutatorThreadCount <= 0)
        {
            throw new ArgumentException($"{nameof(MutatorThreadCount)} must be positive");
        }
        if(AllocationRegionSize == 0 || AllocationRegionSize % pageSize != 0)
        {
            throw new ArgumentException($"{nameof(AllocationRegionSize)} must be a positive multiple of {pageSize}");
        }
        if(AllocationRegionSize > uint.MaxValue)
        {
            //"AllocationRegionHeader.allocatedSize" is 32-bit
            throw new ArgumentException($"{nameof(AllocationRegionSize)} must fit in 32 bits");
        }
        if(LowerSpaceSize % pageSize != 0 || LowerSpaceSize < AllocationRegionSize * (ulong)MutatorThreadCount)
        {
            throw new ArgumentException($"{nameof(LowerSpaceSize)} must be a multiple of {pageSize} and hold one region per mutator");
        }
        if(UpperSpaceSize % pageSize != 0 || UpperSpaceSize < UAS.UpperAddressSpace.GetMinimalSize(MutatorThreadCount))
        {
            throw new ArgumentException($"{nameof(UpperSpaceSize)} must be a multiple of {pageSize} and hold globals, hardware threads and handle table");
        }
        if(MarkBatchBytes <= 0)
        {
            throw new ArgumentException($"{nameof(MarkBatchBytes)} must be positive");
        }
    }
}
