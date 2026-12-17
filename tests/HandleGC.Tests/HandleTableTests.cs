using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.GarbageCollection;
using System.Diagnostics;

namespace HandleGC.Tests;

public sealed unsafe class HandleTableTests : IDisposable
{
    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static Globals* Globals => UpperAddressSpace.Globals;
    private static ulong* Words => (ulong*)UpperAddressSpace.HandleTableBitmap;

    /// <summary>
    /// Fills the handles of the chunk with fake addresses, except the given free slots
    /// </summary>
    private static void FillChunk(uint chunkIndex, params int[] freeSlots)
    {
        HandleTable.EnsureCommitted(chunkIndex);
        ulong* first = UpperAddressSpace.HandleTable + chunkIndex * HandleTableChunk.HandleCount;
        for(int slot = 0; slot < HandleTableChunk.HandleCount; slot++)
        {
            first[slot] = freeSlots.Contains(slot) ? 0 : 0x1000_0000UL + (ulong)slot;
        }
    }

    [Fact]
    public void MarkFreeAndMarkOccupied_SameWordFromTwoThreads_NoLostUpdates()
    {
        //Word 1 (chunks 64..127) is not used by hardware threads. Each thread toggles its own half of the word:
        //a non-atomic "MarkFree" would overwrite bits of the other thread
        Runtime.Init(new GCConfig());
        const int iterations = 200_000;
        using Barrier barrier = new(2);
        Thread[] threads = new Thread[2];
        for(int half = 0; half < 2; half++)
        {
            uint firstChunk = 64 + (uint)half * 32;
            threads[half] = new Thread(() =>
            {
                barrier.SignalAndWait();
                for(int iteration = 0; iteration < iterations; iteration++)
                {
                    uint chunk = firstChunk + (uint)(iteration % 32);
                    Assert.True(HandleTableBitmap.MarkOccupied(chunk));
                    HandleTableBitmap.MarkFree(chunk);
                }
            });
            threads[half].Start();
        }
        foreach(Thread thread in threads)
        {
            thread.Join();
        }
        Assert.Equal(ulong.MaxValue, Words[1]);
    }

    [Fact]
    public void ReserveFreeChunk_SkipsOccupiedAndPublishesOwner()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = Globals->GetHardwareThread(0);

        //Whole word 0 and the low bits of word 1 are occupied
        Words[0] = 0;
        Words[1] = ~0b111UL;
        HandleTableChunk chunk = HandleTableBitmap.ReserveFreeChunk(hthread, out bool success);

