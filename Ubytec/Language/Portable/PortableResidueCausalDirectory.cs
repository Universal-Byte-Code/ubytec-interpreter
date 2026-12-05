using System.Numerics;

namespace Ubytec.Language.Portable;

// Persistent low-bit directory over exact symbolic hierarchies. A lattice
// can be routed through k bits only if its stride is divisible by 2^k.
// Queries then visit only the buckets on the matching residue path.
// Odd strides remain in the root bucket. The directory depth is a policy,
// never a bound on the causal coordinate domain or number of components.
internal sealed class PortableResidueCausalDirectory
{
    internal const int DirectoryDepth = 16;

    private sealed class Node(Node? zero, Node? one, PortableHierarchicalCausalBoundary? bucket)
    {
        internal readonly Node? Zero = zero, One = one;
        internal readonly PortableHierarchicalCausalBoundary? Bucket = bucket;
    }

    private readonly PortableCausalBoundary radix;
    private readonly Node? root;

    private PortableResidueCausalDirectory(PortableCausalBoundary radix, Node? root)
    {
        this.radix = radix; this.root = root;
    }

    internal static PortableResidueCausalDirectory Empty(Guid session) =>
        new(PortableCausalBoundary.Empty(session), null);

    private static Node Insert(Node? node, Guid session, PortableSymbolicCausalBoundary part, int remaining, ulong bits)
    {
        var zero = node?.Zero;
        var one = node?.One;
        var bucket = node?.Bucket;
        if (remaining == 0)
            bucket = (bucket ?? PortableHierarchicalCausalBoundary.Empty(session)).Join(part);
        else if ((bits & 1) == 0)
            zero = Insert(zero, session, part, remaining - 1, bits >> 1);
        else
            one = Insert(one, session, part, remaining - 1, bits >> 1);
        return new Node(zero, one, bucket);
    }

    internal PortableResidueCausalDirectory Join(PortableSymbolicCausalBoundary part)
    {
        if (part.Session != radix.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (part.Runs.Length == 0) return this;
        if (part.Stride == 1 && part.Runs.Length >= 8)
            return new(part.JoinIntoRadix(radix), root);
        int depth = Math.Min(DirectoryDepth, BitOperations.TrailingZeroCount(part.Stride));
        return new(radix, Insert(root, radix.Session, part, depth, part.Residue));
    }

    internal PortableResidueCausalDirectory JoinRadix(PortableCausalBoundary other) =>
        new(radix.Join(other), root);

    internal ulong Counter(ulong dimension)
    {
        ulong known = radix.Counter(dimension), bits = dimension;
        for (var node = root; node is not null;)
        {
            if (node.Bucket is { } bucket) known = Math.Max(known, bucket.Counter(dimension));
            node = (bits & 1) == 0 ? node.Zero : node.One;
            bits >>= 1;
        }
        return known;
    }

    internal PortableResidueCausalDirectory Tick(ulong dimension)
    {
        ulong next = checked(Counter(dimension) + 1);
        return new(radix.JoinSymbolic(1, 0, [new(dimension, (UInt128)dimension + 1, next)]), root);
    }

    private static PortableCausalBoundary Materialize(Node? node, PortableCausalBoundary state)
    {
        if (node is null) return state;
        if (node.Bucket is { } bucket) state = state.Join(bucket.ToRadix());
        return Materialize(node.One, Materialize(node.Zero, state));
    }

    // Explicit finite materialization for differential testing only.
    internal PortableCausalBoundary ToRadix() => Materialize(root, radix);
}
