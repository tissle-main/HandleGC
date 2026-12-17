using HandleGC.UAS;
using HandleGC.Imports;
using HandleGC.LAS.GarbageCollection;
using System.Runtime.CompilerServices;

namespace HandleGC.LAS.Allocations;

/// <summary>
/// Provides way to get free allocation regions
/// </summary>
/// <remarks>
/// Regions are placed down from the end of the lower address space. Region with index 1 is the highest one,
/// region with index <see cref="PageCount"/> is the edge region (the lowest one, next to the free space).
/// <see cref="Globals.allocationHeapSize"/> is changed only under <see cref="Globals.allocationHeapLock"/>.
/// Inside the heap every page is committed except the body of a <see cref="AllocationRegionState.Decommitted"/> region.
/// The header page of a region is never decommitted while it is in the heap: mutators with a stale region count read
/// headers of any region (see <see cref="LowerAddressSpace.Init"/> for the commit rules)
/// </remarks>
internal static unsafe class AllocationHeap
{
    /// <summary>
    /// Size of one allocation region, including its header. Set from <see cref="GCConfig.AllocationRegionSize"/>
    /// </summary>
    internal static ulong AllocationRegionSize { get; private set; }

    /// <summary>
    /// Applies configuration. Must be called before any region is taken
    /// </summary>
    /// <param name="config">Runtime configuration</param>
    internal static void Init(GCConfig config)
    {
        AllocationRegionSize = config.AllocationRegionSize;
    }

