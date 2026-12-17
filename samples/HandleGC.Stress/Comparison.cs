using HandleGC;
using HandleGC.LAS;
using HandleGC.UAS;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// Comparison with other memory managers on the same workload: <c>HandleGC.Stress --measure compare [--backends ...]</c>
/// </summary>
/// <remarks>
/// <para>
/// Workload of every iteration: allocate an object of 16..240 data bytes and write its size into it, read a random live
/// object (and check the value), then keep the new object with probability "live fraction" in place of a random live one
/// (deleting the old one) or delete it at once. The live set (500 000 objects of all threads) is filled first.
/// "Delete" is a no-op for the .NET GC: the object just becomes unreachable.
/// </para>
/// <para>
/// Every backend runs in its own process, so the process memory of one does not count for another.
/// Allocated bytes are counted as data plus 16 bytes for every backend (the HandleGC object header), so MiB/s are comparable.
/// Real overheads differ: HandleGC 16 B header + 8 B handle; .NET 24 B array header; malloc and mimalloc their size classes.
/// </para>
/// </remarks>
internal static unsafe partial class Comparison
{
    #region Static
    internal static string[] Backends = ["handlegc", "dotnet", "dotnet-server", "malloc", "mimalloc"];
    internal static double[] Fractions = [0.01, 0.1, 0.3];

    /// <summary>
    /// <see cref="GCConfig.RetiredBacklogRegionsPerMutator"/> and <see cref="GCConfig.RetiredBacklogLiveRatio"/> of the HandleGC backend;
    /// null = the default
    /// </summary>
    internal static int? RetiredBacklogRegionsPerMutator;
    internal static double? RetiredBacklogLiveRatio;

    /// <summary>
    /// Variant of the workload, for the breakdown (<see cref="RunBreakdown"/>): skip the read of a random live object
    /// </summary>
    internal static bool SkipRead;

    /// <summary>
    /// Variant of the workload: an object that is not kept is deleted this many iterations later instead of at once (0 = at once)
    /// </summary>
    internal static int DelayFree;

    /// <summary>
    /// Variant of the workload: a safepoint every this many iterations instead of every iteration
    /// </summary>
    internal static int SafePointEvery = 1;

    private const int MinPayload = 16;
    private const int MaxPayload = 240;
    private const uint CountedHeader = 16;
    private const double AverageObject = (MinPayload + MaxPayload) / 2.0 + CountedHeader;
    private const int LiveObjects = 500_000;
    private const double MiB = 1024 * 1024;

    /// <summary>Total rate of the latency measurement: every backend keeps up with it</summary>
    private const double LatencyRateMiB = 256;

    /// <summary>Memory measurement: the live set shrinks to 1/10 after the burst, then the threads allocate slowly</summary>
    private const int ShrinkDivisor = 10;
    private const double CalmRateMiB = 64;
    private const double MemoryFraction = 0.1;

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct Counter
    {
        [FieldOffset(0)] internal long Bytes;
        [FieldOffset(8)] internal long MaxTicks;
    }

    //Workload state, read by the threads
    private static bool stop;
    private static double fraction;
    private static double targetBytesPerSecondPerThread;
    private static int liveSlotsTarget;
    private static int readyThreads;
    private static bool timing;
    private static Counter[] counters = [];
    private static LatencyHistogram[] histograms = [];
    private static string? failure;

