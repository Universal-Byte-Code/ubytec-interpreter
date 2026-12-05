using System.Numerics;

namespace Ubytec.Language.Portable;

/// <summary>Exact persistent radix surface over stable u64 context ordinals.
/// Each node occupies its own aligned dyadic extent. Zero regions are
/// implicit; unary paths are absent; uniform adjacent halves collapse.
/// This is a trusted reference index, not a wire or authority boundary.</summary>
internal sealed partial class PortableCausalBoundary
{
    private sealed class Node
    {
        internal readonly ulong Origin, Min, Max;
        internal readonly int Height;
        internal readonly Node? Left, Right;
        internal bool Uniform => Left is null;

        internal Node(ulong origin, int height, ulong value)
        {
            Origin = origin; Height = height; Min = Max = value;
        }

        internal Node(ulong origin, int height, Node left, Node right)
        {
            Origin = origin; Height = height; Left = left; Right = right;
            // Each child may cover less than a full half. The skipped
            // portion is zero, so a partially occupied half has min zero.
            Min = left.Height == height - 1 && right.Height == height - 1
                ? Math.Min(left.Min, right.Min) : 0;
            Max = Math.Max(left.Max, right.Max);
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

    private static ulong Align(ulong dimension, int bits) =>
        bits == 64 ? 0 : dimension & (ulong.MaxValue << bits);

    private static int EnclosingHeight(ulong a, ulong b) =>
        a == b ? 0 : BitOperations.Log2(a ^ b) + 1;

    private static bool Contains(Node outer, Node inner) =>
        outer.Height >= inner.Height && Align(inner.Origin, outer.Height) == outer.Origin;

    private static bool InRight(ulong origin, int height) => ((origin >> (height - 1)) & 1) != 0;

    // Children have disjoint extents. A single child is its own compressed
    // path; two full uniform sibling halves can become one uniform region.
    private static Node? Combine(Node? a, Node? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        int height = EnclosingHeight(a.Origin, b.Origin);
        ulong origin = Align(a.Origin, height);
        if (a.Origin > b.Origin) (a, b) = (b, a);
        if (a.Uniform && b.Uniform && a.Height == height - 1 &&
            b.Height == height - 1 && a.Max == b.Max)
            return new Node(origin, height, a.Max);
        return new Node(origin, height, a, b);
    }

    private static Node Half(Node uniform, bool right)
    {
        int bits = uniform.Height - 1;
        return new Node(uniform.Origin | (right ? 1UL << bits : 0UL), bits, uniform.Max);
    }

    private void RequireSession(PortableCausalBoundary other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Session != other.Session) throw new InvalidOperationException("Incompatible causal sessions.");
    }

    internal ulong Counter(ulong dimension)
    {
        var node = root;
        while (node is not null && Align(dimension, node.Height) == node.Origin)
        {
            if (node.Uniform) return node.Max;
            node = InRight(dimension, node.Height) ? node.Right : node.Left;
        }
        return 0;
    }

    internal bool Covers(PortableRuntimeEventId id)
    {
        if (id.Context.Session != Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (id.Sequence == 0) throw new ArgumentException("Missing event sequence.");
        return Counter(id.Context.Ordinal) >= id.Sequence;
    }

    private static Node Tick(Node? node, ulong dimension)
    {
        if (node is null) return new Node(dimension, 0, 1);
        if (Align(dimension, node.Height) != node.Origin)
            return Combine(node, new Node(dimension, 0, 1))!;
        if (node.Height == 0) return new Node(dimension, 0, checked(node.Max + 1));
        bool right = InRight(dimension, node.Height);
        // Only a genuinely occupied uniform region must be split.
        Node left = node.Uniform ? Half(node, false) : node.Left!;
        Node other = node.Uniform ? Half(node, true) : node.Right!;
        return (right ? Combine(left, Tick(other, dimension))
            : Combine(Tick(left, dimension), other))!;
    }

    internal PortableCausalBoundary Tick(ulong dimension)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.BoundaryTick);
        return new(Session, Tick(root, dimension));
    }

    private static Node? Join(Node? a, Node? b)
    {
        if (a is null) return b;
        if (b is null || ReferenceEquals(a, b)) return a;
        if (a.Height < b.Height) (a, b) = (b, a);
        if (!Contains(a, b)) return Combine(a, b);
        if (a.Min >= b.Max) return a;
        bool equal = a.Height == b.Height;
        if (equal && b.Min >= a.Max) return b;

        Node al = a.Uniform ? Half(a, false) : a.Left!;
        Node ar = a.Uniform ? Half(a, true) : a.Right!;
        Node? left, right;
        if (equal)
        {
            left = Join(al, b.Uniform ? Half(b, false) : b.Left);
            right = Join(ar, b.Uniform ? Half(b, true) : b.Right);
        }
        else if (InRight(b.Origin, a.Height))
        {
            left = al; right = Join(ar, b);
        }
        else
        {
            left = Join(al, b); right = ar;
        }

        if (ReferenceEquals(left, al) && ReferenceEquals(right, ar)) return a;
        if (equal && !b.Uniform && ReferenceEquals(left, b.Left) && ReferenceEquals(right, b.Right)) return b;
        return Combine(left, right);
    }

    internal PortableCausalBoundary Join(PortableCausalBoundary other)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.BoundaryJoin);
        RequireSession(other);
        var merged = Join(root, other.root);
        return ReferenceEquals(merged, root) ? this : ReferenceEquals(merged, other.root) ? other : new(Session, merged);
    }

    // Compare actual compressed extents directly. No alignment nodes,
    // virtual empty-level descent, or full-vector materialization.
    private static void Compare(Node? a, Node? b, ref bool less, ref bool greater)
    {
        if (ReferenceEquals(a, b) || less && greater) return;
        if (a is null) { less = true; return; }
        if (b is null) { greater = true; return; }
        if (a.Height < b.Height) { Compare(b, a, ref greater, ref less); return; }
        if (!Contains(a, b)) { less = greater = true; return; }
        if (a.Height != b.Height)
        {
            // A contains a nonempty region outside B.
            greater = true;
            if (a.Uniform) { less |= a.Max < b.Max; return; }
            Compare(InRight(b.Origin, a.Height) ? a.Right : a.Left, b, ref less, ref greater);
            return;
        }
        if (a.Max <= b.Min) { less |= a.Min < b.Max; return; }
        if (b.Max <= a.Min) { greater |= b.Min < a.Max; return; }
        if (a.Uniform)
        {
            less |= a.Max < b.Max; greater |= a.Max > b.Min; return;
        }
        if (b.Uniform)
        {
            less |= a.Min < b.Max; greater |= a.Max > b.Max; return;
        }
        Compare(a.Left, b.Left, ref less, ref greater);
        Compare(a.Right, b.Right, ref less, ref greater);
    }

    internal CausalRelation Compare(PortableCausalBoundary other)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.BoundaryCompare);
        RequireSession(other);
        bool less = false, greater = false;
        Compare(root, other.root, ref less, ref greater);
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

    internal long RegionCount => Count(root);
    private static long Count(Node? node) => node is null ? 0 : node.Uniform ? 1
        : checked(1 + Count(node.Left) + Count(node.Right));
}
