using BenchmarkDotNet.Attributes;
using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Runtime.CompilerServices;

namespace HandleGC.Bench;

/// <summary>
/// Shape of the object graph
/// </summary>
public enum Shape
{
    /// <summary>
    /// Linked list, nodes linked in allocation order (best locality)
    /// </summary>
    ListSequential,

    /// <summary>
    /// Linked list, nodes linked in random order (pointer chasing)
    /// </summary>
    ListShuffled,

    /// <summary>
    /// Depth-first walk of a complete binary tree with randomly placed nodes, 3 fields read per node
    /// </summary>
    Tree,

    /// <summary>
    /// Lookups of random existing keys in a chained hash table, load factor 1
    /// </summary>
    HashTable
}

/// <summary>
/// Cost of the access through a handle on the real runtime (stage 8, metric 1). Objects are allocated with
/// <see cref="HardwareThread.GCNew"/>, so the layout is the one of the runtime: 16-byte header, objects one after another
/// in allocation regions. No GC thread runs, so "RSFlag" is never set: this is the fast path cost
/// </summary>
/// <remarks>
/// Variants:
/// <list type="bullet">
/// <item>Direct: links hold raw object addresses</item>
/// <item>Handle: links hold handle indexes, every field read resolves the handle again (masked index, volatile read,
/// "RSFlag" check). A compiler that knows nothing about safe points must do this</item>
/// <item>HandleCached: the handle is resolved once per object, then its fields are read through the address.
/// Valid while no safe point is passed</item>
/// <item>Acquire: every object is read inside <see cref="ObjectAccessor.AcquireObject"/> (an indirect call per object)</item>
/// <item>Access: every object is read inside <see cref="ObjectAccessor.Begin"/> / <see cref="ObjectAccess.End"/>, the inline
/// runtime API for compiled code. Same structure as HandleCached, with the real slow-path branch and the end of the access</item>
/// </list>
/// Results are per call: one walk over all nodes (lists, tree) or <see cref="Lookups"/> lookups (hash table).
/// <c>docs/results</c> gives them per node
/// </remarks>
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public unsafe class HandleAccessBenchmarks
{
    //Data part of a node: [Value 8][Left or Next 8][Right 8]. Links are addresses (Direct) or handle indexes
    private const uint NodeDataSize = 24;
    private const int ValueOffset = 0;
    private const int LeftOffset = 8;
    private const int RightOffset = 16;

    //Hash entry: [Key 8][Value 8][Next 8]
    private const int KeyOffset = 0;
    private const int EntryValueOffset = 8;
    private const int NextOffset = 16;

    private const int Lookups = 1 << 16;

    //512K: two node sets of 512K objects plus the thread chunks fit in the handle table (2M handles). 40 MiB of nodes > L3
    [Params(16 * 1024, 512 * 1024)]
    public int Count;

    [Params(Shape.ListSequential, Shape.ListShuffled, Shape.Tree, Shape.HashTable)]
    public Shape Shape;

    private ulong[] handles = [];
    private byte*[] addresses = [];

    //Two copies of each link structure: by address and by handle index. They are built in separate node sets
    //with identical layout, so both variants walk the same memory pattern
    private byte* directRoot;
    private uint handleRoot;
    private byte* directBuckets;
    private uint handleBuckets;
    private ulong bucketMask;
    private ulong[] queries = [];

    //Context of "AcquireObject": function pointers take only the data address
    private static long acquireSum;
    private static uint acquireNext;

    [GlobalSetup]
    public void Setup()
    {
        //Regions of 16 MiB: the bucket array of the largest hash table (8 MiB) must fit in one region
        GCConfig config = new()
        {
            MutatorThreadCount = 1,
            AllocationRegionSize = 16UL * 1024 * 1024,
            LowerSpaceSize = 512UL * 1024 * 1024,
        };
        Runtime.Init(config);
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);

        //Direct node set first, then the handle node set: same sizes, same order, same placement pattern
        int[] permutation = Shape is Shape.ListSequential ? Identity(Count) : Permutation(Count, 42);
        byte*[] directNodes = AllocateNodes(hthread, Count, out _);
        byte*[] handleNodes = AllocateNodes(hthread, Count, out uint[] handleIndexes);
        Random random = new(7);
        for(int index = 0; index < Count; index++)
        {
            ulong value = (ulong)random.Next(1000);
            *(ulong*)(directNodes[index] + ValueOffset) = value;
            *(ulong*)(handleNodes[index] + ValueOffset) = value;
        }

        switch(Shape)
        {
            case Shape.ListSequential:
            case Shape.ListShuffled:
                for(int position = 0; position < Count; position++)
                {
                    int node = permutation[position];
                    bool last = position == Count - 1;
                    *(ulong*)(directNodes[node] + LeftOffset) = last ? 0 : (ulong)directNodes[permutation[position + 1]];
                    *(ulong*)(handleNodes[node] + LeftOffset) = last ? uint.MaxValue : handleIndexes[permutation[position + 1]];
                }
                directRoot = directNodes[permutation[0]];
                handleRoot = handleIndexes[permutation[0]];
                break;
            case Shape.Tree:
                //Heap-shaped complete tree: position k has children 2k+1 and 2k+2, placed at random nodes
                for(int position = 0; position < Count; position++)
                {
                    int node = permutation[position];
                    int left = 2 * position + 1;
                    int right = 2 * position + 2;
                    *(ulong*)(directNodes[node] + LeftOffset) = left < Count ? (ulong)directNodes[permutation[left]] : 0;
                    *(ulong*)(directNodes[node] + RightOffset) = right < Count ? (ulong)directNodes[permutation[right]] : 0;
                    *(ulong*)(handleNodes[node] + LeftOffset) = left < Count ? handleIndexes[permutation[left]] : uint.MaxValue;
                    *(ulong*)(handleNodes[node] + RightOffset) = right < Count ? handleIndexes[permutation[right]] : uint.MaxValue;
                }
                directRoot = directNodes[permutation[0]];
                handleRoot = handleIndexes[permutation[0]];
                break;
            case Shape.HashTable:
                BuildHashTable(hthread, directNodes, handleNodes, handleIndexes, random);
                break;
        }

        //Every variant must compute the same result
        long expected = Direct();
        long[] results = [Handle(), HandleCached(), Acquire(), Access()];
        if(results.Any(result => result != expected))
        {
            throw new InvalidOperationException($"Variants disagree: {expected} vs {string.Join(", ", results)}");
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        Runtime.Shutdown();
    }

    [Benchmark(Baseline = true)]
    public long Direct()
    {
        return Shape switch
        {
            Shape.ListSequential or Shape.ListShuffled => ListDirect(directRoot),
            Shape.Tree => TreeDirect(directRoot),
            _ => HashDirect(directBuckets, bucketMask, queries),
        };
    }

    [Benchmark]
    public long Handle()
    {
        return Shape switch
        {
            Shape.ListSequential or Shape.ListShuffled => ListHandle(handleRoot),
            Shape.Tree => TreeHandle(handleRoot),
            _ => HashHandle(handleBuckets, bucketMask, queries),
        };
    }

    [Benchmark]
    public long HandleCached()
    {
        return Shape switch
        {
            Shape.ListSequential or Shape.ListShuffled => ListHandleCached(handleRoot),
            Shape.Tree => TreeHandleCached(handleRoot),
            _ => HashHandleCached(handleBuckets, bucketMask, queries),
        };
    }

    /// <summary>
    /// Current runtime API: every object is read inside its own <see cref="ObjectAccessor.AcquireObject"/> call
    /// </summary>
    [Benchmark]
    public long Acquire()
    {
        return Shape switch
        {
            Shape.ListSequential or Shape.ListShuffled => ListAcquire(handleRoot),
            Shape.Tree => TreeAcquire(handleRoot),
            _ => HashAcquire(handleBuckets, bucketMask, queries),
        };
    }

    /// <summary>
    /// Inline runtime API: one <see cref="ObjectAccessor.Begin"/> per object, fields read through the kept address
    /// </summary>
    [Benchmark]
    public long Access()
    {
        return Shape switch
        {
            Shape.ListSequential or Shape.ListShuffled => ListAccess(handleRoot),
            Shape.Tree => TreeAccess(handleRoot),
            _ => HashAccess(handleBuckets, bucketMask, queries),
        };
    }

    #region Resolve

    /// <summary>
    /// Fast path of the handle access, as compiled code would inline it: masked table index, volatile read, "RSFlag" check
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte* Resolve(uint handleIndex)
    {
        ulong* handle = HandleTable.GetHandle(handleIndex);
        ulong value = Volatile.Read(ref *handle);
        if(UAS.Handles.Handle.GetRSFlag(value))
        {
            return ResolveSlow(handle);
        }
        return UAS.Handles.Handle.GetObjectAddress(value) + ObjectHeader.Size;
    }

    /// <summary>
    /// Never taken here: no GC thread runs. Present so the fast path has the branch compiled code would have
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte* ResolveSlow(ulong* handle)
    {
        ulong value;
        while(UAS.Handles.Handle.GetRSFlag(value = Volatile.Read(ref *handle)))
        {
            Thread.SpinWait(1);
        }
        return UAS.Handles.Handle.GetObjectAddress(value) + ObjectHeader.Size;
    }

    #endregion

    #region List

    private static long ListDirect(byte* node)
    {
        long sum = 0;
        while(node is not null)
        {
            sum += *(long*)(node + ValueOffset);
            node = *(byte**)(node + LeftOffset);
        }
        return sum;
    }

    private static long ListHandle(uint node)
    {
        long sum = 0;
        while(node != uint.MaxValue)
        {
            sum += *(long*)(Resolve(node) + ValueOffset);
            node = (uint)*(ulong*)(Resolve(node) + LeftOffset);
        }
        return sum;
    }

    private static long ListHandleCached(uint node)
    {
        long sum = 0;
        while(node != uint.MaxValue)
        {
            byte* data = Resolve(node);
            sum += *(long*)(data + ValueOffset);
            node = (uint)*(ulong*)(data + LeftOffset);
        }
        return sum;
    }

    private static long ListAccess(uint node)
    {
        long sum = 0;
        while(node != uint.MaxValue)
        {
            using ObjectAccess access = ObjectAccessor.Begin(HandleTable.GetHandle(node));
            sum += *(long*)(access.Data + ValueOffset);
            node = (uint)*(ulong*)(access.Data + LeftOffset);
        }
        return sum;
    }

    private static long ListAcquire(uint node)
    {
        acquireSum = 0;
        while(node != uint.MaxValue)
        {
            ObjectAccessor.AcquireObject(HandleTable.GetHandle(node), &VisitListNode);
            node = acquireNext;
        }
        return acquireSum;
    }

    private static void VisitListNode(byte* data)
    {
        acquireSum += *(long*)(data + ValueOffset);
        acquireNext = (uint)*(ulong*)(data + LeftOffset);
    }

    #endregion

    #region Tree

    private static long TreeDirect(byte* node)
    {
        if(node is null)
        {
            return 0;
        }
        return *(long*)(node + ValueOffset) + TreeDirect(*(byte**)(node + LeftOffset)) + TreeDirect(*(byte**)(node + RightOffset));
    }

    private static long TreeHandle(uint node)
    {
        if(node == uint.MaxValue)
        {
            return 0;
        }
        return *(long*)(Resolve(node) + ValueOffset) + TreeHandle((uint)*(ulong*)(Resolve(node) + LeftOffset)) +
            TreeHandle((uint)*(ulong*)(Resolve(node) + RightOffset));
    }

    private static long TreeHandleCached(uint node)
    {
        if(node == uint.MaxValue)
        {
            return 0;
        }
        //The children are visited after a call, which may contain a safe point: the address is not kept over it
        byte* data = Resolve(node);
        long value = *(long*)(data + ValueOffset);
        uint left = (uint)*(ulong*)(data + LeftOffset);
        uint right = (uint)*(ulong*)(data + RightOffset);
        return value + TreeHandleCached(left) + TreeHandleCached(right);
    }

    private static long TreeAccess(uint node)
    {
        if(node == uint.MaxValue)
        {
            return 0;
        }
        long value;
        uint left;
        uint right;
        using(ObjectAccess access = ObjectAccessor.Begin(HandleTable.GetHandle(node)))
        {
            value = *(long*)(access.Data + ValueOffset);
            left = (uint)*(ulong*)(access.Data + LeftOffset);
            right = (uint)*(ulong*)(access.Data + RightOffset);
        }
        return value + TreeAccess(left) + TreeAccess(right);
    }

    private static long TreeAcquire(uint node)
    {
        if(node == uint.MaxValue)
        {
            return 0;
        }
        ObjectAccessor.AcquireObject(HandleTable.GetHandle(node), &VisitTreeNode);
        (long value, uint left, uint right) = (treeValue, treeLeft, treeRight);
        return value + TreeAcquire(left) + TreeAcquire(right);
    }

    private static long treeValue;
    private static uint treeLeft;
    private static uint treeRight;

    private static void VisitTreeNode(byte* data)
    {
        treeValue = *(long*)(data + ValueOffset);
        treeLeft = (uint)*(ulong*)(data + LeftOffset);
        treeRight = (uint)*(ulong*)(data + RightOffset);
    }

    #endregion

    #region Hash table

    private void BuildHashTable(HardwareThread* hthread, byte*[] directEntries, byte*[] handleEntries, uint[] handleIndexes, Random random)
    {
        int bucketCount = (int)Math.Min(1u << 20, System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Count));
        bucketMask = (ulong)bucketCount - 1;
        directBuckets = Data(hthread->GCNew((uint)bucketCount * 8, out _));
        ulong* handleBucketsHandle = hthread->GCNew((uint)bucketCount * 8, out _);
        handleBuckets = HandleTable.GetIndex(handleBucketsHandle);
        byte* handleBucketsData = Data(handleBucketsHandle);
        for(int bucket = 0; bucket < bucketCount; bucket++)
        {
            ((ulong*)directBuckets)[bucket] = 0;
            ((ulong*)handleBucketsData)[bucket] = uint.MaxValue;
        }

        //Keys are distinct random numbers, inserted in a random order: chains point to random places
        ulong[] keys = new ulong[Count];
        HashSet<ulong> used = [];
        for(int index = 0; index < Count; index++)
        {
            ulong key;
            do
            {
                key = (ulong)random.NextInt64(1, long.MaxValue);
            }
            while(!used.Add(key));
            keys[index] = key;
        }
        foreach(int index in Permutation(Count, 11))
        {
            ulong bucket = Hash(keys[index]) & bucketMask;
            *(ulong*)(directEntries[index] + KeyOffset) = keys[index];
            *(ulong*)(directEntries[index] + EntryValueOffset) = keys[index] & 1023;
            *(ulong*)(handleEntries[index] + EntryValueOffset) = keys[index] & 1023;
            *(ulong*)(directEntries[index] + NextOffset) = ((ulong*)directBuckets)[bucket];
            ((ulong*)directBuckets)[bucket] = (ulong)directEntries[index];
            *(ulong*)(handleEntries[index] + KeyOffset) = keys[index];
            *(ulong*)(handleEntries[index] + NextOffset) = ((ulong*)handleBucketsData)[bucket];
            ((ulong*)handleBucketsData)[bucket] = handleIndexes[index];
        }
        queries = new ulong[Lookups];
        for(int index = 0; index < Lookups; index++)
        {
            queries[index] = keys[random.Next(Count)];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Hash(ulong key)
    {
        return (key * 0x9E3779B97F4A7C15UL) >> 17;
    }

    private static long HashDirect(byte* buckets, ulong mask, ulong[] queries)
    {
        long sum = 0;
        foreach(ulong key in queries)
        {
            byte* entry = (byte*)((ulong*)buckets)[Hash(key) & mask];
            while(*(ulong*)(entry + KeyOffset) != key)
            {
                entry = *(byte**)(entry + NextOffset);
            }
            sum += *(long*)(entry + EntryValueOffset);
        }
        return sum;
    }

    private static long HashHandle(uint buckets, ulong mask, ulong[] queries)
    {
        long sum = 0;
        foreach(ulong key in queries)
        {
            uint entry = (uint)((ulong*)Resolve(buckets))[Hash(key) & mask];
            while(*(ulong*)(Resolve(entry) + KeyOffset) != key)
            {
                entry = (uint)*(ulong*)(Resolve(entry) + NextOffset);
            }
            sum += *(long*)(Resolve(entry) + EntryValueOffset);
        }
        return sum;
    }

    private static long HashHandleCached(uint buckets, ulong mask, ulong[] queries)
    {
        long sum = 0;
        byte* bucketData = Resolve(buckets);
        foreach(ulong key in queries)
        {
            byte* entry = Resolve((uint)((ulong*)bucketData)[Hash(key) & mask]);
            while(*(ulong*)(entry + KeyOffset) != key)
            {
                entry = Resolve((uint)*(ulong*)(entry + NextOffset));
            }
            sum += *(long*)(entry + EntryValueOffset);
        }
        return sum;
    }

    private static long HashAccess(uint buckets, ulong mask, ulong[] queries)
    {
        long sum = 0;
        //The bucket array is kept for all lookups: no safe point in the loop
        using ObjectAccess bucketAccess = ObjectAccessor.Begin(HandleTable.GetHandle(buckets));
        foreach(ulong key in queries)
        {
            uint entry = (uint)((ulong*)bucketAccess.Data)[Hash(key) & mask];
            while(true)
            {
                using ObjectAccess access = ObjectAccessor.Begin(HandleTable.GetHandle(entry));
                if(*(ulong*)(access.Data + KeyOffset) == key)
                {
                    sum += *(long*)(access.Data + EntryValueOffset);
                    break;
                }
                entry = (uint)*(ulong*)(access.Data + NextOffset);
            }
        }
        return sum;
    }

    private static ulong bucketIndex;
    private static uint bucketEntry;
    private static ulong entryKey;
    private static long entryValue;
    private static uint entryNext;

    private static long HashAcquire(uint buckets, ulong mask, ulong[] queries)
    {
        long sum = 0;
        ulong* bucketsHandle = HandleTable.GetHandle(buckets);
        foreach(ulong key in queries)
        {
            bucketIndex = Hash(key) & mask;
            ObjectAccessor.AcquireObject(bucketsHandle, &ReadBucket);
            uint entry = bucketEntry;
            while(true)
            {
                ObjectAccessor.AcquireObject(HandleTable.GetHandle(entry), &ReadEntry);
                if(entryKey == key)
                {
                    sum += entryValue;
                    break;
                }
                entry = entryNext;
            }
        }
        return sum;
    }

    private static void ReadBucket(byte* data)
    {
        bucketEntry = (uint)((ulong*)data)[bucketIndex];
    }

    private static void ReadEntry(byte* data)
    {
        entryKey = *(ulong*)(data + KeyOffset);
        entryValue = *(long*)(data + EntryValueOffset);
        entryNext = (uint)*(ulong*)(data + NextOffset);
    }

    #endregion

    #region Helpers

    private static byte*[] AllocateNodes(HardwareThread* hthread, int count, out uint[] handleIndexes)
    {
        byte*[] nodes = new byte*[count];
        handleIndexes = new uint[count];
        for(int index = 0; index < count; index++)
        {
            ulong* handle = hthread->GCNew(NodeDataSize, out bool success);
            if(!success)
            {
                throw new OutOfMemoryException("No handles left");
            }
            handleIndexes[index] = HandleTable.GetIndex(handle);
            nodes[index] = Data(handle);
        }
        return nodes;
    }

    private static byte* Data(ulong* handle)
    {
        return UAS.Handles.Handle.GetObjectAddress(Volatile.Read(ref *handle)) + ObjectHeader.Size;
    }

    private static int[] Identity(int count)
    {
        return Enumerable.Range(0, count).ToArray();
    }

    private static int[] Permutation(int count, int seed)
    {
        int[] result = Identity(count);
        new Random(seed).Shuffle(result);
        return result;
    }

    #endregion
}
