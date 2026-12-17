using HandleGC.UAS;
using HandleGC.UAS.Handles;

namespace HandleGC.Tests;

public sealed unsafe class HandleTableCommitTests : IDisposable
{
    private const uint HandlesPerStep = (uint)(HandleTable.CommitStep / sizeof(ulong));

    private static ulong* Words => (ulong*)UpperAddressSpace.HandleTableBitmap;

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    [Fact]
    public void Init_CommitsOnlyTheStepWithInitialChunks()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 4 });
        Assert.Equal(HandlesPerStep, HandleTable.CommittedHandleCount);
        Assert.True(HandleTable.CommittedHandleCount < HandleTable.HandleCount);
    }

    [Fact]
    public void ReserveFreeChunk_BeyondCommittedPart_CommitsUpToItsStep()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);

        //The first three steps are occupied: the next free chunk is the first one of the fourth step
        uint chunksPerStep = HandlesPerStep / HandleTableChunk.HandleCount;
        for(uint word = 0; word < 3 * chunksPerStep / HandleTableBitmap.ChunksPerWord; word++)
        {
            Words[word] = 0;
        }
        HandleTableChunk chunk = HandleTableBitmap.ReserveFreeChunk(hthread, out bool success);

        Assert.True(success);
        Assert.Equal(3 * chunksPerStep, chunk.ChunkIndex);
        Assert.Equal(4 * HandlesPerStep, HandleTable.CommittedHandleCount);

        //The chunk is usable
        uint handleIndex = chunk.Allocate((byte*)0x1000, out bool allocated);
        Assert.True(allocated);
        Assert.Equal(0x1000UL, *HandleTable.GetHandle(handleIndex));
    }

    [Fact]
    public void EnsureCommitted_CommittedChunk_DoesNotGrow()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HandleTable.EnsureCommitted(HandlesPerStep / HandleTableChunk.HandleCount - 1);
        Assert.Equal(HandlesPerStep, HandleTable.CommittedHandleCount);

        HandleTable.EnsureCommitted((uint)HandleTableBitmap.ChunkCount - 1);
        Assert.Equal(HandleTable.HandleCount, HandleTable.CommittedHandleCount);
    }

    [Fact]
    public void ReinitAfterShutdown_StartsFromSmallCommittedPart()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HandleTable.EnsureCommitted((uint)HandleTableBitmap.ChunkCount - 1);
        Runtime.Shutdown();

        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        Assert.Equal(HandlesPerStep, HandleTable.CommittedHandleCount);
        Assert.Equal(0UL, *HandleTable.GetHandle(0));
    }
}
