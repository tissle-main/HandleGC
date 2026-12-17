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
    /// <remarks>
    /// 256 KiB halves the GC time spent waiting for safe points compared to 64 KiB; the share of accesses that take
    /// the slow path grows about 3 times, to ~0.05%, with the same latency percentiles (measured, docs/results)
    /// </remarks>
    public int MarkBatchBytes = 256 * 1024;

    /// <summary>
    /// Objects larger than this threshold are allocated outside of the allocation regions (stage 3)
    /// </summary>
    public ulong LargeObjectThreshold = 256 * 1024;

    /// <summary>
    /// Global heap is compacted when the share of dead bytes in it exceeds this value
    /// </summary>
    public double GlobalHeapDeadRatio = 0.25;

    /// <summary>
    /// Backpressure: when free space is below this count of regions per mutator, a mutator that needs a new region
    /// wakes the GC and waits (parked) for a full GC cycle. The rest of the space is left for the GC to move objects
    /// </summary>
    public int BackpressureRegionsPerMutator = 2;

    /// <summary>
    /// Backpressure before the space runs out: when the retired regions waiting for evacuation reach the backlog limit, a mutator
    /// that finds no free region waits for the GC instead of growing the heap. Free regions are taken without waiting.
    /// The limit is this count of regions per mutator or <see cref="RetiredBacklogLiveRatio"/> times the alive data, whichever
    /// is larger. 0 = no limit: the heap grows until the free space ends
    /// </summary>
    public int RetiredBacklogRegionsPerMutator = 4;

    /// <summary>
    /// The backlog of retired regions may grow to this multiple of the alive bytes of the global heap (see
    /// <see cref="RetiredBacklogRegionsPerMutator"/>). A small backlog is evacuated young, while most of its objects are still
    /// alive: the GC copies more and keeps up with a lower allocation rate (measured, docs/results). 0 = only the region count
    /// </summary>
    public double RetiredBacklogLiveRatio = 4;

    /// <summary>
    /// Time the GC thread sleeps between cycles when nobody requests a collection
    /// </summary>
    public int GCIdleWaitMilliseconds = 5;

    /// <summary>
    /// A free region that stays free this long is decommitted: its pages go back to the OS, and a mutator that takes it
    /// later commits them again. 0 = at the first GC cycle after it is freed; <see cref="int.MaxValue"/> = never.
    /// The delay keeps regions reused under a steady load committed: commit costs page faults on every reuse
    /// </summary>
    public int DecommitDelayMilliseconds = 1000;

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
        if(RetiredBacklogLiveRatio < 0 || double.IsNaN(RetiredBacklogLiveRatio))
        {
            throw new ArgumentException($"{nameof(RetiredBacklogLiveRatio)} must not be negative");
        }
        if(GlobalHeapDeadRatio is < 0 or > 1)
        {
            throw new ArgumentException($"{nameof(GlobalHeapDeadRatio)} must be in range [0, 1]");
        }
        if(BackpressureRegionsPerMutator < 0 || RetiredBacklogRegionsPerMutator < 0 || GCIdleWaitMilliseconds < 0 || DecommitDelayMilliseconds < 0)
        {
            throw new ArgumentException($"{nameof(BackpressureRegionsPerMutator)}, {nameof(RetiredBacklogRegionsPerMutator)}, {nameof(GCIdleWaitMilliseconds)} and " +
                $"{nameof(DecommitDelayMilliseconds)} must not be negative");
        }
    }
}
