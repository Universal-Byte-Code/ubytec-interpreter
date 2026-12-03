namespace Ubytec.Language.Portable;

// Trusted, opt-in shadow of the admitted structural ledger. No payloads,
// guest authority, persistence, or scheduling decisions enter this index.
// Sparse vectors remain an independent oracle during integration.
internal enum PortableLiveCausalMode { Disabled, Sparse, Adaptive, Verify }

internal sealed class PortableLiveCausalIndex(Guid session, PortableLiveCausalMode mode)
{
    internal readonly record struct Surface(PortableCompositeCausalBoundary? Symbolic, PortableCausalBoundary? Radix)
    {
        private bool IsEmpty => Symbolic is null && Radix is null;
        internal ulong Counter(ulong dimension) => Symbolic is { } symbolic
            ? symbolic.Counter(dimension) : Radix?.Counter(dimension) ?? 0;
        internal PortableCausalBoundary ToRadix(Guid session) => Symbolic is { } symbolic
            ? symbolic.ToRadix() : Radix ?? PortableCausalBoundary.Empty(session);
        internal Surface Join(Surface other, Guid session)
        {
            if (IsEmpty) return other;
            if (other.IsEmpty) return this;
            if (Symbolic is { } a && other.Symbolic is { } b && a.TryJoin(b) is { } joined)
                return new(joined, null);
            return new(null, ToRadix(session).Join(other.ToRadix(session)));
        }

        // Materialize the source row's implicit local coordinate only at
        // a cross-context join (or an explicit verification boundary).
        internal Surface Include(PortableRuntimeEventId id)
        {
            ulong known = Counter(id.Context.Ordinal);
            if (known > id.Sequence)
                throw new InvalidDataException("Causal base contains a future local event.");
            if (known == id.Sequence) return this;
            var point = PortableSymbolicCausalBoundary.Create(id.Context.Session, 1, 0,
                [new(id.Context.Ordinal, (UInt128)id.Context.Ordinal + 1, id.Sequence)]);
            return Join(new(new PortableCompositeCausalBoundary(point), null), id.Context.Session);
        }
    }

    // State is an immutable causal base. The row identity supplies its
    // exact local counter; local-only advances share the base verbatim.
    internal readonly record struct Row(PortableRuntimeEventId Id, Surface State, PortableVectorClock? Oracle)
    {
        internal ulong Counter(ulong dimension) => dimension == Id.Context.Ordinal
            ? Id.Sequence : State.Counter(dimension);
        internal Surface Complete() => State.Include(Id);
    }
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
        ulong dimension = order.Id.Context.Ordinal;
        if (order.Id.Sequence == 0 ||
            (previous is null ? 0UL : previous.Id.Sequence) != order.Id.Sequence - 1 ||
            (previous is not null && previous.Id.Context != order.Id.Context))
            throw new InvalidDataException("Live causal predecessor sequence mismatch.");
        Row local = previous is null ? default : Resolve(previous);
        Surface state = useSurface ? local.State : default;
        PortableVectorClock? oracle = useOracle ? local.Oracle ?? PortableVectorClock.Empty(session) : null;
        foreach (var edge in order.Dependencies)
        {
            var row = Resolve(resolve(edge));
            if (useOracle) oracle = oracle!.Join(row.Oracle!);
            // The local chain already covers older local edges. Never
            // discard an edge from the ledger or the maximal frontier.
            // Exact coverage of an admitted emitting identity implies
            // coverage of its entire past. Avoid materializing a redundant
            // parent, but retain every original structural edge.
            if (useSurface && row.Id.Context != order.Id.Context &&
                state.Counter(row.Id.Context.Ordinal) < row.Id.Sequence)
                state = state.Join(row.Complete(), session);
        }
        if ((useSurface && state.Counter(dimension) > order.Id.Sequence - 1) ||
            (useOracle && oracle!.Counter(dimension) != order.Id.Sequence - 1))
            throw new InvalidDataException("Live causal predecessor sequence mismatch.");
        if (useOracle) oracle = oracle!.Tick(dimension);
        var result = new Row(order.Id, state, oracle);
        // Only verification materializes both representations.
        if (mode == PortableLiveCausalMode.Verify &&
            result.Complete().ToRadix(session).ToVector().Compare(oracle!) != CausalRelation.Equal)
            throw new InvalidDataException("Adaptive live causal surface differs from sparse oracle.");
        return result;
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
        bool before = right.Counter(left.Id.Context.Ordinal) >= left.Id.Sequence;
        bool after = left.Counter(right.Id.Context.Ordinal) >= right.Id.Sequence;
        if (before && after) throw new InvalidDataException("Cyclic live causal stamps.");
        var actual = before ? CausalRelation.Before : after ? CausalRelation.After : CausalRelation.Concurrent;
        if (useOracle && actual != left.Oracle!.Compare(right.Oracle!))
            throw new InvalidDataException("Live causal relation differs from sparse oracle.");
        return actual;
    }
}
