namespace Ubytec.Language.Portable;

// Exact max overlay of a radix surface, a bounded active symbolic block,
// and a persistent binomial forest of sealed symbolic blocks.
// Appending a block copies only the carry path; point lookup prunes by
// coordinate envelope and counter ceiling. No implicit sparse expansion.
internal sealed class PortableHierarchicalCausalBoundary
{
    private sealed class Node
    {
        internal readonly Node? Left, Right;
        internal readonly PortableCompositeCausalBoundary Block;
        internal readonly PortableCompositeCausalBoundary.PackedRun[]? Packed;
        internal readonly int Height;
        internal readonly bool UsefulModulus;
        internal readonly ulong Min, Max, Ceiling, Residues, Modulus;

        internal Node(PortableCompositeCausalBoundary block)
        {
            Block = block;
            (Min, Max, Ceiling) = block.Bounds();
            Residues = block.ResidueMask64();
            // Min is itself occupied, hence interchangeable with the hull anchor.
            Modulus = block.AffineHull().Modulus;
            UsefulModulus = Modulus > 1 && 64UL % Modulus != 0;
            // Focus extra storage on leaves without a useful common modulus.
            if (Modulus == 1) Packed = block.TryPackRuns();
        }

        internal Node(Node left, Node right)
        {
            Left = left; Right = right;
            Height = left.Height + 1;
            Min = Math.Min(left.Min, right.Min);
            Max = Math.Max(left.Max, right.Max);
            Ceiling = Math.Max(left.Ceiling, right.Ceiling);
            Residues = left.Residues | right.Residues;
            ulong delta = left.Min >= right.Min ? left.Min - right.Min : right.Min - left.Min;
            Modulus = PortableCompositeCausalBoundary.Gcd(
                PortableCompositeCausalBoundary.Gcd(left.Modulus, right.Modulus), delta);
            UsefulModulus = Modulus > 1 && 64UL % Modulus != 0;
        }

        internal ulong Counter(ulong dimension, ulong known, ulong residueBit, int pruning)
        {
            if (Ceiling <= known || dimension < Min || dimension > Max ||
                (pruning != 0 && (Residues & residueBit) == 0)) return known;
            // A modulus dividing 64 adds no discrimination beyond the mask.
            if (pruning >= 2 && UsefulModulus &&
                (dimension - Min) % Modulus != 0) return known;
            if (Left is null)
                return pruning >= 3 && Packed is not null
                    ? PortableCompositeCausalBoundary.PackedCounter(Packed, dimension, known)
                    : Math.Max(known, Block.Counter(dimension));
            // Visit the stronger bound first to maximize pruning.
            return Left.Ceiling >= Right!.Ceiling
                ? Right.Counter(dimension, Left.Counter(dimension, known, residueBit, pruning), residueBit, pruning)
                : Left.Counter(dimension, Right.Counter(dimension, known, residueBit, pruning), residueBit, pruning);
        }

        internal PortableCausalBoundary Materialize(PortableCausalBoundary radix) =>
            Left is null ? radix.Join(Block.ToRadix()) : Right!.Materialize(Left.Materialize(radix));
    }

    private sealed record Root(Node Tree, Root? Next);
    private readonly PortableCausalBoundary radix;
    private readonly PortableCompositeCausalBoundary active;
    private readonly Root? roots;
    internal long SealedBlocks { get; }

    private PortableHierarchicalCausalBoundary(PortableCausalBoundary radix,
        PortableCompositeCausalBoundary active, Root? roots, long sealedBlocks)
    {
        this.radix = radix; this.active = active; this.roots = roots;
        SealedBlocks = sealedBlocks;
    }

    internal static PortableHierarchicalCausalBoundary Empty(Guid session) =>
        new(PortableCausalBoundary.Empty(session), PortableCompositeCausalBoundary.Empty(session), null, 0);


    // Experimental bulk construction. Ordering is permitted because pointwise
    // maximum is associative, commutative and idempotent. Low bits are the
    // most significant sorting keys: nearby leaves share dyadic congruences.
    // The sort does not change identities, counters or session boundaries.
    internal static PortableHierarchicalCausalBoundary BuildResidueOrdered(
        Guid session, IEnumerable<PortableSymbolicCausalBoundary> parts)
    {
        var state = Empty(session);
        foreach (var part in parts.OrderBy(p => ReverseBits(p.Residue)).ThenBy(p => p.Stride))
            state = state.Join(part);
        return state;
    }

