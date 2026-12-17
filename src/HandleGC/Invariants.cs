using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;

namespace HandleGC;

/// <summary>
/// Thrown when a heap invariant is broken. The message contains a dump of the broken state
/// </summary>
internal sealed class InvariantViolationException(string message) : Exception(message);

/// <summary>
/// Checks heap invariants (stage 6.3)
/// </summary>
/// <remarks>
/// Two modes:
/// <list type="bullet">
/// <item>Quiescent: no mutator runs and the GC thread is stopped. Every invariant is checked strictly</item>
/// <item>Concurrent: called by the GC thread between collections while mutators run. Only invariants that hold
/// regardless of mutators are checked: layout of the global heap and retired regions (changed only by the GC),
/// heap sizes, and flags and ranges of all handles</item>
/// </list>
/// </remarks>
internal static unsafe class Invariants
{
    /// <summary>
    /// Checks the invariants and throws on the first violation
    /// </summary>
    /// <param name="quiescent">True if no mutator and no GC runs</param>
    /// <exception cref="InvariantViolationException">Throws if an invariant is broken</exception>
    internal static void Check(bool quiescent)
    {
        if(!quiescent)
        {
            //Concurrent mode relies on the GC layout being stable: only the GC thread may call it
            GarbageCollector.CheckGCThread();
        }

        Globals* globals = UpperAddressSpace.Globals;
        AllocationHeap.EnterLock();
        ulong globalHeapSize = globals->globalHeapSize;
        ulong allocationHeapSize = globals->allocationHeapSize;
        AllocationHeap.ExitLock();

        //4. Heaps do not overlap: the top of the global heap is below the edge of the allocation heap
        if(globalHeapSize + allocationHeapSize > LowerAddressSpace.Size)
        {
            Fail($"Heaps overlap: global heap {globalHeapSize} + allocation heap {allocationHeapSize} > lower space {LowerAddressSpace.Size}");
        }
        if(allocationHeapSize % AllocationHeap.AllocationRegionSize != 0)
        {
            Fail($"Allocation heap size {allocationHeapSize} is not a multiple of the region size {AllocationHeap.AllocationRegionSize}");
        }

        //3. Global heap is dense: headers follow each other up to the top exactly
        long aliveObjects = 0;
        byte* globalStart = LowerAddressSpace.StartAddress;
        aliveObjects += CheckObjects(globalStart, globalStart + globalHeapSize, "global heap", quiescent, out ulong globalDeadBytes);

        //Dead bytes counted by the mutators match the heap. While mutators run the counter is only a hint
        if(quiescent && GarbageCollector.GlobalHeapDeadBytes != globalDeadBytes)
        {
            Fail($"Global heap has {globalDeadBytes} dead bytes, but the counter says {GarbageCollector.GlobalHeapDeadBytes}");
        }

        //Regions: retired ones are stable (only the GC frees them), active ones only without mutators
        for(ulong index = 1; index <= allocationHeapSize / AllocationHeap.AllocationRegionSize; index++)
        {
            AllocationRegionHeader* region = AllocationHeap.GetRegion(index);
            AllocationRegionState state = AllocationRegionHeader.ReadState(region);
            uint allocatedSize = region->allocatedSize;
            if(allocatedSize < AllocationRegionHeader.Size || allocatedSize > AllocationHeap.AllocationRegionSize)
            {
                Fail($"Region {index} at {(nuint)region:X}: allocated size {allocatedSize} is out of range, state {state}");
            }
            if(state is AllocationRegionState.Retired || (quiescent && state is AllocationRegionState.Active))
            {
                byte* start = (byte*)region + AllocationRegionHeader.Size;
                aliveObjects += CheckObjects(start, (byte*)region + allocatedSize, $"region {index} ({state})", quiescent, out _);
            }
            else if(quiescent && state is AllocationRegionState.Free or AllocationRegionState.Decommitted && allocatedSize != AllocationRegionHeader.Size)
            {
                Fail($"{state} region {index} at {(nuint)region:X} has allocated size {allocatedSize}");
            }
        }

        //Hardware threads own active regions inside the allocation heap
        if(quiescent)
        {
            for(int index = 0; index < globals->mutatorThreadCount; index++)
            {
                AllocationRegionHeader* region = globals->GetHardwareThread(index)->allocationRegion.regionHeader;
                if(region is null)
                {
                    continue;
                }
                if(!InAllocationHeap((byte*)region, allocationHeapSize) || region->regionState is not AllocationRegionState.Active)
                {
                    Fail($"Hardware thread {index} owns region {(nuint)region:X} in state {region->regionState} outside of the allocation heap or not active");
                }
            }
        }

        //2, 5. Handles: no flags between collections, address inside a heap, and in quiescent mode a bijection with alive objects
        long usedHandles = 0;
        //Handles outside of the committed part are not in use and cannot be read
        for(uint index = 0; index < HandleTable.CommittedHandleCount; index++)
        {
            ulong value = Volatile.Read(ref *HandleTable.GetHandle(index));
            if(value == 0)
            {
                continue;
            }
            usedHandles++;
            if((value & ~Handle.AddressMask) != 0)
            {
                Fail($"Handle {index} has flags outside of a collection: {DescribeHandle(value)}");
            }
            byte* address = Handle.GetObjectAddress(value);
            bool inGlobalHeap = address >= globalStart && address < globalStart + globalHeapSize;
            if(!inGlobalHeap && !InAllocationHeap(address, allocationHeapSize))
            {
                //The allocation heap may have grown since it was read: check again with a fresh size
                if(quiescent || !InAllocationHeap(address, Volatile.Read(ref globals->allocationHeapSize)))
                {
                    Fail($"Handle {index} points outside of the heaps: {DescribeHandle(value)}");
                }
            }
            if(quiescent)
            {
                ObjectHeader* header = (ObjectHeader*)address;
                if(!header->Alive || header->HandleIndex != index)
                {
                    Fail($"Handle {index} points to an object that is dead or belongs to another handle: {DescribeHandle(value)}, header {header->ToString()}");
                }
            }
        }
        if(quiescent && usedHandles != aliveObjects)
        {
            Fail($"Used handles ({usedHandles}) differ from alive objects ({aliveObjects})");
        }
    }

