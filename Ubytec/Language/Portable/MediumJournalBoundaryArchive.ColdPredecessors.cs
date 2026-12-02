namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // Prefetch only a bounded window, not a whole history or an entire
    // potentially huge publication batch. Every distinct cold ordinal
    // is restored once per window. Cold identities remain unknown:
    // neither the ordinal nor the largest lane proves an emitting ID.
    private const int ColdWindowRows = 64;
    internal readonly record struct ColdReadStatistics(long RequestedRoots, long TableBorrows, long RangeLookups);
    internal ColdReadStatistics ColdReads { get; private set; }

    private PortableCausalBoundary RestoreWriterRecipe(RootRecipe recipe) =>
        recipe.Lattice is { } lattice ? lattice.Restore(source.JournalId)
        : recipe.Strips is { } strips ? recipe.Apply(PortableCausalBoundary.FromUniformIntervals(source.JournalId, strips))
        : recipe.Geometry is { } geometry ? PortableCausalBoundary.FromUniformInterval(source.JournalId, geometry)
        : recipe.Apply(writer.RestoreClassifiedPublic(recipe.Basis!));

    private void ResolveColdPredecessors(HashSet<ulong> requested,
        Dictionary<ulong, CausalBoundaryPredecessor> resolved)
    {
        var checkpoint = Checkpoint;
        var ordinals = requested.ToArray();
        Array.Sort(ordinals);
        int start = 0;
        long lookups = 0, borrows = 0;
        while (start < ordinals.Length)
        {
            var range = heads.FindRange(checkpoint, ordinals[start])
                ?? throw new InvalidDataException("Missing committed cold predecessor.");
            ++lookups;
            if (ordinals[start] < range.First || ordinals[start] > range.Last)
                throw new InvalidDataException("Invalid cold predecessor range.");
            int end = start + 1;
            while (end < ordinals.Length && ordinals[end] <= range.Last) ++end;
            ulong count = range.Last - range.First + 1;
            var recipes = new RootRecipe[end - start];
            // All temporary recipes belong to this bounded request window.
            // No page access inside the borrowed root table callback.
            _ = heads.ReadPublic(range.Block, bytes =>
            {
                if (bytes.Length < HeaderBytes)
                    throw new InvalidDataException("Invalid cold predecessor table.");
                var model = IsModelTable(bytes) ? DecodeGeometryModel(bytes, count) : null;
                for (int i = start; i < end; ++i)
                {
                    ulong index = ordinals[i] - range.First;
                    recipes[i - start] = model is not null ? model.Recipe(index)
                        : DecodePageOrPieceRecipe(bytes, range, count, index);
                }
                return true;
            });
            ++borrows;
            // Publish no roots into the working set until the table
            // borrow (including mapped post-verification) has completed.
            for (int i = start; i < end; ++i)
                resolved.Add(ordinals[i], new(RestoreWriterRecipe(recipes[i - start])));
            start = end;
        }
        var previous = ColdReads;
        ColdReads = new(previous.RequestedRoots + ordinals.Length,
            previous.TableBorrows + borrows, previous.RangeLookups + lookups);
    }
}
