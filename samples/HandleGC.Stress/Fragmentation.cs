using System.Diagnostics;
using System.Globalization;

/// <summary>
/// Fragmentation part of the comparison: <c>HandleGC.Stress --measure fragmentation [--backends ...]</c>
/// </summary>
/// <remarks>
/// <para>
/// A non-moving allocator cannot return a page while one object on it is alive, and its free blocks fit only their own size class.
/// Every round the threads fill the live set with <see cref="FillMiB"/> of objects of one size class, then keep a random
/// 1/<see cref="ThinDivisor"/> of all live objects. The survivors are scattered over the pages of that class, so its pages
/// stay; the next round fills with another class, which cannot reuse them. Classes rotate, so a non-moving heap is expected
/// to hold about one fill per class. A compacting heap holds about the live data.
/// </para>
/// <para>
/// After thinning the threads allocate garbage slowly (<see cref="FragmentationCalmRateMiB"/>) for one step: the .NET GC
/// collects only when something is allocated, and HandleGC compacts and decommits in its own cycles.
/// </para>
/// </remarks>
internal static partial class Comparison
{
    #region Static
    /// <summary>Live data added by one fill, all threads</summary>
    private const double FillMiB = 192;
    private const int ThinDivisor = 10;
    private const int FragmentationRounds = 6;
    private const double FragmentationCalmRateMiB = 16;

    /// <summary>
    /// Payload ranges of the size classes. Each is wider than one class of mimalloc (12.5% apart) and of the Windows LFH,
    /// and they do not overlap. The smallest keeps a fill under ~1.1 M objects: the HandleGC handle table has 2 M handles
    /// </summary>
    private static readonly (uint Min, uint Max)[] SizeClasses = [(144, 208), (400, 560), (1200, 1700)];

    private const int CommandFill = 1;
    private const int CommandThin = 2;

    //Commands of the parent: a new sequence number starts a command, every thread increments "commandsDone" when finished
    private static int commandSequence;
    private static int commandKind;
    private static int commandClass;
    private static int commandsDone;
    private static long[] liveBytes = [];

    #region Parent
    /// <summary>
    /// Runs the fragmentation part of every backend in a child process and prints the table
    /// </summary>
    internal static void RunFragmentation()
    {
        double step = Measurements.StepSeconds;
        Console.WriteLine();
        Console.WriteLine($"Fragmentation ({Measurements.Threads} threads): {FragmentationRounds} rounds; a round fills {FillMiB} MiB of one size class " +
            $"(payload {string.Join(", ", SizeClasses.Select(c => $"{c.Min}..{c.Max}"))} B, in turn), keeps a random 1/{ThinDivisor} of all live objects, " +
            $"then allocates garbage at {FragmentationCalmRateMiB} MiB/s for {step} s. Private memory is the median of the 2nd half of that time:");
        Console.WriteLine();
        Console.WriteLine("| Backend | Fill, MiB/s | Peak live, MiB | Peak private, MiB | Private after thinning, rounds 1..N, MiB | Live after thinning, MiB | " +
            "Private / live at the end |");
        Console.WriteLine("|---|---:|---:|---:|---|---:|---:|");
        foreach(string backend in Backends)
        {
            Console.WriteLine($"| {backend} | {RunChild(backend, "fragmentation", 0)} |");
        }
    }
    #endregion

