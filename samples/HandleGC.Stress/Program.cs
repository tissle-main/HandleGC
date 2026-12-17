using HandleGC;
using HandleGC.LAS;
using HandleGC.UAS;
using HandleGC.LAS.GarbageCollection;
using System.Diagnostics;
using System.Globalization;

//Stress test with self-checking objects (stage 6.2).
//Usage: HandleGC.Stress [--threads N] [--duration SECONDS] [--live-fraction P] [--live-slots N] [--seed N] [--lower-space MIB] [--decommit-delay MS] [--backlog-regions N] [--backlog-ratio R]
//Live slots default to 48000 in total, split between the mutators.
//Measurements (stage 8): HandleGC.Stress --measure alloc-rate|latency|safepoint|memory|overload|chunks|decommit|compare|fragmentation|breakdown|all [--threads N] [--step-seconds S] [--fractions F,..] [--rates MIBS,..] [--batches KIB,..]
GCConfig config = new() { MutatorThreadCount = Environment.ProcessorCount, GCIdleWaitMilliseconds = 0 };
double durationSeconds = double.PositiveInfinity;
int seed = Environment.TickCount;
int liveSlots = 0;
string? measure = null;
(string Backend, string Part, double Fraction)? compareRun = null;
try
{
    for(int index = 0; index < args.Length; index++)
    {
        switch(args[index])
        {
            case "--threads":
                config.MutatorThreadCount = Measurements.Threads = int.Parse(args[++index], CultureInfo.InvariantCulture);
                break;
            case "--duration":
                durationSeconds = double.Parse(args[++index], CultureInfo.InvariantCulture);
                break;
            case "--live-fraction":
                StressTest.LiveFraction = double.Parse(args[++index], CultureInfo.InvariantCulture);
                break;
            case "--live-slots":
                liveSlots = int.Parse(args[++index], CultureInfo.InvariantCulture);
                break;
            case "--decommit-delay":
                config.DecommitDelayMilliseconds = int.Parse(args[++index], CultureInfo.InvariantCulture);
                break;
            case "--backlog-regions":
                config.RetiredBacklogRegionsPerMutator = int.Parse(args[++index], CultureInfo.InvariantCulture);
                Comparison.RetiredBacklogRegionsPerMutator = config.RetiredBacklogRegionsPerMutator;
                break;
            case "--backlog-ratio":
                config.RetiredBacklogLiveRatio = double.Parse(args[++index], CultureInfo.InvariantCulture);
                Comparison.RetiredBacklogLiveRatio = config.RetiredBacklogLiveRatio;
                break;
            case "--lower-space":
                config.LowerSpaceSize = ulong.Parse(args[++index], CultureInfo.InvariantCulture) * 1024 * 1024;
                break;
            case "--measure":
                measure = args[++index];
                break;
            case "--backends":
                Comparison.Backends = args[++index].Split(',');
                break;
            case "--compare-run":
                compareRun = (args[index + 1], args[index + 2], double.Parse(args[index + 3], CultureInfo.InvariantCulture));
                index += 3;
                break;
            case "--variant":
            {
                int[] variant = args[++index].Split(',').Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                Comparison.SkipRead = variant[0] != 0;
                Comparison.DelayFree = variant[1];
                Comparison.SafePointEvery = variant[2];
                break;
            }
            case "--fractions":
                Measurements.Fractions = Comparison.Fractions = args[++index].Split(',').Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                break;
            case "--batches":
                Measurements.Batches = args[++index].Split(',').Select(value => int.Parse(value, CultureInfo.InvariantCulture) * 1024).ToArray();
                break;
            case "--rates":
                Measurements.Rates = args[++index].Split(',').Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                break;
            case "--step-seconds":
                Measurements.StepSeconds = double.Parse(args[++index], CultureInfo.InvariantCulture);
                break;
            case "--seed":
                seed = int.Parse(args[++index], CultureInfo.InvariantCulture);
                break;
            default:
                throw new FormatException($"Unknown argument: {args[index]}");
        }
    }
}
catch(Exception exception) when(exception is FormatException or IndexOutOfRangeException or OverflowException)
{
    Console.Error.WriteLine(exception.Message);
    Console.Error.WriteLine("Usage: HandleGC.Stress [--threads N] [--duration SECONDS] [--live-fraction P] [--live-slots N] [--seed N] [--lower-space MIB] [--decommit-delay MS] [--backlog-regions N] [--backlog-ratio R]");
    Console.Error.WriteLine("       HandleGC.Stress --measure alloc-rate|latency|safepoint|memory|overload|chunks|decommit|compare|fragmentation|breakdown|all [--threads N] [--step-seconds S] [--fractions F,..] [--rates MIBS,..] [--batches KIB,..] [--backends handlegc,dotnet,dotnet-server,malloc,mimalloc]");
    return 1;
}
if(compareRun is var (backend, part, fraction))
{
    return Comparison.RunBackend(backend, part, fraction);
}
if(measure is not null)
{
    return Measurements.Run(measure);
}
StressTest.Seed = seed;
StressTest.LiveSlotsPerThread = liveSlots > 0 ? liveSlots : Math.Max(1000, 48_000 / config.MutatorThreadCount);

