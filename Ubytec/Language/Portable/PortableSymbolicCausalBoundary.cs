using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

using Interval = PortableCausalBoundary.UniformInterval;

// Immutable working surface with an exact common coordinate lattice.
// Zero is implicit. This is not a new authority or wire boundary.
// A nullable result from TryJoin/TryTick requests radix fallback;
// it never indicates an invalid event or a truncated causal history.
internal abstract partial class PortableSymbolicCausalBoundary
{
    internal const int RunBudget = 16;
    internal Guid Session { get; }
    internal ulong Stride { get; }
    internal ulong Residue { get; }
    internal abstract ReadOnlySpan<Interval> Runs { get; }

    private PortableSymbolicCausalBoundary(Guid session, ulong stride, ulong residue)
    {
        Session = session; Stride = stride; Residue = residue;
    }

    // One allocation for the common empty/single-run case. The span
    // borrows the inline field of an immutable managed object, never
    // an escaped stack temporary. Only the multi-run variant has an array.
    private sealed class Inline(Guid session, ulong stride, ulong residue, Interval interval)
        : PortableSymbolicCausalBoundary(session, stride, residue)
    {
        // Private field is initialized once and never mutated. ref rather
        // than in keeps CreateReadOnlySpan compatible across target SDKs.
        private Interval value = interval;
        internal override ReadOnlySpan<Interval> Runs =>
            value.Counter == 0 ? ReadOnlySpan<Interval>.Empty : MemoryMarshal.CreateReadOnlySpan(ref value, 1);
    }

    private sealed class Multiple(Guid session, ulong stride, ulong residue, Interval[] runs)
        : PortableSymbolicCausalBoundary(session, stride, residue)
    {
        internal override ReadOnlySpan<Interval> Runs => runs;
    }

    private PortableSymbolicCausalBoundary WithRuns(ReadOnlySpan<Interval> runs) =>
        runs.Length <= 1 ? new Inline(Session, Stride, Residue, runs.Length == 0 ? default : runs[0])
            : new Multiple(Session, Stride, Residue, runs.ToArray());

    internal static PortableSymbolicCausalBoundary Empty(Guid session)
    {
        if (session == Guid.Empty) throw new ArgumentException("Invalid symbolic causal domain.");
        return new Inline(session, 1, 0, default);
    }

    internal static PortableSymbolicCausalBoundary Create(Guid session, ulong stride, ulong residue,
        ReadOnlySpan<Interval> source)
    {
        if (session == Guid.Empty || stride == 0 || residue >= stride)
            throw new ArgumentException("Invalid symbolic causal domain.");
        UInt128 maximum = (UInt128)((ulong.MaxValue - residue) / stride) + 1;
        UInt128 end = 0;
        // Creation accepts arbitrary validated input. The hot operation
        // budget is not a limit on the public shape or the causal domain.
        Span<Interval> normalized = source.Length <= RunBudget
            ? stackalloc Interval[RunBudget] : new Interval[source.Length];
        int used = 0;
        foreach (var run in source)
        {
            if (run == Interval.Empty) continue;
            if (run.Start < end || run.Start >= run.End || run.End > maximum || run.Counter == 0)
                throw new InvalidDataException("Invalid symbolic causal interval.");
            Append(normalized, ref used, run.Start, run.End, run.Counter);
            end = run.End;
        }
        return used <= 1 ? new Inline(session, stride, residue, used == 0 ? default : normalized[0])
            : new Multiple(session, stride, residue, normalized[..used].ToArray());
    }

    // Appends to a bounded, normalized scratch span. Once the number
    // of disjoint runs exceeds capacity, subsequent ordered runs cannot
    // reduce it. Returning false requests the exact radix fallback.
    private static bool Append(Span<Interval> result, ref int used, UInt128 start, UInt128 end, ulong value)
    {
        if (start >= end || value == 0) return true;
        if (used > 0 && result[used - 1].End == start && result[used - 1].Counter == value)
            result[used - 1] = result[used - 1] with { End = end };
        else
        {
            if (used == result.Length) return false;
            result[used++] = new(start, end, value);
        }
        return true;
    }

