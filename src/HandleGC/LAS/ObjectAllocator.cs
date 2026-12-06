using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;

namespace HandleGC.LAS;

internal static unsafe class ObjectAllocator
{
    /// <summary>
    /// Allocates an object in the region of the calling hardware thread. Takes a new region if the current one is full
    /// </summary>
    /// <param name="allocationRegion">Region of the calling hardware thread</param>
    /// <param name="handleTableChunk">Handle table chunk of the calling hardware thread</param>
    /// <param name="size">Size of the data part of the object</param>
    /// <param name="success">Contains true if the object was allocated</param>
    /// <returns>Handle of the object</returns>
    /// <exception cref="ArgumentOutOfRangeException">Throws if the object does not fit in an empty region</exception>
    /// <exception cref="OutOfMemoryException">Throws if there is no space for a new region</exception>
    internal static ulong* Allocate(AllocationRegion* allocationRegion, HandleTableChunk* handleTableChunk, uint size, out bool success)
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

        while(true)
        {
            AllocationRegionHeader* regionHeader = allocationRegion->regionHeader;
            uint allocatedSize = regionHeader->allocatedSize;
            if(AllocationHeap.AllocationRegionSize - allocatedSize >= objectSize)
            {
                byte* objAddress = (byte*)regionHeader + allocatedSize;
                ObjectHeader* header = (ObjectHeader*)objAddress;
                header->Alive = true;
                header->Length = (uint)objectSize;
                header->HandleIndex = HandleAllocator.Allocate(handleTableChunk, objAddress, out success);
                if(!success)
                {
                    return null;
                }
                regionHeader->allocatedSize = allocatedSize + (uint)objectSize;
                return UpperAddressSpace.HandleTable + header->HandleIndex;
            }

            //Take the new region first: if there is no memory, the thread keeps its current region
            AllocationRegion newRegion = AllocationHeap.TakeFreeRegion(out success);
            if(!success)
            {
                throw new OutOfMemoryException("No enough memory to allocate new region");
            }

            //Release: the GC reads the state first, then objects and "allocatedSize" written before
            AllocationRegionHeader.WriteState(regionHeader, AllocationRegionState.Retired);
            *allocationRegion = newRegion;
        }
    }
}
