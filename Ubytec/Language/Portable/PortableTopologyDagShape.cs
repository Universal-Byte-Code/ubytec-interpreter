namespace Ubytec.Language.Portable;

// Shared immutable binary topology descriptor. A leaf belongs to a
// particular semantic domain; edges carry that domain's placement.
// The hash is an index hint only. Branch identity requires exact child
// references and placements. Existing roots survive directory eviction.
internal readonly record struct PortableTopologyDagShape<TLeaf, TEdge>(
    TLeaf? Leaf, TEdge Left, TEdge Right, ulong Extent, ulong Hash)
    where TLeaf : class
    where TEdge : struct, IEquatable<TEdge>
{
    internal bool Matches(TLeaf? leaf, TEdge left, TEdge right, ulong extent, ulong hash) =>
        Hash == hash && Extent == extent && ReferenceEquals(Leaf, leaf) &&
        Left.Equals(left) && Right.Equals(right);
}

// Exact immutable leaf content shared by hierarchical and direct-indexed
// topology representations. The directory owns only references; a root
// can retain an evicted leaf. Callers must never mutate returned arrays.
internal static class PortableTopologyLeaf<T> where T : IEquatable<T>
{
    internal static ulong Hash(ReadOnlySpan<T> input)
    {
        var hash = new HashCode();
        hash.Add(input.Length);
        foreach (var value in input) hash.Add(value);
        return unchecked((uint)hash.ToHashCode());
    }

    internal static T[] Intern(PortableTopologyMemoTable<T[]> table, ReadOnlySpan<T> input, out bool hit)
    {
        var existing = table.Probe(Hash(input), out int slot);
        if (existing is not null && input.SequenceEqual(existing))
        {
            hit = true;
            return existing;
        }
        hit = false;
        var leaf = input.ToArray();
        table.Publish(slot, leaf);
        return leaf;
    }
}

// Ordered, value-independent sequence structure. The owning domain supplies
// immutable equatable steps. No activation identities or runtime values
// are retained here. The bounded directory is only an optimization;
// immutable roots own their descendants, including evicted fragments.
internal sealed class PortableSequenceTopologyMemo<T> where T : IEquatable<T>
{
    private const int FragmentSize = 16;
    private readonly PortableTopologyMemoTable<Node> roots;
    private readonly PortableTopologyMemoTable<Node> fragments;
    internal long FragmentHits { get; private set; }

    internal PortableSequenceTopologyMemo(int rootCapacity = 16, int fragmentCapacity = 64)
    {
        roots = new(rootCapacity);
        fragments = new(fragmentCapacity);
    }

    internal sealed class Node
    {
        internal readonly record struct Edge(Node? Child);
        private readonly PortableTopologyDagShape<T[], Edge> shape;
        internal int Count => (int)shape.Extent;
        internal ulong Hash => shape.Hash;
        internal Node? Left => shape.Left.Child;
        internal Node? Right => shape.Right.Child;

        internal Node(T[]? leaf, Node? left, Node? right, int count, ulong hash) =>
            shape = new(leaf, new(left), new(right), (ulong)count, hash);

        internal bool MatchesBranch(Node left, Node right, int count, ulong hash) =>
            shape.Matches(null, new(left), new(right), (ulong)count, hash);

        internal bool MatchesLeaf(ReadOnlySpan<T> input) =>
            shape.Leaf is { } leaf && input.SequenceEqual(leaf);

        internal bool Matches(ReadOnlySpan<T> input)
        {
            if (input.Length != Count) return false;
            if (shape.Leaf is { } leaf) return input.SequenceEqual(leaf);
            var left = Left!;
            return left.Matches(input[..left.Count]) && Right!.Matches(input[left.Count..]);
        }
    }

    private static ulong HashSequence(ReadOnlySpan<T> input) => PortableTopologyLeaf<T>.Hash(input);

    private Node Build(ReadOnlySpan<T> input)
    {
        if (input.Length <= FragmentSize)
        {
            ulong hash = HashSequence(input);
            var old = fragments.Probe(hash, out int slot);
            if (old is not null && old.Hash == hash && old.MatchesLeaf(input))
            {
                FragmentHits++;
                return old;
            }
            var leaf = new Node(input.ToArray(), null, null, input.Length, hash);
            fragments.Publish(slot, leaf);
            return leaf;
        }
        // Split on complete fragments to preserve aligned repeated blocks.
        int middle = ((input.Length / 2 + FragmentSize - 1) / FragmentSize) * FragmentSize;
        if (middle >= input.Length) middle = FragmentSize;
        var left = Build(input[..middle]);
        var right = Build(input[middle..]);
        ulong branchHash = unchecked((uint)HashCode.Combine(left.Hash, right.Hash, input.Length));
        var existing = fragments.Probe(branchHash, out int index);
        if (existing is not null && existing.MatchesBranch(left, right, input.Length, branchHash))
        {
            FragmentHits++;
            return existing;
        }
        var branch = new Node(null, left, right, input.Length, branchHash);
        fragments.Publish(index, branch);
        return branch;
    }

    internal bool Contains(ReadOnlySpan<T> input) =>
        !input.IsEmpty && roots.Probe(HashSequence(input), out _) is { } root && root.Matches(input);

    internal Node Record(ReadOnlySpan<T> input)
    {
        if (input.IsEmpty) throw new ArgumentException("Empty topology sequence.", nameof(input));
        if (roots.Probe(HashSequence(input), out int slot) is { } root && root.Matches(input)) return root;
        var node = Build(input);
        roots.Publish(slot, node);
        return node;
    }
}
