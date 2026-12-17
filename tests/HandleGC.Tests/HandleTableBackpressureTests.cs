using HandleGC.LAS;
using HandleGC.LAS.GarbageCollection;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Diagnostics;

namespace HandleGC.Tests;

/// <summary>
/// Backpressure of the handle table: a mutator without a free chunk waits for the GC instead of failing
/// </summary>
public sealed unsafe class HandleTableBackpressureTests : IDisposable
{
    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static ulong* Words => (ulong*)UpperAddressSpace.HandleTableBitmap;

    /// <summary>
    /// Starts the GC thread that runs cycles only on request, and waits for its first cycle
    /// </summary>
    private static void StartIdleGC()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1, GCIdleWaitMilliseconds = 60_000 });
        Runtime.StartGCThread();
        Assert.True(SpinWait.SpinUntil(() => GCThread.CompletedCycles >= 1, TimeSpan.FromSeconds(10)));
    }

    /// <summary>
    /// Marks every chunk occupied, as if all of them were left full by other threads. Such chunks would have been committed
    /// when the threads took them, and the GC scans them, so the whole table is committed
    /// </summary>
    private static void OccupyAllChunks()
    {
        HandleTable.EnsureCommitted((uint)HandleTableBitmap.ChunkCount - 1);
        for(uint word = 0; word < HandleTableBitmap.WordCount; word++)
        {
            Volatile.Write(ref Words[word], 0);
        }
    }

    private static Exception? RunMutator(Action<nint> body)
    {
        Exception? error = null;
        UpperAddressSpace.Globals->RunAll(hthread =>
        {
            try
            {
                body((nint)hthread);
            }
            catch(Exception exception)
            {
                error = exception;
            }
        });
        Runtime.StopMutatorThreads();
        return error;
    }

    [Fact]
    public void Allocate_NoFreeChunk_WaitsForGCCycleAndContinues()
    {
        StartIdleGC();
        //Chunks other than the thread's own are occupied but empty: only a GC scan makes them free again
        OccupyAllChunks();

        Exception? error = RunMutator(hthread =>
        {
            for(int index = 0; index < 3 * (int)HandleTableChunk.HandleCount; index++)
            {
                ((HardwareThread*)hthread)->GCNew(16, out bool success);
                Assert.True(success);
            }
        });

        Assert.Null(error);
        Assert.Equal(1, GCStatistics.HandleTableWaits);
        Assert.True(GarbageCollector.FreedChunkCount > 0);
    }

    [Fact]
    public void Allocate_TableReallyFull_ThrowsAfterOneCycle()
    {
        StartIdleGC();
        Stopwatch stopwatch = new();

        Exception? error = RunMutator(hthread =>
        {
            HardwareThread* self = (HardwareThread*)hthread;
            ulong* first = self->GCNew(16, out _);

            //Every handle of every other chunk is used. They all point to one real object: in Debug the GC checks
            //after each cycle that handles point inside a heap
            HandleTable.EnsureCommitted((uint)HandleTableBitmap.ChunkCount - 1);
            ulong value = Volatile.Read(ref *first);
            for(uint index = HandleTableChunk.HandleCount; index < HandleTable.HandleCount; index++)
            {
                *HandleTable.GetHandle(index) = value;
            }
            OccupyAllChunks();

            //The rest of the own chunk, then one more
            stopwatch.Start();
            for(uint index = 1; index <= HandleTableChunk.HandleCount; index++)
            {
                self->GCNew(16, out _);
            }
        });

        Assert.IsType<OutOfMemoryException>(error);
        Assert.Equal(1, GCStatistics.HandleTableWaits);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Waited {stopwatch.Elapsed}");
        Assert.Equal(HardwareThread.NoChunk, UpperAddressSpace.Globals->GetHardwareThread(0)->ownedChunkIndex);
    }

    [Fact]
    public void Allocate_NoFreeChunkWithoutGCThread_ThrowsAtOnce()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        OccupyAllChunks();
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        for(uint index = 0; index < HandleTableChunk.HandleCount; index++)
        {
            hthread->GCNew(16, out _);
        }

        Assert.Throws<OutOfMemoryException>(() => hthread->GCNew(16, out _));
        Assert.Equal(0, GCStatistics.HandleTableWaits);
    }
}
