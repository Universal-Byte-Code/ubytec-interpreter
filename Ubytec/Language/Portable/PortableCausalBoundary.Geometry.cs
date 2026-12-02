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
        UInt128 start = root.Origin, end = start;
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