    #region Child
    /// <summary>
    /// Drives the rounds in the child process
    /// </summary>
    /// <returns>Cells of the result row</returns>
    private static string MeasureFragmentation<B, TRef>() where B : struct, IBackend<TRef>
    {
        int threads = Measurements.Threads;
        double step = Measurements.StepSeconds;
        Volatile.Write(ref stop, false);
        commandSequence = 0;
        commandsDone = 0;
        liveBytes = new long[threads * 16];
        counters = new Counter[threads];

        B.Start(threads);
        B.Run(threads, thread => FragmentationBody<B, TRef>(thread));

        double fillSeconds = 0;
        double peakLive = 0;
        long peakPrivate = 0;
        List<string> afterThinning = [];
        double liveAfterThinning = 0;
        long lastPrivate = 0;
        for(int round = 0; round < FragmentationRounds; round++)
        {
            long start = Stopwatch.GetTimestamp();
            Issue(CommandFill, round % SizeClasses.Length);
            fillSeconds += Stopwatch.GetElapsedTime(start).TotalSeconds;
            peakLive = Math.Max(peakLive, LiveMiB());
            peakPrivate = Math.Max(peakPrivate, PrivateMemory());

            Issue(CommandThin, 0);
            liveAfterThinning = LiveMiB();

            //Samples twice a second; the first half lets the GCs catch up
            List<long> samples = [];
            int count = Math.Max(2, (int)Math.Round(step * 2));
            for(int sample = 0; sample < count; sample++)
            {
                Thread.Sleep(500);
                long memory = PrivateMemory();
                peakPrivate = Math.Max(peakPrivate, memory);
                samples.Add(memory);
                CheckFailure();
            }
            lastPrivate = samples.Skip(count / 2).Order().ElementAt((count - count / 2) / 2);
            afterThinning.Add((lastPrivate / MiB).ToString("N0", CultureInfo.InvariantCulture));
        }
        Volatile.Write(ref stop, true);
        B.Stop();
        CheckFailure();

        double filled = FragmentationRounds * FillMiB;
        return string.Join("|", (filled / fillSeconds).ToString("N0", CultureInfo.InvariantCulture), peakLive.ToString("N0", CultureInfo.InvariantCulture),
            (peakPrivate / MiB).ToString("N0", CultureInfo.InvariantCulture), string.Join(" / ", afterThinning),
            liveAfterThinning.ToString("N1", CultureInfo.InvariantCulture), (lastPrivate / MiB / liveAfterThinning).ToString("N1", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Starts a command on every thread and waits until all of them have finished it
    /// </summary>
    private static void Issue(int kind, int sizeClass)
    {
        int threads = Measurements.Threads;
        int expected = Volatile.Read(ref commandsDone) + threads;
        commandKind = kind;
        commandClass = sizeClass;
        Interlocked.Increment(ref commandSequence);
        while(Volatile.Read(ref commandsDone) < expected)
        {
            CheckFailure();
            Thread.Sleep(1);
        }
    }

    private static double LiveMiB()
    {
        long total = 0;
        for(int thread = 0; thread < Measurements.Threads; thread++)
        {
            total += Volatile.Read(ref liveBytes[thread * 16]);
        }
        return total / MiB;
    }

    private static void CheckFailure()
    {
        string? error = Volatile.Read(ref failure);
        if(error is not null)
        {
            throw new InvalidOperationException(error);
        }
    }

    private static void FragmentationBody<B, TRef>(int thread) where B : struct, IBackend<TRef>
    {
        try
        {
            FragmentationLoop<B, TRef>(thread);
        }
        catch(Exception exception)
        {
            Interlocked.CompareExchange(ref failure, $"{exception.GetType().Name}: {exception.Message}", null);
        }
    }

    /// <summary>
    /// One thread: runs the commands of the parent, and between them allocates garbage slowly
    /// </summary>
    private static void FragmentationLoop<B, TRef>(int thread) where B : struct, IBackend<TRef>
    {
        Random random = new(2000 + thread);
        List<TRef> live = [];
        long bytes = 0;
        long fillBytes = (long)(FillMiB * MiB / Measurements.Threads);
        double rate = FragmentationCalmRateMiB * MiB / Measurements.Threads;
        double credit = 0;
        long last = Stopwatch.GetTimestamp();
        int done = 0;
        while(!Volatile.Read(ref stop))
        {
            int sequence = Volatile.Read(ref commandSequence);
            if(sequence != done)
            {
                if(commandKind == CommandFill)
                {
                    (uint min, uint max) = SizeClasses[commandClass];
                    for(long filled = 0; filled < fillBytes;)
                    {
                        uint payload = (uint)random.Next((int)min, (int)max + 1);
                        live.Add(B.New(thread, payload));
                        B.SafePoint(thread);
                        filled += payload + CountedHeader;
                    }
                }
                else
                {
                    //Keep a random 1/ThinDivisor: the survivors are scattered over the pages
                    int kept = 0;
                    for(int index = 0; index < live.Count; index++)
                    {
                        TRef reference = live[index];
                        if(random.Next(ThinDivisor) == 0)
                        {
                            live[kept++] = reference;
                            continue;
                        }
                        B.Delete(thread, reference);
                        B.SafePoint(thread);
                    }
                    live.RemoveRange(kept, live.Count - kept);
                }

                //Survivors still hold their sizes
                bytes = 0;
                foreach(TRef reference in live)
                {
                    uint value = B.Read(reference);
                    if(value < SizeClasses[0].Min || value > SizeClasses[^1].Max)
                    {
                        throw new InvalidOperationException($"Object holds {value} instead of its size");
                    }
                    bytes += value + CountedHeader;
                    B.SafePoint(thread);
                }
                Volatile.Write(ref liveBytes[thread * 16], bytes);
                done = sequence;
                last = Stopwatch.GetTimestamp();
                credit = 0;
                Interlocked.Increment(ref commandsDone);
                continue;
            }

            //Calm: garbage at a low rate, so that the GCs have a reason and a chance to run
            long now = Stopwatch.GetTimestamp();
            credit = Math.Min(credit + (now - last) * rate / Stopwatch.Frequency, rate / 50);
            last = now;
            if(credit < 0)
            {
                B.Idle(thread, true);
                Thread.Sleep(1);
                B.Idle(thread, false);
                continue;
            }
            uint garbage = (uint)random.Next(MinPayload, MaxPayload + 1);
            B.Delete(thread, B.New(thread, garbage));
            B.SafePoint(thread);
            credit -= garbage + CountedHeader;
        }

        foreach(TRef reference in live)
        {
            B.Delete(thread, reference);
        }
    }
    #endregion
    #endregion
}