    internal ulong Counter(ulong dimension)
    {
        if (Stride != 1 && dimension % Stride != Residue) return 0;
        UInt128 q = Stride == 1 ? dimension : (dimension - Residue) / Stride;
        var runs = Runs;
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
    // disjoint constant runs. Stack scratch eliminates temporary heap
    // allocations on both successful dominance checks and fallbacks.
    internal PortableSymbolicCausalBoundary? TryJoin(PortableSymbolicCausalBoundary other)
    {
        if (Session != other.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (ReferenceEquals(this, other)) return this;
        var left = Runs;
        var right = other.Runs;
        if (right.Length == 0) return this;
        if (left.Length == 0) return other;
        if (Stride != other.Stride || Residue != other.Residue) return TryJoinDifferentLattices(other);
        if (left.Length == 1 && right.Length == 1)
        {
            var aRun = left[0]; var bRun = right[0];
            if (aRun.Start <= bRun.Start && aRun.End >= bRun.End && aRun.Counter >= bRun.Counter)
                return this;
            if (bRun.Start <= aRun.Start && bRun.End >= aRun.End && bRun.Counter >= aRun.Counter)
                return other;
            if (aRun.Counter == bRun.Counter && aRun.End >= bRun.Start && bRun.End >= aRun.Start)
                return new Inline(Session, Stride, Residue,
                    new(UInt128.Min(aRun.Start, bRun.Start), UInt128.Max(aRun.End, bRun.End), aRun.Counter));
        }
        Span<Interval> result = stackalloc Interval[RunBudget];
        int used = 0, a = 0, b = 0;
        UInt128 cursor = UInt128.Min(left[0].Start, right[0].Start);
        UInt128 infinity = (UInt128)1 << 64;
        while (a < left.Length || b < right.Length)
        {
            if (a < left.Length && left[a].End <= cursor) ++a;
            if (b < right.Length && right[b].End <= cursor) ++b;
            bool inA = a < left.Length && left[a].Start <= cursor;
            bool inB = b < right.Length && right[b].Start <= cursor;
            UInt128 nextA = a == left.Length ? infinity : inA ? left[a].End : left[a].Start;
            UInt128 nextB = b == right.Length ? infinity : inB ? right[b].End : right[b].Start;
            UInt128 next = UInt128.Min(nextA, nextB);
            if (!Append(result, ref used, cursor, next,
                Math.Max(inA ? left[a].Counter : 0, inB ? right[b].Counter : 0))) return null;
            if (next == infinity) break;
            cursor = next;
        }
        if (left.SequenceEqual(result[..used])) return this;
        if (right.SequenceEqual(result[..used])) return other;
        return WithRuns(result[..used]);
    }

    internal PortableSymbolicCausalBoundary? TryTick(ulong dimension)
    {
        if (Stride != 1 && dimension % Stride != Residue)
            return TryJoin(new Inline(Session, 1, 0, new(dimension, (UInt128)dimension + 1, 1)));
        UInt128 q = Stride == 1 ? dimension : (dimension - Residue) / Stride;
        var runs = Runs;
        if (runs.Length == 0)
            return new Inline(Session, Stride, Residue, new(q, q + 1, 1));
        if (runs.Length == 1)
        {
            var run = runs[0];
            if (q == run.End && run.Counter == 1)
                return new Inline(Session, Stride, Residue, run with { End = q + 1 });
            if (q + 1 == run.Start && run.Counter == 1)
                return new Inline(Session, Stride, Residue, run with { Start = q });
            if (q == run.Start && q + 1 == run.End)
                return new Inline(Session, Stride, Residue, run with { Counter = checked(run.Counter + 1) });
        }

        // Specialized singleton overlay: only the containing interval
        // (if any) can split. Normalize its immediate neighbors as we
        // copy the ordered runs once; no temporary state or generic join.
        Span<Interval> result = stackalloc Interval[RunBudget];
        int used = 0;
        bool inserted = false;
        foreach (var run in runs)
        {
            if (!inserted && q < run.End)
            {
                if (q < run.Start)
                {
                    if (!Append(result, ref used, q, q + 1, 1)) return null;
                }
                else
                {
                    ulong incremented = checked(run.Counter + 1);
                    if (!Append(result, ref used, run.Start, q, run.Counter) ||
                        !Append(result, ref used, q, q + 1, incremented) ||
                        !Append(result, ref used, q + 1, run.End, run.Counter)) return null;
                    inserted = true;
                    continue;
                }
                inserted = true;
            }
            if (!Append(result, ref used, run.Start, run.End, run.Counter)) return null;
        }
        if (!inserted && !Append(result, ref used, q, q + 1, 1)) return null;
        return WithRuns(result[..used]);
    }

    internal PortableCausalBoundary ToRadix() => JoinIntoRadix(PortableCausalBoundary.Empty(Session));

    internal PortableCausalBoundary JoinIntoRadix(PortableCausalBoundary result)
    {
        if (result.Session != Session) throw new InvalidOperationException("Incompatible causal sessions.");
        // Sparse input comes from existing validated lattice rows or
        // bounded hot operations. Avoid treating the wire codec's 2048
        // lane policy as an execution limit. Chunk large sparse runs.
        var runs = Runs;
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
