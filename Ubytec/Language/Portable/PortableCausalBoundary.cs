using System.Numerics;

namespace Ubytec.Language.Portable;

/// <summary>Experimental exact persistent causal surface, indexed by stable
/// u64 context ordinal. A null node denotes an entirely zero region; a
/// uniform nonzero node denotes every lane in its implicit dyadic interval.
/// Immutable branches share unchanged regions across versions. No wire
/// format, guest authority, or confidentiality boundary is implied.</summary>
internal sealed class PortableCausalBoundary
{
    private sealed class Node
    {
        internal readonly ulong Min, Max;
        internal readonly Node? Left, Right;
        internal Node(ulong value) { Min = Max = value; }
        internal Node(Node? left, Node? right)
        {
            Left = left; Right = right;
            Min = Math.Min(Low(left), Low(right));
            Max = Math.Max(High(left), High(right));
        }
    }

    private readonly Node? root;
    // Smallest enclosing dyadic interval of nonzero dimensions. Its height
    // may be 64 (the entire u64 space); never shift by 64 in CLR arithmetic.
    private readonly ulong origin;
    private readonly int height;
    internal Guid Session { get; }

    private PortableCausalBoundary(Guid session, Node? root, ulong origin = 0, int height = 0)
    {
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        Session = session; this.root = root; this.origin = origin; this.height = height;
    }

    internal static PortableCausalBoundary Empty(Guid session) => new(session, null);

    private static ulong Align(ulong dimension, int bits) =>
        bits == 64 ? 0 : dimension & (ulong.MaxValue << bits);

    private static int EnclosingHeight(ulong a, ulong b) =>
        a == b ? 0 : BitOperations.Log2(a ^ b) + 1;

    private static Node? Lift(Node? node, ulong start, int from, int to)
    {
        if (node is null) return null;
        for (int bit = from; bit < to; ++bit)
            node = ((start >> bit) & 1) == 0 ? Branch(node, null) : Branch(null, node);
        return node;
    }

    private int SharedHeight(PortableCausalBoundary other) =>
        Math.Max(Math.Max(height, other.height), EnclosingHeight(origin, other.origin));

    private static ulong Low(Node? node) => node?.Min ?? 0;
    private static ulong High(Node? node) => node?.Max ?? 0;
    private static bool Uniform(Node? node) => Low(node) == High(node);
    private static Node? Left(Node? node) => Uniform(node) ? node : node!.Left;
    private static Node? Right(Node? node) => Uniform(node) ? node : node!.Right;

    private static Node? Branch(Node? left, Node? right)
    {
        if (Uniform(left) && Uniform(right) && Low(left) == Low(right)) return left;
        return new Node(left, right);
    }