using ManualResetEventSlim stopEvent = new(false);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopEvent.Set();
};

Runtime.Init(config);
StressTest.Prepare(config.MutatorThreadCount);
//GC first: mutators that run out of space before it starts have nobody to wait for
Runtime.StartGCThread();
unsafe
{
    UpperAddressSpace.Globals->RunAll(StressTest.Mutator);
}

Console.WriteLine($"Mutators: {config.MutatorThreadCount}, live fraction: {StressTest.LiveFraction}, live slots per mutator: {StressTest.LiveSlotsPerThread}, " +
    $"lower space: {config.LowerSpaceSize / 1024 / 1024} MiB, seed: {seed}, duration: {(double.IsInfinity(durationSeconds) ? "until Ctrl+C" : $"{durationSeconds} s")}");
Stopwatch stopwatch = Stopwatch.StartNew();
while(!stopEvent.Wait(StressTest.Failed ? 0 : 1000) && !StressTest.Failed && stopwatch.Elapsed.TotalSeconds < durationSeconds)
{
    StressTest.PrintStats(stopwatch.Elapsed);
}
if(StressTest.Failed)
{
    //After a failure the heap may be corrupted and the GC thread may never finish its cycle, so shutdown could hang.
    //Threads are background ones, so exiting the process stops them
    Console.WriteLine($"Failed after {stopwatch.Elapsed.TotalSeconds:F1} s");
    return 2;
}

//Final check in a quiet state: every live object is intact and the heap invariants hold
Runtime.StopGCThread();
Runtime.StopMutatorThreads();
StressTest.PrintStats(stopwatch.Elapsed);
long checkedObjects = StressTest.VerifyAll();
Invariants.Check(quiescent: true);
Runtime.Shutdown();
Console.WriteLine($"OK: {checkedObjects:N0} live objects verified, invariants hold. Stopped after {stopwatch.Elapsed.TotalSeconds:F1} s");
return 0;

/// <summary>
/// Mutator loop of the stress test. Each object carries a self-checking content in its data part:
/// [handleIndex: uint][version: uint][payloadLength: int][payload ...][checksum: ulong]
/// </summary>
internal static unsafe class StressTest
{
    private const int FixedSize = sizeof(uint) + sizeof(uint) + sizeof(int) + sizeof(ulong);
    private const int MaxPayload = 1000;

    /// <summary>
    /// Probability that a new object replaces a random object of the live set. Otherwise it is deleted right away
    /// </summary>
    internal static double LiveFraction = 0.5;
    internal static int LiveSlotsPerThread = 10_000;
    internal static int Seed;

    private static ThreadState[] threads = [];
    private static long allocations;
    private static long reads;
    private static long writes;
    private static bool failed;

    [ThreadStatic]
    private static ThreadState? current;

    internal static bool Failed => Volatile.Read(ref failed);

    /// <summary>
    /// State of one mutator: its live set and expected versions, plus the context of the current object access
    /// </summary>
    private sealed class ThreadState(int index, int slots)
    {
        internal readonly int Index = index;
        internal readonly nint[] Handles = new nint[slots];
        internal readonly uint[] Versions = new uint[slots];
        internal readonly Random Random = new(Seed + index);

        //Context of the access through "AcquireObject": function pointers take only the data address
        internal ulong* Handle;
        internal uint ExpectedVersion;
        internal int PayloadLength;
    }

    internal static void Prepare(int threadCount)
    {
        threads = new ThreadState[threadCount];
    }

    internal static void Mutator(HardwareThread* hthread)
    {
        int index = (int)(hthread - UpperAddressSpace.Globals->GetHardwareThread(0));
        ThreadState state = current = threads[index] = new ThreadState(index, LiveSlotsPerThread);
        Random random = state.Random;
        try
        {
            while(!Runtime.MutatorStopRequested && !Failed)
            {
                //Allocate and initialize a new object, then read it back
                int payloadLength = random.Next(0, MaxPayload);
                ulong* handle = hthread->GCNew((uint)(FixedSize + payloadLength), out _);
                state.Handle = handle;
                state.PayloadLength = payloadLength;
                ObjectAccessor.AcquireObject(handle, &Initialize);
                Interlocked.Increment(ref allocations);
                Access(state, handle, 0, &Verify);

                //Read or write a random live object
                int slot = random.Next(LiveSlotsPerThread);
                if(state.Handles[slot] != 0)
                {
                    ulong* old = (ulong*)state.Handles[slot];
                    if(random.NextDouble() < 0.6)
                    {
                        Access(state, old, state.Versions[slot], &Verify);
                        Interlocked.Increment(ref reads);
                    }
                    else
                    {
                        Access(state, old, state.Versions[slot], &Write);
                        state.Versions[slot]++;
                        Interlocked.Increment(ref writes);
                    }
                }

                //Keep the new object (replacing the old one) or delete it right away
                if(random.NextDouble() < LiveFraction)
                {
                    if(state.Handles[slot] != 0)
                    {
                        ObjectAccessor.DeleteObject(hthread, (ulong*)state.Handles[slot]);
                    }
                    state.Handles[slot] = (nint)handle;
                    state.Versions[slot] = 0;
                }
                else
                {
                    ObjectAccessor.DeleteObject(hthread, handle);
                }
                HardwareThread.SafePoint(hthread);
            }
        }
        catch(OutOfMemoryException exception)
        {
            Fail($"mutator {index}: {exception.Message}");
        }
    }

