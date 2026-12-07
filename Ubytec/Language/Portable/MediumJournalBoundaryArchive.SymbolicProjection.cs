namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // Experimental projection path. Existing encoders and radix remain
    // authoritative fallback. Do not select this policy implicitly.
    private bool enableSymbolicProjection;
    private readonly record struct SymbolicParent(PortableCompositeCausalBoundary State, PortableRuntimeEventId Id);
    internal long SymbolicRows { get; private set; }
    internal long SymbolicTables { get; private set; }
    internal long SymbolicReentries { get; private set; }
    internal long CompositeRows { get; private set; }

    // Re-enter only at a publication boundary with a selected exact
    // dense geometry model. This provides a natural hysteresis window:
    // do not repeatedly extract runs from an irregular radix tree.
    private void ReenterSymbolicBatch(byte[] table, PortableCompositeCausalBoundary?[] roots)
    {
        if (!IsModelTable(table)) return;
        var model = DecodeGeometryModel(table, (ulong)roots.Length);
        for (int i = 0; i < roots.Length; ++i)
        {
            if (roots[i] is not null) continue;
            var recipe = model.Recipe((ulong)i);
            roots[i] = new PortableCompositeCausalBoundary(recipe.Geometry is { } single
                ? PortableSymbolicCausalBoundary.Create(source.JournalId, 1, 0, [single])
                : recipe.Lattice is { } lattice
                    ? PortableSymbolicCausalBoundary.Create(source.JournalId, lattice.Stride, lattice.Residue, lattice.Intervals)
                    : PortableSymbolicCausalBoundary.Create(source.JournalId, 1, 0, recipe.Strips!));
            ++SymbolicReentries;
        }
    }

    private static PortableCompositeCausalBoundary? TryProjectSymbolically(PortableRuntimeEventId id,
        ulong first, ReadOnlySpan<ulong> edges, ReadOnlySpan<int> fields,
        PortableRuntimeEventId[] identities, PortableCompositeCausalBoundary?[] pending,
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
        PortableCompositeCausalBoundary? combined = null;
        for (int i = 0; i < used; ++i)
        {
            if (dominated[i]) continue;
            var parent = GetSymbolicParent(admitted[i], first, identities, pending, previous);
            combined = combined is null ? parent.State : combined.Value.TryJoin(parent.State);
            if (combined is null) return null;
        }
        if (used != 0 && combined is null)
            throw new InvalidDataException("Cyclic symbolic predecessor set.");
        var joined = combined ?? PortableCompositeCausalBoundary.Empty(id.Context.Session);
        if (id.Sequence == 0 || joined.Counter(id.Context.Ordinal) != id.Sequence - 1)
            throw new InvalidDataException("Missing, future or inconsistent local predecessor.");
        return joined.TryTick(id.Context.Ordinal);
    }

    private static SymbolicParent GetSymbolicParent(ulong edge, ulong first,
        PortableRuntimeEventId[] identities, PortableCompositeCausalBoundary?[] pending,
        Dictionary<ulong, SymbolicParent> previous)
    {
        if (edge < first) return previous[edge];
        int index = checked((int)(edge - first));
        return new(pending[index]!.Value, identities[index]);
    }

    private static byte[]? TryEncodeSymbolicBatch(ReadOnlySpan<byte> anchor,
        PortableCompositeCausalBoundary?[] roots)
    {
        // Existing wire formats require one lattice per row. Composite
        // working states remain exact but use the ordinary radix encoder.
        if (roots.Length == 0 || roots[0]?.Single is not { } first) return null;
        foreach (var root in roots)
            if (root?.Single is not { } state || state.Stride != first.Stride || state.Residue != first.Residue ||
                state.Session != first.Session) return null;

        long lower = Math.Min(HeaderBytes + (long)roots.Length * PinBytes,
            PackedRootHeader + RootDictionaryRecord + ((long)roots.Length * 6 + 7) / 8);
        lower = Math.Min(lower, HeaderBytes + FullRootRecord + (long)roots.Length * 4);

        // Preserve the cheap single-interval path, then try constant
        // strip topology and periodic affine phases directly on runs.
        int n = first.Runs.Length;
        if (n <= StripLimit && (roots.Length >= 2 || n <= 1))
        {
            var a = first.Runs;
            var b = roots.Length > 1 ? roots[1]!.Value.Single!.Runs : a;
            if (a.Length == b.Length)
            {
                var models = new AffineSurface[Math.Max(1, n)];
                if (n == 0) models[0] = new(0, 0, 0, 0, 0, 0);
                for (int j = 0; j < n; ++j)
                    models[j] = new((Int128)a[j].Start, (Int128)a[j].End, a[j].Counter,
                        (Int128)b[j].Start - (Int128)a[j].Start,
                        (Int128)b[j].End - (Int128)a[j].End,
                        (Int128)b[j].Counter - a[j].Counter);
                bool exact = true;
                try
                {
                    for (int i = 0; i < roots.Length && exact; ++i)
                    {
                        var actual = roots[i]!.Value.Single!.Runs;
                        if (actual.Length != n) { exact = false; break; }
                        for (int j = 0; j < n; ++j)
                            if (models[j].Row((ulong)i) != actual[j]) { exact = false; break; }
                    }
                }
                catch (InvalidDataException) { exact = false; }
                if (exact)
                {
                    byte[]? table = null;
                    if (first.Stride == 1)
                        table = n <= 1 ? EncodeAffineTable(anchor, models[0]) : EncodeStripTable(anchor, models);
                    else if (n > 0 && roots.Length >= 3 && roots.Length <= PieceSearchRows)
                    {
                        // Sparse hot states may exceed the existing wire
                        // expansion policy. Only emit if every row is
                        // admissible to the unchanged strict decoder.
                        try
                        {
                            foreach (var state in roots)
                                PortableCausalBoundary.ValidateLatticeRow(first.Stride, first.Residue, state!.Value.Single!.Runs);
                            table = EncodeLatticeTable(anchor, first.Stride, first.Residue, models);
                        }
                        catch (InvalidDataException) { }
                    }
                    if (table is not null && table.Length < lower) return table;
                }
            }
        }
        if (first.Stride != 1 || roots.Length < 6 || roots.Length > PeriodSearchRows) return null;
        var rows = new PortableCausalBoundary.UniformInterval[roots.Length][];
        for (int i = 0; i < rows.Length; ++i)
        {
            var runs = roots[i]!.Value.Single!.Runs;
            if (runs.Length > StripLimit) return null;
            rows[i] = runs.ToArray();
        }
        var periodic = FitPeriodicRows(anchor, rows);
        return periodic is not null && periodic.Length < lower ? periodic : null;
    }
}
