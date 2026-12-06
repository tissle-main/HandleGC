using HandleGC;
using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.LAS.GarbageCollection;
using System.Diagnostics;

//Usage: HandleGC.Stress [--threads N] [--duration SECONDS] [--live OBJECTS]
//Without --duration runs until Ctrl+C
GCConfig config = new();
double durationSeconds = double.PositiveInfinity;
for(int index = 0; index < args.Length; index++)
{
    switch(args[index])
    {
        case "--threads":
            config.MutatorThreadCount = int.Parse(args[++index]);
            break;
        case "--duration":
            durationSeconds = double.Parse(args[++index]);
            break;
        case "--live":
            StressLoops.LiveObjectsPerThread = int.Parse(args[++index]);
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[index]}");
            Console.Error.WriteLine("Usage: HandleGC.Stress [--threads N] [--duration SECONDS] [--live OBJECTS]");
            return 1;
    }
}

using ManualResetEventSlim stopEvent = new(false);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopEvent.Set();
};

Runtime.Init(config);
unsafe
{
    UpperAddressSpace.Globals->RunAll(StressLoops.Mutator);
}
Runtime.StartGCThread();

Console.WriteLine($"Mutators: {config.MutatorThreadCount}, live objects per mutator: {StressLoops.LiveObjectsPerThread}, " +
    $"duration: {(double.IsInfinity(durationSeconds) ? "until Ctrl+C" : $"{durationSeconds} s")}");
Stopwatch stopwatch = Stopwatch.StartNew();
while(!stopEvent.Wait(StressLoops.Failed ? 0 : 1000) && !StressLoops.Failed && stopwatch.Elapsed.TotalSeconds < durationSeconds)
{
    StressLoops.PrintStats(stopwatch.Elapsed);
}

StressLoops.PrintStats(stopwatch.Elapsed);
if(StressLoops.Failed)
{
    //After a failure the heap may be corrupted and the GC thread may never finish its cycle, so shutdown could hang.
    //Threads are background ones, so exiting the process stops them
    Console.WriteLine($"Failed after {stopwatch.Elapsed.TotalSeconds:F1} s");
    return 2;
}
Runtime.Shutdown();
Console.WriteLine($"Stopped after {stopwatch.Elapsed.TotalSeconds:F1} s");
return 0;

/// <summary>
/// Thread loops of the stress test
/// </summary>
internal static unsafe class StressLoops
{
    private static long allocationCount;
    private static bool failed;

    /// <summary>
    /// Each mutator keeps this many objects alive: a new object replaces (deletes) a random old one
    /// </summary>
    internal static int LiveObjectsPerThread = 10_000;

    /// <summary>
    /// True if any mutator failed (for example, ran out of memory)
    /// </summary>
    internal static bool Failed => Volatile.Read(ref failed);

    /// <summary>
    /// Allocates objects of random size, accesses them and replaces random old objects, keeping the live set bounded
    /// </summary>
    internal static void Mutator(HardwareThread* hthread)
    {
        nint[] live = new nint[LiveObjectsPerThread];
        Random random = new();
        try
        {
            while(!Runtime.MutatorStopRequested)
            {
                ulong* handle = hthread->GCNew((uint)random.Next(0, 1024), out bool success);
                Interlocked.Increment(ref allocationCount);
                if(random.NextDouble() > 0.5)
                {
                    ObjectAccessor.AcquireObject(handle, &ObjectAction);
                }

                int slot = random.Next(live.Length);
                if(live[slot] != 0)
                {
                    ObjectAccessor.AcquireObject((ulong*)live[slot], &ObjectAction);
                    ObjectAccessor.DeleteObject((ulong*)live[slot]);
                }
                live[slot] = (nint)handle;
                HardwareThread.SafePoint(hthread);
            }
        }
        catch(OutOfMemoryException exception)
        {
            //Runtime parks the thread after the loop exits, so the GC does not wait for it
            Console.WriteLine($"{Thread.CurrentThread.Name}: {exception.Message}");
            Volatile.Write(ref failed, true);
        }

        static void ObjectAction(byte* obj)
        {

        }
    }

    internal static void PrintStats(TimeSpan elapsed)
    {
        Globals* globals = UpperAddressSpace.Globals;
        Console.WriteLine(
            $"[{elapsed.TotalSeconds,6:F1} s] allocations: {Interlocked.Read(ref allocationCount),12:N0}, " +
            $"GC cycles: {GCThread.CompletedCycles,7:N0}, global heap collections: {GCThread.GlobalHeapCollections,6:N0}, " +
            $"global heap: {Volatile.Read(ref globals->globalHeapSize) / 1024,8:N0} KiB, " +
            $"allocation heap: {Volatile.Read(ref globals->allocationHeapSize) / 1024,8:N0} KiB, " +
            $"free: {LowerAddressSpace.FreeSpace / 1024,8:N0} KiB");
    }
}
