namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    internal readonly record struct CounterQuery(ulong Ordinal, ulong Dimension);
    private readonly record struct IndexedCounterQuery(CounterQuery Query, int Position);

    // One authenticated checkpoint snapshot per logical operation.
    // Group by authenticated range, never infer a range from chunk size.
    // Results remain private until every provider borrow has succeeded.
    // Input order (including duplicates) is preserved. No persistent
    // locator cache or authentication shortcut is introduced.
    internal ulong[] ReadCounters(ReadOnlySpan<CounterQuery> queries)
    {
        var checkpoint = Checkpoint;
        var ordered = new IndexedCounterQuery[queries.Length];
        var results = new ulong[queries.Length];
        for (int i = 0; i < queries.Length; ++i)
        {
            if (queries[i].Ordinal == 0 || queries[i].Ordinal > checkpoint.LastOrdinal)
                throw new ArgumentOutOfRangeException(nameof(queries));
            ordered[i] = new(queries[i], i);
        }
        // Already ordered requests need no sort.
        bool sorted = true;
        for (int i = 1; i < ordered.Length; ++i)
            if (ordered[i - 1].Query.Ordinal > ordered[i].Query.Ordinal)
            { sorted = false; break; }
        if (!sorted)
            Array.Sort(ordered, static (a, b) => a.Query.Ordinal.CompareTo(b.Query.Ordinal));

        int first = 0;
        while (first < ordered.Length)
        {
            var range = heads.FindRange(checkpoint, ordered[first].Query.Ordinal)
                ?? throw new InvalidDataException("Missing committed boundary root.");
            if (ordered[first].Query.Ordinal < range.First || ordered[first].Query.Ordinal > range.Last)
                throw new InvalidDataException("Invalid boundary range.");
            int end = first + 1;
            while (end < ordered.Length && ordered[end].Query.Ordinal <= range.Last) ++end;
            ulong count = range.Last - range.First + 1;

            // Bound temporary decoded recipes for page-based fallback.
            // Geometric groups need no recipe array, regardless of query count.
            // The local callback must not reenter the provider or return
            // a value to the caller before mapped post-verification.
            const int RecipeBatch = 64;
            int groupFirst = first;
            while (groupFirst < end)
            {
                int next = groupFirst;
                RootRecipe[]? recipes = null;
                _ = heads.ReadPublic(range.Block, bytes =>
                {
                    if (bytes.Length < HeaderBytes)
                        throw new InvalidDataException("Invalid boundary root table.");
                    if (IsModelTable(bytes))
                    {
                        var model = DecodeGeometryModel(bytes, count);
                        for (int i = groupFirst; i < end; ++i)
                        {
                            var query = ordered[i];
                            results[query.Position] = model.Counter(query.Query.Ordinal - range.First,
                                query.Query.Dimension);
                        }
                        next = end;
                    }
                    else
                    {
                        next = groupFirst + Math.Min(RecipeBatch, end - groupFirst);
                        recipes = new RootRecipe[next - groupFirst];
                        ulong previous = 0;
                        RootRecipe? recipe = null;
                        for (int i = groupFirst; i < next; ++i)
                        {
                            ulong ordinal = ordered[i].Query.Ordinal;
                            if (recipe is null || ordinal != previous)
                            {
                                recipe = DecodePageOrPieceRecipe(bytes, range, count, ordinal - range.First);
                                previous = ordinal;
                            }
                            recipes[i - groupFirst] = recipe;
                        }
                    }
                    return true;
                });
                // Page reads may use the same provider. Only perform them
                // after the root-table borrow and verification have ended.
                if (recipes is not null)
                    for (int i = groupFirst; i < next; ++i)
                    {
                        var query = ordered[i];
                        results[query.Position] = EvaluateRecipeCounter(recipes[i - groupFirst], query.Query.Dimension);
                    }
                groupFirst = next;
            }
            first = end;
        }
        return results;
    }
}
