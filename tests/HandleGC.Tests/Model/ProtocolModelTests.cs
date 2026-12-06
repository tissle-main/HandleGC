using Xunit.Abstractions;

namespace HandleGC.Tests.Model;

/// <summary>
/// Exhaustive check of the handle protocol on small scenarios (stage 6.4). Every scenario passes with the real protocol,
/// and every deliberate bug is found in at least one scenario
/// </summary>
public sealed class ProtocolModelTests(ITestOutputHelper output)
{
    #region Static
    private static Op Read(int handle = 0) => new(OpKind.Read, handle);
    private static Op Write(int handle = 0) => new(OpKind.Write, handle);
    private static Op Delete(int handle = 0) => new(OpKind.Delete, handle);
    private static readonly Op SafePoint = new(OpKind.SafePoint);

    /// <summary>
    /// One object at L1 moved to L2, then L1 is freed
    /// </summary>
    private static Scenario OneMove(params Op[][] mutators)
    {
        return new Scenario
        {
            HandleCount = 1,
            LocationCount = 2,
            ObjectCount = 1,
            Objects = [(0, 1)],
            Mutators = mutators,
            Collector = [new Batch([new Move(1, 2)], [1])]
        };
    }

    /// <summary>
    /// The owner writes the object while the GC moves it
    /// </summary>
    internal static Scenario WriterAndMove => OneMove([Write(), SafePoint, Write(), SafePoint, Write()]);

    /// <summary>
    /// Two threads read the object (shared borrows) while the GC moves it
    /// </summary>
    internal static Scenario TwoReadersAndMove => OneMove([Read(), SafePoint, Read()], [Read(), SafePoint, Read()]);

    /// <summary>
    /// The reader starts parked: the GC passes it without a safe point, and it must still see "RSFlag" after "Unpark"
    /// </summary>
    internal static Scenario ParkedReaderAndMove => new()
    {
        HandleCount = 1,
        LocationCount = 2,
        ObjectCount = 1,
        Objects = [(0, 1)],
        Mutators = [[new Op(OpKind.Unpark), Read(), SafePoint, Read()], [SafePoint, SafePoint]],
        StartParked = [true, false],
        Collector = [new Batch([new Move(1, 2)], [1])]
    };

    /// <summary>
    /// The owner writes and deletes the object while the GC moves it
    /// </summary>
    internal static Scenario DeleteDuringMove => OneMove([Write(), SafePoint, Delete()]);

    /// <summary>
    /// The object is moved twice, in two batches, while it is read in a loop
    /// </summary>
    internal static Scenario TwoMoves => new()
    {
        HandleCount = 1,
        LocationCount = 3,
        ObjectCount = 1,
        Objects = [(0, 1)],
        Mutators = [[Write(), SafePoint, Write(), SafePoint, Write(), SafePoint, Write()]],
        Collector = [new Batch([new Move(1, 2)], [1]), new Batch([new Move(2, 3)], [2])]
    };

    /// <summary>
    /// Compaction: D at L2 and X at L3 move down to L1 and L2. D is deleted meanwhile:
    /// the copy of X overwrites the memory the deleting thread may still write. The deleting thread passes a safe point first,
    /// so the GC can get past the mark wait before the deletion
    /// </summary>
    internal static Scenario CompactionWithDeletion => new()
    {
        HandleCount = 2,
        LocationCount = 3,
        ObjectCount = 2,
        Objects = [(0, 2), (1, 3)],
        Mutators = [[SafePoint, Delete(0)], [Write(1), SafePoint, Write(1)]],
        Collector = [new Batch([new Move(2, 1), new Move(3, 2)], [3])]
    };

    /// <summary>
    /// The object is deleted and its handle slot is given to a new object (ABA) while the GC moves the old one
    /// </summary>
    internal static Scenario HandleReuse => new()
    {
        HandleCount = 1,
        LocationCount = 3,
        ObjectCount = 2,
        Objects = [(0, 1)],
        Mutators = [[Delete(), new Op(OpKind.Reuse, Handle: 0, Location: 3, Object: 2), Write(), SafePoint, Write()]],
        Collector = [new Batch([new Move(1, 2)], [1])]
    };

    public static TheoryData<string> Scenarios =>
    [
        nameof(WriterAndMove), nameof(TwoReadersAndMove), nameof(ParkedReaderAndMove), nameof(DeleteDuringMove),
        nameof(TwoMoves), nameof(CompactionWithDeletion), nameof(HandleReuse)
    ];

    private static Scenario Get(string name)
    {
        return (Scenario)typeof(ProtocolModelTests).GetProperty(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
    }
    #endregion

    #region Instance
    private ModelResult Check(string scenario, Mutation mutation)
    {
        ModelResult result = ProtocolModel.Check(Get(scenario), mutation);
        output.WriteLine($"{scenario}, {mutation}: {result.States:N0} states");
        if(result.Violation is not null)
        {
            output.WriteLine(result.Violation);
            foreach(string step in result.Trace)
            {
                output.WriteLine("  " + step);
            }
        }
        return result;
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Protocol_HoldsInEveryInterleaving(string scenario)
    {
        ModelResult result = Check(scenario, Mutation.None);
        Assert.Null(result.Violation);
    }

    [Theory]
    [InlineData(nameof(WriterAndMove), Mutation.NoSafePointAfterMark)]
    [InlineData(nameof(WriterAndMove), Mutation.NoUsageWait)]
    [InlineData(nameof(DeleteDuringMove), Mutation.DeleteMarksDeadFirst)]
    [InlineData(nameof(CompactionWithDeletion), Mutation.NoPendingDeletionWait)]
    [InlineData(nameof(HandleReuse), Mutation.NoAddressCheck)]
    [InlineData(nameof(CompactionWithDeletion), Mutation.WaitWhileLocked)]
    public void Mutation_IsFound(string scenario, Mutation mutation)
    {
        ModelResult result = Check(scenario, mutation);
        Assert.NotNull(result.Violation);
    }
    #endregion
}
