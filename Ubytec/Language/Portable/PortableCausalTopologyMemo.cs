using System.Numerics;

namespace Ubytec.Language.Portable;

// Instance-owned cache of immutable, value-independent query plans. Keys
// preserve input slot order, but ignore translation and positive scaling.
// No session identity, causal counter, or authority is interned here.
internal sealed class PortableCausalTopologyMemo
{
    internal readonly record struct Row(ulong First, ulong Last, ulong Step);
    internal readonly record struct Placement(ulong Anchor, ulong Scale)
    {
        internal bool TryNormalize(ulong dimension, out ulong coordinate)
        {
            coordinate = 0;
            if (dimension < Anchor) return false;
            ulong delta = dimension - Anchor;
            if (delta % Scale != 0) return false;
            coordinate = delta / Scale;
            return true;
        }
    }

    internal sealed class Plan
    {
        private readonly Row[] rows;
        private readonly ulong[]? candidates;
        private MeetPlan? meet;
        private MeetPreparation? preparation;
        internal ulong Hash { get; }
        internal int Count => rows.Length;
        internal Row GeometryAt(int slot) => rows[slot];
        internal ulong OccupiedResidues { get; }
        internal ulong CandidateSlots(ulong coordinate) => candidates![coordinate & 63];

        internal Plan(ReadOnlySpan<Row> normalized, ulong hash)
        {
            rows = normalized.ToArray();
            Hash = hash;
            if (rows.Length == 0 || rows.Length > 64) return;
            candidates = new ulong[64];
            for (int i = 0; i < rows.Length; ++i)
            {
                var row = rows[i];
                ulong bit = 1UL << i;
                int residue = (int)(row.First & 63), initial = residue;
                int step = (int)(row.Step & 63);
                // The modulo-64 cycle never needs more than 64 visits.
                UInt128 count = row.Step == 0 ? 1 :
                    (UInt128)(row.Last - row.First) / row.Step + 1;
                int limit = (int)UInt128.Min(count, 64);
                for (int j = 0; j < limit; ++j)
                {
                    candidates[residue] |= bit;
                    OccupiedResidues |= 1UL << residue;
                    residue = (residue + step) & 63;
                    if (residue == initial) break;
                }
            }
        }


        // A single cached split per topology, bounded by the plan's admission
        // policy. Replacing it does not invalidate previously returned plans.
        internal MeetPlan CompileMeet(int split, out bool hit, bool useCache = true)
        {
            if ((uint)split > (uint)rows.Length) throw new ArgumentOutOfRangeException(nameof(split));
            var existing = System.Threading.Volatile.Read(ref meet);
            if (useCache && existing is not null && existing.Split == split)
            {
                hit = true;
                return existing;
            }
            hit = false;
            var compiled = new MeetPlan(rows, split, candidates: candidates);
            if (useCache && rows.Length <= 64)
                System.Threading.Volatile.Write(ref meet, compiled);
            return compiled;
        }

        // Join of two states sharing exactly the same geometry and placement.
        // Caller owns the destination; all values are freshly evaluated.
        internal void JoinValues(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right, Span<ulong> result)
        {
            if (left.Length != rows.Length || right.Length != rows.Length || result.Length != rows.Length)
                throw new ArgumentException("Counter slots do not match topology.");
            if ((left.Overlaps(result, out int a) && a != 0) ||
                (right.Overlaps(result, out int b) && b != 0))
                throw new ArgumentException("Partially overlapping counter slots.");
            for (int i = 0; i < rows.Length; ++i) result[i] = Math.Max(left[i], right[i]);
        }



        // One cached split per topology, independently of eager plans.
        // Rejected specializations are memoized too, so no instance has
        // to repeat a previously unsuccessful geometric compilation.
        internal MeetPreparation PrepareMeet(int split, bool reuse = true)
        {
            if ((uint)split > (uint)rows.Length) throw new ArgumentOutOfRangeException(nameof(split));
            if (!reuse || rows.Length > 64) return new MeetPreparation(rows, split, candidates);
            while (true)
            {
                var old = System.Threading.Volatile.Read(ref preparation);
                if (old is not null && old.Generic.Split == split) return old;
                var created = new MeetPreparation(rows, split, candidates);
                if (ReferenceEquals(System.Threading.Interlocked.CompareExchange(ref preparation, created, old), old))
                    return created;
            }
        }

        internal sealed class MeetPreparation
        {
            private readonly object gate = new();
            private MeetPlan? sparse;
            internal MeetPlan Generic { get; }

            internal MeetPreparation(Row[] rows, int split, ulong[]? candidates)
            {
                Generic = new MeetPlan(rows, split, compile: false, candidates: candidates);
            }

            // Only a completed immutable result (including rejection) is
            // published. Cold contention serializes compilation, not queries.
            internal MeetPlan GetSparse()
            {
                if (Generic.IsProvenEmpty) return Generic;
                var existing = System.Threading.Volatile.Read(ref sparse);
                if (existing is not null) return existing;
                lock (gate)
                {
                    if (sparse is not null) return sparse;
                    var compiled = Generic.Specialize();
                    System.Threading.Volatile.Write(ref sparse, compiled);
                    return compiled;
                }
            }
        }

        // Profiling is owned by an execution-local handle, not the shared
        // topology. Admission depends only on geometry and call count.
        internal AdaptiveMeet CreateAdaptiveMeet(int split, int promotionUses = 128, bool reusePreparation = true)
        {
            if ((uint)split > (uint)rows.Length) throw new ArgumentOutOfRangeException(nameof(split));
            if (promotionUses < 1) throw new ArgumentOutOfRangeException(nameof(promotionUses));
            return new AdaptiveMeet(PrepareMeet(split, reusePreparation), rows.Length, promotionUses);
        }

        internal sealed class AdaptiveMeet
        {
            private readonly int count;
            private readonly MeetPreparation preparation;
            private readonly MeetPlan generic;
            private readonly int threshold;
            private int uses, attempted;
            private MeetPlan? specialized;
            internal bool IsProvenEmpty => generic.IsProvenEmpty;
            internal bool IsSpecialized => System.Threading.Volatile.Read(ref specialized) is not null;
            internal bool PromotionAttempted => System.Threading.Volatile.Read(ref attempted) != 0;

            internal AdaptiveMeet(MeetPreparation preparation, int count, int threshold)
            {
                this.preparation = preparation; this.count = count; this.threshold = threshold;
                generic = preparation.Generic;
                int split = generic.Split;
                // No reason to promote an oversized cross product.
                if (!generic.IsProvenEmpty && (long)split * (count - split) > 1024) attempted = 1;
            }

            internal ulong Counter(Placement placement, ReadOnlySpan<ulong> values, ulong dimension)
            {
                if (values.Length != count) throw new ArgumentException("Counter slots do not match topology.");
                if (generic.IsProvenEmpty) return 0;
                var plan = System.Threading.Volatile.Read(ref specialized);
                if (plan is not null) return plan.Counter(placement, values, dimension);
                if (System.Threading.Volatile.Read(ref attempted) == 0 &&
                    System.Threading.Interlocked.Increment(ref uses) >= threshold &&
                    System.Threading.Interlocked.CompareExchange(ref attempted, 1, 0) == 0)
                {
                    // Conservative static admission: at most half as many
                    // intersection rows as input rows. Dense cases stop
                    // compiling early rather than allocating a quadratic plan.
                    var candidate = preparation.GetSparse();
                    if (candidate.IntersectionCount >= 0)
                    {
                        System.Threading.Volatile.Write(ref specialized, candidate);
                        return candidate.Counter(placement, values, dimension);
                    }
                }
                return generic.CounterIndexed(placement, values, dimension);
            }
        }

        internal sealed class MeetPlan
        {
            private readonly record struct Pair(Row Region, int Left, int Right);
            private readonly Row[] source;
            private readonly Pair[]? intersections;
            private readonly ulong[]? candidates;
            private readonly ulong leftMask, lower, upper;
            internal bool IsProvenEmpty { get; }
            internal int Split { get; }
            internal int IntersectionCount => intersections?.Length ?? -1;

            internal MeetPlan(Row[] source, int split, bool compile = true, int maxIntersections = 1024, ulong[]? candidates = null)
            {
                this.source = source; Split = split; this.candidates = candidates;
                leftMask = split >= 64 ? ulong.MaxValue : (1UL << split) - 1;
                var left = Hull(source.AsSpan(0, split));
                var right = Hull(source.AsSpan(split));
                lower = Math.Max(left.Min, right.Min);
                upper = Math.Min(left.Max, right.Max);
                ulong divisor = Gcd(left.Modulus, right.Modulus);
                ulong delta = left.Min >= right.Min ? left.Min - right.Min : right.Min - left.Min;
                bool empty = split == 0 || split == source.Length || lower > upper ||
                    (divisor != 0 && delta % divisor != 0);
                if (!empty && candidates is not null)
                {
                    bool possible = false;
                    foreach (ulong mask in candidates)
                        if ((mask & leftMask) != 0 && (mask & ~leftMask) != 0)
                        { possible = true; break; }
                    empty = !possible;
                }
                // Independent of profiling: these are necessary geometric
                // conditions for any positive meet. No counter is inspected.
                IsProvenEmpty = empty;
                if (empty) { intersections = []; return; }
                if (compile) intersections = CompilePairs(maxIntersections);
            }

