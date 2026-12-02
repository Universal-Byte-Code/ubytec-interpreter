namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // Experimental projection path. Existing encoders and radix remain
    // authoritative fallback. Do not select this policy implicitly.
    private bool enableSymbolicProjection;
    private readonly record struct SymbolicParent(PortableSymbolicCausalBoundary State, PortableRuntimeEventId Id);
    internal long SymbolicRows { get; private set; }
    internal long SymbolicTables { get; private set; }

    private static PortableSymbolicCausalBoundary? TryProjectSymbolically(PortableRuntimeEventId id,
        ulong first, ReadOnlySpan<ulong> edges, ReadOnlySpan<int> fields,
        PortableRuntimeEventId[] identities, PortableSymbolicCausalBoundary?[] pending,
        Dictionary<ulong, SymbolicParent> previous)
    {
        // Cold recipes, incompatible lattices and irregular roots use
        // the ordinary authenticated projection path.
        // Fixed small edge set. Validate every original edge before
        // reducing the known identities; never infer causal order from
        // the physical ordinal. No per-event collection allocation.
        Span<ulong> admitted = stackalloc ulong[edges.Length];
        int used = 0;
        for (int j = 0; j < edges.Length; ++j)
        {
            ulong edge = edges[j];
            if (edge == 0) continue;
            SymbolicParent parent;
            if (edge >= first)
            {
                int index = checked((int)(edge - first));
                if (pending[index] is not { } state) return null;
                parent = new(state, identities[index]);
            }
            else if (!previous.TryGetValue(edge, out parent)) return null;
            if (parent.Id.Context.Session != id.Context.Session ||
                parent.State.Session != id.Context.Session || parent.Id.Sequence == 0 ||
                parent.State.Counter(parent.Id.Context.Ordinal) != parent.Id.Sequence)
                throw new InvalidDataException("Invalid admitted symbolic predecessor.");
            if (fields[j] == 13 && parent.State.Counter(id.Context.Ordinal) != id.Sequence - 1)
                throw new InvalidDataException("Inconsistent local symbolic predecessor.");
            bool duplicate = false;
            for (int k = 0; k < used; ++k)
                if (admitted[k] == edge) { duplicate = true; break; }
            if (!duplicate) admitted[used++] = edge;
        }
        // Every parent has been validated. Compare the emitting
        // identities with point lookups, as in the radix antichain.
        // Equal identities on different ordinals use the radix oracle.
        Span<bool> dominated = stackalloc bool[used];
        dominated.Clear();
        for (int i = 0; i < used; ++i)
        {
            var a = GetSymbolicParent(admitted[i], first, identities, pending, previous);
            for (int j = i + 1; j < used; ++j)
            {
                var b = GetSymbolicParent(admitted[j], first, identities, pending, previous);
                if (a.Id == b.Id) return null;
                bool before = b.State.Counter(a.Id.Context.Ordinal) >= a.Id.Sequence;
                bool after = a.State.Counter(b.Id.Context.Ordinal) >= b.Id.Sequence;
                if (before && after)
                    throw new InvalidDataException("Cyclic causal predecessor identities.");
                if (before) dominated[i] = true;
                if (after) dominated[j] = true;
            }
        }
        PortableSymbolicCausalBoundary? combined = null;
        for (int i = 0; i < used; ++i)
        {
            if (dominated[i]) continue;
            var parent = GetSymbolicParent(admitted[i], first, identities, pending, previous);
            combined = combined is null ? parent.State : combined.TryJoin(parent.State);
            if (combined is null) return null;
        }
        if (used != 0 && combined is null)
            throw new InvalidDataException("Cyclic symbolic predecessor set.");
        combined ??= PortableSymbolicCausalBoundary.Empty(id.Context.Session);
        if (id.Sequence == 0 || combined.Counter(id.Context.Ordinal) != id.Sequence - 1)
            throw new InvalidDataException("Missing, future or inconsistent local predecessor.");
        return combined.TryTick(id.Context.Ordinal);
    }

    private static SymbolicParent GetSymbolicParent(ulong edge, ulong first,
        PortableRuntimeEventId[] identities, PortableSymbolicCausalBoundary?[] pending,
        Dictionary<ulong, SymbolicParent> previous)
    {
        if (edge < first) return previous[edge];
        int index = checked((int)(edge - first));
        return new(pending[index]!, identities[index]);
    }

    private static byte[]? TryEncodeSymbolicBatch(ReadOnlySpan<byte> anchor,
        PortableSymbolicCausalBoundary?[] roots)
    {
        // Direct VBP7 emission for a complete exact affine batch.
        // All other cases materialize and reuse the existing selector.
        if (roots.Length == 0 || roots[0] is not { Stride: 1 } first || first.Runs.Length > 1)
            return null;
        var a = first.Runs.Length == 0 ? PortableCausalBoundary.UniformInterval.Empty : first.Runs[0];
        var b = a;
        if (roots.Length > 1)
        {
            if (roots[1] is not { Stride: 1 } second || second.Runs.Length > 1) return null;
            b = second.Runs.Length == 0 ? PortableCausalBoundary.UniformInterval.Empty : second.Runs[0];
        }
        var model = new AffineSurface((Int128)a.Start, (Int128)a.End, a.Counter,
            (Int128)b.Start - (Int128)a.Start, (Int128)b.End - (Int128)a.End,
            (Int128)b.Counter - a.Counter);
        for (int i = 0; i < roots.Length; ++i)
        {
            if (roots[i] is not { Stride: 1 } state || state.Session != first.Session ||
                state.Runs.Length > 1) return null;
            var actual = state.Runs.Length == 0 ? PortableCausalBoundary.UniformInterval.Empty : state.Runs[0];
            try { if (model.Row((ulong)i) != actual) return null; }
            catch (InvalidDataException) { return null; }
        }
        var table = EncodeAffineTable(anchor, model);
        long lower = Math.Min(HeaderBytes + (long)roots.Length * PinBytes,
            PackedRootHeader + RootDictionaryRecord + ((long)roots.Length * 6 + 7) / 8);
        lower = Math.Min(lower, HeaderBytes + FullRootRecord + (long)roots.Length * 4);
        return table.Length < lower ? table : null;
    }
}
