namespace Ubytec.Language.Portable;

using Interval = PortableCausalBoundary.UniformInterval;

// Immutable working surface with an exact common coordinate lattice.
// Zero is implicit. This is not a new authority or wire boundary.
// A nullable result from TryJoin/TryTick requests radix fallback;
// it never indicates an invalid event or a truncated causal history.
internal sealed class PortableSymbolicCausalBoundary
{
    internal const int RunBudget = 16;
    private readonly Interval[] runs;
    internal Guid Session { get; }
    internal ulong Stride { get; }
    internal ulong Residue { get; }
    internal ReadOnlySpan<Interval> Runs => runs;

    private PortableSymbolicCausalBoundary(Guid session, ulong stride, ulong residue, Interval[] runs)
    {
        Session = session; Stride = stride; Residue = residue; this.runs = runs;
    }

    internal static PortableSymbolicCausalBoundary Empty(Guid session) =>
        Create(session, 1, 0, []);

    internal static PortableSymbolicCausalBoundary Create(Guid session, ulong stride, ulong residue,
        ReadOnlySpan<Interval> source)
    {
        if (session == Guid.Empty || stride == 0 || residue >= stride)
            throw new ArgumentException("Invalid symbolic causal domain.");
        UInt128 maximum = (UInt128)((ulong.MaxValue - residue) / stride) + 1;
        UInt128 end = 0;
        var normalized = new List<Interval>();
        foreach (var run in source)
        {
            if (run == Interval.Empty) continue;
            if (run.Start < end || run.Start >= run.End || run.End > maximum || run.Counter == 0)
                throw new InvalidDataException("Invalid symbolic causal interval.");
            Append(normalized, run.Start, run.End, run.Counter);
            end = run.End;
        }
        return new(session, stride, residue, normalized.ToArray());
    }

    private static void Append(List<Interval> result, UInt128 start, UInt128 end, ulong value)
    {
        if (start >= end || value == 0) return;
        if (result.Count > 0 && result[^1].End == start && result[^1].Counter == value)
            result[^1] = result[^1] with { End = end };
        else result.Add(new(start, end, value));
    }

    internal ulong Counter(ulong dimension)
    {
        if (dimension % Stride != Residue) return 0;
        UInt128 q = (dimension - Residue) / Stride;
        int lo = 0, hi = runs.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var run = runs[mid];
            if (q < run.Start) hi = mid;
            else if (q >= run.End) lo = mid + 1;
            else return run.Counter;
        }
        return 0;
    }

    // Sweep only discontinuities, not individuals. Output maximal
    // disjoint constant runs. A large dense interval is constant work.
    internal PortableSymbolicCausalBoundary? TryJoin(PortableSymbolicCausalBoundary other)
    {
        if (Session != other.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (ReferenceEquals(this, other) || other.runs.Length == 0) return this;
        if (runs.Length == 0) return other;
        if (Stride != other.Stride || Residue != other.Residue) return null;
        var result = new List<Interval>(Math.Min(RunBudget + 1, runs.Length + other.runs.Length));
        int a = 0, b = 0;
        UInt128 cursor = UInt128.Min(runs[0].Start, other.runs[0].Start);
        UInt128 infinity = (UInt128)1 << 64;
        while (a < runs.Length || b < other.runs.Length)
        {
            if (a < runs.Length && runs[a].End <= cursor) ++a;
            if (b < other.runs.Length && other.runs[b].End <= cursor) ++b;
            bool inA = a < runs.Length && runs[a].Start <= cursor;
            bool inB = b < other.runs.Length && other.runs[b].Start <= cursor;
            UInt128 nextA = a == runs.Length ? infinity : inA ? runs[a].End : runs[a].Start;
            UInt128 nextB = b == other.runs.Length ? infinity : inB ? other.runs[b].End : other.runs[b].Start;
            UInt128 next = UInt128.Min(nextA, nextB);
            Append(result, cursor, next, Math.Max(inA ? runs[a].Counter : 0, inB ? other.runs[b].Counter : 0));
            if (result.Count > RunBudget) return null;
            if (next == infinity) break;
            cursor = next;
        }
        if (runs.AsSpan().SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(result))) return this;
        if (other.runs.AsSpan().SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(result))) return other;
        return new(Session, Stride, Residue, result.ToArray());
    }

    internal PortableSymbolicCausalBoundary? TryTick(ulong dimension)
    {
        if (dimension % Stride != Residue) return null;
        UInt128 q = (dimension - Residue) / Stride;
        // Most hot chains have exactly one interval. Avoid allocating
        // a temporary overlay state, sweep list and backing array.
        if (runs.Length == 0)
            return new(Session, Stride, Residue, [new(q, q + 1, 1)]);
        if (runs.Length == 1)
        {
            var run = runs[0];
            if (q == run.End && run.Counter == 1)
                return new(Session, Stride, Residue, [run with { End = q + 1 }]);
            if (q + 1 == run.Start && run.Counter == 1)
                return new(Session, Stride, Residue, [run with { Start = q }]);
            if (q == run.Start && q + 1 == run.End)
                return new(Session, Stride, Residue, [run with { Counter = checked(run.Counter + 1) }]);
        }
        ulong value = checked(Counter(dimension) + 1);
        return TryJoin(new(Session, Stride, Residue, [new(q, q + 1, value)]));
    }

    internal PortableCausalBoundary ToRadix()
    {
        // Sparse input comes from existing validated lattice rows or
        // bounded hot operations. Avoid treating the wire codec's 2048
        // lane policy as an execution limit. Chunk large sparse runs.
        var result = PortableCausalBoundary.Empty(Session);
        if (Stride == 1) return result.JoinSymbolic(1, 0, runs);
        foreach (var run in runs)
            for (UInt128 start = run.Start; start < run.End;)
            {
                UInt128 end = UInt128.Min(run.End, start + PortableCausalBoundary.LatticeExpansion);
                result = result.JoinSymbolic(Stride, Residue, [new(start, end, run.Counter)]);
                start = end;
            }
        return result;
    }
}
