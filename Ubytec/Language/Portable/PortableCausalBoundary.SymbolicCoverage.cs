namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // Prove pointwise domination of an authenticated symbolic row by
    // this radix surface. Project dyadic extents onto the lattice:
    // ceil((d-residue)/stride) gives the first included q coordinate.
    // Implicit zero gaps are detected by the advancing coverage cursor.
    // A failed/abandoned proof merely requests ordinary reconstruction.
    internal bool ProvesCoverage(ulong stride, ulong residue, ReadOnlySpan<UniformInterval> intervals)
    {
        if (stride == 0 || residue >= stride)
            throw new ArgumentOutOfRangeException(nameof(stride));
        UInt128 maximum = (UInt128)((ulong.MaxValue - residue) / stride) + 1;
        UInt128 prior = 0;
        int budget = 1024;
        foreach (var run in intervals)
        {
            if (run == UniformInterval.Empty) continue;
            if (run.Start < prior || run.Start >= run.End || run.End > maximum || run.Counter == 0)
                throw new InvalidDataException("Invalid symbolic causal coverage interval.");
            prior = run.End;
            UInt128 cursor = run.Start;
            if (!CoverLattice(root, stride, residue, run.End, run.Counter, ref cursor, ref budget) ||
                cursor != run.End) return false;
        }
        return true;
    }

    private static UInt128 LatticeCeiling(UInt128 boundary, ulong stride, ulong residue) =>
        boundary <= residue ? 0 : (boundary - residue + stride - 1) / stride;

    private static bool CoverLattice(Node? node, ulong stride, ulong residue,
        UInt128 end, ulong counter, ref UInt128 cursor, ref int budget)
    {
        if (node is null || cursor == end) return true;
        if (--budget < 0) return false;
        UInt128 first = LatticeCeiling(node.Origin, stride, residue);
        UInt128 last = LatticeCeiling((UInt128)node.Origin + ((UInt128)1 << node.Height), stride, residue);
        if (last <= cursor || first >= end || first == last) return true;
        // A nonempty gap before this extent cannot be supplied by a
        // later node in the in-order traversal.
        if (first > cursor || node.Max < counter) return false;
        if (node.Min >= counter)
        {
            cursor = UInt128.Min(last, end);
            return true;
        }
        if (node.Uniform) return false;
        return CoverLattice(node.Left, stride, residue, end, counter, ref cursor, ref budget) &&
            CoverLattice(node.Right, stride, residue, end, counter, ref cursor, ref budget);
    }
}
