namespace HandleGC.LAS.Allocations;

internal enum AllocationRegionState : uint
{
    /// <summary>
    /// Region is free to use
    /// </summary>
    Free,

    /// <summary>
    /// Region in use
    /// </summary>
    Active,

    /// <summary>
    /// Region is full and gonna be freed by GC
    /// </summary>
    Retired,

    /// <summary>
    /// Region is free, and its pages except the header page are returned to the OS.
    /// A mutator that takes it commits them again (<see cref="AllocationHeap.CommitBody"/>)
    /// </summary>
    Decommitted
}