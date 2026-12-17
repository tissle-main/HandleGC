using HandleGC;
using System.Diagnostics;
using System.Globalization;

/// <summary>
/// Breakdown of the cost of HandleGC on the comparison workload: <c>HandleGC.Stress --measure breakdown</c>
/// </summary>
/// <remarks>
/// <para>
/// The counters of <see cref="GCStatistics"/> are taken over the measurement window: how long the mutators
/// waited for the GC (backpressure) and searched for chunks, how busy the GC thread was and how long it waited for safepoints.
/// The time the mutators do not wait is the cost of the mutator side itself (handles, the access protocol, safepoints,
/// allocation into regions) and of sharing the memory with the GC thread.
/// </para>
/// <para>
/// A variant without the GC thread cannot isolate the mutators: only the GC frees the chunks of the handle table whose handles
/// were all deleted, so without it the table runs out of chunks within seconds at a live fraction of 10 %.
/// </para>
/// </remarks>
internal static unsafe partial class Comparison
{
    #region Static
    #region Parent
    /// <summary>
    /// Prints the rates of HandleGC, malloc and mimalloc, and where the time of HandleGC goes
    /// </summary>
    internal static void RunBreakdown()
    {
        int threads = Measurements.Threads;
        double step = Measurements.StepSeconds;
        Console.WriteLine();
        Console.WriteLine($"### Breakdown of the cost of HandleGC ({threads} threads, step {step} s)");
        Console.WriteLine();
        Console.WriteLine($"Allocation rate without a limit, MiB/s (warm-up {step} s, then {step} s):");
        Console.WriteLine();
        string[] backends = ["handlegc", "malloc", "mimalloc"];
        Console.WriteLine("| Live | " + string.Join(" | ", backends) + " |");
        Console.WriteLine("|---|" + string.Concat(backends.Select(_ => "---:|")));
        foreach(double liveFraction in Fractions)
        {
            Console.WriteLine($"| {liveFraction.ToString("P0", CultureInfo.InvariantCulture)} | " +
                string.Join(" | ", backends.Select(backend => RunChild(backend, "throughput", liveFraction))) + " |");
        }

        Console.WriteLine();
        Console.WriteLine($"Where the time of handlegc goes (warm-up {step} s, then {step} s). Mutator columns are shares of the time of all mutators, " +
            "GC columns are shares of the wall time:");
        Console.WriteLine();
        Console.WriteLine("| Live | MiB/s | Mutators wait for the GC, % | Mutators search for chunks, % | GC busy, % | GC waits for safepoints, % | " +
            "Waits for safepoints, count/s | Copied, MiB/s |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|");
        foreach(double liveFraction in Fractions)
        {
            Console.WriteLine($"| {liveFraction.ToString("P0", CultureInfo.InvariantCulture)} | {RunChild("handlegc", "breakdown", liveFraction)} |");
        }

        RunVariants();
    }

    /// <summary>
    /// Workload variants at the live fraction of 10 %: the change of the time of one iteration against the base workload
    /// is the cost of the removed part for every backend
    /// </summary>
    private static void RunVariants()
    {
        const double liveFraction = 0.1;
        (string Name, bool SkipRead, int DelayFree, int SafePointEvery)[] variants =
        [
            ("base", false, 0, 1),
            ("no read of a live object", true, 0, 1),
            ("safepoint every 16 iterations", false, 0, 16),
            ("garbage deleted 4 096 iterations later", false, 4096, 1),
            ("garbage deleted 65 536 iterations later", false, 65536, 1),
            ("no read, safepoint every 16, garbage deleted 65 536 later", true, 65536, 16),
        ];
        string[] backends = ["handlegc", "malloc", "mimalloc"];
        int threads = Measurements.Threads;
        Console.WriteLine();
        Console.WriteLine($"Workload variants, live fraction {liveFraction:P0}: rate in MiB/s and time of one iteration of one thread " +
            $"({threads} threads x {AverageObject} B / rate):");
        Console.WriteLine();
        Console.WriteLine("| Variant | " + string.Join(" | ", backends) + " |");
        Console.WriteLine("|---|" + string.Concat(backends.Select(_ => "---:|")));
        foreach((string name, bool skipRead, int delayFree, int safePointEvery) in variants)
        {
            SkipRead = skipRead;
            DelayFree = delayFree;
            SafePointEvery = safePointEvery;
            Console.WriteLine($"| {name} | " + string.Join(" | ", backends.Select(backend =>
            {
                string cell = RunChild(backend, "throughput", liveFraction);
                return double.TryParse(cell, NumberStyles.Number, CultureInfo.InvariantCulture, out double rate) && rate > 0
                    ? $"{cell} ({threads * AverageObject * 1e9 / (rate * MiB):N0} ns)"
                    : cell;
            })) + " |");
        }
        SkipRead = false;
        DelayFree = 0;
        SafePointEvery = 1;
    }
    #endregion

    #region Child
    /// <summary>
    /// Throughput window of "handlegc" with the counters of <see cref="GCStatistics"/>
    /// </summary>
    /// <returns>Cells: rate, waits of mutators, chunk search, GC busy, GC waits for safepoints, safepoint waits per second, copied</returns>
    private static string MeasureBreakdown(int threads, double seconds)
    {
        long waits = GCStatistics.BackpressureWaitTicks;
        long chunks = GCStatistics.ChunkReservationTicks;
        long idle = GCStatistics.GCIdleTicks;
        long safePoints = GCStatistics.SafePointWaitTicks;
        long safePointCount = GCStatistics.SafePointWaits;
        long moved = GCStatistics.MovedBytes;
        (double rate, double elapsed) = MeasureRate(seconds);
        double window = elapsed * Stopwatch.Frequency;
        double mutatorTime = window * threads;
        return string.Join("|", rate.ToString("N0", CultureInfo.InvariantCulture),
            Percent((GCStatistics.BackpressureWaitTicks - waits) / mutatorTime),
            Percent((GCStatistics.ChunkReservationTicks - chunks) / mutatorTime),
            Percent(1 - (GCStatistics.GCIdleTicks - idle) / window),
            Percent((GCStatistics.SafePointWaitTicks - safePoints) / window),
            ((GCStatistics.SafePointWaits - safePointCount) / elapsed).ToString("N0", CultureInfo.InvariantCulture),
            ((GCStatistics.MovedBytes - moved) / MiB / elapsed).ToString("N0", CultureInfo.InvariantCulture));
    }

    private static string Percent(double share)
    {
        return (share * 100).ToString("N1", CultureInfo.InvariantCulture);
    }
    #endregion
    #endregion
}
