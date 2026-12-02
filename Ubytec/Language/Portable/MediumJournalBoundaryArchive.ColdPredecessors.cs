namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // Prefetch only a bounded window, not a whole history or an entire
    // potentially huge publication batch. Every distinct cold ordinal
    // is restored once per window. Cold identities remain unknown:
    // neither the ordinal nor the largest lane proves an emitting ID.
    private const int ColdWindowRows = 64;
    internal readonly record struct ColdReadStatistics(long RequestedRoots, long TableBorrows, long RangeLookups,
        long RestoredRoots = 0, long SymbolicElisions = 0, long SymbolicJoins = 0);
    internal ColdReadStatistics ColdReads { get; private set; }

    private PortableCausalBoundary RestoreWriterRecipe(RootRecipe recipe) =>
        recipe.Lattice is { } lattice ? lattice.Restore(source.JournalId)
        : recipe.Strips is { } strips ? recipe.Apply(PortableCausalBoundary.FromUniformIntervals(source.JournalId, strips))
        : recipe.Geometry is { } geometry ? PortableCausalBoundary.FromUniformInterval(source.JournalId, geometry)
        : recipe.Apply(writer.RestoreClassifiedPublic(recipe.Basis!));

    private sealed class ColdPredecessor(RootRecipe recipe)
    {
        private PortableCausalBoundary? restored;

        // Only fully decoded page-free rows qualify. Residual and
        // page recipes follow the ordinary restoration path; no page
        // authentication can be bypassed by a dominance proof.
        internal bool IsSymbolic => recipe.Basis is null && recipe.Patches is null &&
            recipe.CommonPatches is null &&
            (recipe.Geometry is not null || recipe.Strips is not null || recipe.Lattice is not null);

        internal ulong Counter(MediumJournalBoundaryArchive owner, ulong dimension) =>
            IsSymbolic ? owner.EvaluateRecipeCounter(recipe, dimension) : Restore(owner).Boundary.Counter(dimension);

        internal bool ProvesDominatedBy(PortableCausalBoundary available)
        {
            if (!IsSymbolic) return false;
            if (recipe.Geometry is { } geometry)
                return available.ProvesCoverage(1, 0, [geometry]);
            if (recipe.Lattice is { } lattice)
                return available.ProvesCoverage(lattice.Stride, lattice.Residue, lattice.Intervals);
            return available.ProvesCoverage(1, 0, recipe.Strips!);
        }

        internal PortableCausalBoundary JoinInto(MediumJournalBoundaryArchive owner,
            PortableCausalBoundary available)
        {
            if (!IsSymbolic) throw new InvalidOperationException("Expected symbolic predecessor.");
            var stats = owner.ColdReads;
            if (ProvesDominatedBy(available))
            {
                owner.ColdReads = stats with { SymbolicElisions = stats.SymbolicElisions + 1 };
                return available;
            }

            var joined = recipe.Geometry is { } geometry
                ? available.JoinSymbolic(1, 0, [geometry])
                : recipe.Lattice is { } lattice
                    ? available.JoinSymbolic(lattice.Stride, lattice.Residue, lattice.Intervals)
                    : available.JoinSymbolic(1, 0, recipe.Strips!);
            // The coverage proof has a work budget; a reference-equal
            // result can also establish that no update was required.
            owner.ColdReads = ReferenceEquals(joined, available)
                ? stats with { SymbolicElisions = stats.SymbolicElisions + 1 }
                : stats with { SymbolicJoins = stats.SymbolicJoins + 1 };
            return joined;
        }

        internal CausalBoundaryPredecessor Restore(MediumJournalBoundaryArchive owner)
        {
            if (restored is null)
            {
                restored = owner.RestoreWriterRecipe(recipe);
                var stats = owner.ColdReads;
                owner.ColdReads = stats with { RestoredRoots = stats.RestoredRoots + 1 };
            }
            return new(restored);
        }
    }

    private void ResolveColdPredecessors(HashSet<ulong> requested,
        Dictionary<ulong, ColdPredecessor> resolved)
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
                resolved.Add(ordinals[i], new(recipes[i - start]));
            start = end;
        }
        var previous = ColdReads;
        ColdReads = previous with {
            RequestedRoots = previous.RequestedRoots + ordinals.Length,
            TableBorrows = previous.TableBorrows + borrows,
            RangeLookups = previous.RangeLookups + lookups
        };
    }
}
