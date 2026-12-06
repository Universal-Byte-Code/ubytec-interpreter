using System.Numerics;

namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // One contiguous constant-valued interval in a row of the causal
    // surface. End is exclusive and can equal 2^64. Empty is canonical.
    internal readonly record struct UniformInterval(UInt128 Start, UInt128 End, ulong Counter)
    {
        internal static UniformInterval Empty => new(0, 0, 0);
    }

    private static readonly UInt128 DimensionEnd = (UInt128)1 << 64;

    internal bool TryUniformInterval(out UniformInterval interval)
    {
        interval = UniformInterval.Empty;
        if (root is null) return true;
        // A compressed branch may have an implicit zero prefix inside
        // its aligned extent. Start at its first occupied leaf instead.
        var first = root;
        while (!first.Uniform) first = first.Left!;
        UInt128 start = first.Origin, end = start;
        ulong value = root.Max;
        bool Walk(Node node)
        {
            if (node.Max != value) return false;
            if (node.Uniform)
            {
                if ((UInt128)node.Origin != end) return false;
                end += (UInt128)1 << node.Height;
                return true;
            }
            return Walk(node.Left!) && Walk(node.Right!);
        }
        if (!Walk(root)) return false;
        interval = new(start, end, value);
        return true;
    }

    // Enumerate maximal nonzero runs, not individual lanes. Bound the
    // search for optional geometry; an unsuccessful fit is never an
    // admission failure. Neighboring equal runs merge even across radix
    // boundaries.
    internal UniformInterval[]? TryUniformIntervals(int maxIntervals)
    {
        if (maxIntervals < 1) throw new ArgumentOutOfRangeException(nameof(maxIntervals));
        var runs = new List<UniformInterval>();
        int visited = 0;
        bool Walk(Node? node)
        {
            if (node is null) return true;
            if (++visited > 4096) return false;
            if (!node.Uniform) return Walk(node.Left) && Walk(node.Right);
            UInt128 start = node.Origin, end = start + ((UInt128)1 << node.Height);
            if (runs.Count != 0 && runs[^1].End == start && runs[^1].Counter == node.Max)
            {
                runs[^1] = runs[^1] with { End = end };
                return true;
            }
            if (runs.Count == maxIntervals) return false;
            runs.Add(new(start, end, node.Max));
            return true;
        }
        return Walk(root) ? runs.ToArray() : null;
    }

    internal static PortableCausalBoundary FromUniformIntervals(Guid session, ReadOnlySpan<UniformInterval> intervals)
    {
        var result = Empty(session);
        UInt128 last = 0;
        foreach (var interval in intervals)
        {
            if (interval.Start < last || interval.Start >= interval.End || interval.Counter == 0)
                throw new InvalidDataException("Overlapping or empty causal strips.");
            result = result.Join(FromUniformInterval(session, interval));
            last = interval.End;
        }
        return result;
    }

    internal static PortableCausalBoundary FromUniformInterval(Guid session, UniformInterval interval)
    {
        if (interval.Start > interval.End || interval.End > DimensionEnd ||
            (interval.Start == interval.End ? interval != UniformInterval.Empty : interval.Counter == 0))
            throw new InvalidDataException("Invalid causal interval.");
        // Decompose a contiguous interval into aligned dyadic blocks.
        // At most 128 blocks over u64 coordinates, never one per lane.
        Node? node = null;
        UInt128 start = interval.Start;
        while (start < interval.End)
        {
            ulong origin = (ulong)start;
            int alignment = origin == 0 ? 64 : BitOperations.TrailingZeroCount(origin);
            UInt128 left = interval.End - start;
            int height = left == DimensionEnd ? 64 : BitOperations.Log2((ulong)left);
            height = Math.Min(height, alignment);
            node = Join(node, new Node(origin, height, interval.Counter));
            start += (UInt128)1 << height;
        }
        return new(session, node);
    }
}
