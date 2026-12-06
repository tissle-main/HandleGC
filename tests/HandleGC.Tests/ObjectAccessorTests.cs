using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Runtime.InteropServices;

namespace HandleGC.Tests;

public sealed unsafe class ObjectAccessorTests : IDisposable
{
    private const ulong RS = Handle.RSFlagMask;
    private const ulong Locked = Handle.GCLockedMask;

    private static ulong* sharedHandle;
    private static int gcCopying;
    private static int copyViolations;
    private static long actionCount;

    private readonly ulong* handle = (ulong*)NativeMemory.AllocZeroed(sizeof(ulong));
    private readonly byte* objectA = (byte*)NativeMemory.AllocZeroed(64);
    private readonly byte* objectB = (byte*)NativeMemory.AllocZeroed(64);

    public void Dispose()
    {
        Runtime.Shutdown();
        NativeMemory.Free(handle);
        NativeMemory.Free(objectA);
        NativeMemory.Free(objectB);
    }

    private static void CheckNotCopying(byte* data)
    {
        //Called inside "AcquireObject": the GC may lock the handle while a slow-path user is inside,
        //but it must never copy or publish the object until every user has left
        if(Volatile.Read(ref gcCopying) != 0)
        {
            Interlocked.Increment(ref copyViolations);
        }
        Thread.SpinWait(5);
        if(Volatile.Read(ref gcCopying) != 0)
        {
            Interlocked.Increment(ref copyViolations);
        }
        Interlocked.Increment(ref actionCount);
    }

    [Fact]
    public void Acquire_FastPath_DoesNotChangeHandle()
    {
        *handle = (ulong)objectA;
        sharedHandle = handle;
        ObjectAccessor.AcquireObject(handle, &CheckNotCopying);
        Assert.Equal((ulong)objectA, *handle);
    }

    [Fact]
    public void Acquire_SlowPath_ReleasesUsageCount()
    {
        *handle = (ulong)objectA | RS;
        sharedHandle = handle;
        ObjectAccessor.AcquireObject(handle, &CheckNotCopying);
        Assert.Equal((ulong)objectA | RS, *handle);
    }

    [Fact]
    public void Begin_FastPath_GivesDataAddressAndTouchesNothing()
    {
        *handle = (ulong)objectA;
        ObjectAccess access = ObjectAccessor.Begin(handle);
        Assert.Equal((nint)(objectA + ObjectHeader.Size), (nint)access.Data);
        Assert.Equal((ulong)objectA, *handle);
#if DEBUG
        Assert.Equal(1, ObjectAccessor.OpenAccesses);
#endif
        access.End();
        Assert.Equal((ulong)objectA, *handle);
        Assert.Equal(0, ObjectAccessor.OpenAccesses);
    }

    [Fact]
    public void Begin_RSFlag_HoldsUsageCountUntilEnd()
    {
        *handle = (ulong)objectA | RS;
        using(ObjectAccess access = ObjectAccessor.Begin(handle))
        {
            Assert.Equal((nint)(objectA + ObjectHeader.Size), (nint)access.Data);
            Assert.Equal((ulong)objectA | RS | Handle.UsageOne, *handle);

            //The GC can lock the handle now, but must wait for the count before copying
            Assert.True(HandleOps.TryLock(handle, objectA));
            Assert.Equal(1UL, Handle.GetUsageCount(*handle));
        }
        Assert.Equal(0UL, Handle.GetUsageCount(*handle));
        Assert.Equal(0, ObjectAccessor.OpenAccesses);
    }

    [Fact]
    public void Begin_GCLocked_WaitsForPublishAndTakesFastPathAtNewAddress()
    {
        *handle = (ulong)objectA | RS | Locked;
        nint data = 0;
        Thread mutator = new(() =>
        {
            ObjectAccess access = ObjectAccessor.Begin(handle);
            data = (nint)access.Data;
            access.End();
        });
        mutator.Start();
        Assert.False(mutator.Join(200));

        Assert.True(HandleOps.TryPublish(handle, objectA, objectB));
        Assert.True(mutator.Join(5000));
        Assert.Equal((nint)(objectB + ObjectHeader.Size), data);
        Assert.Equal((ulong)objectB, *handle);
    }

