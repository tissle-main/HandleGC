using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Runtime.InteropServices;

namespace HandleGC.Tests;

/// <summary>
/// Tests of the handle primitives on a standalone handle word (only the deletion test needs a runtime: deletion takes a hardware thread)
/// </summary>
public sealed unsafe class HandleOpsTests : IDisposable
{
    private const ulong RS = Handle.RSFlagMask;
    private const ulong Locked = Handle.GCLockedMask;

    private readonly ulong* handle = (ulong*)NativeMemory.AllocZeroed(sizeof(ulong));
    private readonly byte* objectA = (byte*)0x1000_0000;
    private readonly byte* objectB = (byte*)0x2000_0000;

    public void Dispose()
    {
        NativeMemory.Free(handle);
    }

    #region TrySetRS
    [Fact]
    public void TrySetRS_SetsFlag()
    {
        *handle = (ulong)objectA;
        Assert.True(HandleOps.TrySetRS(handle, objectA));
        Assert.Equal((ulong)objectA | RS, *handle);
    }

    [Fact]
    public void TrySetRS_KeepsUsageCountAndAlreadySetFlag()
    {
        *handle = (ulong)objectA | RS | 3 * Handle.UsageOne;
        Assert.True(HandleOps.TrySetRS(handle, objectA));
        Assert.Equal((ulong)objectA | RS | 3 * Handle.UsageOne, *handle);
    }

    [Fact]
    public void TrySetRS_DeletedHandle_Fails()
    {
        *handle = 0;
        Assert.False(HandleOps.TrySetRS(handle, objectA));
        Assert.Equal(0UL, *handle);
    }

    [Fact]
    public void TrySetRS_ReassignedHandle_Fails()
    {
        *handle = (ulong)objectB;
        Assert.False(HandleOps.TrySetRS(handle, objectA));
        Assert.Equal((ulong)objectB, *handle);
    }
    #endregion

    #region TryLock
    [Fact]
    public void TryLock_SetsLockAndKeepsUsageCount()
    {
        *handle = (ulong)objectA | RS | Handle.UsageOne;
        Assert.True(HandleOps.TryLock(handle, objectA));
        Assert.Equal((ulong)objectA | RS | Locked | Handle.UsageOne, *handle);
    }

    [Fact]
    public void TryLock_WithoutRS_Fails()
    {
        *handle = (ulong)objectA;
        Assert.False(HandleOps.TryLock(handle, objectA));
        Assert.Equal((ulong)objectA, *handle);
    }

    [Fact]
    public void TryLock_DeletedHandle_Fails()
    {
        *handle = 0;
        Assert.False(HandleOps.TryLock(handle, objectA));
        Assert.Equal(0UL, *handle);
    }

    [Fact]
    public void TryLock_ReassignedHandle_Fails()
    {
        //Handle was deleted, given to object B, and B is also being moved
        *handle = (ulong)objectB | RS;
        Assert.False(HandleOps.TryLock(handle, objectA));
        Assert.Equal((ulong)objectB | RS, *handle);
    }
    #endregion

    #region TryPublish
    [Fact]
    public void TryPublish_SetsNewAddressAndClearsFlags()
    {
        *handle = (ulong)objectA | RS | Locked;
        Assert.True(HandleOps.TryPublish(handle, objectA, objectB));
        Assert.Equal((ulong)objectB, *handle);
    }

    [Fact]
    public void TryPublish_WithUsers_Fails()
    {
        *handle = (ulong)objectA | RS | Locked | Handle.UsageOne;
        Assert.False(HandleOps.TryPublish(handle, objectA, objectB));
        Assert.Equal((ulong)objectA | RS | Locked | Handle.UsageOne, *handle);
    }

    [Fact]
    public void TryPublish_DeletedHandle_Fails()
    {
        *handle = 0;
        Assert.False(HandleOps.TryPublish(handle, objectA, objectB));
        Assert.Equal(0UL, *handle);
    }

    [Fact]
    public void TryPublish_ReassignedHandle_Fails()
    {
        *handle = (ulong)objectB | RS | Locked;
        Assert.False(HandleOps.TryPublish(handle, objectA, objectB));
        Assert.Equal((ulong)objectB | RS | Locked, *handle);
    }
    #endregion

