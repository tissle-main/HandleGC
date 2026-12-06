namespace HandleGC.Tests.Model;

/// <summary>
/// Deliberate protocol bugs. The model checker must find a violation for each of them, which shows that the checks can fail
/// </summary>
[Flags]
public enum Mutation
{
    None = 0,

    /// <summary>The GC locks objects right after marking, without <c>WaitForSafePoints</c></summary>
    NoSafePointAfterMark = 1 << 0,

    /// <summary><c>DeleteObject</c> writes <c>Alive = false</c> before zeroing the handle</summary>
    DeleteMarksDeadFirst = 1 << 1,

    /// <summary><c>TrySetRS</c> and <c>TryLock</c> do not compare the address in the handle with the object (ABA)</summary>
    NoAddressCheck = 1 << 3,

    /// <summary><c>TryMoveObject</c> overwrites memory without waiting for pending deletions</summary>
    NoPendingDeletionWait = 1 << 4,

    /// <summary><c>TryMoveObject</c> copies without waiting for <c>UsageCount == 0</c></summary>
    NoUsageWait = 1 << 5,

    /// <summary>
    /// The old order of <c>TryMoveObject</c>: lock first, wait for pending deletions while the handle is locked (deadlock)
    /// </summary>
    WaitWhileLocked = 1 << 6
}

internal enum OpKind
{
    /// <summary><c>Begin</c>, read the data, <c>End</c></summary>
    Read,

    /// <summary><c>Begin</c>, read the data, write it plus one, <c>End</c></summary>
    Write,
    SafePoint,
    Delete,

    /// <summary>Allocates a new object in a zero handle slot (the slot of a deleted object: ABA)</summary>
    Reuse,

    /// <summary>Leaves the parked state (the thread starts parked)</summary>
    Unpark
}

/// <summary>
/// Operation of a mutator program
/// </summary>
/// <param name="Handle">Handle slot</param>
/// <param name="Location">For <see cref="OpKind.Reuse"/>: location of the new object</param>
/// <param name="Object">For <see cref="OpKind.Reuse"/>: id of the new object</param>
internal readonly record struct Op(OpKind Kind, int Handle = 0, int Location = 0, int Object = 0);

/// <summary>
/// Object move of the GC: from one memory location to another
/// </summary>
internal readonly record struct Move(int Source, int Destination);

/// <summary>
/// One batch of the GC: mark, wait for the safe points, move. Then the freed locations are overwritten
/// </summary>
internal sealed record Batch(Move[] Moves, int[] Frees);

/// <summary>
/// Scenario of the model: memory, objects, mutator programs and GC batches
/// </summary>
internal sealed class Scenario
{
    internal required int HandleCount { get; init; }

    /// <summary>Memory locations are numbered from 1; address 0 is null</summary>
    internal required int LocationCount { get; init; }

    /// <summary>Highest object id, objects created by <see cref="OpKind.Reuse"/> included</summary>
    internal required int ObjectCount { get; init; }

    /// <summary>Objects alive at the start: object id is the index plus one</summary>
    internal required (int Handle, int Location)[] Objects { get; init; }
    internal required Op[][] Mutators { get; init; }
    internal bool[]? StartParked { get; init; }
    internal required Batch[] Collector { get; init; }
}

/// <summary>
/// Result of the exhaustive search
/// </summary>
internal sealed record ModelResult(long States, string? Violation, IReadOnlyList<string> Trace);

