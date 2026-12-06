namespace Ubytec.Language.Portable;

// Exact finite maximum of symbolic lattice surfaces. Different residue
// classes may overlap; the counter is their maximum, never their sum.
// This is an optional working representation, not a new wire format.
// A single component needs no heap wrapper or component array.
internal readonly struct PortableCompositeCausalBoundary
{
    internal const int ComponentBudget = 8;
    private readonly PortableSymbolicCausalBoundary first;
    private readonly PortableSymbolicCausalBoundary[]? many;

    internal PortableCompositeCausalBoundary(PortableSymbolicCausalBoundary state)
    {
        ArgumentNullException.ThrowIfNull(state);
        first = state; many = null;
    }

    private PortableCompositeCausalBoundary(PortableSymbolicCausalBoundary[] components)
    {
        first = components[0]; many = components;
    }

    internal Guid Session => first.Session;
    internal int ComponentCount => many?.Length ?? 1;
    internal PortableSymbolicCausalBoundary? Single => many is null ? first : null;
    private PortableSymbolicCausalBoundary Component(int i) => many is null ? first : many[i];

    internal static PortableCompositeCausalBoundary Empty(Guid session) =>
        new(PortableSymbolicCausalBoundary.Empty(session));

    internal ulong Counter(ulong dimension)
    {
        ulong value = first.Counter(dimension);
        if (many is not null)
            for (int i = 1; i < many.Length; ++i)
                value = Math.Max(value, many[i].Counter(dimension));
        return value;
    }

    internal PortableCompositeCausalBoundary? TryJoin(PortableCompositeCausalBoundary other)
    {
        if (Session != other.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (ReferenceEquals(first, other.first) && ReferenceEquals(many, other.many)) return this;
        if (many is null && first.Runs.Length == 0) return other;
        if (other.many is null && other.first.Runs.Length == 0) return this;
        if (many is null && other.many is null)
        {
            if (first.TryJoin(other.first) is { } merged)
                return new PortableCompositeCausalBoundary(merged);
            return new PortableCompositeCausalBoundary([first, other.first]);
        }

        // Every successful pair fusion replaces two components with
        // their exact maximum, including cross-lattice dominance.
        // Restart against the remaining components after a fusion.
        // At most 2*ComponentBudget temporary references; no expansion
        // proportional to the number of represented individuals.
        var work = new PortableSymbolicCausalBoundary[ComponentCount + other.ComponentCount];
        int used = 0;
        for (int i = 0; i < ComponentCount; ++i) work[used++] = Component(i);
        for (int i = 0; i < other.ComponentCount; ++i)
        {
            var next = other.Component(i);
            for (int j = 0; j < used;)
            {
                if (work[j].TryJoin(next) is not { } joined) { ++j; continue; }
                next = joined;
                work[j] = work[--used];
                j = 0;
            }
            work[used++] = next;
        }
        // Only pay for a collective proof when the cheap pairwise
        // reduction would otherwise force materialization. Remove one
        // at a time: simultaneous removal of redundant generators is
        // not sound. Budget exhaustion keeps the ordinary exact fallback.
        if (used > ComponentBudget)
        {
            int budget = PortableCollectiveCausalCoverage.ProofBudget;
            for (int i = 0; i < used && used > ComponentBudget && budget > 0;)
            {
                if (PortableCollectiveCausalCoverage.Prove(work[i], work.AsSpan(0, used), i, ref budget)
                    == CollectiveCoverageResult.Covered)
                {
                    --used;
                    Array.Copy(work, i + 1, work, i, used - i);
                }
                else ++i;
            }
            if (used > ComponentBudget) return null;
        }
        return used == 1 ? new PortableCompositeCausalBoundary(work[0])
            : new PortableCompositeCausalBoundary(work.AsSpan(0, used).ToArray());
    }

    internal PortableCompositeCausalBoundary? TryTick(ulong dimension)
    {
        if (many is null && first.TryTick(dimension) is { } ticked)
            return new PortableCompositeCausalBoundary(ticked);
        // Increment the maximum, not each component's counter. This
        // singleton overlay is exact even at intersecting residues.
        ulong value = checked(Counter(dimension) + 1);
        var overlay = PortableSymbolicCausalBoundary.Create(Session, 1, 0,
            [new(dimension, (UInt128)dimension + 1, value)]);
        return TryJoin(new PortableCompositeCausalBoundary(overlay));
    }

    internal PortableCausalBoundary ToRadix()
    {
        var result = PortableCausalBoundary.Empty(Session);
        for (int i = 0; i < ComponentCount; ++i)
            result = Component(i).JoinIntoRadix(result);
        return result;
    }

    // Conservative coordinate envelope and exact maximum counter for
    // branch-and-bound point queries. No lattice is expanded.
    internal (ulong Min, ulong Max, ulong Ceiling) Bounds()
    {
        ulong min = ulong.MaxValue, max = 0, ceiling = 0;
        for (int i = 0; i < ComponentCount; ++i)
        {
            var part = Component(i);
            foreach (var run in part.Runs)
            {
                min = Math.Min(min, (ulong)(run.Start * part.Stride + part.Residue));
                max = Math.Max(max, (ulong)((run.End - 1) * part.Stride + part.Residue));
                ceiling = Math.Max(ceiling, run.Counter);
            }
        }
        return (min, max, ceiling);
    }

    // Exact projection of occupied coordinates modulo 64. A progression
    // repeats after at most 64 steps, independent of its total length.
    internal ulong ResidueMask64()
    {
        ulong mask = 0;
        for (int i = 0; i < ComponentCount; ++i)
        {
            var part = Component(i);
            int step = (int)(part.Stride & 63);
            foreach (var run in part.Runs)
            {
                int bit = (int)((run.Start * part.Stride + part.Residue) & 63);
                int initial = bit;
                int count = (int)UInt128.Min(run.End - run.Start, 64);
                for (int j = 0; j < count; ++j)
                {
                    mask |= 1UL << bit;
                    if (mask == ulong.MaxValue) return mask;
                    bit = (bit + step) & 63;
                    if (bit == initial) break;
                }
            }
        }
        return mask;
    }

    internal static ulong Gcd(ulong a, ulong b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    // Largest modulus shared by all occupied coordinates. Modulus zero
    // denotes a singleton (or an empty surface, distinguished by Ceiling).
    // Finite runs with one point contribute no stride constraint.
    internal (ulong Anchor, ulong Modulus) AffineHull()
    {
        ulong anchor = 0, modulus = 0;
        bool seen = false;
        for (int i = 0; i < ComponentCount; ++i)
        {
            var part = Component(i);
            foreach (var run in part.Runs)
            {
                ulong start = (ulong)(run.Start * part.Stride + part.Residue);
                if (!seen) { anchor = start; seen = true; }
                else modulus = Gcd(modulus, start >= anchor ? start - anchor : anchor - start);
                if (run.End - run.Start > 1) modulus = Gcd(modulus, part.Stride);
                if (modulus == 1) return (anchor, 1);
            }
        }
        return (anchor, modulus);
    }

    // Only the normalized geometry is interned. Placement and counters
    // are owned by this immutable leaf binding, never by the shared plan.
    internal sealed class TopologyBinding(PortableCausalTopologyMemo.Plan plan,
        PortableCausalTopologyMemo.Placement placement, ulong[] values, bool hit)
    {
        internal PortableCausalTopologyMemo.Plan Plan { get; } = plan;
        internal bool CacheHit { get; } = hit;
        internal ulong Counter(ulong dimension) => Plan.Counter(placement, values, dimension);
    }

    internal TopologyBinding? TryBindTopology(PortableCausalTopologyMemo memo)
    {
        const int minimum = 4, maximum = 16;
        int count = 0;
        for (int i = 0; i < ComponentCount; ++i)
        {
            int length = Component(i).Runs.Length;
            if (length > maximum - count) return null;
            count += length;
        }
        if (count < minimum) return null;
        Span<PortableCausalTopologyMemo.Row> rows = stackalloc PortableCausalTopologyMemo.Row[count];
        Span<ulong> source = stackalloc ulong[count];
        Span<int> permutation = stackalloc int[count];
        int used = 0;
        for (int i = 0; i < ComponentCount; ++i)
        {
            var part = Component(i);
            foreach (var run in part.Runs)
            {
                rows[used] = new((ulong)(run.Start * part.Stride + part.Residue),
                    (ulong)((run.End - 1) * part.Stride + part.Residue), part.Stride);
                source[used++] = run.Counter;
            }
        }
        var plan = memo.CompileCanonical(rows, count, permutation, out var placement, out bool hit);
        var values = new ulong[count];
        PortableCausalTopologyMemo.BindCanonicalValues(source, permutation, values);
        return new(plan, placement, values, hit);
    }

    // Compact exact disjunction for sealed leaves, useful when a union
    // has no shared modulus. Rows are ordered by descending counter;
    // the first matching row already supplies the exact local maximum.
    internal readonly record struct PackedRun(ulong First, ulong Last, ulong Step, ulong Counter);

    internal PackedRun[]? TryPackRuns()
    {
        const int budget = 16;
        int count = 0;
        for (int i = 0; i < ComponentCount; ++i)
        {
            int length = Component(i).Runs.Length;
            if (length > budget - count) return null;
            count += length;
        }
        // Avoid duplicating a simple single-lattice representation.
        if (ComponentCount < 2 || count < 2) return null;
        var rows = new PackedRun[count];
        int used = 0;
        for (int i = 0; i < ComponentCount; ++i)
        {
            var part = Component(i);
            foreach (var run in part.Runs)
                rows[used++] = new((ulong)(run.Start * part.Stride + part.Residue),
                    (ulong)((run.End - 1) * part.Stride + part.Residue), part.Stride, run.Counter);
        }
        Array.Sort(rows, static (a, b) => b.Counter.CompareTo(a.Counter));
        return rows;
    }

    internal static ulong PackedCounter(ReadOnlySpan<PackedRun> rows, ulong dimension, ulong known)
    {
        foreach (var row in rows)
        {
            if (row.Counter <= known) break;
            if (dimension < row.First || dimension > row.Last) continue;
            if (row.Step == 1 || dimension == row.First || (dimension - row.First) % row.Step == 0)
                return row.Counter;
        }
        return known;
    }
}
