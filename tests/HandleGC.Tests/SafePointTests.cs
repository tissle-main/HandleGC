using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;
using System.Runtime.CompilerServices;

namespace HandleGC.Tests;

public sealed unsafe class SafePointTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BlockedTime = TimeSpan.FromMilliseconds(300);

    public void Dispose()
    {
        Runtime.Shutdown();
    }

    private static Globals* Globals => UpperAddressSpace.Globals;

    private static Task StartWait()
    {
        return Task.Factory.StartNew(() => Globals->WaitForSafePoints(), TaskCreationOptions.LongRunning);
    }

    [Fact]
    public void Layout_EpochIsAloneOnCacheLine()
    {
        Runtime.Init(new GCConfig());
        Globals* globals = Globals;
        Assert.Equal(64, sizeof(EpochLine));
        Assert.Equal(0UL, (ulong)&globals->epoch % 64);
        Assert.True((byte*)&globals->hardwareThreads >= (byte*)&globals->epoch + 64);
        Assert.True((byte*)&globals->allocationHeapLock >= (byte*)&globals->epoch + 64);
        Assert.Equal(64, sizeof(HardwareThread));
        Assert.Equal(0UL, (ulong)globals->GetHardwareThread(0) % 64);
    }

    [Fact]
    public void WaitForSafePoints_AllThreadsParkedAfterInit_DoesNotHang()
    {
        //Mutator threads are not started: they are parked from initialization
        Runtime.Init(new GCConfig { MutatorThreadCount = 4 });
        Assert.True(StartWait().Wait(Timeout));
        Assert.Equal(1UL, Globals->epoch.value);
    }

    [Fact]
    public void WaitForSafePoints_MutatorParked_DoesNotHang()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        HardwareThread.Unpark(hthread);
        HardwareThread.Park(hthread);

        Assert.True(StartWait().Wait(Timeout));
    }

    [Fact]
    public void WaitForSafePoints_MutatorWithoutSafePoint_BlocksGC()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 2 });
        HardwareThread* running = Globals->GetHardwareThread(0);
        HardwareThread.Unpark(running);

        //Thread 1 stays parked, thread 0 is running and does not reach a safe point
        Task wait = StartWait();
        Assert.False(wait.Wait(BlockedTime));

        HardwareThread.SafePoint(running);
        Assert.True(wait.Wait(Timeout));
        Assert.Equal(Globals->epoch.value, running->seenEpoch);
    }

    [Fact]
    public void WaitForSafePoints_SafePointBeforeNewEpoch_DoesNotCount()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* running = Globals->GetHardwareThread(0);
        HardwareThread.Unpark(running);
        HardwareThread.SafePoint(running);

        //A safe point reached before the epoch increment must not release the next wait
        Task wait = StartWait();
        Assert.False(wait.Wait(BlockedTime));

        HardwareThread.Park(running);
        Assert.True(wait.Wait(Timeout));
    }

    [Fact]
    public void Unpark_SeesEpochAdvancedWhileParked()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = Globals->GetHardwareThread(0);
        for(int index = 0; index < 5; index++)
        {
            Globals->WaitForSafePoints();
        }

        HardwareThread.Unpark(hthread);
        Assert.Equal(0, hthread->parked);
        Assert.Equal(5UL, hthread->seenEpoch);
    }

    [Fact]
    public void WaitForSafePoints_RunningMutators_CompletesRepeatedly()
    {
        Runtime.Init(new GCConfig { MutatorThreadCount = 3 });
        Globals->RunAll(SpinningMutator);

        Task waits = Task.Factory.StartNew(() =>
        {
            for(int index = 0; index < 2000; index++)
            {
                Globals->WaitForSafePoints();
            }
        }, TaskCreationOptions.LongRunning);
        Assert.True(waits.Wait(Timeout));
    }

    [Fact]
    public void Shutdown_WithExitedMutator_DoesNotHang()
    {
        //A mutator that exits (here immediately) is parked by the runtime, so the GC does not wait for it
        Runtime.Init(new GCConfig { MutatorThreadCount = 2 });
        Globals->RunAll(static hthread => { });
        Thread.Sleep(50);
        Assert.True(StartWait().Wait(Timeout));
    }

    [Fact]
    public void CollectAllocationHeap_SmallBatches_MovesLiveObjects()
    {
        //Batch smaller than one object: every object gets its own batch and its own epoch
        GCConfig config = new() { MutatorThreadCount = 1, MarkBatchBytes = 1 };
        Runtime.Init(config);
        HardwareThread* hthread = Globals->GetHardwareThread(0);

        const int count = 200;
        ulong*[] handles = new ulong*[count];
        ulong liveBytes = 0;
        for(int index = 0; index < count; index++)
        {
            handles[index] = hthread->GCNew((uint)(8 + index % 50), out bool success);
            Assert.True(success);
            *(int*)(Handle.GetObjectAddress(*handles[index]) + ObjectHeader.Size) = index;
        }
        for(int index = 0; index < count; index++)
        {
            if(index % 3 == 0)
            {
                ObjectAccessor.DeleteObject(hthread, handles[index]);
            }
            else
            {
                liveBytes += ObjectHeader.Size + (uint)(8 + index % 50);
            }
        }
        AllocationRegionHeader* region = hthread->allocationRegion.regionHeader;
        region->regionState = AllocationRegionState.Retired;

        ulong epochBefore = Globals->epoch.value;
        GarbageCollector.CollectAllocationHeap();

        //The only region is the edge one: after freeing it is returned to the free space
        Assert.Equal(0UL, Globals->allocationHeapSize);
        Assert.Equal(liveBytes, Globals->globalHeapSize);
        Assert.True(Globals->epoch.value - epochBefore >= (ulong)(count * 2 / 3));
        for(int index = 0; index < count; index++)
        {
            if(index % 3 == 0)
            {
                Assert.Equal(0UL, *handles[index]);
                continue;
            }
            ulong value = *handles[index];
            Assert.False(Handle.GetRSFlag(value) || Handle.GetGCLocked(value) || Handle.GetUsageCount(value) != 0);
            ObjectHeader* header = (ObjectHeader*)Handle.GetObjectAddress(value);
            Assert.True((byte*)header >= LowerAddressSpace.StartAddress && (byte*)header < GlobalHeap.TopAddress);
            Assert.True(header->Alive);
            Assert.Equal((uint)(handles[index] - UpperAddressSpace.HandleTable), header->HandleIndex);
            Assert.Equal(index, *(int*)((byte*)header + ObjectHeader.Size));
        }
    }

    private static void SpinningMutator(HardwareThread* hthread)
    {
        while(!Runtime.MutatorStopRequested)
        {
            HardwareThread.SafePoint(hthread);
        }
    }
}
