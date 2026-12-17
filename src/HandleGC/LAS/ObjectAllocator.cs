using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;

namespace HandleGC.LAS;

internal static unsafe class ObjectAllocator
{
    /// <summary>
    /// Allocates an object in the region of the calling hardware thread. Takes a new region if the current one is full
    /// </summary>
    /// <param name="self">Hardware thread of the calling mutator</param>
    /// <param name="size">Size of the data part of the object</param>
    /// <param name="success">Contains true if the object was allocated</param>
    /// <returns>Handle of the object</returns>
    /// <exception cref="ArgumentOutOfRangeException">Throws if the object does not fit in an empty region</exception>
    /// <exception cref="OutOfMemoryException">Throws if there is no space for a new region even after a full GC cycle</exception>
    /// <remarks>
    /// Taking a new region may wait for the GC (backpressure), so allocation is a safe point:
    /// the caller must hold no raw object addresses
    /// </remarks>
    internal static ulong* Allocate(HardwareThread* self, uint size, out bool success)
    {
        ulong objectSize = ObjectHeader.Size + (ulong)size;
        ulong maxObjectSize = AllocationHeap.AllocationRegionSize - AllocationRegionHeader.Size;
        if(objectSize > maxObjectSize)
        {
            //Otherwise the loop below would retire regions forever.
            //TODO: objects above "GCConfig.LargeObjectThreshold" go to the unmanaged heap when it has an allocator
            throw new ArgumentOutOfRangeException(nameof(size), size,
                $"Object of {objectSize} bytes (with header) does not fit in an allocation region ({maxObjectSize} bytes available). Large objects are not supported yet");
        }

        AllocationRegion* allocationRegion = &self->allocationRegion;
        while(true)
        {
            AllocationRegionHeader* regionHeader = allocationRegion->regionHeader;
            if(regionHeader is null)
            {
                //No region: the previous attempt to take one failed with OOM
                AllocationRegion newRegion = AllocationHeap.TakeFreeRegion(self, out success);
                if(!success)
                {
                    throw new OutOfMemoryException("No enough memory to allocate new region");
                }
                *allocationRegion = newRegion;
                continue;
            }

            uint allocatedSize = regionHeader->allocatedSize;
            if(AllocationHeap.AllocationRegionSize - allocatedSize >= objectSize)
            {
                byte* objAddress = (byte*)regionHeader + allocatedSize;
                ObjectHeader* header = (ObjectHeader*)objAddress;
                header->Alive = true;
                header->Length = (uint)objectSize;
                header->HandleIndex = HandleAllocator.Allocate(self, objAddress, out success);
                if(!success)
                {
                    return null;
                }
                regionHeader->allocatedSize = allocatedSize + (uint)objectSize;
                return HandleTable.GetHandle(header->HandleIndex);
            }

            //Retire the full region before taking a new one, so the GC can collect it while this thread waits (backpressure).
            //Release: the GC reads the state first, then objects and "allocatedSize" written before
            AllocationRegionHeader.WriteState(regionHeader, AllocationRegionState.Retired);
            Interlocked.Increment(ref UpperAddressSpace.Globals->retiredRegionCount);
            *allocationRegion = default;
        }
    }
}