    #region ClearRS
    [Fact]
    public void ClearRS_ClearsFlagAndKeepsUsageCount()
    {
        *handle = (ulong)objectA | RS | 2 * Handle.UsageOne;
        HandleOps.ClearRS(handle, objectA);
        Assert.Equal((ulong)objectA | 2 * Handle.UsageOne, *handle);
    }

    [Fact]
    public void ClearRS_DeletedHandle_DoesNothing()
    {
        *handle = 0;
        HandleOps.ClearRS(handle, objectA);
        Assert.Equal(0UL, *handle);
    }

    [Fact]
    public void ClearRS_ReassignedHandle_DoesNothing()
    {
        *handle = (ulong)objectB | RS;
        HandleOps.ClearRS(handle, objectA);
        Assert.Equal((ulong)objectB | RS, *handle);
    }
    #endregion

    #region Concurrency
    [Fact]
    public void ConcurrentUsageCount_IsNotLostByFlagChanges()
    {
        //Mutators increment and decrement the counter through CAS while the GC toggles "RSFlag".
        //A lost update would leave a non-zero counter or a wrong flag at the end
        *handle = (ulong)objectA | RS;
        const int iterations = 200_000;
        using Barrier barrier = new(3);
        bool stop = false;

        Thread[] mutators = new Thread[2];
        for(int index = 0; index < mutators.Length; index++)
        {
            mutators[index] = new Thread(() =>
            {
                barrier.SignalAndWait();
                for(int iteration = 0; iteration < iterations; iteration++)
                {
                    ulong value;
                    do
                    {
                        value = Volatile.Read(ref *handle);
                    }
                    while(Interlocked.CompareExchange(ref *handle, value + Handle.UsageOne, value) != value);
                    HandleOps.DecrementUsage(handle);
                }
            });
            mutators[index].Start();
        }
        Thread gc = new(() =>
        {
            barrier.SignalAndWait();
            while(!Volatile.Read(ref stop))
            {
                HandleOps.ClearRS(handle, objectA);
                Assert.True(HandleOps.TrySetRS(handle, objectA));
            }
        });
        gc.Start();

        foreach(Thread mutator in mutators)
        {
            mutator.Join();
        }
        Volatile.Write(ref stop, true);
        gc.Join();

        Assert.Equal((ulong)objectA | RS, *handle);
    }

    [Fact]
    public void ConcurrentDeleteAndMove_HandleEndsZeroAndObjectDead()
    {
        //The GC moves an object between two buffers while the owner deletes it at a random moment.
        //Whatever the interleaving, the handle must end zero (never "resurrected") and the last copy must be dead
        const int objectSize = 64;
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        nint hthread = (nint)UpperAddressSpace.Globals->GetHardwareThread(0);
        byte* bufferA = (byte*)NativeMemory.AllocZeroed(objectSize);
        byte* bufferB = (byte*)NativeMemory.AllocZeroed(objectSize);
        try
        {
            for(int round = 0; round < 300; round++)
            {
                ObjectHeader* header = (ObjectHeader*)bufferA;
                header->Alive = true;
                header->Length = objectSize;
                *handle = (ulong)bufferA;
                nint lastCopy = (nint)bufferA;
                int deleteDelay = round % 50 * 20;
                using Barrier barrier = new(2);

                Thread gc = new(() =>
                {
                    barrier.SignalAndWait();
                    byte* source = bufferA;
                    byte* destination = bufferB;
                    while(((ObjectHeader*)source)->Alive && HandleOps.TrySetRS(handle, source))
                    {
                        if(!HandleOps.TryLock(handle, source))
                        {
                            break;
                        }
                        Buffer.MemoryCopy(source, destination, objectSize, objectSize);
                        Assert.True(HandleOps.TryPublish(handle, source, destination));
                        Volatile.Write(ref lastCopy, (nint)destination);
                        byte* previous = source;
                        source = destination;
                        destination = previous;
                    }
                });
                Thread owner = new(() =>
                {
                    barrier.SignalAndWait();
                    Thread.SpinWait(deleteDelay);
                    ObjectAccessor.DeleteObject((HardwareThread*)hthread, handle);
                });
                gc.Start();
                owner.Start();
                gc.Join();
                owner.Join();

                Assert.Equal(0UL, *handle);
                Assert.False(((ObjectHeader*)Volatile.Read(ref lastCopy))->Alive);
            }
        }
        finally
        {
            NativeMemory.Free(bufferA);
            NativeMemory.Free(bufferB);
            Runtime.Shutdown();
        }
    }
    #endregion
}
