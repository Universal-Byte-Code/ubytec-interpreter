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
        internal ulong Hash { get; }
        internal int Count => rows.Length;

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
                    residue = (residue + step) & 63;
                    if (residue == initial) break;
                }
            }
        }

        internal bool Matches(ReadOnlySpan<Row> normalized) => normalized.SequenceEqual(rows);

        private static bool Contains(Row row, ulong coordinate) =>
            coordinate >= row.First && coordinate <= row.Last &&
            (row.Step == 0 || row.Step == 1 || (coordinate - row.First) % row.Step == 0);

        internal ulong Counter(Placement placement, ReadOnlySpan<ulong> values, ulong dimension)
        {
            if (values.Length != rows.Length) throw new ArgumentException("Counter slots do not match topology.");
            if (!placement.TryNormalize(dimension, out ulong coordinate)) return 0;
            ulong result = 0;
            if (candidates is null)
            {
                for (int i = 0; i < rows.Length; ++i)
                    if (values[i] > result && Contains(rows[i], coordinate)) result = values[i];
                return result;
            }
            ulong bits = candidates[coordinate & 63];
            while (bits != 0)
            {
                int i = BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                if (values[i] > result && Contains(rows[i], coordinate)) result = values[i];
            }
            return result;
        }
    }

    private readonly Plan?[] slots;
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
        hit = false;
        // Large plans still work, but are never admitted to this cache.
        if (!useCache || input.Length > 64) return new Plan(scratch, hash);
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