    [Fact]
    public void Acquire_UsageCountAtMaximum_WaitsInsteadOfOverflowing()
    {
        //Counter is full: an increment would carry into "GCLocked". The mutator must wait until a user leaves
        *handle = (ulong)objectA | RS | Handle.MaxUsageCount * Handle.UsageOne;
        sharedHandle = handle;
        actionCount = 0;
        Thread mutator = new(() => ObjectAccessor.AcquireObject(handle, &CheckNotCopying));
        mutator.Start();

        Assert.False(mutator.Join(200));
        Assert.False(Handle.GetGCLocked(Volatile.Read(ref *handle)));
        Assert.Equal(0, Interlocked.Read(ref actionCount));

        //One user leaves: the waiting mutator gets in and out
        HandleOps.DecrementUsage(handle);
        Assert.True(mutator.Join(5000));
        Assert.Equal(1, Interlocked.Read(ref actionCount));
        Assert.Equal((ulong)objectA | RS | (Handle.MaxUsageCount - 1) * Handle.UsageOne, *handle);
    }

    [Fact]
    public void Delete_ZeroesHandleAndMarksDead()
    {
        //Deletion needs a hardware thread. The object is outside of the heaps, so no dead bytes are counted
        Runtime.Init(new GCConfig { MutatorThreadCount = 1 });
        HardwareThread* hthread = UpperAddressSpace.Globals->GetHardwareThread(0);
        ((ObjectHeader*)objectA)->Alive = true;
        *handle = (ulong)objectA | RS;
        ObjectAccessor.DeleteObject(hthread, handle);
        Assert.Equal(0UL, hthread->globalHeapDeadBytes);
        Assert.Equal(0UL, *handle);
        Assert.False(((ObjectHeader*)objectA)->Alive);
    }

    [Fact]
    public void Acquire_ConcurrentMoves_NeverInsideLockedObject()
    {
        //The GC repeatedly marks, locks, copies and publishes. Before locking it waits for a "safe point" of the mutator
        //(an iteration counter), as the real GC does. The mutator must never run its action while the GC copies
        *handle = (ulong)objectA;
        sharedHandle = handle;
        copyViolations = 0;
        gcCopying = 0;
        actionCount = 0;
        long safePoints = 0;
        bool stop = false;

        Thread mutator = new(() =>
        {
            while(!Volatile.Read(ref stop))
            {
                ObjectAccessor.AcquireObject(handle, &CheckNotCopying);
                Interlocked.Increment(ref safePoints);
            }
        });
        mutator.Start();

        byte* source = objectA;
        byte* destination = objectB;
        for(int move = 0; move < 20_000; move++)
        {
            Assert.True(HandleOps.TrySetRS(handle, source));
            long target = Interlocked.Read(ref safePoints) + 2;
            while(Interlocked.Read(ref safePoints) < target)
            {
                Thread.SpinWait(1);
            }
            Assert.True(HandleOps.TryLock(handle, source));
            while(Handle.GetUsageCount(Volatile.Read(ref *handle)) > 0)
            {
                Thread.SpinWait(1);
            }
            Volatile.Write(ref gcCopying, 1);
            Buffer.MemoryCopy(source, destination, 64, 64);
            Thread.SpinWait(5);

            //Copy is finished: after publishing, the mutator may legally enter the fast path at the new address
            Volatile.Write(ref gcCopying, 0);
            Assert.True(HandleOps.TryPublish(handle, source, destination));
            byte* previous = source;
            source = destination;
            destination = previous;
        }
        Volatile.Write(ref stop, true);
        mutator.Join();

        Assert.Equal(0, copyViolations);
        Assert.True(actionCount > 0);
        Assert.Equal((ulong)source, *handle);
    }
}