        Assert.True(success);
        Assert.Equal(64u + 3, chunk.ChunkIndex);
        Assert.Equal(64u + 3, hthread->ownedChunkIndex);
        Assert.False(HandleTableBitmap.IsFree(64 + 3));
    }

    [Fact]
    public void ReserveFreeChunk_AllOccupied_Fails()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        for(uint word = 0; word < HandleTableBitmap.WordCount; word++)
        {
            Words[word] = 0;
        }
        HandleTableBitmap.ReserveFreeChunk(Globals->GetHardwareThread(0), out bool success);
        Assert.False(success);
    }

    [Fact]
    public void ReserveFreeChunk_ConcurrentThreads_GetDistinctChunks()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 8 });
        const int perThread = 500;
        uint[][] taken = new uint[8][];
        using Barrier barrier = new(8);
        Thread[] threads = new Thread[8];
        for(int index = 0; index < 8; index++)
        {
            int thread = index;
            threads[index] = new Thread(() =>
            {
                HardwareThread* hthread = Globals->GetHardwareThread(thread);
                taken[thread] = new uint[perThread];
                barrier.SignalAndWait();
                for(int chunk = 0; chunk < perThread; chunk++)
                {
                    taken[thread][chunk] = HandleTableBitmap.ReserveFreeChunk(hthread, out bool success).ChunkIndex;
                    Assert.True(success);
                }
            });
            threads[index].Start();
        }
        foreach(Thread thread in threads)
        {
            thread.Join();
        }

        uint[] all = taken.SelectMany(chunks => chunks).ToArray();
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.DoesNotContain(all, chunk => chunk < 8);
    }

    [Fact]
    public void CollectHandleTable_FreesEveryUnownedChunkWithFreeHandles()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 2 });

        //Chunks 0 and 1 are owned by the hardware threads, the rest are occupied and not owned
        FillChunk(0, 5);
        FillChunk(1, 5);
        FillChunk(10, 3);
        FillChunk(11);
        FillChunk(12, 0, 63);
        FillChunk(70, 1);
        foreach(uint chunk in new uint[] { 10, 11, 12, 70 })
        {
            Assert.True(HandleTableBitmap.MarkOccupied(chunk));
        }

        GarbageCollector.CollectHandleTable();

        //Several chunks of the same word are freed in one pass (stage 5.3)
        Assert.True(HandleTableBitmap.IsFree(10));
        Assert.True(HandleTableBitmap.IsFree(12));
        Assert.True(HandleTableBitmap.IsFree(70));

        //Full chunk and owned chunks stay occupied
        Assert.False(HandleTableBitmap.IsFree(11));
        Assert.False(HandleTableBitmap.IsFree(0));
        Assert.False(HandleTableBitmap.IsFree(1));
    }

    [Fact]
    public void ReserveFreeChunk_ConcurrentCollect_NeverFreesOwnedChunk()
    {
        //Every chunk has one free handle, so the GC frees every occupied chunk it does not see as owned.
        //The thread keeps reserving chunks and checks that the chunk it owns stays occupied
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        for(uint chunk = 0; chunk < 4 * HandleTableBitmap.ChunksPerWord; chunk++)
        {
            FillChunk(chunk, 7);
        }

        //Only the first four words are free: chunks are reused quickly. The GC scans the occupied chunks, so they are committed
        HandleTable.EnsureCommitted((uint)HandleTableBitmap.ChunkCount - 1);
        for(uint word = 4; word < HandleTableBitmap.WordCount; word++)
        {
            Words[word] = 0;
        }
        bool stop = false;
        int ownedFreed = 0;
        Thread gc = new(() =>
        {
            while(!Volatile.Read(ref stop))
            {
                GarbageCollector.CollectHandleTable();
            }
        });
        gc.Start();
        Stopwatch stopwatch = Stopwatch.StartNew();
        while(stopwatch.ElapsedMilliseconds < 1500)
        {
            HandleTableChunk chunk = HandleTableBitmap.ReserveFreeChunk(hthread, out bool success);
            if(!success)
            {
                Thread.Yield();
                continue;
            }
            Thread.SpinWait(50);
            if(HandleTableBitmap.IsFree(chunk.ChunkIndex))
            {
                ownedFreed++;
            }
        }
        Volatile.Write(ref stop, true);
        gc.Join();
        Assert.Equal(0, ownedFreed);
    }

    [Fact]
    public void AllocateAndDelete_ManyThreadsWithGC_NoHandleIssuedTwiceAndCountsMatch()
    {
        //Stage 5 criterion. More allocations than the table has handles, so chunks must be recycled by the GC.
        //Every handle is claimed in a shared array when issued and released before deletion:
        //a handle issued twice while alive fails the claim
        GCConfig config = new() { MutatorThreadCount = 4, GCIdleWaitMilliseconds = 1 };
        Runtime.Init(config);
        ulong totalHandles = HandleTableBitmap.ChunkCount * HandleTableChunk.HandleCount;
        int allocationsPerThread = (int)(totalHandles / (ulong)config.MutatorThreadCount) + 200_000;
        const int liveObjects = 3000;
        int[] handleOwner = new int[totalHandles];
        int doubleIssues = 0;
        int failures = 0;
        long completedAllocations = 0;
        nint[][] liveHandles = new nint[config.MutatorThreadCount][];
        int threadIndex = -1;
        using CountdownEvent finished = new(config.MutatorThreadCount);

        //GC first: mutators that run out of space before it starts have nobody to wait for
        Runtime.StartGCThread();
        Globals->RunAll(hthread =>
        {
            int index = Interlocked.Increment(ref threadIndex);
            int tag = index + 1;
            nint[] live = liveHandles[index] = new nint[liveObjects];
            Random random = new(index);
            try
            {
                for(int iteration = 0; iteration < allocationsPerThread; iteration++)
                {
                    ulong* handle = hthread->GCNew((uint)random.Next(0, 32), out _);
                    long handleIndex = handle - UpperAddressSpace.HandleTable;
                    if(Interlocked.CompareExchange(ref handleOwner[handleIndex], tag, 0) != 0)
                    {
                        Interlocked.Increment(ref doubleIssues);
                    }

                    int slot = random.Next(liveObjects);
                    if(live[slot] != 0)
                    {
                        ulong* old = (ulong*)live[slot];
                        Volatile.Write(ref handleOwner[old - UpperAddressSpace.HandleTable], 0);
                        ObjectAccessor.DeleteObject(hthread, old);
                    }
                    live[slot] = (nint)handle;
                    HardwareThread.SafePoint(hthread);
                    Interlocked.Increment(ref completedAllocations);
                }
            }
            catch(Exception)
            {
                Interlocked.Increment(ref failures);
            }
            finally
            {
                finished.Signal();
            }
        });
        Assert.True(finished.Wait(TimeSpan.FromMinutes(3)));
        Runtime.StopGCThread();

        Assert.Equal(0, failures);
        Assert.Equal(0, doubleIssues);
        Assert.Equal((long)allocationsPerThread * config.MutatorThreadCount, completedAllocations);
        Assert.True(completedAllocations > (long)totalHandles);

        //Occupied handles = live objects, and they are exactly the live handles
        HashSet<nint> expected = liveHandles.SelectMany(handles => handles).Where(handle => handle != 0).ToHashSet();
        long occupied = 0;
        for(ulong index = 0; index < Math.Min(totalHandles, HandleTable.CommittedHandleCount); index++)
        {
            ulong value = UpperAddressSpace.HandleTable[index];
            if(value == 0)
            {
                continue;
            }
            occupied++;
            Assert.Contains((nint)(UpperAddressSpace.HandleTable + index), expected);
            ObjectHeader* header = (ObjectHeader*)Handle.GetObjectAddress(value);
            Assert.True(header->Alive);
            Assert.Equal((uint)index, header->HandleIndex);
        }
        Assert.Equal(expected.Count, occupied);
    }
}
