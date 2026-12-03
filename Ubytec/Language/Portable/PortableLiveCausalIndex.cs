namespace Ubytec.Language.Portable;

// Trusted, opt-in shadow of the admitted structural ledger. No payloads,
// guest authority, persistence, or scheduling decisions enter this index.
// Sparse vectors remain an independent oracle during integration.
internal enum PortableLiveCausalMode { Disabled, Sparse, Adaptive, Verify }

internal sealed class PortableLiveCausalIndex(Guid session, PortableLiveCausalMode mode)
{
    internal readonly record struct Surface(PortableCompositeCausalBoundary? Symbolic, PortableCausalBoundary? Radix)
    {
        internal static Surface Empty(Guid session) => new(PortableCompositeCausalBoundary.Empty(session), null);
        internal ulong Counter(ulong dimension) => Symbolic is { } symbolic
            ? symbolic.Counter(dimension) : Radix!.Counter(dimension);
        internal PortableCausalBoundary ToRadix() => Symbolic is { } symbolic ? symbolic.ToRadix() : Radix!;
        internal Surface Join(Surface other)
        {
            if (Symbolic is { } a && other.Symbolic is { } b && a.TryJoin(b) is { } joined)
                return new(joined, null);
            return new(null, ToRadix().Join(other.ToRadix()));
        }
        internal Surface Tick(ulong dimension)
        {
            if (Symbolic is { } a && a.TryTick(dimension) is { } ticked)
                return new(ticked, null);
            return new(null, ToRadix().Tick(dimension));
        }
    }

    internal readonly record struct Row(PortableRuntimeEventId Id, Surface State, PortableVectorClock? Oracle);
    private readonly bool useSurface = mode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify;
    private readonly bool useOracle = mode is PortableLiveCausalMode.Sparse or PortableLiveCausalMode.Verify;
    private readonly List<Row> rows = [];
    private readonly PortableCausalFrontier frontier = new(session);
    internal int Count => rows.Count;
    internal PortableRuntimeEventId[] Frontier() => frontier.Snapshot();

    private Row Resolve(PortableOrderedEvent order)
    {
        if (order.Id.Context.Session != session || order.CommitSequence == 0 ||
            order.CommitSequence > (ulong)rows.Count)
            throw new InvalidDataException("Unknown live causal predecessor.");
        var row = rows[checked((int)order.CommitSequence - 1)];
        if (row.Id != order.Id) throw new InvalidDataException("Live causal identity disagrees with ledger.");
        return row;
    }

    internal Row Prepare(PortableOrderedEvent order, PortableOrderedEvent? previous,
        Func<PortableRuntimeEventId, PortableOrderedEvent> resolve)
    {
        if (order.Id.Context.Session != session || order.CommitSequence != (ulong)rows.Count + 1)
            throw new InvalidDataException("Live causal order disagrees with ledger.");
        var state = useSurface ? Surface.Empty(session) : default;
        var oracle = useOracle ? PortableVectorClock.Empty(session) : null;
        void Merge(PortableOrderedEvent parent)
        {
            var row = Resolve(parent);
            if (useSurface) state = state.Join(row.State);
            if (useOracle) oracle = oracle!.Join(row.Oracle!);
        }
        if (previous is not null) Merge(previous);
        foreach (var edge in order.Dependencies) Merge(resolve(edge));
        ulong dimension = order.Id.Context.Ordinal;
        if (order.Id.Sequence == 0 ||
            (useSurface && state.Counter(dimension) != order.Id.Sequence - 1) ||
            (useOracle && oracle!.Counter(dimension) != order.Id.Sequence - 1))
            throw new InvalidDataException("Live causal predecessor sequence mismatch.");
        if (useSurface) state = state.Tick(dimension);
        if (useOracle) oracle = oracle!.Tick(dimension);
        // Only verification materializes both representations.
        if (mode == PortableLiveCausalMode.Verify && state.ToRadix().ToVector().Compare(oracle!) != CausalRelation.Equal)
            throw new InvalidDataException("Adaptive live causal surface differs from sparse oracle.");
        return new(order.Id, state, oracle);
    }

    internal void Append(Row row, PortableOrderedEvent order, PortableOrderedEvent? previous)
    {
        // All edges were admitted and resolved before publication. Include
        // implicit local order, even when absent from the public edge list.
        int count = order.Dependencies.Count + (previous is null ? 0 : 1);
        Span<PortableRuntimeEventId> parents = count <= 16
            ? stackalloc PortableRuntimeEventId[count] : new PortableRuntimeEventId[count];
        int i = 0;
        if (previous is not null) parents[i++] = previous.Id;
        foreach (var edge in order.Dependencies) parents[i++] = edge;
        frontier.Advance(row.Id, parents);
        rows.Add(row);
    }

    internal CausalRelation Compare(PortableOrderedEvent a, PortableOrderedEvent b)
    {
        var left = Resolve(a);
        var right = Resolve(b);
        if (left.Id == right.Id) return CausalRelation.Equal;
        if (!useSurface) return left.Oracle!.Compare(right.Oracle!);
        bool before = right.State.Counter(left.Id.Context.Ordinal) >= left.Id.Sequence;
        bool after = left.State.Counter(right.Id.Context.Ordinal) >= right.Id.Sequence;
        if (before && after) throw new InvalidDataException("Cyclic live causal stamps.");
        var actual = before ? CausalRelation.Before : after ? CausalRelation.After : CausalRelation.Concurrent;
        if (useOracle && actual != left.Oracle!.Compare(right.Oracle!))
            throw new InvalidDataException("Live causal relation differs from sparse oracle.");
        return actual;
    }
}