/// <summary>
/// Explicit-state model of the handle protocol (stage 6.4): every interleaving of the shared memory accesses of the mutators
/// and the GC thread is explored, states are deduplicated.
/// </summary>
/// <remarks>
/// <para>
/// The model repeats the steps of the code; every shared memory access is one atomic step:
/// <c>ObjectAccessor.Begin</c>/<c>BeginSlow</c>/<c>ObjectAccess.End</c>, <c>ObjectAccessor.DeleteObject</c>,
/// <c>HardwareThread.SafePoint</c>/<c>Park</c>/<c>Unpark</c>, <c>GarbageCollector.MarkBatch</c>/<c>TryMoveObject</c>/
/// <c>WaitForPendingDeletion</c>, <c>Globals.WaitForSafePoints</c>, <c>HandleOps</c>. A spin loop is a step that is enabled
/// only when its condition holds. <c>WaitForSafePoints</c> reads "parked" and "seenEpoch" of a thread in one step: both only
/// let the GC go on, so reading them at the moment of the second read loses no behaviour.
/// </para>
/// <para>
/// Checked: a mutator touches only memory of its own object (no use after move, free or overwrite); reads see the last
/// write (no lost write behind a copy); a deleted handle stays zero; no step of the debug asserts fails; no deadlock;
/// at the end every handle points to its object with all flags clear and there is no alive copy without a handle.
/// </para>
/// <para>
/// Limitation: memory is sequentially consistent. Reorderings allowed by the hardware (store-load on x64, more on ARM64)
/// are not modelled: there the argument relies on the fences of <c>Interlocked</c> and <c>Volatile</c> (see stage 2.4 in the plan).
/// The model must be kept in step with the code by hand.
/// </para>
/// </remarks>
internal sealed class ProtocolModel
{
    #region Static
    //Fields of a handle
    private const int HRS = 0, HLock = 1, HUse = 2, HAddr = 3, HSize = 4;

    //Fields of a memory location (the object header and its data)
    private const int LObj = 0, LAlive = 1, LData = 2, LHandle = 3, LSize = 4;

    //Fields of a mutator: seen epoch, parked, operation, phase, loaded handle (4), address, counted, temporary
    private const int MSeen = 0, MParked = 1, MOp = 2, MPhase = 3, MLv = 4, MAddr = 8, MCounted = 9, MTmp = 10, MSize = 11;

    //Fields of the GC: batch, index, phase, phase after the wait, target epoch, waited thread, pending deletion,
    //loaded handle (4), copied location (4)
    private const int GBatch = 0, GIndex = 1, GPhase = 2, GAfter = 3, GTarget = 4, GWaitIndex = 5, GPending = 6, GLv = 7, GCopy = 11, GSize = 15;

    //Phases of the GC
    private const int MarkAlive = 0, MarkRead = 1, MarkCas = 2;
    private const int WaitIncrement = 10, WaitThread = 11;
    private const int TryAlive = 20, TryRead = 21, TryCas = 22, TryUsage = 23, TryPending = 24, CopyRead = 25, CopyWrite = 26, Publish = 27, PublishFailed = 28;
    private const int BatchEnd = 30, Free = 31, Done = 40;

    private sealed class StateComparer : IEqualityComparer<byte[]>
    {
        internal static readonly StateComparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y)
        {
            return x.AsSpan().SequenceEqual(y);
        }

