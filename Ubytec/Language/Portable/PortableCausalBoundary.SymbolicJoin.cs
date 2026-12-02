namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // Join an authenticated page-free row directly into the persistent
    // radix surface. No separately materialized predecessor tree.
    // The compressed radix remains the canonical output representation.
    internal PortableCausalBoundary JoinSymbolic(ulong stride, ulong residue,
        ReadOnlySpan<UniformInterval> intervals)
    {
        if (stride == 0 || residue >= stride)
            throw new ArgumentOutOfRangeException(nameof(stride));
        if (stride != 1) ValidateLatticeRow(stride, residue, intervals);
        UInt128 maximum = (UInt128)((ulong.MaxValue - residue) / stride) + 1;
        UInt128 prior = 0;
        var merged = root;
        foreach (var run in intervals)
        {
            if (stride == 1 && run == UniformInterval.Empty) continue;
            if (run.Start < prior || run.Start >= run.End || run.End > maximum || run.Counter == 0)
                throw new InvalidDataException("Invalid symbolic causal join interval.");
            prior = run.End;
            merged = JoinLatticeRegion(merged, 0, 64, stride, residue, run);
        }
        return ReferenceEquals(merged, root) ? this : new(Session, merged);
    }

    private static Node? JoinLatticeRegion(Node? node, ulong origin, int height,
        ulong stride, ulong residue, UniformInterval run)
    {
        UInt128 limit = (UInt128)origin + ((UInt128)1 << height);
        UInt128 first = UInt128.Max(run.Start, LatticeCeiling(origin, stride, residue));
        UInt128 last = UInt128.Min(run.End, LatticeCeiling(limit, stride, residue));
        if (first >= last) return node;

        // A sufficient full-node minimum proves every affected lane is
        // already covered. Do not descend into or split that subtree.
        if (node is not null && node.Height == height && node.Min >= run.Counter)
            return node;
        if (stride == 1 && first == origin && last == limit)
            return Join(node, new Node(origin, height, run.Counter));
        if (last - first == 1)
        {
            ulong lane = checked((ulong)(first * stride + residue));
            return Join(node, new Node(lane, 0, run.Counter));
        }

        // Two or more lattice points imply a non-leaf dyadic region.
        // Partition the existing compressed tree without allocating
        // alignment nodes, then recurse only on intersecting halves.
        int childHeight = height - 1;
        ulong rightOrigin = origin | (1UL << childHeight);
        Node? left = node is null ? null : Part(node, height, false);
        Node? right = node is null ? null : Part(node, height, true);
        Node? joinedLeft = JoinLatticeRegion(left, origin, childHeight, stride, residue, run);
        Node? joinedRight = JoinLatticeRegion(right, rightOrigin, childHeight, stride, residue, run);
        if (ReferenceEquals(joinedLeft, left) && ReferenceEquals(joinedRight, right)) return node;
        return Combine(joinedLeft, joinedRight);
    }
}