    /// <summary>
    /// Walks a sequence of objects and checks the layout and, in quiescent mode, the handles of alive objects
    /// </summary>
    /// <param name="deadBytes">Total length of the dead objects</param>
    /// <returns>Count of alive objects</returns>
    private static long CheckObjects(byte* start, byte* end, string area, bool quiescent, out ulong deadBytes)
    {
        long alive = 0;
        deadBytes = 0;
        byte* address = start;
        while(address < end)
        {
            ObjectHeader* header = (ObjectHeader*)address;
            uint length = header->Length;
            if(length < ObjectHeader.Size || address + length > end)
            {
                Fail($"{area}: object at {(nuint)address:X} has length {length}, area ends at {(nuint)end:X}, header {header->ToString()}");
            }
            if(header->Alive)
            {
                alive++;
                if(quiescent)
                {
                    ulong value = *HandleTable.GetHandle(header->HandleIndex);
                    if(Handle.GetObjectAddress(value) != address)
                    {
                        Fail($"{area}: alive object at {(nuint)address:X} {header->ToString()} is not referenced by its handle: {DescribeHandle(value)}");
                    }
                }
            }
            else
            {
                deadBytes += length;
            }
            address += length;
        }
        return alive;
    }

    private static bool InAllocationHeap(byte* address, ulong allocationHeapSize)
    {
        return address >= LowerAddressSpace.EndAddress - allocationHeapSize && address < LowerAddressSpace.EndAddress;
    }

    /// <summary>
    /// Human-readable state of a handle word
    /// </summary>
    internal static string DescribeHandle(ulong value)
    {
        return $"[0x{value:X16}: address 0x{(nuint)Handle.GetObjectAddress(value):X}, RS {Handle.GetRSFlag(value)}, " +
            $"GCLocked {Handle.GetGCLocked(value)}, usage {Handle.GetUsageCount(value)}]";
    }

    private static void Fail(string message)
    {
        throw new InvariantViolationException(message);
    }
}