    internal static ulong PageCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Volatile.Read(ref UpperAddressSpace.Globals->allocationHeapSize) / AllocationRegionSize;
    }

    /// <summary>
    /// Returns the header of the region by its index
    /// </summary>
    /// <param name="index">Index in range [1, <see cref="PageCount"/>]</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static AllocationRegionHeader* GetRegion(ulong index)
    {
        return (AllocationRegionHeader*)(LowerAddressSpace.EndAddress - index * AllocationRegionSize);
    }

    /// <summary>
    /// Finds free region and reserves it. If no free regions available, allocates a new one. Never waits for the GC
    /// </summary>
    /// <param name="success">Contains true if region was reserved successfully. Otherwise, contains false</param>
    /// <returns>Active region owned by the caller</returns>
    /// <remarks>
    /// Method is thread-safe
    /// </remarks>
    internal static AllocationRegion TakeFreeRegion(out bool success)
    {
        return TakeFreeRegion(null, out success);
    }

    /// <summary>
    /// Finds free region and reserves it. If no free regions available, allocates a new one
    /// </summary>
    /// <param name="self">
    /// Hardware thread of the calling mutator, or null if the caller must not wait. Backpressure has two levels.
    /// The backlog: if no region is free and the retired regions waiting for evacuation reach <see cref="GetRetiredLimit"/>, the mutator waits for the GC to free some of them instead of growing the heap (once per call: after the wait
    /// the heap may grow, so a GC that cannot keep up only slows mutators down). The space: when free space is below
    /// <see cref="GCConfig.BackpressureRegionsPerMutator"/> regions per mutator, the mutator wakes the GC and waits parked
    /// for a full GC cycle. It keeps waiting while cycles reclaim memory: what one cycle frees may be taken by other mutators.
    /// Taking a region is therefore a safe point: the caller must hold no raw object addresses
    /// </param>
    /// <param name="success">
    /// Contains true if region was reserved successfully. False only if there is no space and a full GC cycle reclaimed nothing
    /// </param>
    /// <returns>Active region owned by the caller</returns>
    /// <remarks>
    /// Method is thread-safe
    /// </remarks>
    internal static AllocationRegion TakeFreeRegion(HardwareThread* self, out bool success)
    {
        GCConfig config = Runtime.Config!;
        ulong threshold = (ulong)config.BackpressureRegionsPerMutator * (ulong)config.MutatorThreadCount * AllocationRegionSize;
        bool canWait = self is not null;
        bool waited = false;
        bool backlogWaited = false;
        long reclaimMark = 0;
        while(true)
        {
            //Space that must stay free after the growth. Before waiting: the backpressure threshold. After a GC cycle: one region,
            //the evacuation reserve. With it the GC can always move the alive objects of at least one retired region,
            //so every cycle can reclaim something while there is garbage. Without a GC thread nobody evacuates: all space is used
            ulong reserve = !canWait || !GCThread.IsRunning ? 0 : waited ? AllocationRegionSize : threshold;

            //The GC is behind: growth would only hold more garbage. Wait for it once, then grow if it still has not caught up.
            //The limit depends on the alive data: computed only when the backlog is over its lower bound
            long retiredLimit = 0;
            bool behind = false;
            if(canWait && !backlogWaited && GCThread.IsRunning && config.RetiredBacklogRegionsPerMutator != 0)
            {
                long retired = Volatile.Read(ref UpperAddressSpace.Globals->retiredRegionCount);
                if(retired >= (long)config.RetiredBacklogRegionsPerMutator * config.MutatorThreadCount)
                {
                    retiredLimit = GetRetiredLimit(config);
                    behind = retired >= retiredLimit;
                }
            }
            if(TryTakeRegion(reserve, !behind, out AllocationRegion region))
            {
                success = true;
                return region;
            }
            if(behind)
            {
                GCThread.WaitForRetiredRegions(self!, retiredLimit);
                backlogWaited = true;
                continue;
            }
            if(!canWait || !GCThread.IsRunning || (waited && GarbageCollector.ReclaimCount == reclaimMark))
            {
                //Either a full GC cycle reclaimed nothing, or nobody can reclaim memory
                success = false;
                return default;
            }

            //Leave the rest of the space to the GC and wait for a cycle. Then search again with a fresh region count
            reclaimMark = GarbageCollector.ReclaimCount;
            GCThread.WaitForCycle(self);
            waited = true;
        }
    }

    /// <summary>
    /// Count of retired regions at which a mutator waits instead of growing the heap (<see cref="GCConfig.RetiredBacklogRegionsPerMutator"/>,
    /// <see cref="GCConfig.RetiredBacklogLiveRatio"/>)
    /// </summary>
    /// <remarks>
    /// Alive data is estimated as the global heap minus its dead bytes: evacuated objects that are still alive.
    /// Objects in the regions are not counted, so the estimate is low right after a burst starts and the limit is the lower bound
    /// </remarks>
    internal static long GetRetiredLimit(GCConfig config)
    {
        long regions = (long)config.RetiredBacklogRegionsPerMutator * config.MutatorThreadCount;
        if(config.RetiredBacklogLiveRatio > 0)
        {
            ulong size = Volatile.Read(ref UpperAddressSpace.Globals->globalHeapSize);
            ulong dead = GarbageCollector.GlobalHeapDeadBytes;
            ulong alive = size > dead ? size - dead : 0;
            regions = Math.Max(regions, (long)(alive * config.RetiredBacklogLiveRatio / AllocationRegionSize));
        }
        return regions;
    }

    /// <summary>
    /// Part of the region that may be decommitted: everything after the page with the header
    /// </summary>
    private static byte* GetBody(AllocationRegionHeader* header, out ulong size)
    {
        size = AllocationRegionSize - LowerAddressSpace.MemoryPageSize;
        return (byte*)header + LowerAddressSpace.MemoryPageSize;
    }

    /// <summary>
    /// Returns the pages of a region to the OS, except the header page. The caller owns the region (state Active)
    /// </summary>
    internal static void DecommitBody(AllocationRegionHeader* header)
    {
        byte* address = GetBody(header, out ulong size);
        if(size != 0)
        {
            VirtualMemory.Decommit(address, size);
        }
    }

    /// <summary>
    /// Commits the pages decommitted by <see cref="DecommitBody"/>. The caller owns the region (state Active)
    /// </summary>
    /// <exception cref="OutOfMemoryException">Throws if the system cannot commit the memory</exception>
    internal static void CommitBody(AllocationRegionHeader* header)
    {
        byte* address = GetBody(header, out ulong size);
        if(size != 0)
        {
            VirtualMemory.Commit(address, size);
        }
    }

    /// <summary>
    /// One attempt to take a region: a free region first, then a decommitted one, then growth of the heap
    /// </summary>
    /// <param name="reserve">Growth is refused if free space after it would be below this value</param>
    /// <param name="mayGrow">False to take only a free or decommitted region</param>
    /// <param name="region">Taken region</param>
    /// <remarks>
    /// A decommitted region is preferred to growth: growth takes the free space that the GC needs to evacuate regions
    /// </remarks>
    private static bool TryTakeRegion(ulong reserve, bool mayGrow, out AllocationRegion region)
    {
        if(TryTakeRegionInState(AllocationRegionState.Free, out region))
        {
            return true;
        }
        if(TryTakeRegionInState(AllocationRegionState.Decommitted, out region))
        {
            try
            {
                CommitBody(region.regionHeader);
            }
            catch(OutOfMemoryException)
            {
                AllocationRegionHeader.WriteState(region.regionHeader, AllocationRegionState.Decommitted);
                throw;
            }
            GCStatistics.AddRegionRecommitted();
            return true;
        }
        if(!mayGrow)
        {
            region = default;
            return false;
        }
        return TryGrow(reserve, out region);
    }

    /// <summary>
    /// Takes the first region in the state, from the far end of the heap
    /// </summary>
    private static bool TryTakeRegionInState(AllocationRegionState state, out AllocationRegion region)
    {
        for(ulong index = 1, pageCount = PageCount; index <= pageCount; index++)
        {
            //Finds free region. Reserves it with CAS.
            //"pageCount" may be stale if the GC returned edge regions meanwhile. That is safe: the GC claims a region
            //(Free -> Active) before returning it, and does not reuse its memory until every mutator reaches a safe point
            AllocationRegionHeader* header = GetRegion(index);
            if(AllocationRegionHeader.ReadState(header) != state)
            {
                continue;
            }
            if(Interlocked.CompareExchange(ref header->regionState, AllocationRegionState.Active, state) == state)
            {
                //"allocatedSize" was reset before the region was published as free
                region = new AllocationRegion(header);
                return true;
            }
        }
        region = default;
        return false;
    }

    /// <summary>
    /// Grows the heap by one region into the free space
    /// </summary>
    /// <param name="reserve">Growth is refused if free space after it would be below this value</param>
    /// <param name="region">New region</param>
    private static bool TryGrow(ulong reserve, out AllocationRegion region)
    {
        //Other threads can also try to allocate new region, so we using lock to ensure single access
        EnterLock();

        //Allocate new region. The global heap grows only under the same lock (GC reservation), so the check is exact
        ulong freeSpace = LowerAddressSpace.FreeSpace;
        if(freeSpace < AllocationRegionSize || freeSpace - AllocationRegionSize < reserve)
        {
            ExitLock();
            region = default;
            return false;
        }

        //Initialize the header before publishing the new heap size. Otherwise another thread could find the region
        //in the search loop while its zeroed state still reads "Free", and two threads would get the same region.
        //The free space may be decommitted: commit its uncommitted part first. Usually there is none
        ulong newHeapSize = UpperAddressSpace.Globals->allocationHeapSize + AllocationRegionSize;
        AllocationRegionHeader* newHeader = (AllocationRegionHeader*)(LowerAddressSpace.EndAddress - newHeapSize);
        LowerAddressSpace.TakeUncommitted((byte*)newHeader, (byte*)newHeader + AllocationRegionSize, out byte* commitStart, out byte* commitEnd);
        try
        {
            LowerAddressSpace.Commit(commitStart, commitEnd);
        }
        catch(OutOfMemoryException)
        {
            LowerAddressSpace.MarkUncommitted(commitStart, commitEnd);
            ExitLock();
            throw;
        }
        newHeader->allocatedSize = AllocationRegionHeader.Size;
        AllocationRegionHeader.WriteState(newHeader, AllocationRegionState.Active);
        Volatile.Write(ref UpperAddressSpace.Globals->allocationHeapSize, newHeapSize);
        ExitLock();

        region = new AllocationRegion(newHeader);
        return true;
    }

    /// <summary>
    /// Returns free regions from the edge of the heap to the free space, while the edge region is free
    /// </summary>
    /// <returns>True if at least one region was returned</returns>
    /// <remarks>
    /// Called only by the GC thread. After a true result the GC must wait for the safe points before the memory of
    /// returned regions is reused: a mutator with a stale <see cref="PageCount"/> may still read their headers.
    /// The wait must be outside of the lock, because mutators spin on the lock without reaching a safe point
    /// </remarks>
    internal static bool ReturnEdgeRegions()
    {
        bool returned = false;
        EnterLock();
        while(true)
        {
            ulong heapSize = UpperAddressSpace.Globals->allocationHeapSize;
            if(heapSize == 0)
            {
                break;
            }

            //Claim the edge region, so a mutator in the search loop cannot take it while it is being returned.
            //The claimed header stays "Active" outside of the heap: a stale reader skips it,
            //and growing the heap initializes it again
            AllocationRegionHeader* edge = (AllocationRegionHeader*)(LowerAddressSpace.EndAddress - heapSize);
            AllocationRegionState state = AllocationRegionHeader.ReadState(edge);
            if(state is not (AllocationRegionState.Free or AllocationRegionState.Decommitted) ||
                Interlocked.CompareExchange(ref edge->regionState, AllocationRegionState.Active, state) != state)
            {
                break;
            }

            //The body of a decommitted region becomes uncommitted free space
            if(state == AllocationRegionState.Decommitted)
            {
                LowerAddressSpace.MarkUncommitted((byte*)edge, (byte*)edge + AllocationRegionSize);
            }
            Volatile.Write(ref UpperAddressSpace.Globals->allocationHeapSize, heapSize - AllocationRegionSize);
            GCStatistics.AddEdgeRegionsReturned(1);
            returned = true;
        }
        ExitLock();
        return returned;
    }

    /// <summary>
    /// Acquires <see cref="Globals.allocationHeapLock"/>
    /// </summary>
    internal static void EnterLock()
    {
        while(true)
        {
            while(Volatile.Read(ref UpperAddressSpace.Globals->allocationHeapLock))
            {
                Thread.SpinWait(100);
            }
            if(!Interlocked.CompareExchange(ref UpperAddressSpace.Globals->allocationHeapLock, true, false))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Releases <see cref="Globals.allocationHeapLock"/>. Release write publishes every change made under the lock
    /// </summary>
    internal static void ExitLock()
    {
        Volatile.Write(ref UpperAddressSpace.Globals->allocationHeapLock, false);
    }
}