    private static ulong ReverseBits(ulong x)
    {
        x = ((x & 0x5555555555555555UL) << 1) | ((x >> 1) & 0x5555555555555555UL);
        x = ((x & 0x3333333333333333UL) << 2) | ((x >> 2) & 0x3333333333333333UL);
        x = ((x & 0x0F0F0F0F0F0F0F0FUL) << 4) | ((x >> 4) & 0x0F0F0F0F0F0F0F0FUL);
        x = ((x & 0x00FF00FF00FF00FFUL) << 8) | ((x >> 8) & 0x00FF00FF00FF00FFUL);
        x = ((x & 0x0000FFFF0000FFFFUL) << 16) | ((x >> 16) & 0x0000FFFF0000FFFFUL);
        return (x << 32) | (x >> 32);
    }

    internal ulong Counter(ulong dimension) => CounterCore(dimension, 3);

    internal ulong CounterWithAffineHullOnly(ulong dimension) => CounterCore(dimension, 2);

    internal ulong CounterWithoutResiduePruning(ulong dimension) => CounterCore(dimension, 0);

    internal ulong CounterWithResidueMaskOnly(ulong dimension) => CounterCore(dimension, 1);

    private ulong CounterCore(ulong dimension, int pruning)
    {
        ulong bit = 1UL << (int)(dimension & 63);
        ulong known = Math.Max(radix.Counter(dimension), active.Counter(dimension));
        for (var root = roots; root is not null; root = root.Next)
            known = root.Tree.Counter(dimension, known, bit, pruning);
        return known;
    }

    internal PortableHierarchicalCausalBoundary JoinRadix(PortableCausalBoundary other) =>
        new(radix.Join(other), active, roots, SealedBlocks);

    internal PortableHierarchicalCausalBoundary Join(PortableSymbolicCausalBoundary incoming)
    {
        if (incoming.Session != radix.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (incoming.Stride == 1 && incoming.Runs.Length >= 8)
            return new(incoming.JoinIntoRadix(radix), active, roots, SealedBlocks);
        return JoinComposite(new PortableCompositeCausalBoundary(incoming));
    }

    internal PortableHierarchicalCausalBoundary JoinComposite(PortableCompositeCausalBoundary block)
    {
        if (block.Session != radix.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (active.TryJoin(block) is { } joined)
            return new(radix, joined, roots, SealedBlocks);

        // Seal the active block, not the entire causal history.
        return new(radix, block, CarryLeaf(roots, new Node(active)), checked(SealedBlocks + 1));
    }

    // Existing leaf identity is preserved across carries and joins.
    private static Root CarryLeaf(Root? rest, Node leaf)
    {
        var node = leaf;
        while (rest is not null && rest.Tree.Height == node.Height)
        {
            node = new Node(rest.Tree, node);
            rest = rest.Next;
        }
        return new Root(node, rest);
    }

    internal PortableHierarchicalCausalBoundary JoinHierarchy(PortableHierarchicalCausalBoundary other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (radix.Session != other.radix.Session)
            throw new InvalidOperationException("Incompatible causal sessions.");
        if (ReferenceEquals(this, other)) return this;
        if (SealedBlocks < other.SealedBlocks) return other.JoinHierarchy(this);
        var merged = JoinRadix(other.radix);
        // Shared immutable leaves already represent exactly the same max
        // terms. Skip them even when different carries rearranged roots.
        // The temporary set scales with symbolic blocks, never coordinates.
        if (other.roots is not null && !ReferenceEquals(roots, other.roots))
        {
            var known = new HashSet<Node>();
            void Remember(Node node)
            {
                if (!known.Add(node) || node.Left is null) return;
                Remember(node.Left);
                Remember(node.Right!);
            }
            for (var root = roots; root is not null; root = root.Next) Remember(root.Tree);
            Root? forest = merged.roots;
            long sealedCount = merged.SealedBlocks;
            void Include(Node node)
            {
                if (!known.Add(node)) return;
                if (node.Left is not null)
                {
                    Include(node.Left);
                    Include(node.Right!);
                    return;
                }
                forest = CarryLeaf(forest, node);
                sealedCount = checked(sealedCount + 1);
            }
            for (var root = other.roots; root is not null; root = root.Next) Include(root.Tree);
            merged = new(merged.radix, merged.active, forest, sealedCount);
        }
        return merged.JoinComposite(other.active);
    }

    internal PortableHierarchicalCausalBoundary Tick(ulong dimension)
    {
        ulong value = checked(Counter(dimension) + 1);
        return new(radix.JoinSymbolic(1, 0, [new(dimension, (UInt128)dimension + 1, value)]),
            active, roots, SealedBlocks);
    }

    // Explicit finite materialization for differential testing only.
    internal PortableCausalBoundary ToRadix()
    {
        var result = radix.Join(active.ToRadix());
        for (var root = roots; root is not null; root = root.Next)
            result = root.Tree.Materialize(result);
        return result;
    }
}
