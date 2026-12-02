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
    internal Guid Session { get; }

    private PortableCausalBoundary(Guid session, Node? root)
    {
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        Session = session; this.root = root;
    }

    internal static PortableCausalBoundary Empty(Guid session) => new(session, null);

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
        Node? node = root;
        for (int bit = 63; !Uniform(node); --bit)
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

    internal PortableCausalBoundary Tick(ulong dimension) => new(Session, Tick(root, dimension, 63));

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
        var merged = Join(root, other.root);
        return ReferenceEquals(merged, root) ? this : ReferenceEquals(merged, other.root) ? other : new(Session, merged);
    }

    private static void Compare(Node? a, Node? b, ref bool less, ref bool greater)
    {
        if (ReferenceEquals(a, b) || less && greater) return;
        if (High(a) <= Low(b)) { less |= Low(a) < High(b); return; }
        if (High(b) <= Low(a)) { greater |= Low(b) < High(a); return; }
        Compare(Left(a), Left(b), ref less, ref greater);
        Compare(Right(a), Right(b), ref less, ref greater);
    }

    internal CausalRelation Compare(PortableCausalBoundary other)
    {
        RequireSession(other);
        bool less = false, greater = false;
        Compare(root, other.root, ref less, ref greater);
        return less && greater ? CausalRelation.Concurrent : less ? CausalRelation.Before
            : greater ? CausalRelation.After : CausalRelation.Equal;
    }

    internal static PortableCausalBoundary Commit(PortableRuntimeEventId id,
        IEnumerable<PortableCausalBoundary> predecessors)
    {
        var joined = Empty(id.Context.Session);
        foreach (var predecessor in predecessors) joined = joined.Join(predecessor);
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