    private void RequireSession(PortableCausalBoundary other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Session != other.Session) throw new InvalidOperationException("Incompatible causal sessions.");
    }

    internal ulong Counter(ulong dimension)
    {
        if (root is null || Align(dimension, height) != origin) return 0;
        Node? node = root;
        for (int bit = height - 1; !Uniform(node); --bit)
            node = ((dimension >> bit) & 1) == 0 ? node!.Left : node!.Right;
        return Low(node);
    }

    internal bool Covers(PortableRuntimeEventId id)
    {
        if (id.Context.Session != Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (id.Sequence == 0) throw new ArgumentException("Missing event sequence.");
        return Counter(id.Context.Ordinal) >= id.Sequence;
    }

    private static Node? Tick(Node? node, ulong dimension, int bit)
    {
        if (bit < 0) return new Node(checked(Low(node) + 1));
        Node? left = Left(node), right = Right(node);
        return ((dimension >> bit) & 1) == 0
            ? Branch(Tick(left, dimension, bit - 1), right)
            : Branch(left, Tick(right, dimension, bit - 1));
    }

    internal PortableCausalBoundary Tick(ulong dimension)
    {
        if (root is null) return new(Session, new Node(1), dimension);
        int nextHeight = Math.Max(height, EnclosingHeight(origin, dimension));
        ulong nextOrigin = Align(origin, nextHeight);
        var expanded = Lift(root, origin, height, nextHeight);
        return new(Session, Tick(expanded, dimension, nextHeight - 1), nextOrigin, nextHeight);
    }

    // The extrema are exact. If one entire region dominates the other,
    // component-wise maximum is already represented by that region.
    private static Node? Join(Node? a, Node? b)
    {
        if (ReferenceEquals(a, b) || High(b) <= Low(a)) return a;
        if (High(a) <= Low(b)) return b;
        var left = Join(Left(a), Left(b));
        var right = Join(Right(a), Right(b));
        if (ReferenceEquals(left, Left(a)) && ReferenceEquals(right, Right(a))) return a;
        if (ReferenceEquals(left, Left(b)) && ReferenceEquals(right, Right(b))) return b;
        return Branch(left, right);
    }

    internal PortableCausalBoundary Join(PortableCausalBoundary other)
    {
        RequireSession(other);
        if (root is null) return other;
        if (other.root is null || ReferenceEquals(this, other)) return this;
        int bits = SharedHeight(other);
        var a = Lift(root, origin, height, bits);
        var b = Lift(other.root, other.origin, other.height, bits);
        var merged = Join(a, b);
        return ReferenceEquals(merged, a) ? this : ReferenceEquals(merged, b) ? other
            : new(Session, merged, Align(origin, bits), bits);
    }

    // Virtual zero padding: an occupied dyadic subregion can be compared
    // inside a larger interval without allocating any alignment nodes.
    private readonly record struct Slice(Node? Node, ulong Origin, int Height)
    {
        internal ulong MinAt(int extent) => Height < extent ? 0 : Low(Node);
        internal ulong Max => High(Node);

        internal Slice Child(ulong start, int extent)
        {
            if (Node is null) return default;
            if (Height < extent)
                return Align(Origin, extent) == start ? this : default;
            if (Height == extent) return this;
            var child = ((start >> extent) & 1) == 0 ? Left(Node) : Right(Node);
            return new(child, start, extent);
        }
    }

    private static void Compare(Slice a, Slice b, ulong start, int bits,
        ref bool less, ref bool greater)
    {
        if (less && greater) return;
        if (ReferenceEquals(a.Node, b.Node) && a.Origin == b.Origin && a.Height == b.Height) return;
        ulong amin = a.MinAt(bits), amax = a.Max, bmin = b.MinAt(bits), bmax = b.Max;
        if (amax <= bmin) { less |= amin < bmax; return; }
        if (bmax <= amin) { greater |= bmin < amax; return; }
        int childBits = bits - 1;
        ulong right = start | (1UL << childBits);
        Compare(a.Child(start, childBits), b.Child(start, childBits), start, childBits, ref less, ref greater);
        Compare(a.Child(right, childBits), b.Child(right, childBits), right, childBits, ref less, ref greater);
    }

    internal CausalRelation Compare(PortableCausalBoundary other)
    {
        RequireSession(other);
        if (root is null) return other.root is null ? CausalRelation.Equal : CausalRelation.Before;
        if (other.root is null) return CausalRelation.After;
        if (ReferenceEquals(this, other)) return CausalRelation.Equal;
        // Disjoint nonempty dyadic support ranges imply concurrency.
        if (height >= other.height ? Align(other.origin, height) != origin
            : Align(origin, other.height) != other.origin) return CausalRelation.Concurrent;
        int bits = SharedHeight(other);
        bool less = false, greater = false;
        Compare(new(root, origin, height), new(other.root, other.origin, other.height),
            Align(origin, bits), bits, ref less, ref greater);
        return less && greater ? CausalRelation.Concurrent : less ? CausalRelation.Before
            : greater ? CausalRelation.After : CausalRelation.Equal;
    }

    internal static PortableCausalBoundary Commit(PortableRuntimeEventId id,
        IEnumerable<PortableCausalBoundary> predecessors)
    {
        if (id.Context.Session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        PortableCausalBoundary? combined = null;
        foreach (var predecessor in predecessors)
        {
            ArgumentNullException.ThrowIfNull(predecessor);
            if (predecessor.Session != id.Context.Session)
                throw new InvalidOperationException("Incompatible causal sessions.");
            combined = combined is null ? predecessor : combined.Join(predecessor);
        }
        var joined = combined ?? Empty(id.Context.Session);
        if (id.Sequence == 0 || joined.Counter(id.Context.Ordinal) != id.Sequence - 1)
            throw new InvalidDataException("Missing, future or inconsistent local predecessor.");
        return joined.Tick(id.Context.Ordinal);
    }

    // Diagnostic tree size, counting logical nodes (not cumulative allocations
    // or distinct objects across versions). Uniform regions count as one.
    internal long RegionCount => Count(root);
    private static long Count(Node? node) => node is null ? 0 : Uniform(node) ? 1
        : checked(1 + Count(node.Left) + Count(node.Right));
}