            // Reuse every geometry-only proof instead of recomputing hulls.
            private MeetPlan(MeetPlan prepared, int maxIntersections)
            {
                source = prepared.source; Split = prepared.Split; candidates = prepared.candidates;
                leftMask = prepared.leftMask; lower = prepared.lower; upper = prepared.upper;
                IsProvenEmpty = prepared.IsProvenEmpty;
                intersections = IsProvenEmpty ? [] : CompilePairs(maxIntersections);
            }

            internal MeetPlan Specialize() => new(this, source.Length / 2);

            private Pair[]? CompilePairs(int maxIntersections)
            {
                if ((long)Split * (source.Length - Split) > 1024) return null;
                var pairs = new List<Pair>();
                for (int i = 0; i < Split; ++i)
                    for (int j = Split; j < source.Length; ++j)
                        if (Intersect(source[i], source[j]) is { } overlap)
                        {
                            if (pairs.Count == maxIntersections) return null;
                            pairs.Add(new(overlap, i, j));
                        }
                return pairs.ToArray();
            }

            private static (ulong Min, ulong Max, ulong Modulus) Hull(ReadOnlySpan<Row> rows)
            {
                if (rows.IsEmpty) return (0, 0, 0);
                ulong min = rows[0].First, max = rows[0].Last, modulus = 0;
                foreach (var row in rows)
                {
                    min = Math.Min(min, row.First);
                    max = Math.Max(max, row.Last);
                    ulong delta = row.First >= rows[0].First ? row.First - rows[0].First : rows[0].First - row.First;
                    modulus = Gcd(Gcd(modulus, delta), row.Step);
                }
                return (min, max, modulus);
            }

            internal ulong Counter(Placement placement, ReadOnlySpan<ulong> values, ulong dimension)
            {
                if (values.Length != source.Length) throw new ArgumentException("Counter slots do not match topology.");
                if (IsProvenEmpty) return 0;
                if (!placement.TryNormalize(dimension, out ulong coordinate) || coordinate < lower || coordinate > upper) return 0;
                if (intersections is null) return Indexed(coordinate, values);
                ulong result = 0;
                foreach (var pair in intersections)
                {
                    ulong value = Math.Min(values[pair.Left], values[pair.Right]);
                    if (value > result && Contains(pair.Region, coordinate)) result = value;
                }
                return result;
            }


            // Factorized evaluation uses the already compiled modular
            // candidate index, never a Cartesian product. Both masks
            // are conservative; exact range and congruence checks follow.
            internal ulong CounterIndexed(Placement placement, ReadOnlySpan<ulong> values, ulong dimension)
            {
                if (values.Length != source.Length) throw new ArgumentException("Counter slots do not match topology.");
                if (IsProvenEmpty) return 0;
                if (!placement.TryNormalize(dimension, out ulong coordinate) || coordinate < lower || coordinate > upper) return 0;
                return Indexed(coordinate, values);
            }

            private ulong Indexed(ulong coordinate, ReadOnlySpan<ulong> values)
            {
                if (candidates is null) return Generic(coordinate, values);
                ulong bits = candidates[coordinate & 63];
                ulong left = bits & leftMask, right = bits & ~leftMask;
                if (left == 0 || right == 0) return 0;
                // Evaluate the smaller candidate set first. Once the second
                // reaches that maximum, its remaining rows cannot affect meet.
                if (BitOperations.PopCount(left) > BitOperations.PopCount(right))
                    (left, right) = (right, left);
                ulong limit = Maximum(left, values, coordinate, ulong.MaxValue);
                if (limit == 0) return 0;
                return Maximum(right, values, coordinate, limit);
            }

            private ulong Maximum(ulong bits, ReadOnlySpan<ulong> values, ulong coordinate, ulong limit)
            {
                ulong result = 0;
                while (bits != 0)
                {
                    int i = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    ulong value = values[i];
                    if (value <= result || !Contains(source[i], coordinate)) continue;
                    if (value >= limit) return limit;
                    result = value;
                }
                return result;
            }

            internal ulong CounterGeneric(Placement placement, ReadOnlySpan<ulong> values, ulong dimension)
            {
                if (values.Length != source.Length) throw new ArgumentException("Counter slots do not match topology.");
                return placement.TryNormalize(dimension, out ulong coordinate) ? Generic(coordinate, values) : 0;
            }

            private ulong Generic(ulong coordinate, ReadOnlySpan<ulong> values)
            {
                ulong left = 0, right = 0;
                for (int i = 0; i < Split; ++i)
                    if (values[i] > left && Contains(source[i], coordinate)) left = values[i];
                if (left == 0) return 0;
                for (int i = Split; i < source.Length; ++i)
                    if (values[i] > right && Contains(source[i], coordinate)) right = values[i];
                return Math.Min(left, right);
            }

            private static BigInteger Mod(BigInteger value, BigInteger divisor)
            {
                var result = value % divisor;
                return result.Sign < 0 ? result + divisor : result;
            }

            private static BigInteger Inverse(BigInteger value, BigInteger modulus)
            {
                BigInteger r = modulus, nextR = Mod(value, modulus), t = 0, nextT = 1;
                while (nextR != 0)
                {
                    BigInteger q = r / nextR;
                    (r, nextR) = (nextR, r - q * nextR);
                    (t, nextT) = (nextT, t - q * nextT);
                }
                return Mod(t, modulus);
            }

            // CRT is compiled once with wide arithmetic. A period exceeding
            // u64 can contribute at most one point in a u64 interval.
            private static Row? Intersect(Row a, Row b)
            {
                ulong lower = Math.Max(a.First, b.First), upper = Math.Min(a.Last, b.Last);
                if (lower > upper) return null;
                if (a.Step == 0) return Contains(b, a.First) ? a : null;
                if (b.Step == 0) return Contains(a, b.First) ? b : null;
                if (lower == upper) return Contains(a, lower) && Contains(b, lower)
                    ? new Row(lower, lower, 0) : null;

                ulong gcd = Gcd(a.Step, b.Step);
                BigInteger delta = (BigInteger)b.First - a.First;
                if (delta % gcd != 0) return null;
                BigInteger modulus = b.Step / gcd;
                BigInteger multiplier = modulus == 1 ? 0 :
                    Mod((delta / gcd) * Inverse(a.Step / gcd, modulus), modulus);
                BigInteger period = (BigInteger)a.Step * modulus;
                BigInteger residue = Mod((BigInteger)a.First + a.Step * multiplier, period);
                BigInteger first = (BigInteger)lower + Mod(residue - lower, period);
                if (first > upper) return null;
                BigInteger last = first + ((upper - first) / period) * period;
                return new Row((ulong)first, (ulong)last, first == last ? 0 : (ulong)period);
            }
        }

        internal bool Matches(ReadOnlySpan<Row> normalized) => normalized.SequenceEqual(rows);

        private static bool Contains(Row row, ulong coordinate) =>
            coordinate >= row.First && coordinate <= row.Last &&
            (row.Step == 0 || row.Step == 1 || (coordinate - row.First) % row.Step == 0);

        internal ulong Counter(Placement placement, ReadOnlySpan<ulong> values, ulong dimension, ulong limit = ulong.MaxValue)
        {
            if (values.Length != rows.Length) throw new ArgumentException("Counter slots do not match topology.");
            if (limit == 0 || !placement.TryNormalize(dimension, out ulong coordinate)) return 0;
            ulong result = 0;
            if (candidates is null)
            {
                for (int i = 0; i < rows.Length; ++i)
                    if (values[i] > result && Contains(rows[i], coordinate))
                    {
                        if (values[i] >= limit) return limit;
                        result = values[i];
                    }
                return result;
            }
            ulong bits = candidates[coordinate & 63];
            while (bits != 0)
            {
                int i = BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                if (values[i] > result && Contains(rows[i], coordinate))
                {
                    if (values[i] >= limit) return limit;
                    result = values[i];
                }
            }
            return result;
        }
    }

