using HandleGC;
using HandleGC.LAS;
using HandleGC.LAS.Allocations;
using HandleGC.LAS.GarbageCollection;
using HandleGC.UAS;
using HandleGC.UAS.Handles;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

/// <summary>
/// Long measurement runs (stage 8): <c>HandleGC.Stress --measure alloc-rate|latency|safepoint|memory|all</c>.
/// Every mode prints Markdown tables for <c>docs/results</c>
/// </summary>
/// <remarks>
/// Workload: mutators allocate objects of 16..240 data bytes (144 bytes on average with the header), write them,
/// and keep each new object with probability "live fraction" in a fixed set of live slots (replacing an older one),
/// otherwise delete it at once. The live set is filled before the measurement, so the share of allocated bytes that
/// survives its allocation region is close to the live fraction. Every mutator iteration ends with a safe point
/// </remarks>
internal static unsafe class Measurements
{
    private const int MinPayload = 16;
    private const int MaxPayload = 240;
    private const double MiB = 1024 * 1024;

    /// <summary>
    /// Live set of all mutators together: about 70 MiB, well above the L3 cache. The handle table holds 2M handles
    /// </summary>
    private const int LiveObjects = 500_000;

    //Workload parameters, read by the mutators
    private static double liveFraction;
    private static int liveSlotsPerThread;
    private static int readerCount;
    private static bool readersChurn;
    private static double targetBytesPerSecondPerThread;

    private static int measurementEpoch;
    private static string? outOfMemory;

    /// <summary>
    /// Total allocation rate of the memory measurement: the GC keeps up with it at every live fraction,
    /// so the heap is in a steady state when the threads stop
    /// </summary>
    private const double MemoryRateMiB = 256;
    private static Counter[] counters = [];
    private static AccessStats[] accessStats = [];

    //Half of the logical processors: paced mutators spin, and the GC thread must not compete with them for a core
    internal static int Threads = Math.Max(1, Environment.ProcessorCount / 2);
    internal static double StepSeconds = 3;

    /// <summary>
    /// Live fractions and total target rates (MiB/s, 0 = no limit) of the overload measurement
    /// </summary>
    internal static double[] Fractions = [0.1];
    internal static double[] Rates = [972, 2187, 0];

    /// <summary>
    /// <see cref="GCConfig.MarkBatchBytes"/> values of the latency and safe point measurements. Null = defaults of each measurement
    /// </summary>
    internal static int[]? Batches;

    private static readonly int DefaultMarkBatchBytes = new GCConfig().MarkBatchBytes;

    /// <summary>
    /// Per-mutator counters on separate cache lines
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct Counter
    {
        [FieldOffset(0)] internal long Bytes;
        [FieldOffset(8)] internal long Objects;
    }

    /// <summary>
    /// Access latency of one reader, split by the handle state seen right before the access
    /// </summary>
    private sealed class AccessStats
    {
        internal readonly LatencyHistogram All = new();
        internal readonly LatencyHistogram RSFlag = new();
        internal long Count;
        internal long RSFlagCount;
        internal long LockedCount;
        internal long MaxTicks;
        internal long RSFlagMaxTicks;
    }

    /// <summary>
    /// Total allocation rate of the latency and safe point measurements: the GC keeps up with it,
    /// so mutators run instead of waiting parked
    /// </summary>
    private const double BackgroundRateMiB = 256;

