namespace Ubytec.Language.Portable;

using Interval = PortableCausalBoundary.UniformInterval;

internal abstract partial class PortableSymbolicCausalBoundary
{
    private static ulong Gcd(ulong a, ulong b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    private static ulong Difference(ulong a, ulong b) => a >= b ? a - b : b - a;
    private ulong First(Interval run) => checked((ulong)(run.Start * Stride + Residue));
    private ulong Last(Interval run) => checked((ulong)((run.End - 1) * Stride + Residue));

    private static UInt128 CeilCoordinate(UInt128 dimension, ulong stride, ulong residue) =>
        dimension <= residue ? 0 : (dimension - residue + stride - 1) / stride;

    // Exact cross-coordinate inclusion. A non-singleton run can be
    // contained in one residue class only if its step is divisible
    // by the containing lattice's step. Then project each containing
    // extent onto the requested coordinates and check all gaps.
    private bool CoversDifferentLattice(PortableSymbolicCausalBoundary other)
    {
        var available = Runs;
        foreach (var requested in other.Runs)
        {
            if (requested.End - requested.Start == 1)
            {
                if (Counter(other.First(requested)) < requested.Counter) return false;
                continue;
            }
            if (other.Stride % Stride != 0 || other.First(requested) % Stride != Residue)
                return false;
            UInt128 cursor = requested.Start;
            foreach (var run in available)
            {
                UInt128 end = CeilCoordinate((UInt128)Last(run) + 1, other.Stride, other.Residue);
                if (end <= cursor) continue;
                UInt128 start = CeilCoordinate(First(run), other.Stride, other.Residue);
                if (start > cursor || run.Counter < requested.Counter) return false;
                cursor = UInt128.Min(end, requested.End);
                if (cursor == requested.End) break;
            }
            if (cursor != requested.End) return false;
        }
        return true;
    }

    // GCD of actual occupied coordinate differences, not just of the
    // declared strides. A singleton imposes no stride constraint.
    private ulong ConstrainStep(ulong origin, ulong step)
    {
        foreach (var run in Runs)
        {
            step = Gcd(step, Difference(origin, First(run)));
            if (run.End - run.Start > 1) step = Gcd(step, Stride);
            if (step == 1) break;
        }
        return step;
    }

    private PortableSymbolicCausalBoundary? TryJoinDifferentLattices(PortableSymbolicCausalBoundary other)
    {
        if (CoversDifferentLattice(other)) return this;
        if (other.CoversDifferentLattice(this)) return other;
        ulong origin = Math.Min(First(Runs[0]), other.First(other.Runs[0]));
        ulong step = other.ConstrainStep(origin, ConstrainStep(origin, 0));
        if (step == 0) step = 1;
        ulong residue = origin % step;

        // Two disjoint constant runs can fill a common lattice exactly.
        // Containment in the new lattice is established by the GCD;
        // equality of finite cardinalities proves that there are no
        // holes. Disjointness is proved by range or congruence, never
        // guessed from the endpoints. No per-individual enumeration.
        if (Runs.Length == 1 && other.Runs.Length == 1)
        {
            var a = Runs[0]; var b = other.Runs[0];
            ulong aFirst = First(a), aLast = Last(a);
            ulong bFirst = other.First(b), bLast = other.Last(b);
            ulong divisor = Gcd(Stride, other.Stride);
            bool disjoint = aLast < bFirst || bLast < aFirst ||
                aFirst % divisor != bFirst % divisor;
            if (disjoint && a.Counter == b.Counter)
            {
                UInt128 start = (origin - residue) / step;
                UInt128 end = (UInt128)((Math.Max(aLast, bLast) - residue) / step) + 1;
                if (end - start == (a.End - a.Start) + (b.End - b.Start))
                    return new Inline(Session, step, residue, new(start, end, a.Counter));
            }
        }

        // Rebase each operand exactly. A run whose step changes may
        // require separated singleton runs; bound that expansion by
        // the existing hot representation budget. A rejected candidate
        // falls back to radix; it does not truncate any dimension.
        var left = TryRebase(step, residue);
        if (left is null) return null;
        var right = other.TryRebase(step, residue);
        return right is null ? null : left.TryJoin(right);
    }

    private PortableSymbolicCausalBoundary? TryRebase(ulong step, ulong residue)
    {
        if (Stride == step && Residue == residue) return this;
        Span<Interval> result = stackalloc Interval[RunBudget];
        int used = 0;
        foreach (var run in Runs)
        {
            ulong first = First(run);
            UInt128 start = (first - residue) / step;
            UInt128 length = run.End - run.Start;
            if (length == 1 || Stride == step)
            {
                if (!Append(result, ref used, start, start + length, run.Counter)) return null;
                continue;
            }
            if (length > RunBudget) return null;
            ulong increment = Stride / step;
            for (UInt128 i = 0; i < length; ++i)
            {
                UInt128 q = start + i * increment;
                if (!Append(result, ref used, q, q + 1, run.Counter)) return null;
            }
        }
        return used <= 1 ? new Inline(Session, step, residue, used == 0 ? default : result[0])
            : new Multiple(Session, step, residue, result[..used].ToArray());
    }
}