    private readonly Plan?[] slots;
    private DagNode?[]? dagSlots;
    internal PortableCausalTopologyMemo(int capacity = 256)
    {
        if (capacity <= 0 || (capacity & (capacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Expected power of two.");
        slots = new Plan?[capacity];
    }

    private static ulong Gcd(ulong a, ulong b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    private static ulong Mix(ulong hash, ulong value) =>
        unchecked((hash ^ value) * 1099511628211UL);

    // Normalization uses actual coordinate differences, including finite
    // singleton runs. All arithmetic is unsigned and within the original
    // domain; no multiplication or affine reconstruction is required.
    private static ulong Normalize(ReadOnlySpan<Row> input, Span<Row> output, out Placement placement)
    {
        ulong anchor = input.IsEmpty ? 0 : ulong.MaxValue, scale = 0;
        foreach (var row in input)
        {
            if (row.First > row.Last || (row.First != row.Last &&
                (row.Step == 0 || (row.Last - row.First) % row.Step != 0)))
                throw new ArgumentException("Invalid finite progression.");
            anchor = Math.Min(anchor, row.First);
        }
        foreach (var row in input)
        {
            scale = Gcd(scale, row.First - anchor);
            if (row.First != row.Last) scale = Gcd(scale, row.Step);
        }
        if (scale == 0) scale = 1;
        placement = new(anchor, scale);
        ulong hash = Mix(14695981039346656037UL, (ulong)input.Length);
        for (int i = 0; i < input.Length; ++i)
        {
            var row = input[i];
            var normalized = new Row((row.First - anchor) / scale,
                (row.Last - anchor) / scale, row.First == row.Last ? 0 : row.Step / scale);
            output[i] = normalized;
            hash = Mix(Mix(Mix(hash, normalized.First), normalized.Last), normalized.Step);
        }
        return hash;
    }

    internal Plan Compile(ReadOnlySpan<Row> input, out Placement placement, out bool hit,
        bool useCache = true)
    {
        Span<Row> scratch = input.Length <= 64 ? stackalloc Row[input.Length] : new Row[input.Length];
        ulong hash = Normalize(input, scratch, out placement);
        return Lookup(scratch, hash, out hit, useCache);
    }

    private readonly record struct CanonicalEntry(Row Geometry, int InputSlot) : IComparable<CanonicalEntry>
    {
        public int CompareTo(CanonicalEntry other)
        {
            int order = Geometry.First.CompareTo(other.Geometry.First);
            if (order == 0) order = Geometry.Last.CompareTo(other.Geometry.Last);
            if (order == 0) order = Geometry.Step.CompareTo(other.Geometry.Step);
            return order == 0 ? InputSlot.CompareTo(other.InputSlot) : order;
        }
    }

    // Sort only within each operand. A meet's split remains semantically
    // significant. Return an explicit canonical-slot -> original-slot map;
    // never intern the map or any of the caller's causal values.
    internal Plan CompileCanonical(ReadOnlySpan<Row> input, int split,
        Span<int> canonicalToInput, out Placement placement, out bool hit, bool useCache = true)
    {
        if ((uint)split > (uint)input.Length) throw new ArgumentOutOfRangeException(nameof(split));
        if (canonicalToInput.Length != input.Length)
            throw new ArgumentException("Permutation slots do not match topology.");
        Span<Row> normalized = input.Length <= 64 ? stackalloc Row[input.Length] : new Row[input.Length];
        Normalize(input, normalized, out placement);
        Span<CanonicalEntry> entries = input.Length <= 64
            ? stackalloc CanonicalEntry[input.Length] : new CanonicalEntry[input.Length];
        for (int i = 0; i < entries.Length; ++i) entries[i] = new(normalized[i], i);
        entries[..split].Sort();
        entries[split..].Sort();
        ulong hash = Mix(14695981039346656037UL, (ulong)input.Length);
        for (int i = 0; i < entries.Length; ++i)
        {
            Row row = entries[i].Geometry;
            normalized[i] = row;
            canonicalToInput[i] = entries[i].InputSlot;
            hash = Mix(Mix(Mix(hash, row.First), row.Last), row.Step);
        }
        return Lookup(normalized, hash, out hit, useCache);
    }

    // Caller-owned buffers avoid allocations in the common small-plan case.
    // Overlap is rejected to avoid clobbering source slots during permutation.
    internal static void BindCanonicalValues(ReadOnlySpan<ulong> source,
        ReadOnlySpan<int> canonicalToInput, Span<ulong> destination)
    {
        if (source.Length != canonicalToInput.Length || destination.Length != source.Length)
            throw new ArgumentException("Counter slots do not match permutation.");
        if (source.Overlaps(destination))
            throw new ArgumentException("Canonical binding requires non-overlapping buffers.");
        for (int i = 0; i < destination.Length; ++i)
            destination[i] = source[canonicalToInput[i]];
    }


    // Each fragment is normalized in its own coordinate system. Plans can
    // therefore be shared across different surrounding topologies and
    // different absolute placements. Only the binding owns placements.
    internal sealed class FragmentedMeet
    {
        internal readonly record struct Fragment(Plan Plan, Placement Placement, int Offset);
        private readonly Fragment[] fragments;
        private readonly int split, leftFragments, count;
        internal int FragmentCount => fragments.Length;
        internal int ReusedFragments { get; }

        internal FragmentedMeet(Fragment[] fragments, int split, int leftFragments, int count, int hits)
        {
            this.fragments = fragments; this.split = split; this.leftFragments = leftFragments;
            this.count = count; ReusedFragments = hits;
        }

        internal Plan FragmentPlan(int index) => fragments[index].Plan;

        internal ulong Counter(ReadOnlySpan<ulong> values, ulong dimension)
        {
            if (values.Length != count) throw new ArgumentException("Counter slots do not match topology.");
            if (split == 0 || split == count) return 0;
            ulong left = 0, right = 0;
            for (int i = 0; i < leftFragments; ++i)
            {
                var f = fragments[i];
                left = Math.Max(left, f.Plan.Counter(f.Placement, values.Slice(f.Offset, f.Plan.Count), dimension));
                if (left == ulong.MaxValue) break;
            }
            if (left == 0) return 0;
            for (int i = leftFragments; i < fragments.Length; ++i)
            {
                var f = fragments[i];
                right = Math.Max(right, f.Plan.Counter(f.Placement, values.Slice(f.Offset, f.Plan.Count), dimension));
                if (right >= left) return left;
            }
            return right;
        }
    }

    // Chunk boundaries are an experimental policy, not a dimension or
    // history limit. No fragment crosses the operand boundary.
    internal FragmentedMeet CompileFragmentedMeet(ReadOnlySpan<Row> input, int split,
        Span<int> canonicalToInput, int fragmentSize = 8, bool useCache = true)
    {
        if ((uint)split > (uint)input.Length) throw new ArgumentOutOfRangeException(nameof(split));
        if (canonicalToInput.Length != input.Length) throw new ArgumentException("Permutation slots do not match topology.");
        if (fragmentSize < 1 || fragmentSize > 64) throw new ArgumentOutOfRangeException(nameof(fragmentSize));
        int leftCount = split / fragmentSize + (split % fragmentSize == 0 ? 0 : 1);
        int right = input.Length - split;
        int rightCount = right / fragmentSize + (right % fragmentSize == 0 ? 0 : 1);
        var fragments = new FragmentedMeet.Fragment[leftCount + rightCount];
        int offset = 0, index = 0, hits = 0;
        while (offset < input.Length)
        {
            int end = offset < split ? split : input.Length;
            int length = Math.Min(fragmentSize, end - offset);
            var map = canonicalToInput.Slice(offset, length);
            var plan = CompileCanonical(input.Slice(offset, length), length, map,
                out var placement, out bool hit, useCache);
            for (int i = 0; i < length; ++i) map[i] += offset;
            fragments[index++] = new(plan, placement, offset);
            if (hit) ++hits;
            offset += length;
        }
        return new FragmentedMeet(fragments, split, leftCount, input.Length, hits);
    }


    // Geometry-only nodes; edges hold affine coordinates relative to parent.
    internal sealed class DagNode
    {
        internal readonly record struct Edge(DagNode Node, Placement Placement);
        internal Plan? Leaf { get; }
        internal Edge Left { get; }
        internal Edge Right { get; }
        internal int Count { get; }
        internal ulong Extent { get; }
        internal ulong Hash { get; }
        internal ulong OccupiedResidues { get; }

        internal DagNode(Plan? leaf, Edge left, Edge right, ulong extent, ulong hash)
        {
            Leaf = leaf; Left = left; Right = right;
            Count = leaf is not null ? leaf.Count : checked(left.Node.Count + right.Node.Count);
            Extent = extent; Hash = hash;
            OccupiedResidues = leaf is not null ? leaf.OccupiedResidues :
                TransformResidues(left) | TransformResidues(right);
        }


        // Affine image of the child's exact residue support. Arithmetic is
        // performed modulo 64, so even full-domain placements cannot overflow.
        internal static ulong TransformResidues(Edge edge)
        {
            ulong mask = edge.Node.OccupiedResidues;
            int anchor = (int)(edge.Placement.Anchor & 63), scale = (int)(edge.Placement.Scale & 63);
            if (scale == 1) return BitOperations.RotateLeft(mask, anchor);
            ulong result = 0;
            while (mask != 0)
            {
                int bit = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                result |= 1UL << ((anchor + bit * scale) & 63);
            }
            return result;
        }

        internal bool HasResidue(ulong coordinate) => (OccupiedResidues & (1UL << (int)(coordinate & 63))) != 0;

        // Exact candidate slots for a single coordinate. A bounded scratch
        // buffer limits cache admission, never evaluation or state size.
        internal bool CollectSlots(Placement placement, ulong dimension, int offset,
            Span<int> slots, ref int used)
        {
            if (!placement.TryNormalize(dimension, out ulong coordinate) || coordinate > Extent || !HasResidue(coordinate))
                return true;
            if (Leaf is { } leaf)
            {
                ulong bits = leaf.CandidateSlots(coordinate);
                while (bits != 0)
                {
                    int i = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    Row row = leaf.GeometryAt(i);
                    if (coordinate < row.First || coordinate > row.Last ||
                        (row.Step > 1 && (coordinate - row.First) % row.Step != 0)) continue;
                    if (used == slots.Length) return false;
                    slots[used++] = offset + i;
                }
                return true;
            }
            return Left.Node.CollectSlots(Left.Placement, coordinate, offset, slots, ref used) &&
                Right.Node.CollectSlots(Right.Placement, coordinate, offset + Left.Node.Count, slots, ref used);
        }

        internal ulong Counter(Placement placement, ReadOnlySpan<ulong> values, ulong dimension, ulong limit, bool pruneResidues = true)
        {
            if (limit == 0 || !placement.TryNormalize(dimension, out ulong coordinate) || coordinate > Extent ||
                (pruneResidues && !HasResidue(coordinate)))
                return 0;
            if (Leaf is { } leaf)
                return leaf.Counter(new Placement(0, 1), values, coordinate, limit);
            int split = Left.Node.Count;
            ulong left = Left.Node.Counter(Left.Placement, values[..split], coordinate, limit, pruneResidues);
            if (left == limit) return left;
            return Math.Max(left, Right.Node.Counter(Right.Placement, values[split..], coordinate, limit, pruneResidues));
        }
    }

    internal readonly record struct DagBinding(DagNode Node, Placement Placement, ulong Maximum);

    internal sealed class DagMeet
    {
        internal DagNode? LeftRoot { get; }
        internal DagNode? RightRoot { get; }
        internal readonly Placement leftPlacement, rightPlacement;
        internal readonly int split, count;
        private readonly ulong lower, upper;
        internal bool IsProvenEmpty { get; }
        internal int ReusedNodes { get; }
        internal int VisitedNodes { get; }

        internal DagMeet(DagNode? left, Placement lp, DagNode? right, Placement rp,
            int split, int count, int hits, int visited)
        {
            LeftRoot = left; RightRoot = right;
            leftPlacement = lp; rightPlacement = rp;
            this.split = split; this.count = count;
            ReusedNodes = hits; VisitedNodes = visited;
            if (left is null || right is null) { IsProvenEmpty = true; return; }
            lower = Math.Max(lp.Anchor, rp.Anchor);
            upper = Math.Min(checked(lp.Anchor + left.Extent * lp.Scale),
                checked(rp.Anchor + right.Extent * rp.Scale));
            ulong divisor = Gcd(left.Extent == 0 ? 0 : lp.Scale, right.Extent == 0 ? 0 : rp.Scale);
            ulong delta = lp.Anchor >= rp.Anchor ? lp.Anchor - rp.Anchor : rp.Anchor - lp.Anchor;
            IsProvenEmpty = lower > upper || (divisor != 0 && delta % divisor != 0);
        }

        internal bool MayMeet(ulong dimension) => !IsProvenEmpty && dimension >= lower && dimension <= upper;

        internal ulong Counter(ReadOnlySpan<ulong> values, ulong dimension)
        {
            if (values.Length != count) throw new ArgumentException("Counter slots do not match topology.");
            if (!MayMeet(dimension)) return 0;
            return CounterUnpruned(values, dimension);
        }

        internal ulong CounterUnpruned(ReadOnlySpan<ulong> values, ulong dimension, bool pruneResidues = true)
        {
            if (values.Length != count) throw new ArgumentException("Counter slots do not match topology.");
            if (LeftRoot is not { } left || RightRoot is not { } right) return 0;
            ulong limit = left.Counter(leftPlacement, values[..split], dimension, ulong.MaxValue, pruneResidues);
            return right.Counter(rightPlacement, values[split..], dimension, limit, pruneResidues);
        }
    }

    // Hash-consing: identity of interned children is a sufficient equality
    // check. Eviction can reduce hits, but cannot change a live node.
    private DagNode InternDag(Plan? leaf, DagNode.Edge left, DagNode.Edge right,
        ulong extent, ulong hash, bool useCache, ref int hits, ref int visited)
    {
        ++visited;
        if (!useCache) return new DagNode(leaf, left, right, extent, hash);
        var directory = System.Threading.Volatile.Read(ref dagSlots);
        if (directory is null)
        {
            var created = new DagNode?[slots.Length];
            directory = System.Threading.Interlocked.CompareExchange(ref dagSlots, created, null) ?? created;
        }
        ulong mixed = unchecked((hash ^ (hash >> 32)) * 0x9E3779B97F4A7C15UL);
        int index = (int)((mixed ^ (mixed >> 32)) & (ulong)(directory.Length - 1));
        var existing = System.Threading.Volatile.Read(ref directory[index]);
        if (existing is not null && existing.Hash == hash && existing.Extent == extent &&
            ReferenceEquals(existing.Leaf, leaf) && existing.Left == left && existing.Right == right)
        {
            ++hits;
            return existing;
        }
        var node = new DagNode(leaf, left, right, extent, hash);
        System.Threading.Volatile.Write(ref directory[index], node);
        return node;
    }

    private DagBinding BuildDag(ReadOnlySpan<Row> input, Span<int> map, int offset,
        int fragmentSize, bool useCache, ref int hits, ref int visited)
    {
        if (input.Length <= fragmentSize)
        {
            var plan = CompileCanonical(input, input.Length, map, out var placement, out _, useCache);
            ulong max = 0;
            foreach (var row in input) max = Math.Max(max, row.Last);
            for (int i = 0; i < map.Length; ++i) map[i] += offset;
            ulong extent = (max - placement.Anchor) / placement.Scale;
            var node = InternDag(plan, default, default, extent, Mix(plan.Hash, 0x4C454146UL),
                useCache, ref hits, ref visited);
            return new(node, placement, max);
        }

        int middle = input.Length / 2;
        var left = BuildDag(input[..middle], map[..middle], offset, fragmentSize, useCache, ref hits, ref visited);
        var right = BuildDag(input[middle..], map[middle..], offset + middle, fragmentSize, useCache, ref hits, ref visited);
        return ComposeDag(left, right, useCache, ref hits, ref visited);
    }

    private DagBinding ComposeDag(DagBinding left, DagBinding right, bool useCache, ref int hits, ref int visited)
    {
        ulong anchor = Math.Min(left.Placement.Anchor, right.Placement.Anchor);
        ulong maximum = Math.Max(left.Maximum, right.Maximum);
        ulong scale = Gcd(left.Node.Extent == 0 ? 0 : left.Placement.Scale,
            right.Node.Extent == 0 ? 0 : right.Placement.Scale);
        scale = Gcd(scale, Math.Max(left.Placement.Anchor, right.Placement.Anchor) - anchor);
        if (scale == 0) scale = 1;
        var le = new DagNode.Edge(left.Node, new Placement((left.Placement.Anchor - anchor) / scale,
            left.Node.Extent == 0 ? 1 : left.Placement.Scale / scale));
        var re = new DagNode.Edge(right.Node, new Placement((right.Placement.Anchor - anchor) / scale,
            right.Node.Extent == 0 ? 1 : right.Placement.Scale / scale));
        ulong hash = Mix(Mix(Mix(Mix(Mix(Mix(0x444147UL, le.Node.Hash), le.Placement.Anchor),
            le.Placement.Scale), re.Node.Hash), re.Placement.Anchor), re.Placement.Scale);
        var nodeParent = InternDag(null, le, re, (maximum - anchor) / scale, hash, useCache, ref hits, ref visited);
        return new(nodeParent, new Placement(anchor, scale), maximum);
    }

    internal DagMeet CompileDagMeet(ReadOnlySpan<Row> input, int split,
        Span<int> canonicalToInput, int fragmentSize = 8, bool useCache = true)
    {
        if ((uint)split > (uint)input.Length) throw new ArgumentOutOfRangeException(nameof(split));
        if (canonicalToInput.Length != input.Length) throw new ArgumentException("Permutation slots do not match topology.");
        if (fragmentSize < 1 || fragmentSize > 64) throw new ArgumentOutOfRangeException(nameof(fragmentSize));
        int hits = 0, visited = 0;
        DagBinding? left = split == 0 ? null : BuildDag(input[..split], canonicalToInput[..split], 0,
            fragmentSize, useCache, ref hits, ref visited);
        DagBinding? right = split == input.Length ? null : BuildDag(input[split..], canonicalToInput[split..], split,
            fragmentSize, useCache, ref hits, ref visited);
        return new DagMeet(left?.Node, left?.Placement ?? new Placement(0, 1),
            right?.Node, right?.Placement ?? new Placement(0, 1), split, input.Length, hits, visited);
    }


    private static DagBinding AbsoluteBinding(DagNode node, Placement placement) =>
        new(node, placement, checked(placement.Anchor + node.Extent * placement.Scale));

    private static DagBinding ChildBinding(DagBinding parent, DagNode.Edge edge)
    {
        ulong anchor = checked(parent.Placement.Anchor + edge.Placement.Anchor * parent.Placement.Scale);
        ulong scale = edge.Node.Extent == 0 ? 1 : checked(edge.Placement.Scale * parent.Placement.Scale);
        return AbsoluteBinding(edge.Node, new Placement(anchor, scale));
    }

    // Only the affected leaf is decoded. The caller's permutation must
    // correspond to the supplied snapshot; a saved snapshot requires its
    // saved binding. No other leaf is normalized or inspected.
    private DagBinding ReplaceDagRow(DagBinding binding, int offset, int inputSlot, Row replacement,
        Span<int> map, bool useCache, ref int hits, ref int visited)
    {
        if (binding.Node.Leaf is { } leaf)
        {
            int length = leaf.Count;
            Span<Row> input = stackalloc Row[length];
            Span<int> nextMap = stackalloc int[length];
            ulong seen = 0;
            for (int i = 0; i < length; ++i)
            {
                int slot = map[offset + i] - offset;
                if ((uint)slot >= (uint)length || (seen & (1UL << slot)) != 0)
                    throw new ArgumentException("Permutation does not match the leaf.");
                seen |= 1UL << slot;
                var row = leaf.GeometryAt(i);
                input[slot] = new Row(
                    checked(binding.Placement.Anchor + row.First * binding.Placement.Scale),
                    checked(binding.Placement.Anchor + row.Last * binding.Placement.Scale),
                    checked(row.Step * binding.Placement.Scale));
            }
            input[inputSlot - offset] = replacement;
            var updated = BuildDag(input, nextMap, offset, length, useCache, ref hits, ref visited);
            nextMap.CopyTo(map.Slice(offset, length));
            return updated;
        }

        var left = ChildBinding(binding, binding.Node.Left);
        var right = ChildBinding(binding, binding.Node.Right);
        int middle = offset + left.Node.Count;
        if (inputSlot < middle)
            left = ReplaceDagRow(left, offset, inputSlot, replacement, map, useCache, ref hits, ref visited);
        else
            right = ReplaceDagRow(right, middle, inputSlot, replacement, map, useCache, ref hits, ref visited);
        return ComposeDag(left, right, useCache, ref hits, ref visited);
    }

    internal DagMeet UpdateDagRow(DagMeet previous, int inputSlot, Row replacement,
        Span<int> canonicalToInput, bool useCache = true)
    {
        if ((uint)inputSlot >= (uint)previous.count) throw new ArgumentOutOfRangeException(nameof(inputSlot));
        if (canonicalToInput.Length != previous.count) throw new ArgumentException("Permutation slots do not match topology.");
        int hits = 0, visited = 0;
        var left = previous.LeftRoot;
        var right = previous.RightRoot;
        var lp = previous.leftPlacement;
        var rp = previous.rightPlacement;
        if (inputSlot < previous.split)
        {
            var next = ReplaceDagRow(AbsoluteBinding(left!, lp), 0, inputSlot, replacement,
                canonicalToInput, useCache, ref hits, ref visited);
            left = next.Node; lp = next.Placement;
        }
        else
        {
            var next = ReplaceDagRow(AbsoluteBinding(right!, rp), previous.split, inputSlot, replacement,
                canonicalToInput, useCache, ref hits, ref visited);
            right = next.Node; rp = next.Placement;
        }
        return new DagMeet(left, lp, right, rp, previous.split, previous.count, hits, visited);
    }


    // Occurrence-local persistent bindings: geometry is interned, maps and
    // counters never are. Children retain absolute placements, so rebasing
    // a parent requires no changes to any unaffected child.
    internal sealed class BoundNode
    {
        internal DagBinding Binding { get; }
        internal BoundNode? Left { get; }
        internal BoundNode? Right { get; }
        private readonly ulong packedMap;
        private readonly byte[]? wideMap;
        private readonly ulong[]? values;
        internal ulong Ceiling { get; }
        internal int Count => Binding.Node.Count;

        internal BoundNode(DagBinding binding, ReadOnlySpan<int> map, ulong[] values)
        {
            Binding = binding; this.values = values;
            // Up to sixteen four-bit leaf-local slots fit in one word.
            // Larger leaves keep a compact byte map, not an int array.
            if (map.Length <= 16)
            {
                ulong packed = 0;
                for (int i = 0; i < map.Length; ++i) packed |= (ulong)map[i] << (i * 4);
                packedMap = packed;
            }
            else
            {
                wideMap = new byte[map.Length];
                for (int i = 0; i < map.Length; ++i) wideMap[i] = checked((byte)map[i]);
            }
            foreach (ulong value in values) Ceiling = Math.Max(Ceiling, value);
        }

        private BoundNode(DagBinding binding, ulong packedMap, byte[]? wideMap, ulong[] values)
        {
            Binding = binding; this.packedMap = packedMap; this.wideMap = wideMap; this.values = values;
            foreach (ulong value in values) Ceiling = Math.Max(Ceiling, value);
        }

        private int InputSlot(int canonical) => wideMap is null
            ? (int)((packedMap >> (canonical * 4)) & 15) : wideMap[canonical];

        internal BoundNode(DagBinding binding, BoundNode left, BoundNode right)
        {
            Binding = binding; Left = left; Right = right;
            Ceiling = Math.Max(left.Ceiling, right.Ceiling);
        }

        internal void DecodeBinding(Span<int> map, Span<ulong> original)
        {
            for (int i = 0; i < Count; ++i)
            {
                int slot = InputSlot(i);
                map[i] = slot;
                original[slot] = values![i];
            }
        }

        internal BoundNode ReplaceValue(int slot, ulong value)
        {
            int index = 0;
            while (index < Count && InputSlot(index) != slot) ++index;
            if (index == Count) throw new InvalidOperationException("Missing local counter binding.");
            if (values![index] == value) return this;
            var next = (ulong[])values.Clone();
            next[index] = value;
            return new BoundNode(Binding, packedMap, wideMap, next);
        }

        internal ulong Counter(ulong dimension, ulong limit)
        {
            if (limit == 0 || Ceiling == 0 || dimension < Binding.Placement.Anchor ||
                dimension > Binding.Maximum) return 0;
            if (Binding.Node.Leaf is { } leaf)
                return leaf.Counter(Binding.Placement, values!, dimension, limit);
            if (Binding.Placement.Scale != 1 && (dimension - Binding.Placement.Anchor) % Binding.Placement.Scale != 0)
                return 0;
            BoundNode first = Left!, second = Right!;
            if (first.Ceiling < second.Ceiling) (first, second) = (second, first);
            ulong known = first.Counter(dimension, limit);
            if (known == limit || second.Ceiling <= known) return known;
            return Math.Max(known, second.Counter(dimension, limit));
        }
    }

    internal sealed class BoundDagMeet
    {
        internal BoundNode? Left { get; }
        internal BoundNode? Right { get; }
        internal int Split { get; }
        internal int Count { get; }
        private readonly ulong lower, upper;
        internal bool IsProvenEmpty { get; }
        internal int GeometryNodes { get; }
        internal int BindingNodes { get; }

        internal BoundDagMeet(BoundNode? left, BoundNode? right, int split, int count,
            int geometryNodes, int bindingNodes)
        {
            Left = left; Right = right; Split = split; Count = count;
            GeometryNodes = geometryNodes; BindingNodes = bindingNodes;
            if (left is null || right is null) { IsProvenEmpty = true; return; }
            var a = left.Binding; var b = right.Binding;
            lower = Math.Max(a.Placement.Anchor, b.Placement.Anchor);
            upper = Math.Min(a.Maximum, b.Maximum);
            ulong divisor = Gcd(a.Node.Extent == 0 ? 0 : a.Placement.Scale, b.Node.Extent == 0 ? 0 : b.Placement.Scale);
            ulong delta = a.Placement.Anchor >= b.Placement.Anchor ? a.Placement.Anchor - b.Placement.Anchor : b.Placement.Anchor - a.Placement.Anchor;
            IsProvenEmpty = lower > upper || (divisor != 0 && delta % divisor != 0);
        }

        internal ulong Counter(ulong dimension)
        {
            if (IsProvenEmpty || dimension < lower || dimension > upper || Left is not { } left || Right is not { } right) return 0;
            if (left.Ceiling > right.Ceiling) (left, right) = (right, left);
            return right.Counter(dimension, left.Counter(dimension, ulong.MaxValue));
        }
    }

    private BoundNode BuildBound(ReadOnlySpan<Row> input, ReadOnlySpan<ulong> values, int fragmentSize,
        bool useCache, ref int hits, ref int visited)
    {
        if (input.Length <= fragmentSize)
        {
            Span<int> map = stackalloc int[input.Length];
            var bound = new ulong[input.Length];
            var binding = BuildDag(input, map, 0, fragmentSize, useCache, ref hits, ref visited);
            BindCanonicalValues(values, map, bound);
            return new BoundNode(binding, map, bound);
        }
        int middle = input.Length / 2;
        var left = BuildBound(input[..middle], values[..middle], fragmentSize, useCache, ref hits, ref visited);
        var right = BuildBound(input[middle..], values[middle..], fragmentSize, useCache, ref hits, ref visited);
        return new BoundNode(ComposeDag(left.Binding, right.Binding, useCache, ref hits, ref visited), left, right);
    }

    internal BoundDagMeet CompileBoundDagMeet(ReadOnlySpan<Row> input, int split, ReadOnlySpan<ulong> values,
        int fragmentSize = 8, bool useCache = true)
    {
        if ((uint)split > (uint)input.Length) throw new ArgumentOutOfRangeException(nameof(split));
        if (values.Length != input.Length) throw new ArgumentException("Counter slots do not match topology.");
        if (fragmentSize < 1 || fragmentSize > 64) throw new ArgumentOutOfRangeException(nameof(fragmentSize));
        int hits = 0, visited = 0;
        var left = split == 0 ? null : BuildBound(input[..split], values[..split], fragmentSize, useCache, ref hits, ref visited);
        var right = split == input.Length ? null : BuildBound(input[split..], values[split..], fragmentSize, useCache, ref hits, ref visited);
        return new BoundDagMeet(left, right, split, input.Length, visited, visited);
    }

    private BoundNode UpdateBound(BoundNode previous, int slot, Row? replacement, ulong? value,
        bool useCache, ref int hits, ref int geometry, ref int bindings)
    {
        ++bindings;
        if (previous.Left is not { } left)
        {
            if (replacement is not { } row) return previous.ReplaceValue(slot, value!.Value);
            Span<int> map = stackalloc int[previous.Count];
            Span<ulong> original = stackalloc ulong[previous.Count];
            previous.DecodeBinding(map, original);
            if (value is { } counter) original[slot] = counter;
            var binding = ReplaceDagRow(previous.Binding, 0, slot, row, map, useCache, ref hits, ref geometry);
            var bound = new ulong[map.Length];
            BindCanonicalValues(original, map, bound);
            return new BoundNode(binding, map, bound);
        }
        var right = previous.Right!;
        if (slot < left.Count)
            left = UpdateBound(left, slot, replacement, value, useCache, ref hits, ref geometry, ref bindings);
        else
            right = UpdateBound(right, slot - left.Count, replacement, value, useCache, ref hits, ref geometry, ref bindings);
        if (ReferenceEquals(left, previous.Left) && ReferenceEquals(right, previous.Right)) return previous;
        var next = replacement.HasValue ? ComposeDag(left.Binding, right.Binding, useCache, ref hits, ref geometry)
            : previous.Binding;
        return new BoundNode(next, left, right);
    }

    internal BoundDagMeet UpdateBoundDag(BoundDagMeet previous, int slot, Row? replacement = null,
        ulong? value = null, bool useCache = true)
    {
        if ((uint)slot >= (uint)previous.Count) throw new ArgumentOutOfRangeException(nameof(slot));
        if (!replacement.HasValue && !value.HasValue) return previous;
        int hits = 0, geometry = 0, bindings = 0;
        var left = previous.Left;
        var right = previous.Right;
        if (slot < previous.Split)
            left = UpdateBound(left!, slot, replacement, value, useCache, ref hits, ref geometry, ref bindings);
        else
            right = UpdateBound(right!, slot - previous.Split, replacement, value, useCache, ref hits, ref geometry, ref bindings);
        return new BoundDagMeet(left, right, previous.Split, previous.Count, geometry, bindings);
    }



    // Compressed sparse row dispatch: one descriptor per leaf occurrence,
    // with an index into those descriptors for each absolute residue.
    // No causal values are copied. The index is optional and immutable.
    private sealed class ResidueDispatch
    {
        private readonly record struct Leaf(Plan Plan, Placement Placement, ulong Maximum, int Offset, ulong Mask);
        private readonly Leaf[] leaves;
        private readonly int[] offsets, indices;
        private List<int>?[]? changedBuckets;
        private int entries;
        internal int Entries => entries;

        private ResidueDispatch(Leaf[] leaves, int[] offsets, int[] indices)
        {
            this.leaves = leaves; this.offsets = offsets; this.indices = indices;
            entries = indices.Length;
        }

        private static void Gather(DagBinding binding, int offset, List<Leaf> leaves)
        {
            if (binding.Node.Leaf is { } plan)
            {
                ulong mask = DagNode.TransformResidues(new DagNode.Edge(binding.Node, binding.Placement));
                leaves.Add(new Leaf(plan, binding.Placement, binding.Maximum, offset, mask));
                return;
            }
            Gather(ChildBinding(binding, binding.Node.Left), offset, leaves);
            Gather(ChildBinding(binding, binding.Node.Right), offset + binding.Node.Left.Node.Count, leaves);
        }

        internal static ResidueDispatch? TryBuild(DagMeet geometry)
        {
            if (geometry.IsProvenEmpty || geometry.LeftRoot is not { } left ||
                geometry.RightRoot is not { } right) return null;
            var leaves = new List<Leaf>();
            Gather(AbsoluteBinding(left, geometry.leftPlacement), 0, leaves);
            int split = leaves.Count;
            Gather(AbsoluteBinding(right, geometry.rightPlacement), geometry.split, leaves);
            Span<int> counts = stackalloc int[128];
            counts.Clear();
            long total = 0;
            for (int i = 0; i < leaves.Count; ++i)
            {
                ulong bits = leaves[i].Mask;
                int side = i < split ? 0 : 64;
                total += BitOperations.PopCount(bits);
                // Admission policy only: dense geometry retains the exact DAG.
                if (total > 16L * leaves.Count || total > 65536) return null;
                while (bits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    ++counts[side + bit];
                }
            }
            var offsets = new int[129];
            for (int i = 0; i < counts.Length; ++i) offsets[i + 1] = offsets[i] + counts[i];
            var indices = new int[(int)total];
            offsets.AsSpan(0, 128).CopyTo(counts);
            for (int i = 0; i < leaves.Count; ++i)
            {
                ulong bits = leaves[i].Mask;
                int side = i < split ? 0 : 64;
                while (bits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    indices[counts[side + bit]++] = i;
                }
            }
            return new ResidueDispatch(leaves.ToArray(), offsets, indices);
        }


        // Leaf boundaries do not change during row replacement. Update the
        // descriptor in place and materialize only buckets whose membership
        // changed. The original CSR remains the baseline for untouched buckets.
        internal bool Repair(DagMeet geometry, int offset)
        {
            int lo = 0, hi = leaves.Length - 1;
            while (lo < hi)
            {
                int middle = lo + (hi - lo) / 2;
                if (leaves[middle].Offset < offset) lo = middle + 1;
                else hi = middle;
            }
            int index = lo;
            var old = leaves[index];
            if (old.Offset != offset) return false;
            bool left = offset < geometry.split;
            var binding = left ? AbsoluteBinding(geometry.LeftRoot!, geometry.leftPlacement) :
                AbsoluteBinding(geometry.RightRoot!, geometry.rightPlacement);
            int start = left ? 0 : geometry.split;
            while (binding.Node.Leaf is null)
            {
                int middle = start + binding.Node.Left.Node.Count;
                if (offset < middle) binding = ChildBinding(binding, binding.Node.Left);
                else { start = middle; binding = ChildBinding(binding, binding.Node.Right); }
            }
            if (start != offset || binding.Node.Count != old.Plan.Count) return false;
            ulong mask = DagNode.TransformResidues(new DagNode.Edge(binding.Node, binding.Placement));
            int nextEntries = entries - BitOperations.PopCount(old.Mask) + BitOperations.PopCount(mask);
            if (nextEntries > 16L * leaves.Length || nextEntries > 65536) return false;
            ulong changed = old.Mask ^ mask;
            while (changed != 0)
            {
                int bit = BitOperations.TrailingZeroCount(changed);
                changed &= changed - 1;
                int bucket = (left ? 0 : 64) + bit;
                var directory = changedBuckets ??= new List<int>?[128];
                var list = directory[bucket];
                if (list is null)
                {
                    list = new List<int>(offsets[bucket + 1] - offsets[bucket] + 1);
                    for (int k = offsets[bucket]; k < offsets[bucket + 1]; ++k) list.Add(indices[k]);
                    directory[bucket] = list;
                }
                if ((mask & (1UL << bit)) != 0) list.Add(index);
                else
                {
                    int position = list.IndexOf(index);
                    if (position < 0) throw new InvalidOperationException("Residue dispatch membership mismatch.");
                    list[position] = list[^1];
                    list.RemoveAt(list.Count - 1);
                }
            }
            leaves[index] = new Leaf(binding.Node.Leaf!, binding.Placement, binding.Maximum, offset, mask);
            entries = nextEntries;
            return true;
        }

        private ReadOnlySpan<int> Bucket(int bucket) => changedBuckets?[bucket] is { } changed
            ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(changed)
            : indices.AsSpan(offsets[bucket], offsets[bucket + 1] - offsets[bucket]);


        // Compile exact coordinate candidates using the same sparse leaf
        // directory as the cold evaluator. Indices remain canonical slots.
        internal bool CollectSlots(ulong dimension, bool right, Span<int> slots, ref int used)
        {
            int bucket = (int)(dimension & 63) + (right ? 64 : 0);
            foreach (int i in Bucket(bucket))
            {
                var leaf = leaves[i];
                if (dimension > leaf.Maximum ||
                    !leaf.Placement.TryNormalize(dimension, out ulong coordinate)) continue;
                ulong bits = leaf.Plan.CandidateSlots(coordinate);
                while (bits != 0)
                {
                    int slot = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    Row row = leaf.Plan.GeometryAt(slot);
                    if (coordinate < row.First || coordinate > row.Last ||
                        (row.Step > 1 && (coordinate - row.First) % row.Step != 0)) continue;
                    if (used == slots.Length) return false;
                    slots[used++] = leaf.Offset + slot;
                }
            }
            return true;
        }

        private ulong Maximum(int bucket, ReadOnlySpan<ulong> values, ulong dimension, ulong limit)
        {
            ulong result = 0;
            foreach (int i in Bucket(bucket))
            {
                var leaf = leaves[i];
                if (dimension < leaf.Placement.Anchor || dimension > leaf.Maximum) continue;
                result = Math.Max(result, leaf.Plan.Counter(leaf.Placement,
                    values.Slice(leaf.Offset, leaf.Plan.Count), dimension, limit));
                if (result == limit) break;
            }
            return result;
        }

        internal ulong Counter(ReadOnlySpan<ulong> values, ulong dimension)
        {
            int left = (int)(dimension & 63), right = left + 64;
            int leftCount = Bucket(left).Length;
            int rightCount = Bucket(right).Length;
            if (leftCount == 0 || rightCount == 0) return 0;
            if (leftCount > rightCount) (left, right) = (right, left);
            ulong limit = Maximum(left, values, dimension, ulong.MaxValue);
            return limit == 0 ? 0 : Maximum(right, values, dimension, limit);
        }
    }

    // Single-owner, mutable counter plane for workloads that do not need
    // persistent snapshots. Geometry remains immutable and internable.
    // The inverse permutation permits O(1) counter writes; a geometry
    // change repairs only its affected leaf. Not thread-safe.
    internal sealed class MutableDagMeet
    {
        private readonly PortableCausalTopologyMemo memo;
        private DagMeet geometry;
        private readonly int[] canonicalToInput, inputToCanonical;
        private readonly ulong[] counters;
        private ulong[]? stableCounters;
        private sealed class Probe(ulong epoch, ulong dimension, int leftCount, int[]? slots, bool stableSlots = false)
        {
            internal ulong Epoch = epoch;
            internal readonly ulong Dimension = dimension;
            internal readonly int LeftCount = leftCount;
            internal readonly int[]? Slots = slots;
            internal readonly bool StableSlots = stableSlots;
        }
        private readonly record struct GeometryEdit(Row Before, Row After, ulong Residues);
        private GeometryEdit[]? edits;
        private ulong[]? residueEpochs;
        internal long ResidueCertifiedHits { get; private set; }
        internal long RetainedProbeHits { get; private set; }
        private Probe?[]? probes;
        private readonly record struct Observation(ulong Epoch, ulong Dimension, bool Valid);
        private Observation[]? observations;
        private Probe?[]? adaptiveProbes;
        private byte[]? replacementWays;
        private ulong epoch;
        private ResidueDispatch? dispatch;
        private bool dispatchAttempted;
        internal enum QueryStrategy : byte { Direct, Adaptive, Dispatched }
        private readonly record struct RecentCoordinate(ulong Dimension, bool Valid);
        private RecentCoordinate[]? recent;
        private int profileQueries, profileRepeats, profileEdits;
        internal QueryStrategy SelectedStrategy { get; private set; }
        internal int StrategyChanges { get; private set; }
        internal int DispatchEntries => dispatch?.Entries ?? 0;
        internal long AdaptiveHits { get; private set; }
        internal long AdaptiveAdmissions { get; private set; }
        internal long ProbeHits { get; private set; }
        internal long ProbeMisses { get; private set; }
        internal int Count => counters.Length;
        internal int LastGeometryNodes { get; private set; }
        internal int LastReboundSlots { get; private set; }

        internal MutableDagMeet(PortableCausalTopologyMemo memo, ReadOnlySpan<Row> input, int split,
            ReadOnlySpan<ulong> values, int fragmentSize, bool useCache)
        {
            this.memo = memo;
            canonicalToInput = new int[input.Length];
            inputToCanonical = new int[input.Length];
            counters = new ulong[input.Length];
            geometry = memo.CompileDagMeet(input, split, canonicalToInput, fragmentSize, useCache);
            BindCanonicalValues(values, canonicalToInput, counters);
            for (int i = 0; i < Count; ++i) inputToCanonical[canonicalToInput[i]] = i;
        }

        internal ulong Counter(ulong dimension) => geometry.Counter(counters, dimension);
        internal ulong CounterWithoutMeetPruning(ulong dimension) => geometry.CounterUnpruned(counters, dimension);
        internal ulong CounterDispatched(ulong dimension)
        {
            if (!geometry.MayMeet(dimension)) return 0;
            if (!dispatchAttempted)
            {
                dispatch = ResidueDispatch.TryBuild(geometry);
                dispatchAttempted = true;
            }
            return dispatch is { } compiled ? compiled.Counter(counters, dimension) : Counter(dimension);
        }


        // Deterministic online policy. Only queries surviving the root proof
        // enter the profile. Exact tags avoid counting collisions as recurrence.
        // Selection changes performance, never the meaning of a counter.
        internal ulong CounterSelected(ulong dimension)
        {
            if (!geometry.MayMeet(dimension)) return 0;
            if (Count < 64) return Counter(dimension);
            var history = recent ??= new RecentCoordinate[128];
            ulong mixed = unchecked((dimension ^ (dimension >> 32)) * 0x9E3779B97F4A7C15UL);
            int index = (int)((mixed ^ (mixed >> 32)) & 127UL);
            var previous = history[index];
            if (previous.Valid && previous.Dimension == dimension) ++profileRepeats;
            else history[index] = new RecentCoordinate(dimension, true);
            if (++profileQueries == 64)
            {
                var next = QueryStrategy.Direct;
                if (profileRepeats >= 32 && profileEdits <= 8)
                    next = QueryStrategy.Adaptive;
                else if (Count >= 128)
                {
                    if (!dispatchAttempted)
                    {
                        dispatch = ResidueDispatch.TryBuild(geometry);
                        dispatchAttempted = true;
                    }
                    if (dispatch is not null) next = QueryStrategy.Dispatched;
                    else if (profileRepeats >= 32 && profileEdits <= 8) next = QueryStrategy.Adaptive;
                }
                if (SelectedStrategy != next) { SelectedStrategy = next; ++StrategyChanges; }
                profileQueries = profileRepeats = profileEdits = 0;
            }
            return SelectedStrategy switch
            {
                QueryStrategy.Adaptive => CounterAdaptiveCore(dimension, dispatch is not null),
                QueryStrategy.Dispatched when dispatch is { } compiled => compiled.Counter(counters, dimension),
                _ => Counter(dimension)
            };
        }

        internal ulong CounterWithoutResiduePruning(ulong dimension) => geometry.MayMeet(dimension)
            ? geometry.CounterUnpruned(counters, dimension, pruneResidues: false) : 0;


        // Optional execution-local inline cache for repeated coordinates.
        // Entries describe only geometric membership; counter writes do
        // not invalidate them. Dense probes retain an exact DAG fallback.
        internal ulong CounterCached(ulong dimension)
        {
            var directory = probes ??= new Probe?[256];
            ulong mixed = unchecked((dimension ^ (dimension >> 32)) * 0x9E3779B97F4A7C15UL);
            int index = (int)((mixed ^ (mixed >> 32)) & 255UL);
            var entry = directory[index];
            if (entry is not null && entry.Epoch == epoch && entry.Dimension == dimension)
                ++ProbeHits;
            else
            {
                ++ProbeMisses;
                entry = BuildProbe(dimension);
                directory[index] = entry;
            }
            return EvaluateProbe(entry, dimension);
        }

        private Probe BuildProbe(ulong dimension, bool useDispatch = false, bool stableSlots = false)
        {
            Span<int> scratch = stackalloc int[64];
            int used = 0, leftCount = 0;
            int[]? selected = null;
            if (!geometry.MayMeet(dimension) || geometry.LeftRoot is not { } left || geometry.RightRoot is not { } right)
                selected = [];
            else if (useDispatch && dispatch is { } compiled)
            {
                if (compiled.CollectSlots(dimension, false, scratch, ref used))
                {
                    leftCount = used;
                    if (leftCount == 0) selected = [];
                    else if (compiled.CollectSlots(dimension, true, scratch, ref used))
                        selected = used == leftCount ? [] : scratch[..used].ToArray();
                }
            }
            else if (left.CollectSlots(geometry.leftPlacement, dimension, 0, scratch, ref used))
            {
                leftCount = used;
                if (leftCount == 0) selected = [];
                else if (right.CollectSlots(geometry.rightPlacement, dimension, geometry.split, scratch, ref used))
                    selected = used == leftCount ? [] : scratch[..used].ToArray();
            }
            if (selected is { Length: 0 }) leftCount = 0;
            if (stableSlots && selected is not null)
                for (int i = 0; i < selected.Length; ++i) selected[i] = canonicalToInput[selected[i]];
            return new Probe(epoch, dimension, leftCount, selected, stableSlots);
        }

        // Two-touch admission; four ways per set prevent a small recurrent
        // working set from thrashing on a direct-mapped collision. A miss
        // is always evaluated exactly, even when never admitted.
        internal ulong CounterAdaptive(ulong dimension) => CounterAdaptiveCore(dimension, false);

        internal ulong CounterHybrid(ulong dimension)
        {
            if (!geometry.MayMeet(dimension)) return 0;
            if (!dispatchAttempted)
            {
                dispatch = ResidueDispatch.TryBuild(geometry);
                dispatchAttempted = true;
            }
            return CounterAdaptiveCore(dimension, true);
        }

        // Stable input identities let a probe survive edits outside its
        // actual membership. The bounded history is a cache policy, not a
        // bound on geometry changes; expired entries are compiled afresh.
        // Optional dense value plane indexed by stable input identity.
        // Allocated only for this experimental policy, never for the DAG.
        internal ulong CounterStableHybrid(ulong dimension)
        {
            if (!geometry.MayMeet(dimension)) return 0;
            if (stableCounters is null)
            {
                var plane = new ulong[Count];
                for (int i = 0; i < Count; ++i) plane[i] = counters[inputToCanonical[i]];
                stableCounters = plane;
            }
            return CounterLocalHybrid(dimension);
        }

        internal ulong CounterLocalHybrid(ulong dimension)
        {
            if (!geometry.MayMeet(dimension)) return 0;
            edits ??= new GeometryEdit[32];
            residueEpochs ??= new ulong[64];
            if (!dispatchAttempted)
            {
                dispatch = ResidueDispatch.TryBuild(geometry);
                dispatchAttempted = true;
            }
            return CounterAdaptiveCore(dimension, true, stableSlots: true);
        }

        private static bool Includes(Row row, ulong dimension) =>
            dimension >= row.First && dimension <= row.Last &&
            (row.Step == 0 || (dimension - row.First) % row.Step == 0);

        private static ulong RowResidues(Row row)
        {
            int residue = (int)(row.First & 63UL), first = residue;
            int step = (int)(row.Step & 63UL);
            UInt128 length = row.Step == 0 ? 1 :
                (UInt128)(row.Last - row.First) / row.Step + 1;
            ulong mask = 0;
            for (int i = 0; i < (int)UInt128.Min(length, 64); ++i)
            {
                mask |= 1UL << residue;
                residue = (residue + step) & 63;
                if (residue == first) break;
            }
            return mask;
        }

        private bool RetainProbe(Probe entry)
        {
            if (entry.Epoch == epoch) return true;
            if (!entry.StableSlots || edits is null || residueEpochs is null || epoch < entry.Epoch)
                return false;
            int residue = (int)(entry.Dimension & 63UL);
            // No edit could have changed membership in this residue since
            // compilation. This proof survives even beyond the history ring.
            if (residueEpochs[residue] <= entry.Epoch)
            {
                entry.Epoch = epoch;
                ++RetainedProbeHits;
                ++ResidueCertifiedHits;
                return true;
            }
            if (epoch - entry.Epoch > (ulong)edits.Length) return false;
            ulong bit = 1UL << residue;
            for (ulong age = epoch - entry.Epoch; age != 0; --age)
            {
                var edit = edits[(int)((epoch - age + 1) & 31UL)];
                if ((edit.Residues & bit) != 0 &&
                    Includes(edit.Before, entry.Dimension) != Includes(edit.After, entry.Dimension))
                    return false;
            }
            entry.Epoch = epoch;
            ++RetainedProbeHits;
            return true;
        }

        private ulong CounterAdaptiveCore(ulong dimension, bool useDispatch, bool stableSlots = false)
        {
            if (!geometry.MayMeet(dimension)) return 0;
            ulong mixed = unchecked((dimension ^ (dimension >> 32)) * 0x9E3779B97F4A7C15UL);
            mixed ^= mixed >> 32;
            int first = (int)(mixed & 63UL) * 4;
            var directory = adaptiveProbes ??= new Probe?[256];
            int free = -1;
            for (int i = first; i < first + 4; ++i)
            {
                var entry = directory[i];
                if (entry is null || entry.StableSlots != stableSlots || (!stableSlots && entry.Epoch != epoch))
                {
                    if (free < 0) free = i;
                    continue;
                }
                if (entry.Dimension == dimension)
                {
                    if (!RetainProbe(entry)) { free = i; continue; }
                    ++AdaptiveHits;
                    return EvaluateProbe(entry, dimension, useDispatch);
                }
            }

            var seen = observations ??= new Observation[512];
            int observed = (int)(mixed & 511UL);
            var prior = seen[observed];
            if (!prior.Valid || (!stableSlots && prior.Epoch != epoch) || prior.Dimension != dimension)
            {
                seen[observed] = new Observation(epoch, dimension, true);
                return ColdCounter(dimension, useDispatch);
            }

            var compiled = BuildProbe(dimension, useDispatch, stableSlots);
            ++AdaptiveAdmissions;
            if (free < 0)
            {
                var ways = replacementWays ??= new byte[64];
                int set = first / 4;
                free = first + ways[set];
                ways[set] = (byte)((ways[set] + 1) & 3);
            }
            directory[free] = compiled;
            return EvaluateProbe(compiled, dimension, useDispatch);
        }

        private ulong ColdCounter(ulong dimension, bool useDispatch) =>
            useDispatch && dispatch is { } compiled ? compiled.Counter(counters, dimension) : Counter(dimension);

        private ulong EvaluateProbe(Probe entry, ulong dimension, bool useDispatch = false)
        {
            if (entry.Slots is not { } slots) return ColdCounter(dimension, useDispatch);
            if (slots.Length == 0) return 0;
            if (entry.StableSlots && stableCounters is null)
            {
                ulong left = 0, right = 0;
                for (int i = 0; i < entry.LeftCount; ++i)
                    left = Math.Max(left, counters[inputToCanonical[slots[i]]]);
                if (left == 0) return 0;
                for (int i = entry.LeftCount; i < slots.Length; ++i)
                {
                    right = Math.Max(right, counters[inputToCanonical[slots[i]]]);
                    if (right >= left) return left;
                }
                return right;
            }
            var plane = entry.StableSlots ? stableCounters! : counters;
            ulong maximum = 0, other = 0;
            for (int i = 0; i < entry.LeftCount; ++i) maximum = Math.Max(maximum, plane[slots[i]]);
            if (maximum == 0) return 0;
            for (int i = entry.LeftCount; i < slots.Length; ++i)
            {
                other = Math.Max(other, plane[slots[i]]);
                if (other >= maximum) return maximum;
            }
            return other;
        }

        internal ulong ValueAt(int slot) => counters[inputToCanonical[slot]];

        internal void SetCounter(int slot, ulong value)
        {
            counters[inputToCanonical[slot]] = value;
            if (stableCounters is not null) stableCounters[slot] = value;
            LastGeometryNodes = 0;
            LastReboundSlots = 1;
        }


        private static Row ReadOriginalRow(DagBinding binding, int canonicalSlot)
        {
            var row = binding.Node.Leaf!.GeometryAt(canonicalSlot);
            return new Row(
                checked(binding.Placement.Anchor + row.First * binding.Placement.Scale),
                checked(binding.Placement.Anchor + row.Last * binding.Placement.Scale),
                checked(row.Step * binding.Placement.Scale));
        }

        internal void ReplaceRow(int slot, Row replacement, ulong? value = null, bool useCache = true, bool retainDispatch = true)
        {
            if ((uint)slot >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(slot));
            bool left = slot < geometry.split;
            int offset = left ? 0 : geometry.split;
            var node = left ? geometry.LeftRoot! : geometry.RightRoot!;
            // Reuse the leaf search for edit history instead of walking
            // the same path a second time. Without history, skip affine work.
            bool track = edits is not null;
            DagBinding binding = track ? AbsoluteBinding(node, left ? geometry.leftPlacement : geometry.rightPlacement) : default;
            while (node.Leaf is null)
            {
                int middle = offset + node.Left.Node.Count;
                var edge = slot < middle ? node.Left : node.Right;
                if (slot >= middle) offset = middle;
                if (track) binding = ChildBinding(binding, edge);
                node = edge.Node;
            }
            Row oldRow = track ? ReadOriginalRow(binding, inputToCanonical[slot] - offset) : default;
            int length = node.Count;
            Span<ulong> original = stackalloc ulong[length];
            for (int i = 0; i < length; ++i)
                original[i] = counters[inputToCanonical[offset + i]];
            if (value is { } updated) original[slot - offset] = updated;

            // UpdateDagRow validates the replacement before changing the map.
            var next = memo.UpdateDagRow(geometry, slot, replacement, canonicalToInput, useCache);
            for (int i = offset; i < offset + length; ++i)
            {
                int source = canonicalToInput[i];
                inputToCanonical[source] = i;
                counters[i] = original[source - offset];
            }
            if (value is { } changed && stableCounters is not null) stableCounters[slot] = changed;
            geometry = next;
            if (recent is not null && profileEdits < 64) ++profileEdits;
            if (!retainDispatch || dispatch is null || !dispatch.Repair(next, offset))
            {
                dispatch = null;
                dispatchAttempted = false;
            }
            epoch = unchecked(epoch + 1);
            if (edits is not null && residueEpochs is not null)
            {
                ulong mask = oldRow == replacement ? 0 : RowResidues(oldRow) | RowResidues(replacement);
                edits[(int)(epoch & 31UL)] = new GeometryEdit(oldRow, replacement, mask);
                while (mask != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1;
                    residueEpochs[bit] = epoch;
                }
            }
            if (epoch == 0)
            {
                if (probes is not null) Array.Clear(probes);
                if (adaptiveProbes is not null) Array.Clear(adaptiveProbes);
                if (observations is not null) Array.Clear(observations);
                if (residueEpochs is not null) Array.Clear(residueEpochs);
            }
            LastGeometryNodes = next.VisitedNodes;
            LastReboundSlots = length;
        }
    }

    internal MutableDagMeet CompileMutableDagMeet(ReadOnlySpan<Row> input, int split,
        ReadOnlySpan<ulong> values, int fragmentSize = 8, bool useCache = true)
    {
        if (values.Length != input.Length) throw new ArgumentException("Counter slots do not match topology.");
        return new MutableDagMeet(this, input, split, values, fragmentSize, useCache);
    }

    private Plan Lookup(ReadOnlySpan<Row> scratch, ulong hash, out bool hit, bool useCache)
    {
        hit = false;
        // Large plans still work, but are never admitted to this cache.
        if (!useCache || scratch.Length > 64) return new Plan(scratch, hash);
        int index = (int)(hash & (ulong)(slots.Length - 1));
        var existing = System.Threading.Volatile.Read(ref slots[index]);
        if (existing is not null && existing.Hash == hash && existing.Matches(scratch))
        {
            hit = true;
            return existing;
        }
        var plan = new Plan(scratch, hash);
        System.Threading.Volatile.Write(ref slots[index], plan);
        return plan;
    }
}