    internal static int Run(string mode)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine($"<!-- HandleGC.Stress --measure {mode}: {Threads} mutators, step {StepSeconds} s, " +
            $"{Environment.ProcessorCount} logical processors, Stopwatch {Stopwatch.Frequency:N0} Hz, .NET {Environment.Version} -->");
        switch(mode)
        {
            case "alloc-rate":
                AllocationRate();
                break;
            case "latency":
                Latency();
                break;
            case "safepoint":
                SafePoints();
                break;
            case "memory":
                Memory();
                break;
            case "overload":
                Overload();
                break;
            case "chunks":
                Chunks();
                break;
            case "decommit":
                Decommit();
                break;
            case "compare":
                Comparison.Run();
                break;
            case "fragmentation":
                Comparison.RunFragmentation();
                break;
            case "breakdown":
                Comparison.RunBreakdown();
                break;
            case "all":
                AllocationRate();
                Latency();
                SafePoints();
                Memory();
                break;
            default:
                Console.Error.WriteLine($"Unknown measurement: {mode}. Use alloc-rate, latency, safepoint, memory, overload, chunks, decommit, compare, fragmentation, breakdown or all");
                return 1;
        }
        return 0;
    }

    #region Allocation rate

    /// <summary>
    /// Metric 2: the highest allocation rate one GC thread keeps up with. For each live fraction the target rate grows
    /// step by step. The GC keeps up when the mutators reach the target without waiting for the GC (backpressure)
    /// and the free space does not trend down: the slope of a least-squares line over samples every 10 ms
    /// is above -max(8 MiB/s, 2% of the target). The slope ignores the saw-tooth of the single cycles
    /// </summary>
    private static void AllocationRate()
    {
        Console.WriteLine();
        Console.WriteLine($"### Allocation rate ({Threads} mutators, {StepSeconds} s per step)");
        foreach(double fraction in new[] { 0.01, 0.1, 0.3 })
        {
            Console.WriteLine();
            Console.WriteLine($"Live fraction {fraction:P0}:");
            Console.WriteLine();
            Console.WriteLine("| Target, MiB/s | Achieved, MiB/s | Moved by GC, MiB/s | GC busy | GC time: regions / handles / dead count / compaction | Backpressure waits (handle table) | Waited, ms | Free space trend, MiB/s | Free space min, MiB | Kept up |");
            Console.WriteLine("|---:|---:|---:|---:|---|---:|---:|---:|---:|:---:|");

            StartChurn(Threads, fraction, liveSlots: LiveObjects / Threads, markBatchBytes: DefaultMarkBatchBytes, lowerSpaceMiB: 1024, targetMiB: 128);
            double target = 128;
            int failures = 0;
            while(failures < 2)
            {
                Step step = MeasureStep(target);
                bool keptUp = step.AchievedMiB >= target * 0.95 && step.BackpressureWaits == 0 && step.OutOfMemory is null &&
                    step.FreeTrendMiB > -Math.Max(8, target * 0.02);
                PrintStep(target.ToString("N0", CultureInfo.InvariantCulture), step, keptUp);
                if(step.OutOfMemory is not null)
                {
                    break;
                }
                failures = keptUp ? 0 : failures + 1;
                target *= 1.5;
                if(target > 20_000)
                {
                    break;
                }
            }

            //Mutators at full speed: the upper limit of this workload on this machine
            if(Volatile.Read(ref outOfMemory) is null)
            {
                Step unlimited = MeasureStep(0);
                PrintStep("unlimited", unlimited, unlimited.BackpressureWaits == 0 && unlimited.OutOfMemory is null);
            }
            StopChurn();
        }
    }

    private static void PrintStep(string target, Step step, bool keptUp)
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"| {target} | {step.AchievedMiB:N0} | {step.MovedMiB:N0} | {step.GCBusy:P0} | {string.Join(" / ", step.PhaseShares.Select(share => share.ToString("P0", CultureInfo.InvariantCulture)))} | {step.BackpressureWaits:N0} ({step.HandleTableWaits:N0}) | " +
            $"{step.BackpressureMilliseconds:N0} | {step.FreeTrendMiB:N0} | {(double.IsNaN(step.MinFreeMiB) ? "—" : step.MinFreeMiB.ToString("N0", CultureInfo.InvariantCulture))} | {(step.OutOfMemory is not null ? $"OOM: {step.OutOfMemory}" : keptUp ? "yes" : "no")} |"));
    }

    private readonly record struct Step(double AchievedMiB, double MovedMiB, double GCBusy, double[] PhaseShares, long BackpressureWaits, long HandleTableWaits,
        double BackpressureMilliseconds, double FreeTrendMiB, double MinFreeMiB, string? OutOfMemory);

    /// <summary>
    /// Sets the target rate, lets the mutators settle for a second and measures for <see cref="StepSeconds"/>
    /// </summary>
    /// <param name="targetMiB">Total target rate of all mutators, MiB/s. 0 = no limit</param>
    private static Step MeasureStep(double targetMiB)
    {
        Volatile.Write(ref targetBytesPerSecondPerThread, targetMiB * MiB / counters.Length);
        Thread.Sleep(1000);

        long startBytes = TotalBytes();
        long startMoved = GCStatistics.MovedBytes;
        long startIdle = GCStatistics.GCIdleTicks;
        long[] startPhases = PhaseTicks();
        long startWaits = GCStatistics.BackpressureWaits;
        long startHandleWaits = GCStatistics.HandleTableWaits;
        long startWaitTicks = GCStatistics.BackpressureWaitTicks;
        long start = Stopwatch.GetTimestamp();
        List<(double Seconds, double FreeMiB)> samples = [];
        while(Stopwatch.GetElapsedTime(start).TotalSeconds < StepSeconds && Volatile.Read(ref outOfMemory) is null)
        {
            samples.Add((Stopwatch.GetElapsedTime(start).TotalSeconds, LowerAddressSpace.FreeSpace / MiB));
            Thread.Sleep(10);
        }
        long elapsedTicks = Stopwatch.GetTimestamp() - start;
        double seconds = (double)elapsedTicks / Stopwatch.Frequency;
        return new Step(
            (TotalBytes() - startBytes) / MiB / seconds,
            (GCStatistics.MovedBytes - startMoved) / MiB / seconds,
            1 - (double)(GCStatistics.GCIdleTicks - startIdle) / elapsedTicks,
            PhaseTicks().Zip(startPhases, (end, begin) => (double)(end - begin) / elapsedTicks).ToArray(),
            GCStatistics.BackpressureWaits - startWaits,
            GCStatistics.HandleTableWaits - startHandleWaits,
            GCStatistics.TicksToNanoseconds(GCStatistics.BackpressureWaitTicks - startWaitTicks) / 1e6,
            Slope(samples),
            samples.Count == 0 ? double.NaN : samples.Min(sample => sample.FreeMiB),
            Volatile.Read(ref outOfMemory));
    }

    /// <summary>
    /// Time of every GC phase so far. A phase is recorded when it ends, so a long phase can straddle a window
    /// </summary>
    private static long[] PhaseTicks()
    {
        return Enum.GetValues<GCPhase>().Select(GCStatistics.GetPhaseTicks).ToArray();
    }

    /// <summary>
    /// Slope of the least-squares line through the samples
    /// </summary>
    private static double Slope(List<(double X, double Y)> samples)
    {
        if(samples.Count < 2)
        {
            return 0;
        }
        double meanX = samples.Average(sample => sample.X);
        double meanY = samples.Average(sample => sample.Y);
        double covariance = samples.Sum(sample => (sample.X - meanX) * (sample.Y - meanY));
        double variance = samples.Sum(sample => (sample.X - meanX) * (sample.X - meanX));
        return variance == 0 ? 0 : covariance / variance;
    }

    /// <summary>
    /// Diagnostics of the GC under overload: where the region phase spends its time. Every point starts a fresh runtime
    /// </summary>
    private static void Overload()
    {
        Console.WriteLine();
        Console.WriteLine($"### Overload diagnostics ({Threads} mutators, {StepSeconds} s per point)");
        Console.WriteLine();
        Console.WriteLine("| Live | Target, MiB/s | Achieved, MiB/s | Moved, MiB/s | GC cycles/s | Regions freed/s | Failed reservations/s | Edge regions returned/s | " +
            "GC time: regions / handles / dead count / compaction | Free space avg, MiB | Allocation heap avg, MiB | Retired avg |");
        Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|---:|---|---:|---:|---:|");
        foreach(double fraction in Fractions)
        {
            foreach(double rate in Rates)
            {
                StartChurn(Threads, fraction, LiveObjects / Threads, DefaultMarkBatchBytes, lowerSpaceMiB: 1024, rate);
                Thread.Sleep(TimeSpan.FromSeconds(StepSeconds));

                long startBytes = TotalBytes();
                long startMoved = GCStatistics.MovedBytes;
                long startCycles = GCThread.CompletedCycles;
                long startFreed = GCStatistics.RegionsFreed;
                long startFailed = GCStatistics.RegionReservationFailures;
                long startEdge = GCStatistics.EdgeRegionsReturned;
                long[] startPhases = PhaseTicks();
                long start = Stopwatch.GetTimestamp();
                double freeSum = 0, heapSum = 0, retiredSum = 0;
                int samples = 0;
                while(Stopwatch.GetElapsedTime(start).TotalSeconds < StepSeconds)
                {
                    freeSum += LowerAddressSpace.FreeSpace / MiB;
                    heapSum += Volatile.Read(ref UpperAddressSpace.Globals->allocationHeapSize) / MiB;
                    int retired = 0;
                    ulong regions = AllocationHeap.PageCount;
                    for(ulong index = 1; index <= regions; index++)
                    {
                        retired += AllocationHeapState(index) is AllocationRegionState.Retired ? 1 : 0;
                    }
                    retiredSum += retired;
                    samples++;
                    Thread.Sleep(10);
                }
                long elapsed = Stopwatch.GetTimestamp() - start;
                double seconds = (double)elapsed / Stopwatch.Frequency;
                string phases = string.Join(" / ", PhaseTicks().Zip(startPhases, (end, begin) => ((double)(end - begin) / elapsed).ToString("P0", CultureInfo.InvariantCulture)));
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {fraction:P0} | {(rate == 0 ? "unlimited" : rate.ToString("N0", CultureInfo.InvariantCulture))} | {(TotalBytes() - startBytes) / MiB / seconds:N0} | " +
                    $"{(GCStatistics.MovedBytes - startMoved) / MiB / seconds:N0} | {(GCThread.CompletedCycles - startCycles) / seconds:N1} | " +
                    $"{(GCStatistics.RegionsFreed - startFreed) / seconds:N0} | {(GCStatistics.RegionReservationFailures - startFailed) / seconds:N0} | " +
                    $"{(GCStatistics.EdgeRegionsReturned - startEdge) / seconds:N0} | {phases} | {freeSum / samples:N0} | {heapSum / samples:N0} | {retiredSum / samples:N0} |"));
                StopChurn();
                ReportOutOfMemory();
            }
        }
    }

    /// <summary>
    /// Fragmentation of the handle table: how many handles a taken chunk gives and what taking it costs the mutators
    /// </summary>
    private static void Chunks()
    {
        Console.WriteLine();
        Console.WriteLine($"### Handle table chunks ({Threads} mutators, {StepSeconds} s per point)");
        Console.WriteLine();
        Console.WriteLine("| Live | Target, MiB/s | Achieved, MiB/s | Allocations/s | Chunks taken/s | Free handles per taken chunk | " +
            "Search mean | Mutator time in search | Handle table waits |");
        Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach(double fraction in Fractions)
        {
            foreach(double rate in Rates)
            {
                StartChurn(Threads, fraction, LiveObjects / Threads, DefaultMarkBatchBytes, lowerSpaceMiB: 1024, rate);
                Thread.Sleep(TimeSpan.FromSeconds(StepSeconds));

                long startBytes = TotalBytes();
                long startObjects = TotalObjects();
                long startReservations = GCStatistics.ChunkReservations;
                long startTicks = GCStatistics.ChunkReservationTicks;
                long startFree = GCStatistics.ReservedFreeHandles;
                long startWaits = GCStatistics.HandleTableWaits;
                long start = Stopwatch.GetTimestamp();
                Thread.Sleep(TimeSpan.FromSeconds(StepSeconds));
                long elapsed = Stopwatch.GetTimestamp() - start;
                double seconds = (double)elapsed / Stopwatch.Frequency;
                long reservations = GCStatistics.ChunkReservations - startReservations;
                long ticks = GCStatistics.ChunkReservationTicks - startTicks;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {fraction:P0} | {(rate == 0 ? "unlimited" : rate.ToString("N0", CultureInfo.InvariantCulture))} | {(TotalBytes() - startBytes) / MiB / seconds:N0} | " +
                    $"{(TotalObjects() - startObjects) / seconds:N0} | {reservations / seconds:N0} | " +
                    $"{(reservations == 0 ? 0 : (double)(GCStatistics.ReservedFreeHandles - startFree) / reservations):N1} | " +
                    $"{Ns(reservations == 0 ? 0 : GCStatistics.TicksToNanoseconds(ticks) / reservations)} | {(double)ticks / (elapsed * Threads):P2} | " +
                    $"{GCStatistics.HandleTableWaits - startWaits:N0} |"));
                StopChurn();
                ReportOutOfMemory();
            }
        }
    }

    /// <summary>
    /// Decommit of free regions: a burst at full speed grows the allocation heap, then a calm load leaves most regions free.
    /// Compares no decommit, the default delay and an immediate decommit
    /// </summary>
    private static void Decommit()
    {
        const double fraction = 0.1;
        const double calmMiB = 64;
        Console.WriteLine();
        Console.WriteLine($"### Decommit ({Threads} mutators, live fraction {fraction:P0}: {StepSeconds * 2} s at full speed, then {StepSeconds * 4} s at {calmMiB} MiB/s)");
        Console.WriteLine();
        Console.WriteLine("| Decommit delay | Burst, MiB/s | Allocation heap after burst, MiB | Calm, MiB/s | Allocation heap, MiB | Committed in it, MiB | " +
            "Decommitted regions | Decommits/s (calm) | Recommits/s (calm) | Process private, MiB | Working set, MiB |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach(int delay in new[] { int.MaxValue, new GCConfig().DecommitDelayMilliseconds, 0 })
        {
            StartChurn(Threads, fraction, LiveObjects / Threads, DefaultMarkBatchBytes, lowerSpaceMiB: 1024, targetMiB: 0, decommitDelayMilliseconds: delay);
            long burstBytes = TotalBytes();
            long burstStart = Stopwatch.GetTimestamp();
            Thread.Sleep(TimeSpan.FromSeconds(StepSeconds * 2));
            double burstRate = (TotalBytes() - burstBytes) / MiB / Stopwatch.GetElapsedTime(burstStart).TotalSeconds;
            double burstHeap = Volatile.Read(ref UpperAddressSpace.Globals->allocationHeapSize) / MiB;

            Volatile.Write(ref targetBytesPerSecondPerThread, calmMiB * MiB / Threads);
            long calmBytes = TotalBytes();
            long decommits = GCStatistics.RegionsDecommitted;
            long recommits = GCStatistics.RegionsRecommitted;
            long calmStart = Stopwatch.GetTimestamp();
            Thread.Sleep(TimeSpan.FromSeconds(StepSeconds * 4));
            double calmSeconds = Stopwatch.GetElapsedTime(calmStart).TotalSeconds;
            double calmRate = (TotalBytes() - calmBytes) / MiB / calmSeconds;

            ulong regions = AllocationHeap.PageCount;
            int decommitted = 0;
            for(ulong index = 1; index <= regions; index++)
            {
                decommitted += AllocationHeapState(index) is AllocationRegionState.Decommitted ? 1 : 0;
            }
            double heap = regions * AllocationHeap.AllocationRegionSize / MiB;
            double committed = heap - decommitted * (double)(AllocationHeap.AllocationRegionSize - LowerAddressSpace.MemoryPageSize) / MiB;
            using Process process = Process.GetCurrentProcess();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {(delay == int.MaxValue ? "never" : $"{delay} ms")} | {burstRate:N0} | {burstHeap:N0} | {calmRate:N0} | {heap:N0} | {committed:N0} | " +
                $"{decommitted:N0} | {(GCStatistics.RegionsDecommitted - decommits) / calmSeconds:N1} | {(GCStatistics.RegionsRecommitted - recommits) / calmSeconds:N1} | " +
                $"{process.PrivateMemorySize64 / MiB:N0} | {process.WorkingSet64 / MiB:N0} |"));
            StopChurn();
            ReportOutOfMemory();
        }
    }

    private static AllocationRegionState AllocationHeapState(ulong index)
    {
        return AllocationRegionHeader.ReadState(AllocationHeap.GetRegion(index));
    }

    #endregion

    #region Latency

    /// <summary>
    /// Metric 3: time of <see cref="ObjectAccessor.AcquireObject"/> with and without the GC. Half of the mutators read
    /// random objects of their own live sets and time every access; with the GC they also replace 1/16 of the objects
    /// they read (so their objects are evacuated and compacted), and the other half allocates at full speed
    /// </summary>
    private static void Latency()
    {
        int readers = Math.Max(1, Threads / 2);
        Console.WriteLine();
        Console.WriteLine($"### Access latency ({readers} readers, {Threads - readers} mutators allocating {BackgroundRateMiB} MiB/s in total, live fraction 10%, {StepSeconds * 3} s per mode)");
        Console.WriteLine();
        Console.WriteLine($"Timer resolution: {1e9 / Stopwatch.Frequency:N0} ns. Percentiles are upper bounds of power-of-two buckets; " +
            "an access shorter than one timer tick counts as 0 ns. The timed interval includes one Stopwatch.GetTimestamp call.");
        Console.WriteLine();
        Console.WriteLine("| Mode | Accesses | ≥ 1 tick | p50 | p99 | p99.9 | p99.99 | max | Saw RSFlag | Saw GCLocked | RSFlag p99 | RSFlag max |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        //No GC once, then the GC with every batch size
        int[] batches = Batches ?? [DefaultMarkBatchBytes];
        foreach((bool withGC, int batch) in batches.Select(batch => (true, batch)).Prepend((false, batches[0])))
        {
            GCConfig config = new() { MutatorThreadCount = Threads, LowerSpaceSize = 1024UL * 1024 * 1024, MarkBatchBytes = batch };
            Runtime.Init(config);
            Prepare(Threads, withGC ? 0.1 : 0, LiveObjects / Threads, readers, readersChurn: withGC);
            Volatile.Write(ref targetBytesPerSecondPerThread, BackgroundRateMiB * MiB / Math.Max(1, Threads - readers));
            if(withGC)
            {
                Runtime.StartGCThread();
            }
            UpperAddressSpace.Globals->RunAll(withGC ? LatencyMutator : ReaderOnlyMutator);
            Thread.Sleep(1000);
            Interlocked.Increment(ref measurementEpoch);
            Thread.Sleep(TimeSpan.FromSeconds(StepSeconds * 3));
            Runtime.StopMutatorThreads();
            Runtime.Shutdown();
            ReportOutOfMemory();

            AccessStats total = new();
            foreach(AccessStats stats in accessStats)
            {
                total.All.Add(stats.All);
                total.RSFlag.Add(stats.RSFlag);
                total.Count += stats.Count;
                total.RSFlagCount += stats.RSFlagCount;
                total.LockedCount += stats.LockedCount;
                total.MaxTicks = Math.Max(total.MaxTicks, stats.MaxTicks);
                total.RSFlagMaxTicks = Math.Max(total.RSFlagMaxTicks, stats.RSFlagMaxTicks);
            }
            long[] buckets = total.All.Snapshot();
            long atLeastOneTick = buckets.Skip(1).Sum();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {(withGC ? $"GC running, batch {batch / 1024} KiB" : "no GC")} | {total.Count:N0} | {(double)atLeastOneTick / total.Count:P2} | " +
                $"{Ns(total.All.GetPercentileUpperBound(50))} | {Ns(total.All.GetPercentileUpperBound(99))} | " +
                $"{Ns(total.All.GetPercentileUpperBound(99.9))} | {Ns(total.All.GetPercentileUpperBound(99.99))} | " +
                $"{Ns(GCStatistics.TicksToNanoseconds(total.MaxTicks))} | {(double)total.RSFlagCount / total.Count:P4} | " +
                $"{(double)total.LockedCount / total.Count:P5} | {Ns(total.RSFlag.GetPercentileUpperBound(99))} | " +
                $"{Ns(GCStatistics.TicksToNanoseconds(total.RSFlagMaxTicks))} |"));
        }
    }

    private static string Ns(double nanoseconds)
    {
        return nanoseconds switch
        {
            < 1 => "0",
            < 10_000 => string.Create(CultureInfo.InvariantCulture, $"{nanoseconds:N0} ns"),
            < 10_000_000 => string.Create(CultureInfo.InvariantCulture, $"{nanoseconds / 1000:N0} µs"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{nanoseconds / 1e6:N0} ms"),
        };
    }

    private static void ReaderOnlyMutator(HardwareThread* hthread)
    {
        int index = Index(hthread);
        if(index < readerCount)
        {
            Reader(hthread, index);
        }
    }

    private static void LatencyMutator(HardwareThread* hthread)
    {
        int index = Index(hthread);
        if(index < readerCount)
        {
            Reader(hthread, index);
        }
        else
        {
            Churn(hthread, index);
        }
    }

    private static void Reader(HardwareThread* hthread, int index)
    {
        Random random = new(index);
        nint[] slots = Fill(hthread, random);
        AccessStats stats = accessStats[index];
        long iteration = 0;
        int epoch = Volatile.Read(ref measurementEpoch);
        while(!Runtime.MutatorStopRequested)
        {
            //The main thread changes the epoch when the warm-up is over: start from clean statistics
            if(Volatile.Read(ref measurementEpoch) != epoch)
            {
                epoch = Volatile.Read(ref measurementEpoch);
                stats.All.Clear();
                stats.RSFlag.Clear();
                stats.Count = stats.RSFlagCount = stats.LockedCount = stats.MaxTicks = stats.RSFlagMaxTicks = 0;
            }

            int slot = random.Next(slots.Length);
            ulong* handle = (ulong*)slots[slot];
            long start = Stopwatch.GetTimestamp();
            ulong value = Volatile.Read(ref *handle);
            ObjectAccessor.AcquireObject(handle, &ReadObject);
            long ticks = Stopwatch.GetTimestamp() - start;

            stats.All.Add(ticks);
            stats.Count++;
            stats.MaxTicks = Math.Max(stats.MaxTicks, ticks);
            if(Handle.GetRSFlag(value))
            {
                stats.RSFlag.Add(ticks);
                stats.RSFlagCount++;
                stats.RSFlagMaxTicks = Math.Max(stats.RSFlagMaxTicks, ticks);
                if(Handle.GetGCLocked(value))
                {
                    stats.LockedCount++;
                }
            }

            if(readersChurn && (++iteration & 15) == 0)
            {
                ObjectAccessor.DeleteObject(hthread, handle);
                ulong* replacement = TryNewObject(hthread, random, index, out _);
                if(replacement is null)
                {
                    return;
                }
                slots[slot] = (nint)replacement;
            }
            HardwareThread.SafePoint(hthread);
        }
    }

    private static void ReadObject(byte* data)
    {
        Volatile.Read(ref *(ulong*)data);
    }

    #endregion

    #region Safe points

    /// <summary>
    /// Metric 4: time of <see cref="Globals.WaitForSafePoints"/> depending on the mutator count and <see cref="GCConfig.MarkBatchBytes"/>
    /// </summary>
    private static void SafePoints()
    {
        Console.WriteLine();
        Console.WriteLine($"### WaitForSafePoints (live fraction 10%, mutators allocating {BackgroundRateMiB} MiB/s in total, {StepSeconds} s per point)");
        Console.WriteLine();
        Console.WriteLine("| Mutators | MarkBatchBytes | Waits/s | Mean | p50 | p99 | max | GC busy | Allocated, MiB/s | Moved, MiB/s |");
        Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        List<int> mutatorCounts = [];
        for(int count = 1; count < Environment.ProcessorCount - 1; count *= 2)
        {
            mutatorCounts.Add(count);
        }
        mutatorCounts.Add(Environment.ProcessorCount - 1);
        mutatorCounts.Add(Environment.ProcessorCount);
        foreach(int mutators in mutatorCounts)
        {
            foreach(int batch in Batches ?? [4 * 1024, 16 * 1024, 64 * 1024, 256 * 1024, 1024 * 1024])
            {
                StartChurn(mutators, 0.1, LiveObjects / mutators, batch, lowerSpaceMiB: 1024, BackgroundRateMiB);
                Thread.Sleep(1000);

                long startWaits = GCStatistics.SafePointWaits;
                long startWaitTicks = GCStatistics.SafePointWaitTicks;
                long[] startHistogram = GCStatistics.SafePointHistogram.Snapshot();
                long startIdle = GCStatistics.GCIdleTicks;
                long startMoved = GCStatistics.MovedBytes;
                long startBytes = TotalBytes();
                long start = Stopwatch.GetTimestamp();
                Thread.Sleep(TimeSpan.FromSeconds(StepSeconds));
                long elapsed = Stopwatch.GetTimestamp() - start;
                double seconds = (double)elapsed / Stopwatch.Frequency;
                long waits = GCStatistics.SafePointWaits - startWaits;
                long waitTicks = GCStatistics.SafePointWaitTicks - startWaitTicks;
                long[] histogram = GCStatistics.SafePointHistogram.Snapshot();
                for(int bucket = 0; bucket < histogram.Length; bucket++)
                {
                    histogram[bucket] -= startHistogram[bucket];
                }
                long busy = elapsed - (GCStatistics.GCIdleTicks - startIdle);
                double moved = (GCStatistics.MovedBytes - startMoved) / MiB / seconds;
                double allocated = (TotalBytes() - startBytes) / MiB / seconds;
                StopChurn();
                ReportOutOfMemory();
                double max = Percentile(histogram, 100);

                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"| {mutators} | {batch / 1024} KiB | {waits / seconds:N0} | {Ns(waits == 0 ? 0 : GCStatistics.TicksToNanoseconds(waitTicks) / waits)} | " +
                    $"{Ns(Percentile(histogram, 50))} | {Ns(Percentile(histogram, 99))} | < {Ns(max)} | {(double)busy / elapsed:P0} | " +
                    $"{allocated:N0} | {moved:N0} |"));
            }
        }
    }

    private static double Percentile(long[] histogram, double percentile)
    {
        long total = histogram.Sum();
        if(total == 0)
        {
            return 0;
        }
        long rank = (long)Math.Ceiling(total * percentile / 100);
        long seen = 0;
        for(int bucket = 0; bucket < histogram.Length; bucket++)
        {
            seen += histogram[bucket];
            if(seen >= rank)
            {
                return LatencyHistogram.GetUpperBound(bucket);
            }
        }
        return LatencyHistogram.GetUpperBound(histogram.Length - 1);
    }

    #endregion

    #region Memory

    /// <summary>
    /// Metric 5: memory cost of the model. After a run the threads are stopped and the heap and the handle table are walked
    /// </summary>
    private static void Memory()
    {
        Console.WriteLine();
        Console.WriteLine($"### Memory ({Threads} mutators at {MemoryRateMiB} MiB/s in total for {StepSeconds} s, then stopped)");
        Console.WriteLine();
        Console.WriteLine("| Live fraction | Live objects | Avg data, B | Header + handle, B/object | Handle table slack, B/object | " +
            "Chunks used | Chunk fill | Partly filled chunks | Global heap dead | Allocation heap, MiB | Regions (active/retired/free) | Region fill |");
        Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---:|");
        foreach(double fraction in new[] { 0.01, 0.1, 0.3 })
        {
            StartChurn(Threads, fraction, LiveObjects / Threads, DefaultMarkBatchBytes, lowerSpaceMiB: 1024, MemoryRateMiB);
            Thread.Sleep(TimeSpan.FromSeconds(StepSeconds));
            Runtime.StopMutatorThreads();
            Runtime.StopGCThread();
            if(ReportOutOfMemory())
            {
                Runtime.Shutdown();
                continue;
            }
            Invariants.Check(quiescent: true);

            Globals* globals = UpperAddressSpace.Globals;
            (long globalAlive, long globalAliveBytes, long globalDeadBytes) = Walk(LowerAddressSpace.StartAddress, LowerAddressSpace.StartAddress + globals->globalHeapSize);
            long alive = globalAlive;
            long aliveBytes = globalAliveBytes;
            long regionUsed = 0;
            int active = 0, retired = 0, free = 0;
            ulong regionCount = AllocationHeap.PageCount;
            for(ulong index = 1; index <= regionCount; index++)
            {
                AllocationRegionHeader* region = AllocationHeap.GetRegion(index);
                switch(AllocationRegionHeader.ReadState(region))
                {
                    case AllocationRegionState.Active:
                        active++;
                        break;
                    case AllocationRegionState.Retired:
                        retired++;
                        break;
                    default:
                        free++;
                        continue;
                }
                (long regionAlive, long regionAliveBytes, _) = Walk((byte*)region + AllocationRegionHeader.Size, (byte*)region + region->allocatedSize);
                alive += regionAlive;
                aliveBytes += regionAliveBytes;
                regionUsed += region->allocatedSize;
            }

            long usedHandles = 0;
            long usedChunks = 0;
            long partlyFilled = 0;
            for(uint chunk = 0; chunk < HandleTable.CommittedHandleCount / HandleTableChunk.HandleCount; chunk++)
            {
                ulong* first = HandleTable.GetHandle(chunk * HandleTableChunk.HandleCount);
                int used = 0;
                for(int slot = 0; slot < HandleTableChunk.HandleCount; slot++)
                {
                    used += first[slot] != 0 ? 1 : 0;
                }
                usedHandles += used;
                usedChunks += used > 0 ? 1 : 0;
                partlyFilled += used is > 0 and < (int)HandleTableChunk.HandleCount ? 1 : 0;
            }
            Runtime.Shutdown();

            double slack = (usedChunks * HandleTableChunk.HandleCount - usedHandles) * sizeof(ulong) / (double)alive;
            double globalSize = globalAliveBytes + globalDeadBytes;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {fraction:P0} | {alive:N0} | {(double)aliveBytes / alive - ObjectHeader.Size:N0} | {ObjectHeader.Size + sizeof(ulong)} | {slack:N1} | " +
                $"{usedChunks:N0} | {(double)usedHandles / (usedChunks * HandleTableChunk.HandleCount):P1} | {partlyFilled:N0} | " +
                $"{(globalSize == 0 ? 0 : globalDeadBytes / globalSize):P1} | {regionCount * AllocationHeap.AllocationRegionSize / MiB:N0} | " +
                $"{active}/{retired}/{free} | {(active + retired == 0 ? 0 : regionUsed / ((double)(active + retired) * AllocationHeap.AllocationRegionSize)):P1} |"));
        }
    }

    /// <summary>
    /// Counts alive objects and alive and dead bytes of an object sequence
    /// </summary>
    private static (long Alive, long AliveBytes, long DeadBytes) Walk(byte* start, byte* end)
    {
        long alive = 0, aliveBytes = 0, deadBytes = 0;
        for(byte* address = start; address < end;)
        {
            ObjectHeader* header = (ObjectHeader*)address;
            if(header->Alive)
            {
                alive++;
                aliveBytes += header->Length;
            }
            else
            {
                deadBytes += header->Length;
            }
            address += header->Length;
        }
        return (alive, aliveBytes, deadBytes);
    }

    #endregion

    #region Churn workload

    private static void Prepare(int threads, double fraction, int liveSlots, int readers, bool readersChurn)
    {
        Volatile.Write(ref outOfMemory, null);
        liveFraction = fraction;
        liveSlotsPerThread = liveSlots;
        readerCount = readers;
        Measurements.readersChurn = readersChurn;
        counters = new Counter[threads];
        accessStats = new AccessStats[threads];
        for(int index = 0; index < threads; index++)
        {
            accessStats[index] = new AccessStats();
        }
    }

    /// <summary>
    /// Starts the runtime, the GC thread and the allocating mutators
    /// </summary>
    /// <param name="targetMiB">Total target rate of all mutators, MiB/s. 0 = no limit. The live set is filled at full speed</param>
    private static void StartChurn(int threads, double fraction, int liveSlots, int markBatchBytes, int lowerSpaceMiB, double targetMiB = 0,
        int decommitDelayMilliseconds = -1)
    {
        GCConfig config = new()
        {
            MutatorThreadCount = threads,
            MarkBatchBytes = markBatchBytes,
            LowerSpaceSize = (ulong)lowerSpaceMiB * 1024 * 1024,
        };
        if(decommitDelayMilliseconds >= 0)
        {
            config.DecommitDelayMilliseconds = decommitDelayMilliseconds;
        }
        Runtime.Init(config);
        Prepare(threads, fraction, liveSlots, readers: 0, readersChurn: false);
        Volatile.Write(ref targetBytesPerSecondPerThread, targetMiB * MiB / threads);
        Runtime.StartGCThread();
        UpperAddressSpace.Globals->RunAll(ChurnMutator);
    }

    private static void StopChurn()
    {
        //Mutators first: one that waits for the GC (backpressure) gets its cycle and exits
        Runtime.StopMutatorThreads();
        Runtime.Shutdown();
    }

    private static void ChurnMutator(HardwareThread* hthread)
    {
        Churn(hthread, Index(hthread));
    }

    private static void Churn(HardwareThread* hthread, int index)
    {
        Random random = new(1000 + index);
        nint[] slots = Fill(hthread, random);
        double credit = 0;
        long last = Stopwatch.GetTimestamp();
        try
        {
            while(!Runtime.MutatorStopRequested)
            {
                //Pacing: a token bucket of at most 20 ms of the target rate. A mutator preempted by the OS (a quantum is ~15 ms)
                //catches up, a mutator stopped for longer (backpressure) does not
                double rate = Volatile.Read(ref targetBytesPerSecondPerThread);
                if(rate > 0)
                {
                    while(true)
                    {
                        long now = Stopwatch.GetTimestamp();
                        credit = Math.Min(credit + (now - last) * rate / Stopwatch.Frequency, rate / 50);
                        last = now;
                        if(credit >= 0 || Runtime.MutatorStopRequested)
                        {
                            break;
                        }
                        if(-credit / rate > 0.002)
                        {
                            HardwareThread.Park(hthread);
                            Thread.Sleep(1);
                            HardwareThread.Unpark(hthread);
                        }
                        else
                        {
                            HardwareThread.SafePoint(hthread);
                            Thread.SpinWait(20);
                        }
                    }
                }

                ulong* handle = NewObject(hthread, random, index, out uint objectSize);
                //Without a limit the credit stays untouched: otherwise a later limit would wait for the whole unlimited debt
                if(rate > 0)
                {
                    credit -= objectSize;
                }
                int slot = random.Next(slots.Length);
                if(random.NextDouble() < liveFraction)
                {
                    ObjectAccessor.DeleteObject(hthread, (ulong*)slots[slot]);
                    slots[slot] = (nint)handle;
                }
                else
                {
                    ObjectAccessor.DeleteObject(hthread, handle);
                }
                HardwareThread.SafePoint(hthread);
            }
        }
        catch(OutOfMemoryException) when(Runtime.MutatorStopRequested)
        {
            //The GC stopped while this mutator waited for it
        }
        catch(OutOfMemoryException exception)
        {
            //A result, not a crash: the measurement reports it. The thread exits and parks
            Interlocked.CompareExchange(ref outOfMemory, exception.Message, null);
        }
    }

    /// <summary>
    /// Fills the live set of the mutator before the measurement
    /// </summary>
    private static nint[] Fill(HardwareThread* hthread, Random random)
    {
        nint[] slots = new nint[liveSlotsPerThread];
        int index = Index(hthread);
        for(int slot = 0; slot < slots.Length; slot++)
        {
            slots[slot] = (nint)NewObject(hthread, random, index, out _);
        }
        return slots;
    }

    /// <summary>
    /// <see cref="NewObject"/> that records an <see cref="OutOfMemoryException"/> and returns null
    /// </summary>
    private static ulong* TryNewObject(HardwareThread* hthread, Random random, int index, out uint objectSize)
    {
        try
        {
            return NewObject(hthread, random, index, out objectSize);
        }
        catch(OutOfMemoryException exception)
        {
            Interlocked.CompareExchange(ref outOfMemory, exception.Message, null);
            objectSize = 0;
            return null;
        }
    }

    /// <summary>
    /// Prints and clears the recorded out-of-memory failure of a mutator
    /// </summary>
    /// <returns>True if a mutator failed</returns>
    private static bool ReportOutOfMemory()
    {
        string? message = Interlocked.Exchange(ref outOfMemory, null);
        if(message is null)
        {
            return false;
        }
        Console.WriteLine($"| OOM in a mutator: {message} |");
        return true;
    }

    /// <summary>
    /// Allocates an object and writes its size into the first data word. Allocation is a safe point
    /// </summary>
    /// <param name="objectSize">Size of the object with its header</param>
    private static ulong* NewObject(HardwareThread* hthread, Random random, int index, out uint objectSize)
    {
        uint payload = (uint)random.Next(MinPayload, MaxPayload + 1);
        ulong* handle = hthread->GCNew(payload, out bool success);
        if(!success)
        {
            throw new OutOfMemoryException("No handles left");
        }
        //The object is new and not shared: GC does not move it before the next safe point
        *(uint*)(Handle.GetObjectAddress(Volatile.Read(ref *handle)) + ObjectHeader.Size) = payload;
        objectSize = ObjectHeader.Size + payload;
        ref Counter counter = ref counters[index];
        Volatile.Write(ref counter.Bytes, counter.Bytes + objectSize);
        Volatile.Write(ref counter.Objects, counter.Objects + 1);
        return handle;
    }

    private static long TotalObjects()
    {
        long total = 0;
        for(int index = 0; index < counters.Length; index++)
        {
            total += Volatile.Read(ref counters[index].Objects);
        }
        return total;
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

    private static int Index(HardwareThread* hthread)
    {
        return (int)(hthread - UpperAddressSpace.Globals->GetHardwareThread(0));
    }

    #endregion
}