        public int GetHashCode(byte[] state)
        {
            HashCode hash = default;
            hash.AddBytes(state);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// Explores every interleaving of the scenario
    /// </summary>
    internal static ModelResult Check(Scenario scenario, Mutation mutation = Mutation.None)
    {
        return new ProtocolModel(scenario, mutation).Run();
    }
    #endregion

    #region Instance
    private readonly Scenario scenario;
    private readonly Mutation mutation;
    private readonly int mutatorCount;
    private readonly int offsetLocations;
    private readonly int offsetEpoch;
    private readonly int offsetMutators;
    private readonly int offsetCollector;
    private readonly int offsetGhostObject;
    private readonly int offsetGhostData;
    private readonly int stateSize;

    private ProtocolModel(Scenario scenario, Mutation mutation)
    {
        this.scenario = scenario;
        this.mutation = mutation;
        mutatorCount = scenario.Mutators.Length;
        offsetLocations = scenario.HandleCount * HSize;
        offsetEpoch = offsetLocations + scenario.LocationCount * LSize;
        offsetMutators = offsetEpoch + 1;
        offsetCollector = offsetMutators + mutatorCount * MSize;
        offsetGhostObject = offsetCollector + GSize;
        offsetGhostData = offsetGhostObject + scenario.HandleCount;
        stateSize = offsetGhostData + scenario.ObjectCount + 1;
    }

    private bool Has(Mutation flag)
    {
        return (mutation & flag) != 0;
    }

    #region State access
    private static Span<byte> Handle(byte[] s, int h) => s.AsSpan(h * HSize, HSize);
    private Span<byte> Location(byte[] s, int l) => s.AsSpan(offsetLocations + (l - 1) * LSize, LSize);
    private Span<byte> Mutator(byte[] s, int m) => s.AsSpan(offsetMutators + m * MSize, MSize);
    private Span<byte> Collector(byte[] s) => s.AsSpan(offsetCollector, GSize);
    private ref byte GhostObject(byte[] s, int h) => ref s[offsetGhostObject + h];
    private ref byte GhostData(byte[] s, int o) => ref s[offsetGhostData + o];
    private ref byte Epoch(byte[] s) => ref s[offsetEpoch];

    private static string Format(ReadOnlySpan<byte> h)
    {
        return $"[RS={h[HRS]} Lock={h[HLock]} Use={h[HUse]} Addr=L{h[HAddr]}]";
    }

    private static bool Same(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        return a.SequenceEqual(b);
    }
    #endregion

    private byte[] Initial()
    {
        byte[] s = new byte[stateSize];
        for(int index = 0; index < scenario.Objects.Length; index++)
        {
            (int h, int l) = scenario.Objects[index];
            Handle(s, h)[HAddr] = (byte)l;
            Span<byte> location = Location(s, l);
            location[LObj] = (byte)(index + 1);
            location[LAlive] = 1;
            location[LHandle] = (byte)h;
            GhostObject(s, h) = (byte)(index + 1);
        }
        for(int m = 0; m < mutatorCount; m++)
        {
            Mutator(s, m)[MParked] = scenario.StartParked is not null && scenario.StartParked[m] ? (byte)1 : (byte)0;
        }
        Collector(s)[GPhase] = scenario.Collector.Length == 0 ? (byte)Done : (byte)MarkAlive;
        return s;
    }

    private sealed class Frame(byte[] state, string label)
    {
        internal readonly byte[] State = state;
        internal readonly string Label = label;
        internal int NextThread;
        internal bool AnyEnabled;
    }

    private ModelResult Run()
    {
        HashSet<byte[]> visited = new(StateComparer.Instance);
        byte[] initial = Initial();
        visited.Add(initial);
        Stack<Frame> stack = new();
        stack.Push(new Frame(initial, "start"));
        while(stack.Count > 0)
        {
            Frame frame = stack.Peek();
            if(frame.NextThread > mutatorCount)
            {
                if(!frame.AnyEnabled)
                {
                    string? error = CheckFinal(frame.State);
                    if(error is not null)
                    {
                        return Fail(visited.Count, error, stack, null);
                    }
                }
                stack.Pop();
                continue;
            }
            int thread = frame.NextThread++;
            byte[] next = (byte[])frame.State.Clone();
            string? violation = null;
            string label;
            bool enabled = thread < mutatorCount ?
                StepMutator(next, thread, out label, ref violation) :
                StepCollector(next, out label, ref violation);
            if(!enabled)
            {
                continue;
            }
            frame.AnyEnabled = true;
            if(violation is not null)
            {
                return Fail(visited.Count, violation, stack, label);
            }
            if(visited.Add(next))
            {
                stack.Push(new Frame(next, label));
            }
        }
        return new ModelResult(visited.Count, null, []);
    }

    private static ModelResult Fail(long states, string violation, Stack<Frame> stack, string? last)
    {
        List<string> trace = stack.Reverse().Skip(1).Select(frame => frame.Label).ToList();
        if(last is not null)
        {
            trace.Add(last);
        }
        return new ModelResult(states, violation, trace);
    }

    private string? CheckFinal(byte[] s)
    {
        for(int m = 0; m < mutatorCount; m++)
        {
            if(Mutator(s, m)[MOp] <= scenario.Mutators[m].Length)
            {
                return $"Deadlock: mutator {m} is blocked at operation {Mutator(s, m)[MOp]}, phase {Mutator(s, m)[MPhase]}";
            }
        }
        if(Collector(s)[GPhase] != Done)
        {
            return $"Deadlock: GC is blocked at batch {Collector(s)[GBatch]}, phase {Collector(s)[GPhase]}";
        }
        for(int h = 0; h < scenario.HandleCount; h++)
        {
            Span<byte> handle = Handle(s, h);
            int o = GhostObject(s, h);
            if(o == 0)
            {
                if(handle.IndexOfAnyExcept((byte)0) >= 0)
                {
                    return $"Deleted handle {h} is not zero at the end: {Format(handle)}";
                }
                continue;
            }
            if(handle[HRS] != 0 || handle[HLock] != 0 || handle[HUse] != 0 || handle[HAddr] == 0)
            {
                return $"Handle {h} of object {o} is not clean at the end: {Format(handle)}";
            }
            Span<byte> location = Location(s, handle[HAddr]);
            if(location[LObj] != o || location[LAlive] != 1 || location[LData] != GhostData(s, o))
            {
                return $"Handle {h} points to L{handle[HAddr]} = (object {location[LObj]}, alive {location[LAlive]}, data {location[LData]}) " +
                    $"instead of object {o} with data {GhostData(s, o)}";
            }
        }
        for(int l = 1; l <= scenario.LocationCount; l++)
        {
            Span<byte> location = Location(s, l);
            if(location[LAlive] == 0)
            {
                continue;
            }
            bool referenced = false;
            for(int h = 0; h < scenario.HandleCount; h++)
            {
                referenced |= GhostObject(s, h) == location[LObj] && Handle(s, h)[HAddr] == l;
            }
            if(!referenced)
            {
                return $"Alive copy of object {location[LObj]} at L{l} has no handle: it is never reclaimed";
            }
        }
        return null;
    }

    #region Mutator
    private void NextOp(Span<byte> m)
    {
        m[MOp]++;
        m[MPhase] = 0;
    }

    /// <summary>
    /// Checks that the mutator touches memory of its own object
    /// </summary>
    private string? CheckOwn(byte[] s, int thread, int h, int address, string what)
    {
        int o = GhostObject(s, h);
        if(address == 0 || Location(s, address)[LObj] != o)
        {
            return $"Mutator {thread} {what} L{address} that holds object {(address == 0 ? 0 : Location(s, address)[LObj])} instead of object {o}";
        }
        return null;
    }

    private bool StepMutator(byte[] s, int thread, out string label, ref string? violation)
    {
        Span<byte> m = Mutator(s, thread);
        Op[] program = scenario.Mutators[thread];
        int op = m[MOp];
        label = $"M{thread}";
        if(op > program.Length)
        {
            return false;
        }
        if(op == program.Length)
        {
            //End of the program: Park
            return StepPark(s, thread, m, ref label);
        }
        Op current = program[op];
        Span<byte> handle = Handle(s, current.Handle);
        Span<byte> lv = m.Slice(MLv, HSize);
        switch(current.Kind)
        {
            case OpKind.Read:
            case OpKind.Write:
                return StepAccess(s, thread, current, m, handle, lv, ref label, ref violation);
            case OpKind.SafePoint:
                return StepSafePoint(s, m, ref label, then: 0);
            case OpKind.Delete:
                return StepDelete(s, thread, current, m, handle, lv, ref label, ref violation);
            case OpKind.Reuse:
                switch(m[MPhase])
                {
                    case 0:
                        label += $" Reuse: reads handle {current.Handle} {Format(handle)}";
                        if(handle.IndexOfAnyExcept((byte)0) >= 0)
                        {
                            violation = $"Handle {current.Handle} of a deleted object is not zero: {Format(handle)}";
                        }
                        m[MPhase] = 1;
                        return true;
                    case 1:
                    {
                        Span<byte> location = Location(s, current.Location);
                        label += $" Reuse: writes object {current.Object} to L{current.Location}";
                        if(location[LObj] != 0)
                        {
                            violation = $"Mutator {thread} allocates over L{current.Location} that holds object {location[LObj]}";
                        }
                        location[LObj] = (byte)current.Object;
                        location[LAlive] = 1;
                        location[LData] = 0;
                        location[LHandle] = (byte)current.Handle;
                        m[MPhase] = 2;
                        return true;
                    }
                    default:
                        label += $" Reuse: handle {current.Handle} -> L{current.Location}";
                        handle.Clear();
                        handle[HAddr] = (byte)current.Location;
                        GhostObject(s, current.Handle) = (byte)current.Object;
                        GhostData(s, current.Object) = 0;
                        NextOp(m);
                        return true;
                }
            case OpKind.Unpark:
                //Interlocked.Exchange(parked, 0), then SafePoint
                if(m[MPhase] == 0)
                {
                    label += " Unpark: parked = 0";
                    m[MParked] = 0;
                    m[MPhase] = 1;
                    return true;
                }
                return StepSafePoint(s, m, ref label, then: 1);
            default:
                throw new InvalidOperationException();
        }
    }

    /// <summary>
    /// <c>HardwareThread.SafePoint</c>: read the epoch, then publish it. Phases <paramref name="then"/> and the next one
    /// </summary>
    private bool StepSafePoint(byte[] s, Span<byte> m, ref string label, int then)
    {
        if(m[MPhase] == then)
        {
            m[MTmp] = Epoch(s);
            label += $" SafePoint: reads epoch {m[MTmp]}";
            if(m[MTmp] == m[MSeen])
            {
                NextOp(m);
            }
            else
            {
                m[MPhase] = (byte)(then + 1);
            }
            return true;
        }
        label += $" SafePoint: seenEpoch = {m[MTmp]}";
        m[MSeen] = m[MTmp];
        NextOp(m);
        return true;
    }

    private bool StepPark(byte[] s, int thread, Span<byte> m, ref string label)
    {
        switch(m[MPhase])
        {
            case 0:
                m[MTmp] = Epoch(s);
                label += $" Park: reads epoch {m[MTmp]}";
                m[MPhase] = m[MTmp] == m[MSeen] ? (byte)2 : (byte)1;
                return true;
            case 1:
                label += $" Park: seenEpoch = {m[MTmp]}";
                m[MSeen] = m[MTmp];
                m[MPhase] = 2;
                return true;
            default:
                label += " Park: parked = 1";
                m[MParked] = 1;
                m[MOp]++;
                return true;
        }
    }

    private bool StepAccess(byte[] s, int thread, Op current, Span<byte> m, Span<byte> handle, Span<byte> lv, ref string label, ref string? violation)
    {
        string name = current.Kind == OpKind.Read ? "Read" : "Write";
        switch(m[MPhase])
        {
            case 0:
                //Begin: one read of the handle; without "RSFlag" it is the fast path
                handle.CopyTo(lv);
                label += $" {name} Begin: reads {Format(lv)}";
                if(lv[HRS] == 0)
                {
                    m[MAddr] = lv[HAddr];
                    m[MCounted] = 0;
                    m[MPhase] = 4;
                }
                else
                {
                    m[MPhase] = 1;
                }
                return true;
            case 1:
                //BeginSlow: loop head
                handle.CopyTo(lv);
                label += $" {name} BeginSlow: reads {Format(lv)}";
                if(lv[HRS] == 0)
                {
                    m[MAddr] = lv[HAddr];
                    m[MCounted] = 0;
                    m[MPhase] = 4;
                }
                else
                {
                    m[MPhase] = lv[HLock] != 0 ? (byte)2 : (byte)3;
                }
                return true;
            case 2:
                //WaitForUnlock, then read the handle again
                if(handle[HLock] != 0)
                {
                    return false;
                }
                label += $" {name} BeginSlow: unlocked {Format(handle)}";
                m[MPhase] = 1;
                return true;
            case 3:
                //CAS: UsageCount + 1
                if(Same(handle, lv))
                {
                    handle[HUse]++;
                    m[MAddr] = lv[HAddr];
                    m[MCounted] = 1;
                    m[MPhase] = 4;
                    label += $" {name} BeginSlow: CAS UsageCount+1 -> {Format(handle)}";
                }
                else
                {
                    m[MPhase] = 1;
                    label += $" {name} BeginSlow: CAS fails on {Format(handle)}";
                }
                return true;
            case 4:
            {
                violation = CheckOwn(s, thread, current.Handle, m[MAddr], "reads");
                Span<byte> location = Location(s, m[MAddr]);
                m[MTmp] = location[LData];
                label += $" {name}: reads L{m[MAddr]} data {m[MTmp]}";
                int o = GhostObject(s, current.Handle);
                if(violation is null && m[MTmp] != GhostData(s, o))
                {
                    violation = $"Mutator {thread} reads data {m[MTmp]} of object {o} at L{m[MAddr]}, the last write was {GhostData(s, o)}: a write was lost";
                }
                m[MPhase] = current.Kind == OpKind.Write ? (byte)5 : (byte)6;
                return true;
            }
            case 5:
            {
                violation = CheckOwn(s, thread, current.Handle, m[MAddr], "writes");
                int value = m[MTmp] + 1;
                Location(s, m[MAddr])[LData] = (byte)value;
                GhostData(s, GhostObject(s, current.Handle)) = (byte)value;
                label += $" {name}: writes L{m[MAddr]} data {value}";
                m[MPhase] = 6;
                return true;
            }
            case 6:
                //End: the fast path touches no shared memory
                if(m[MCounted] == 0)
                {
                    label += $" {name} End (fast path)";
                    NextOp(m);
                    return true;
                }
                handle.CopyTo(lv);
                label += $" {name} EndSlow: reads {Format(lv)}";
                if(lv[HUse] == 0)
                {
                    violation = "Usage count decremented below zero";
                }
                m[MPhase] = 7;
                return true;
            default:
                if(Same(handle, lv))
                {
                    handle[HUse]--;
                    label += $" {name} EndSlow: CAS UsageCount-1 -> {Format(handle)}";
                    NextOp(m);
                }
                else
                {
                    label += $" {name} EndSlow: CAS fails on {Format(handle)}";
                    m[MPhase] = 6;
                }
                return true;
        }
    }

    private bool StepDelete(byte[] s, int thread, Op current, Span<byte> m, Span<byte> handle, Span<byte> lv, ref string label, ref string? violation)
    {
        switch(m[MPhase])
        {
            case 0:
                handle.CopyTo(lv);
                label += $" Delete: reads {Format(lv)}";
                if(lv[HLock] != 0)
                {
                    m[MPhase] = 1;
                }
                else if(Has(Mutation.DeleteMarksDeadFirst))
                {
                    m[MPhase] = 5;
                }
                else
                {
                    m[MPhase] = 2;
                }
                return true;
            case 1:
                if(handle[HLock] != 0)
                {
                    return false;
                }
                label += " Delete: unlocked";
                m[MPhase] = 0;
                return true;
            case 2:
                if(!Same(handle, lv))
                {
                    label += $" Delete: CAS fails on {Format(handle)}";
                    m[MPhase] = 0;
                    return true;
                }
                if(lv[HUse] != 0)
                {
                    violation = "Object is deleted while other mutators use it";
                }
                handle.Clear();
                m[MAddr] = lv[HAddr];
                label += $" Delete: CAS handle = 0 (object at L{m[MAddr]})";
                m[MPhase] = 3;
                return true;
            case 3:
                //Reads the length for the dead byte counter
                violation = CheckOwn(s, thread, current.Handle, m[MAddr], "reads the length of");
                label += $" Delete: reads the length at L{m[MAddr]}";
                m[MPhase] = 4;
                return true;
            case 4:
                violation = CheckOwn(s, thread, current.Handle, m[MAddr], "writes Alive = false to");
                Location(s, m[MAddr])[LAlive] = 0;
                GhostObject(s, current.Handle) = 0;
                label += $" Delete: L{m[MAddr]} Alive = false";
                NextOp(m);
                return true;
            case 5:
                //Mutation: Alive = false first, then zero the handle
                violation = CheckOwn(s, thread, current.Handle, lv[HAddr], "writes Alive = false to");
                Location(s, lv[HAddr])[LAlive] = 0;
                label += $" Delete (mutation): L{lv[HAddr]} Alive = false";
                m[MPhase] = 6;
                return true;
            case 6:
                if(handle[HLock] != 0)
                {
                    return false;
                }
                if(!Same(handle, lv))
                {
                    handle.CopyTo(lv);
                    label += $" Delete (mutation): CAS fails, reads {Format(lv)}";
                    return true;
                }
                handle.Clear();
                GhostObject(s, current.Handle) = 0;
                label += " Delete (mutation): CAS handle = 0";
                NextOp(m);
                return true;
            default:
                throw new InvalidOperationException();
        }
    }
    #endregion

    #region Collector
    private void StartWait(Span<byte> g, int after)
    {
        g[GAfter] = (byte)after;
        g[GPhase] = WaitIncrement;
    }

    private bool StepCollector(byte[] s, out string label, ref string? violation)
    {
        Span<byte> g = Collector(s);
        label = "GC";
        if(g[GPhase] == Done)
        {
            return false;
        }
        Batch batch = scenario.Collector[g[GBatch]];
        Move move = g[GIndex] < batch.Moves.Length ? batch.Moves[g[GIndex]] : default;
        Span<byte> lv = g.Slice(GLv, HSize);
        switch(g[GPhase])
        {
            case MarkAlive:
            {
                if(g[GIndex] == batch.Moves.Length)
                {
                    g[GIndex] = 0;
                    label += " MarkBatch done";
                    if(Has(Mutation.NoSafePointAfterMark))
                    {
                        g[GPhase] = TryAlive;
                    }
                    else
                    {
                        StartWait(g, TryAlive);
                    }
                    return true;
                }
                Span<byte> header = Location(s, move.Source);
                label += $" MarkBatch: reads header L{move.Source} (alive {header[LAlive]})";
                if(header[LAlive] == 0)
                {
                    g[GIndex]++;
                }
                else
                {
                    g[GPhase] = MarkRead;
                }
                return true;
            }
            case MarkRead:
            {
                //TrySetRS: loop head
                Span<byte> handle = Handle(s, Location(s, move.Source)[LHandle]);
                handle.CopyTo(lv);
                label += $" TrySetRS: reads {Format(lv)}";
                if((lv[HAddr] != move.Source && !Has(Mutation.NoAddressCheck)) || lv[HRS] != 0)
                {
                    g[GIndex]++;
                    g[GPhase] = MarkAlive;
                }
                else
                {
                    g[GPhase] = MarkCas;
                }
                return true;
            }
            case MarkCas:
            {
                Span<byte> handle = Handle(s, Location(s, move.Source)[LHandle]);
                if(Same(handle, lv))
                {
                    handle[HRS] = 1;
                    label += $" TrySetRS: CAS -> {Format(handle)}";
                    g[GIndex]++;
                    g[GPhase] = MarkAlive;
                }
                else
                {
                    label += $" TrySetRS: CAS fails on {Format(handle)}";
                    g[GPhase] = MarkRead;
                }
                return true;
            }
            case WaitIncrement:
                Epoch(s)++;
                g[GTarget] = Epoch(s);
                g[GWaitIndex] = 0;
                g[GPhase] = WaitThread;
                label += $" WaitForSafePoints: epoch = {g[GTarget]}";
                return true;
            case WaitThread:
            {
                if(g[GWaitIndex] == mutatorCount)
                {
                    g[GPhase] = g[GAfter];
                    label += " WaitForSafePoints done";
                    return true;
                }
                Span<byte> m = Mutator(s, g[GWaitIndex]);
                if(m[MParked] == 0 && m[MSeen] < g[GTarget])
                {
                    return false;
                }
                label += $" WaitForSafePoints: mutator {g[GWaitIndex]} is {(m[MParked] != 0 ? "parked" : "at the epoch")}";
                g[GWaitIndex]++;
                return true;
            }
            case TryAlive:
            {
                if(g[GIndex] == batch.Moves.Length)
                {
                    g[GPhase] = BatchEnd;
                    label += " Batch moved";
                    return true;
                }
                Span<byte> header = Location(s, move.Source);
                label += $" TryMoveObject: reads header L{move.Source} (alive {header[LAlive]})";
                if(header[LAlive] == 0)
                {
                    g[GIndex]++;
                }
                else
                {
                    g[GPhase] = TryPending;
                }
                return true;
            }
            case TryRead:
            {
                //TryLock: loop head
                Span<byte> handle = Handle(s, Location(s, move.Source)[LHandle]);
                handle.CopyTo(lv);
                label += $" TryLock: reads {Format(lv)}";
                if((lv[HAddr] != move.Source && !Has(Mutation.NoAddressCheck)) || lv[HRS] == 0)
                {
                    label += ": deleted, pending deletion";
                    g[GPending] = 1;
                    g[GIndex]++;
                    g[GPhase] = TryAlive;
                }
                else
                {
                    if(lv[HLock] != 0)
                    {
                        violation = "Handle is already locked: there must be only one GC thread";
                    }
                    g[GPhase] = TryCas;
                }
                return true;
            }
            case TryCas:
            {
                Span<byte> handle = Handle(s, Location(s, move.Source)[LHandle]);
                if(Same(handle, lv))
                {
                    handle[HLock] = 1;
                    label += $" TryLock: CAS -> {Format(handle)}";
                    g[GPhase] = TryUsage;
                }
                else
                {
                    label += $" TryLock: CAS fails on {Format(handle)}";
                    g[GPhase] = TryRead;
                }
                return true;
            }
            case TryUsage:
            {
                Span<byte> handle = Handle(s, Location(s, move.Source)[LHandle]);
                if(handle[HUse] != 0 && !Has(Mutation.NoUsageWait))
                {
                    return false;
                }
                label += " TryMoveObject: UsageCount is 0";
                if(Has(Mutation.WaitWhileLocked) && g[GPending] != 0)
                {
                    //The old order: the wait for pending deletions while the handle is locked
                    g[GPending] = 0;
                    label += ", WaitForPendingDeletion (locked)";
                    StartWait(g, CopyRead);
                    return true;
                }
                g[GPhase] = CopyRead;
                return true;
            }
            case TryPending:
            {
                //WaitForPendingDeletion before the lock, if HandleOps.IsMarked
                if(g[GPending] == 0)
                {
                    label += " TryMoveObject: no pending deletion";
                    g[GPhase] = TryRead;
                    return true;
                }
                Span<byte> handle = Handle(s, Location(s, move.Source)[LHandle]);
                label += $" IsMarked: reads {Format(handle)}";
                if(handle[HAddr] == move.Source && handle[HRS] != 0 && !Has(Mutation.NoPendingDeletionWait | Mutation.WaitWhileLocked))
                {
                    g[GPending] = 0;
                    label += ", WaitForPendingDeletion";
                    StartWait(g, TryRead);
                    return true;
                }
                g[GPhase] = TryRead;
                return true;
            }
            case CopyRead:
                Location(s, move.Source).CopyTo(g.Slice(GCopy, LSize));
                label += $" Copy: reads L{move.Source} (data {g[GCopy + LData]})";
                g[GPhase] = CopyWrite;
                return true;
            case CopyWrite:
                g.Slice(GCopy, LSize).CopyTo(Location(s, move.Destination));
                label += $" Copy: writes L{move.Destination}";
                g[GPhase] = Publish;
                return true;
            case Publish:
            {
                int h = Location(s, move.Source)[LHandle];
                Span<byte> handle = Handle(s, h);
                ReadOnlySpan<byte> expected = [1, 1, 0, (byte)move.Source];
                if(Same(handle, expected))
                {
                    handle.Clear();
                    handle[HAddr] = (byte)move.Destination;
                    label += $" TryPublish: handle {h} -> L{move.Destination}";
                    g[GIndex]++;
                    g[GPhase] = TryAlive;
                }
                else
                {
                    label += $" TryPublish fails on {Format(handle)}";
                    g[GPhase] = PublishFailed;
                }
                return true;
            }
            case PublishFailed:
                Location(s, move.Destination)[LAlive] = 0;
                label += $" TryPublish failed: L{move.Destination} Alive = false";
                g[GIndex]++;
                g[GPhase] = TryAlive;
                return true;
            case BatchEnd:
                //WaitForPendingDeletion before the memory of the batch is freed or reused
                //(the code waits at the end of a collection; a batch without frees leaves it to the next copy)
                g[GIndex] = 0;
                if(g[GPending] != 0 && !Has(Mutation.NoPendingDeletionWait) &&
                    (batch.Frees.Length > 0 || g[GBatch] == scenario.Collector.Length - 1))
                {
                    g[GPending] = 0;
                    label += " WaitForPendingDeletion";
                    StartWait(g, Free);
                    return true;
                }
                label += " Batch end";
                g[GPhase] = Free;
                return true;
            case Free:
                if(g[GIndex] == batch.Frees.Length)
                {
                    g[GIndex] = 0;
                    g[GBatch]++;
                    g[GPhase] = g[GBatch] == scenario.Collector.Length ? (byte)Done : (byte)MarkAlive;
                    label += g[GPhase] == Done ? " Done" : " Next batch";
                    return true;
                }
                int free = batch.Frees[g[GIndex]];
                Location(s, free).Clear();
                label += $" Frees L{free} (reused memory)";
                g[GIndex]++;
                return true;
            default:
                throw new InvalidOperationException();
        }
    }
    #endregion
    #endregion
}
