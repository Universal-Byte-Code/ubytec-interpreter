namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // A coordinate lattice d = residue + stride*q. The ordinary radix
    // representation still needs separate leaves for these sparse lanes.
    // Bound optional fitting and reconstruction work; other encodings
    // remain available for arbitrary histories and cardinalities.
    internal const int LatticeExpansion = 2048;

    private static ulong Gcd(ulong a, ulong b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    internal bool TryLatticeStride(out ulong stride, out ulong residue)
    {
        ulong first = 0, gcd = 0;
        int leaves = 0;
        bool Walk(Node? node)
        {
            if (node is null) return true;
            if (!node.Uniform) return Walk(node.Left) && Walk(node.Right);
            if (node.Height != 0 || ++leaves > LatticeExpansion) return false;
            if (leaves == 1) first = node.Origin;
            else gcd = Gcd(gcd, node.Origin - first);
            return gcd != 1;
        }
        bool valid = Walk(root) && gcd > 1;
        stride = valid ? gcd : 0;
        residue = valid ? first % gcd : 0;
        return valid;
    }

    internal UniformInterval[]? TryLatticeIntervals(ulong stride, ulong residue, int maxIntervals)
    {
        if (stride < 2 || residue >= stride || maxIntervals < 1)
            throw new ArgumentOutOfRangeException(nameof(stride));
        var runs = new List<UniformInterval>();
        int leaves = 0;
        bool Walk(Node? node)
        {
            if (node is null) return true;
            if (!node.Uniform) return Walk(node.Left) && Walk(node.Right);
            if (node.Height != 0 || ++leaves > LatticeExpansion ||
                node.Origin % stride != residue) return false;
            UInt128 q = (node.Origin - residue) / stride;
            if (runs.Count != 0 && runs[^1].End == q && runs[^1].Counter == node.Max)
            {
                runs[^1] = runs[^1] with { End = q + 1 };
                return true;
            }
            if (runs.Count == maxIntervals) return false;
            runs.Add(new(q, q + 1, node.Max));
            return true;
        }
        return Walk(root) ? runs.ToArray() : null;
    }

    internal static PortableCausalBoundary FromLatticeIntervals(Guid session, ulong stride, ulong residue,
        ReadOnlySpan<UniformInterval> intervals)
    {
        ValidateLatticeRow(stride, residue, intervals);
        Node? node = null;
        foreach (var run in intervals)
            for (UInt128 q = run.Start; q < run.End; ++q)
            {
                ulong dimension = checked((ulong)(q * stride + residue));
                node = Join(node, new Node(dimension, 0, run.Counter));
            }
        return new(session, node);
    }

    internal static void ValidateLatticeRow(ulong stride, ulong residue, ReadOnlySpan<UniformInterval> intervals)
    {
        if (stride < 2 || residue >= stride) throw new InvalidDataException("Invalid causal lattice transform.");
        UInt128 maximum = (UInt128)((ulong.MaxValue - residue) / stride) + 1;
        UInt128 last = 0, occupied = 0;
        foreach (var run in intervals)
        {
            if (run.Start < last || run.Start >= run.End || run.End > maximum || run.Counter == 0)
                throw new InvalidDataException("Invalid causal lattice interval.");
            occupied += run.End - run.Start;
            if (occupied > LatticeExpansion) throw new InvalidDataException("Oversized lattice reconstruction.");
            last = run.End;
        }
    }

    internal static ulong LatticeCounter(ulong stride, ulong residue, ReadOnlySpan<UniformInterval> runs, ulong dimension)
    {
        if (dimension % stride != residue) return 0;
        ulong q = (dimension - residue) / stride;
        int lo = 0, hi = runs.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if ((UInt128)q < runs[mid].Start) hi = mid;
            else if ((UInt128)q >= runs[mid].End) lo = mid + 1;
            else return runs[mid].Counter;
        }
        return 0;
    }
}
