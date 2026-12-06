using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;

namespace HandleGC;

/// <summary>
/// Entry point of the runtime: initializes address spaces, owns managed threads and frees everything on shutdown
/// </summary>
/// <remarks>
/// <see cref="Init"/> and <see cref="Shutdown"/> are not thread-safe and must be called from one controlling thread
/// </remarks>
internal static unsafe class Runtime
{
    private static readonly List<Thread> mutatorThreads = [];
    private static Thread? gcThread;
    private static bool mutatorStopRequested;
    private static bool gcStopRequested;

    internal static GCConfig? Config { get; private set; }
    internal static bool IsInitialized => Config is not null;

    /// <summary>
    /// Mutator loops must exit when this becomes true
    /// </summary>
    internal static bool MutatorStopRequested => Volatile.Read(ref mutatorStopRequested);

    /// <summary>
    /// GC loop must exit when this becomes true
    /// </summary>
    internal static bool GCStopRequested => Volatile.Read(ref gcStopRequested);

    /// <summary>
    /// Initializes lower and upper address spaces, globals and hardware threads. Starts no threads
    /// </summary>
    /// <param name="config">Runtime configuration. Must not be changed until <see cref="Shutdown"/></param>
    /// <exception cref="InvalidOperationException">Throws if runtime is already initialized</exception>
    internal static void Init(GCConfig config)
    {
        if(IsInitialized)
        {
            throw new InvalidOperationException("Runtime is already initialized");
        }
        config.Validate();

        Volatile.Write(ref mutatorStopRequested, false);
        Volatile.Write(ref gcStopRequested, false);
        GarbageCollector.Reset();
        GCThread.Reset();
        GCStatistics.Reset();
        //Config is visible during initialization: hardware threads take their regions through the allocator
        Config = config;
        try
        {
            AllocationHeap.Init(config);
            GarbageCollector.Init(config);
            LowerAddressSpace.Init(config);
            UpperAddressSpace.Init(config);
        }
        catch
        {
            UpperAddressSpace.Release();
            LowerAddressSpace.Release();
            Config = null;
            throw;
        }
    }

    /// <summary>
    /// Starts a managed thread that executes the mutator loop for the hardware thread
    /// </summary>
    /// <param name="hthread">Hardware thread state</param>
    /// <param name="body">Mutator loop. Must exit when <see cref="MutatorStopRequested"/> becomes true</param>
    internal static void StartMutatorThread(HardwareThread* hthread, MutatorBody body)
    {
        EnsureInitialized();
        Thread thread = new(() =>
        {
            //Thread is parked from initialization until it runs, and parks again when the loop exits for any reason,
            //so the GC never waits for a thread that is not running
            HardwareThread.Unpark(hthread);
            try
            {
                body(hthread);
            }
            finally
            {
                HardwareThread.Park(hthread);
            }
        })
        {
            IsBackground = true,
            Name = $"HandleGC mutator {mutatorThreads.Count}"
        };
        mutatorThreads.Add(thread);
        thread.Start();
    }

    /// <summary>
    /// Starts the single GC thread (<see cref="GCThread"/>)
    /// </summary>
    /// <remarks>
    /// Start it before the mutators: without a running GC thread a mutator that runs out of space does not wait
    /// for a collection and gets <see cref="OutOfMemoryException"/>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Throws if GC thread is already started</exception>
    internal static void StartGCThread()
    {
        EnsureInitialized();
        if(gcThread is not null)
        {
            //Main invariant: there is always only one GC thread
            throw new InvalidOperationException("GC thread is already started");
        }
        gcThread = new Thread(GCThread.Run)
        {
            IsBackground = true,
            Name = "HandleGC GC"
        };
        GCThread.MarkStarted();
        gcThread.Start();
    }

    /// <summary>
    /// Stops all threads and frees memory of both address spaces. Does nothing if runtime is not initialized
    /// </summary>
    internal static void Shutdown()
    {
        if(!IsInitialized)
        {
            return;
        }

        //GC is stopped first, so it never works on the heap while mutators exit.
        //It does not depend on mutators to finish: exited mutator threads are parked
        StopGCThread();

        StopMutatorThreads();

        UpperAddressSpace.Release();
        LowerAddressSpace.Release();
        GarbageCollector.Reset();
        Config = null;
    }

    /// <summary>
    /// Stops the GC thread and waits for it. Mutators keep running; a mutator waiting for a GC cycle
    /// (backpressure) stops waiting, because the GC thread is not running anymore
    /// </summary>
    internal static void StopGCThread()
    {
        Volatile.Write(ref gcStopRequested, true);
        //Wake the GC thread if it sleeps between cycles: otherwise it notices the request only after the idle timeout
        GCThread.RequestCycle();
        gcThread?.Join();
        gcThread = null;
    }

    /// <summary>
    /// Stops the mutator threads and waits for them. Memory stays available, so the heap can be inspected
    /// </summary>
    internal static void StopMutatorThreads()
    {
        Volatile.Write(ref mutatorStopRequested, true);
        foreach(Thread thread in mutatorThreads)
        {
            thread.Join();
        }
        mutatorThreads.Clear();
    }

    private static void EnsureInitialized()
    {
        if(!IsInitialized)
        {
            throw new InvalidOperationException("Runtime is not initialized");
        }
    }
}