    #region Parent
    /// <summary>
    /// Runs every backend in a child process and prints the tables
    /// </summary>
    internal static void Run()
    {
        int threads = Measurements.Threads;
        double step = Measurements.StepSeconds;
        Console.WriteLine();
        Console.WriteLine($"### Comparison ({threads} threads, step {step} s; backends: {string.Join(", ", Backends.Select(Describe))})");

        Console.WriteLine();
        Console.WriteLine($"Allocation rate without a limit, MiB/s (warm-up {step} s, then {step} s):");
        Console.WriteLine();
        Console.WriteLine("| Backend | " + string.Join(" | ", Fractions.Select(f => f.ToString("P0", CultureInfo.InvariantCulture))) + " |");
        Console.WriteLine("|---|" + string.Concat(Fractions.Select(_ => "---:|")));
        foreach(string backend in Backends)
        {
            Console.WriteLine($"| {backend} | " + string.Join(" | ", Fractions.Select(f => RunChild(backend, "throughput", f))) + " |");
        }

        Console.WriteLine();
        Console.WriteLine($"Latency of one iteration (allocate, read, delete) at {LatencyRateMiB} MiB/s, live fraction 10 %, {step * 2} s " +
            "(percentiles are upper bounds of power-of-two buckets):");
        Console.WriteLine();
        Console.WriteLine("| Backend | Achieved, MiB/s | p50 | p99 | p99.9 | p99.99 | max |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|");
        foreach(string backend in Backends)
        {
            Console.WriteLine($"| {backend} | {RunChild(backend, "latency", 0.1)} |");
        }

        Console.WriteLine();
        Console.WriteLine($"Memory: burst without a limit for {step * 2} s (live fraction {MemoryFraction:P0}, ~{LiveObjects * AverageObject / MiB:N0} MiB live), " +
            $"then 9 of 10 live objects are deleted at random and the threads run at {CalmRateMiB} MiB/s for {step * 4} s:");
        Console.WriteLine();
        Console.WriteLine("| Backend | Burst, MiB/s | Private after burst, MiB | Live after shrink, MiB | Private in calm, median of the 2nd half, MiB | " +
            "Private in calm, max, MiB | Working set at the end, MiB |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|");
        foreach(string backend in Backends)
        {
            Console.WriteLine($"| {backend} | {RunChild(backend, "memory", MemoryFraction)} |");
        }

        RunFragmentation();
    }

    private static string Describe(string backend)
    {
        return backend switch
        {
            "dotnet" => "dotnet (workstation concurrent GC)",
            "dotnet-server" => "dotnet-server (server GC)",
            "malloc" => "malloc (NativeMemory, the C runtime heap)",
            "mimalloc" => $"mimalloc ({MimallocBackend.Version()})",
            _ => backend
        };
    }