    /// <summary>
    /// Checks every live object of every mutator. Called when no mutator and no GC runs
    /// </summary>
    /// <returns>Count of checked objects</returns>
    internal static long VerifyAll()
    {
        long count = 0;
        foreach(ThreadState state in threads)
        {
            current = state;
            for(int slot = 0; slot < state.Handles.Length; slot++)
            {
                if(state.Handles[slot] != 0)
                {
                    Access(state, (ulong*)state.Handles[slot], state.Versions[slot], &Verify);
                    count++;
                }
            }
        }
        return count;
    }

    private static void Access(ThreadState state, ulong* handle, uint expectedVersion, delegate*<byte*, void> action)
    {
        state.Handle = handle;
        state.ExpectedVersion = expectedVersion;
        ObjectAccessor.AcquireObject(handle, action);
    }

    private static void Initialize(byte* data)
    {
        ThreadState state = current!;
        *(uint*)data = (uint)(state.Handle - UpperAddressSpace.HandleTable);
        *(uint*)(data + 4) = 0;
        *(int*)(data + 8) = state.PayloadLength;
        state.Random.NextBytes(new Span<byte>(data + 12, state.PayloadLength));
        WriteChecksum(data);
    }

    private static void Write(byte* data)
    {
        //Verify first: a write over a stale copy must not hide a lost update
        Verify(data);
        ThreadState state = current!;
        *(uint*)(data + 4) = state.ExpectedVersion + 1;
        int payloadLength = *(int*)(data + 8);
        if(payloadLength > 0)
        {
            data[12 + state.Random.Next(payloadLength)] ^= 0x5A;
        }
        WriteChecksum(data);
    }

    private static void Verify(byte* data)
    {
        ThreadState state = current!;
        uint expectedIndex = (uint)(state.Handle - UpperAddressSpace.HandleTable);
        uint handleIndex = *(uint*)data;
        uint version = *(uint*)(data + 4);
        int payloadLength = *(int*)(data + 8);
        if(handleIndex != expectedIndex || version != state.ExpectedVersion || payloadLength is < 0 or >= MaxPayload)
        {
            Fail(Dump(state, data, $"header mismatch: handle index {handleIndex} (expected {expectedIndex}), " +
                $"version {version} (expected {state.ExpectedVersion}), payload length {payloadLength}"));
        }
        ulong stored = *(ulong*)(data + 12 + payloadLength);
        ulong computed = Checksum(data, payloadLength);
        if(stored != computed)
        {
            Fail(Dump(state, data, $"checksum mismatch: stored 0x{stored:X16}, computed 0x{computed:X16}"));
        }
    }

    private static void WriteChecksum(byte* data)
    {
        int payloadLength = *(int*)(data + 8);
        *(ulong*)(data + 12 + payloadLength) = Checksum(data, payloadLength);
    }

    /// <summary>
    /// FNV-1a over the fixed fields and the payload
    /// </summary>
    private static ulong Checksum(byte* data, int payloadLength)
    {
        ulong hash = 14695981039346656037UL;
        for(int index = 0; index < 12 + payloadLength; index++)
        {
            hash = (hash ^ data[index]) * 1099511628211UL;
        }
        return hash;
    }

    private static string Dump(ThreadState state, byte* data, string problem)
    {
        ulong* handle = state.Handle;
        ulong value = Volatile.Read(ref *handle);
        ObjectHeader* header = (ObjectHeader*)(data - ObjectHeader.Size);
        return $"mutator {state.Index}: {problem}{Environment.NewLine}" +
            $"  handle index: {handle - UpperAddressSpace.HandleTable}, handle: {Invariants.DescribeHandle(value)}{Environment.NewLine}" +
            $"  object address: 0x{(nuint)header:X}, header: {header->ToString()}";
    }

    private static void Fail(string message)
    {
        if(Interlocked.Exchange(ref failed, true))
        {
            return;
        }
        Console.Error.WriteLine($"FAILURE (seed {Seed}): {message}");
        Console.Error.Flush();
        Environment.Exit(3);
    }

    internal static void PrintStats(TimeSpan elapsed)
    {
        Globals* globals = UpperAddressSpace.Globals;
        Console.WriteLine(
            $"[{elapsed.TotalSeconds,6:F0} s] allocations: {Interlocked.Read(ref allocations),13:N0}, reads: {Interlocked.Read(ref reads),12:N0}, " +
            $"writes: {Interlocked.Read(ref writes),12:N0}, GC cycles: {GCThread.CompletedCycles,8:N0}, " +
            $"global heap: {Volatile.Read(ref globals->globalHeapSize) / 1024,7:N0} KiB, " +
            $"allocation heap: {Volatile.Read(ref globals->allocationHeapSize) / 1024,7:N0} KiB");
    }
}