    /// <summary>
    /// Runs one measurement in a child process
    /// </summary>
    /// <returns>Cells of the result row</returns>
    private static string RunChild(string backend, string part, double liveFraction)
    {
        ProcessStartInfo start = new()
        {
            FileName = Environment.ProcessPath!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        //Started as "dotnet HandleGC.Stress.dll": the dll is the first argument
        if(Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        }
        foreach(string argument in new[] { "--threads", Measurements.Threads.ToString(CultureInfo.InvariantCulture),
            "--step-seconds", Measurements.StepSeconds.ToString(CultureInfo.InvariantCulture),
            "--compare-run", backend, part, liveFraction.ToString(CultureInfo.InvariantCulture) })
        {
            start.ArgumentList.Add(argument);
        }
        if(RetiredBacklogRegionsPerMutator is int backlogRegions)
        {
            start.ArgumentList.Add("--backlog-regions");
            start.ArgumentList.Add(backlogRegions.ToString(CultureInfo.InvariantCulture));
        }
        if(RetiredBacklogLiveRatio is double backlogRatio)
        {
            start.ArgumentList.Add("--backlog-ratio");
            start.ArgumentList.Add(backlogRatio.ToString(CultureInfo.InvariantCulture));
        }
        if(SkipRead || DelayFree != 0 || SafePointEvery != 1)
        {
            start.ArgumentList.Add("--variant");
            start.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"{(SkipRead ? 1 : 0)},{DelayFree},{SafePointEvery}"));
        }
        start.Environment["DOTNET_gcServer"] = backend == "dotnet-server" ? "1" : "0";

        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        string? result = output.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.StartsWith("RESULT|", StringComparison.Ordinal));
        if(process.ExitCode != 0 || result is null)
        {
            string message = (error.Result + output).Trim().Split('\n')[0].Trim();
            return $"failed: {message}";
        }
        return result["RESULT|".Length..].Replace("|", " | ");
    }
    #endregion

    #region Child
    /// <summary>
    /// Runs one measurement of one backend in this process and prints <c>RESULT|cell|cell...</c>
    /// </summary>
    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint milliseconds);

    internal static int RunBackend(string backend, string part, double liveFraction)
    {
        if(backend.StartsWith("dotnet", StringComparison.Ordinal) && GCSettings.IsServerGC != (backend == "dotnet-server"))
        {
            throw new InvalidOperationException($"Server GC is {GCSettings.IsServerGC} for {backend}");
        }

        //Paced threads sleep 1 ms between bursts. With the default timer of Windows it is a tick of ~15.6 ms, unless another
        //program (often a browser) has raised the resolution: the latency then depended on what else was running
        if(OperatingSystem.IsWindows())
        {
            TimeBeginPeriod(1);
        }
        string result = backend switch
        {
            "handlegc" => Measure<HandleGCBackend, nint>(part, liveFraction),
            "dotnet" or "dotnet-server" => Measure<DotNetBackend, byte[]>(part, liveFraction),
            "malloc" => Measure<MallocBackend, nint>(part, liveFraction),
            "mimalloc" => Measure<MimallocBackend, nint>(part, liveFraction),
            _ => throw new FormatException($"Unknown backend: {backend}")
        };
        Console.WriteLine("RESULT|" + result);
        return 0;
    }

    private static string Measure<B, TRef>(string part, double liveFraction) where B : struct, IBackend<TRef>
    {
        if(part == "fragmentation")
        {
            return MeasureFragmentation<B, TRef>();
        }
        int threads = Measurements.Threads;
        double step = Measurements.StepSeconds;
        Volatile.Write(ref stop, false);
        fraction = liveFraction;
        liveSlotsTarget = LiveObjects / threads;
        readyThreads = 0;
        timing = part == "latency";
        counters = new Counter[threads];
        histograms = Enumerable.Range(0, threads).Select(_ => new LatencyHistogram()).ToArray();
        Volatile.Write(ref targetBytesPerSecondPerThread, part == "latency" ? LatencyRateMiB * MiB / threads : 0);

        B.Start(threads);
        B.Run(threads, Body<B, TRef>);
        while(Volatile.Read(ref readyThreads) < threads && Volatile.Read(ref failure) is null)
        {
            Thread.Sleep(10);
        }
        string result;
        switch(part)
        {
            case "throughput":
            {
                Thread.Sleep(TimeSpan.FromSeconds(step));
                (double rate, _) = MeasureRate(step);
                result = rate.ToString("N0", CultureInfo.InvariantCulture);
                break;
            }
            case "breakdown":
            {
                Thread.Sleep(TimeSpan.FromSeconds(step));
                result = MeasureBreakdown(threads, step);
                break;
            }
            case "latency":
            {
                Thread.Sleep(TimeSpan.FromSeconds(step));
                foreach(LatencyHistogram histogram in histograms)
                {
                    histogram.Clear();
                }
                for(int index = 0; index < threads; index++)
                {
                    Volatile.Write(ref counters[index].MaxTicks, 0);
                }
                (double rate, _) = MeasureRate(step * 2);
                LatencyHistogram all = new();
                foreach(LatencyHistogram histogram in histograms)
                {
                    all.Add(histogram);
                }
                long max = counters.Max(counter => Volatile.Read(ref counter.MaxTicks));
                result = string.Join("|", rate.ToString("N0", CultureInfo.InvariantCulture),
                    Ns(all.GetPercentileUpperBound(50)), Ns(all.GetPercentileUpperBound(99)), Ns(all.GetPercentileUpperBound(99.9)),
                    Ns(all.GetPercentileUpperBound(99.99)), Ns(GCStatistics.TicksToNanoseconds(max)));
                break;
            }
            case "memory":
            {
                (double burst, _) = MeasureRate(step * 2);
                long privateBurst = PrivateMemory();
                int shrunk = LiveObjects / threads / ShrinkDivisor;
                Volatile.Write(ref liveSlotsTarget, shrunk);
                Volatile.Write(ref targetBytesPerSecondPerThread, CalmRateMiB * MiB / threads);

                //One sample a second: a single sample at the end depends on where the last GC cycle happened to be
                List<long> samples = [];
                int seconds = Math.Max(2, (int)Math.Round(step * 4));
                for(int second = 0; second < seconds; second++)
                {
                    Thread.Sleep(1000);
                    samples.Add(PrivateMemory());
                }
                long[] settled = samples.Skip(seconds / 2).Order().ToArray();
                using Process process = Process.GetCurrentProcess();
                result = string.Join("|", burst.ToString("N0", CultureInfo.InvariantCulture), (privateBurst / MiB).ToString("N0", CultureInfo.InvariantCulture),
                    (shrunk * threads * AverageObject / MiB).ToString("N1", CultureInfo.InvariantCulture),
                    (settled[settled.Length / 2] / MiB).ToString("N0", CultureInfo.InvariantCulture),
                    (samples.Max() / MiB).ToString("N0", CultureInfo.InvariantCulture),
                    (process.WorkingSet64 / MiB).ToString("N0", CultureInfo.InvariantCulture));
                break;
            }
            default:
                throw new FormatException($"Unknown part: {part}");
        }
        Volatile.Write(ref stop, true);
        B.Stop();
        string? error = Volatile.Read(ref failure);
        if(error is not null)
        {
            throw new InvalidOperationException(error);
        }
        return result;
    }

    private static (double MiBPerSecond, double Seconds) MeasureRate(double seconds)
    {
        long startBytes = TotalBytes();
        long start = Stopwatch.GetTimestamp();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        return ((TotalBytes() - startBytes) / MiB / elapsed, elapsed);
    }

    private static long TotalBytes()
    {
        long total = 0;
        for(int index = 0; index < counters.Length; index++)
        {
            total += Volatile.Read(ref counters[index].Bytes);
        }
        return total;
    }

    private static long PrivateMemory()
    {
        using Process process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    private static string Ns(double nanoseconds)
    {
        return nanoseconds switch
        {
            >= 1e6 => (nanoseconds / 1e6).ToString("N1", CultureInfo.InvariantCulture) + " ms",
            >= 1e3 => (nanoseconds / 1e3).ToString("N1", CultureInfo.InvariantCulture) + " µs",
            _ => nanoseconds.ToString("N0", CultureInfo.InvariantCulture) + " ns"
        };
    }

    /// <summary>
    /// Workload of one thread
    /// </summary>
    private static void Body<B, TRef>(int thread) where B : struct, IBackend<TRef>
    {
        try
        {
            Loop<B, TRef>(thread);
        }
        catch(Exception exception)
        {
            Interlocked.CompareExchange(ref failure, $"{exception.GetType().Name}: {exception.Message}", null);
        }
    }

    private static void Loop<B, TRef>(int thread) where B : struct, IBackend<TRef>
    {
        Random random = new(1000 + thread);
        int count = Volatile.Read(ref liveSlotsTarget);
        TRef[] slots = new TRef[count];
        for(int slot = 0; slot < count; slot++)
        {
            slots[slot] = B.New(thread, (uint)random.Next(MinPayload, MaxPayload + 1));
            B.SafePoint(thread);
        }
        Interlocked.Increment(ref readyThreads);

        ref Counter counter = ref counters[thread];
        LatencyHistogram histogram = histograms[thread];
        bool measureTime = timing;
        bool skipRead = SkipRead;
        int safePointEvery = SafePointEvery;
        int sinceSafePoint = 0;
        TRef[] delayed = new TRef[DelayFree];
        int delayedCount = 0;
        int delayedNext = 0;
        double credit = 0;
        long last = Stopwatch.GetTimestamp();
        while(!Volatile.Read(ref stop))
        {
            int target = Volatile.Read(ref liveSlotsTarget);
            if(target < count)
            {
                for(int slot = target; slot < count; slot++)
                {
                    B.Delete(thread, slots[slot]);
                    slots[slot] = default!;
                }
                count = target;
            }

            //Pacing: a token bucket of at most 20 ms of the target rate (as in the other measurements)
            double rate = Volatile.Read(ref targetBytesPerSecondPerThread);
            if(rate > 0)
            {
                while(true)
                {
                    long now = Stopwatch.GetTimestamp();
                    credit = Math.Min(credit + (now - last) * rate / Stopwatch.Frequency, rate / 50);
                    last = now;
                    if(credit >= 0 || Volatile.Read(ref stop))
                    {
                        break;
                    }
                    if(-credit / rate > 0.002)
                    {
                        B.Idle(thread, true);
                        Thread.Sleep(1);
                        B.Idle(thread, false);
                    }
                    else
                    {
                        B.SafePoint(thread);
                        Thread.SpinWait(20);
                    }
                }
            }

            uint payload = (uint)random.Next(MinPayload, MaxPayload + 1);
            long start = measureTime ? Stopwatch.GetTimestamp() : 0;
            TRef created = B.New(thread, payload);
            if(!skipRead)
            {
                uint value = B.Read(slots[random.Next(count)]);
                if(value < MinPayload || value > MaxPayload)
                {
                    throw new InvalidOperationException($"Object holds {value} instead of its size");
                }
            }
            int replaced = random.Next(count);
            if(random.NextDouble() < fraction)
            {
                B.Delete(thread, slots[replaced]);
                slots[replaced] = created;
            }
            else if(delayed.Length == 0)
            {
                B.Delete(thread, created);
            }
            else
            {
                if(delayedCount == delayed.Length)
                {
                    B.Delete(thread, delayed[delayedNext]);
                }
                else
                {
                    delayedCount++;
                }
                delayed[delayedNext] = created;
                delayedNext = delayedNext + 1 == delayed.Length ? 0 : delayedNext + 1;
            }
            if(measureTime)
            {
                long ticks = Stopwatch.GetTimestamp() - start;
                histogram.Add(ticks);
                if(ticks > counter.MaxTicks)
                {
                    Volatile.Write(ref counter.MaxTicks, ticks);
                }
            }
            if(++sinceSafePoint >= safePointEvery)
            {
                B.SafePoint(thread);
                sinceSafePoint = 0;
            }
            uint bytes = payload + CountedHeader;
            Volatile.Write(ref counter.Bytes, counter.Bytes + bytes);
            if(rate > 0)
            {
                credit -= bytes;
            }
        }
    }
    #endregion
    #endregion

    #region Backends
    /// <summary>
    /// Memory manager under comparison. Static abstract members: the workload is compiled for every backend without virtual calls
    /// </summary>
    /// <typeparam name="TRef">Reference to an object</typeparam>
    private interface IBackend<TRef>
    {
        static abstract void Start(int threads);

        /// <summary>Starts the threads and returns</summary>
        static abstract void Run(int threads, Action<int> body);

        /// <summary>Joins the threads after <see cref="stop"/> is set and frees everything</summary>
        static abstract void Stop();

        /// <summary>Allocates an object of <paramref name="payload"/> data bytes and writes the size into its first word</summary>
        static abstract TRef New(int thread, uint payload);
        static abstract uint Read(TRef reference);
        static abstract void Delete(int thread, TRef reference);
        static abstract void SafePoint(int thread);

        /// <summary>The thread is about to sleep (true) or has woken up (false)</summary>
        static abstract void Idle(int thread, bool idle);
    }

    /// <summary>
    /// Plain threads for the backends without a runtime of their own
    /// </summary>
    private static class PlainThreads
    {
        private static readonly List<Thread> threads = [];

        internal static void Run(int count, Action<int> body)
        {
            for(int index = 0; index < count; index++)
            {
                int thread = index;
                Thread started = new(() => body(thread)) { IsBackground = true };
                threads.Add(started);
                started.Start();
            }
        }

        internal static void Join()
        {
            foreach(Thread thread in threads)
            {
                thread.Join();
            }
            threads.Clear();
        }
    }

    private struct HandleGCBackend : IBackend<nint>
    {
        private static nint[] hardwareThreads = [];

        public static void Start(int threads)
        {
            GCConfig config = new() { MutatorThreadCount = threads, LowerSpaceSize = 1024UL * 1024 * 1024 };
            config.RetiredBacklogRegionsPerMutator = RetiredBacklogRegionsPerMutator ?? config.RetiredBacklogRegionsPerMutator;
            config.RetiredBacklogLiveRatio = RetiredBacklogLiveRatio ?? config.RetiredBacklogLiveRatio;
            Runtime.Init(config);
            hardwareThreads = Enumerable.Range(0, threads).Select(index => (nint)UpperAddressSpace.Globals->GetHardwareThread(index)).ToArray();
            Runtime.StartGCThread();
        }

        public static void Run(int threads, Action<int> body)
        {
            UpperAddressSpace.Globals->RunAll(hthread => body((int)(hthread - UpperAddressSpace.Globals->GetHardwareThread(0))));
        }

        public static void Stop()
        {
            Runtime.StopMutatorThreads();
            Runtime.Shutdown();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nint New(int thread, uint payload)
        {
            ulong* handle = ((HardwareThread*)hardwareThreads[thread])->GCNew(payload, out bool success);
            if(!success)
            {
                throw new OutOfMemoryException("No handles left");
            }
            using(ObjectAccess access = ObjectAccessor.Begin(handle))
            {
                *(uint*)access.Data = payload;
            }
            return (nint)handle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read(nint reference)
        {
            using ObjectAccess access = ObjectAccessor.Begin((ulong*)reference);
            return *(uint*)access.Data;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Delete(int thread, nint reference)
        {
            ObjectAccessor.DeleteObject((HardwareThread*)hardwareThreads[thread], (ulong*)reference);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SafePoint(int thread)
        {
            HardwareThread.SafePoint((HardwareThread*)hardwareThreads[thread]);
        }

        public static void Idle(int thread, bool idle)
        {
            if(idle)
            {
                HardwareThread.Park((HardwareThread*)hardwareThreads[thread]);
            }
            else
            {
                HardwareThread.Unpark((HardwareThread*)hardwareThreads[thread]);
            }
        }
    }

    private struct DotNetBackend : IBackend<byte[]>
    {
        public static void Start(int threads)
        {
        }

        public static void Run(int threads, Action<int> body)
        {
            PlainThreads.Run(threads, body);
        }

        public static void Stop()
        {
            PlainThreads.Join();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte[] New(int thread, uint payload)
        {
            byte[] array = new byte[payload];
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetArrayDataReference(array), payload);
            return array;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read(byte[] reference)
        {
            return Unsafe.ReadUnaligned<uint>(ref MemoryMarshal.GetArrayDataReference(reference));
        }

        public static void Delete(int thread, byte[] reference)
        {
        }

        public static void SafePoint(int thread)
        {
        }

        public static void Idle(int thread, bool idle)
        {
        }
    }

    private struct MallocBackend : IBackend<nint>
    {
        public static void Start(int threads)
        {
        }

        public static void Run(int threads, Action<int> body)
        {
            PlainThreads.Run(threads, body);
        }

        public static void Stop()
        {
            PlainThreads.Join();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nint New(int thread, uint payload)
        {
            void* memory = NativeMemory.Alloc(payload);
            *(uint*)memory = payload;
            return (nint)memory;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read(nint reference)
        {
            return *(uint*)reference;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Delete(int thread, nint reference)
        {
            NativeMemory.Free((void*)reference);
        }

        public static void SafePoint(int thread)
        {
        }

        public static void Idle(int thread, bool idle)
        {
        }
    }

    private partial struct MimallocBackend : IBackend<nint>
    {
        private const string Library = "mimalloc";

        [LibraryImport(Library, EntryPoint = "mi_malloc")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        [SuppressGCTransition]
        private static partial void* Malloc(nuint size);

        [LibraryImport(Library, EntryPoint = "mi_free")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        [SuppressGCTransition]
        private static partial void Free(void* pointer);

        [LibraryImport(Library, EntryPoint = "mi_version")]
        private static partial int MiVersion();

        static MimallocBackend()
        {
            NativeLibrary.SetDllImportResolver(typeof(MimallocBackend).Assembly, (name, _, _) =>
                name == Library ? NativeLibrary.Load(FindLibrary()) : 0);
        }

        /// <summary>
        /// mimalloc.dll built by <c>bench/mimalloc/build.ps1</c>: searched upwards from the application folder
        /// </summary>
        private static string FindLibrary()
        {
            for(DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                string path = Path.Combine(directory.FullName, "bench", "mimalloc", "bin", "mimalloc.dll");
                if(File.Exists(path))
                {
                    return path;
                }
            }
            throw new DllNotFoundException("mimalloc.dll not found: run bench/mimalloc/build.ps1");
        }

        internal static string Version()
        {
            try
            {
                //v1/v2: 100 * major + 10 * minor + patch; v3: 10000 * major + 100 * minor + patch
                int version = MiVersion();
                return version >= 1000 ? $"v{version / 10000}.{version / 100 % 100}.{version % 100}" : $"v{version / 100}.{version / 10 % 10}.{version % 10}";
            }
            catch(DllNotFoundException)
            {
                return "not built";
            }
        }

        public static void Start(int threads)
        {
        }

        public static void Run(int threads, Action<int> body)
        {
            PlainThreads.Run(threads, body);
        }

        public static void Stop()
        {
            PlainThreads.Join();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nint New(int thread, uint payload)
        {
            void* memory = Malloc(payload);
            if(memory is null)
            {
                throw new OutOfMemoryException("mi_malloc failed");
            }
            *(uint*)memory = payload;
            return (nint)memory;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Read(nint reference)
        {
            return *(uint*)reference;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Delete(int thread, nint reference)
        {
            Free((void*)reference);
        }

        public static void SafePoint(int thread)
        {
        }

        public static void Idle(int thread, bool idle)
        {
        }
    }
    #endregion
}
