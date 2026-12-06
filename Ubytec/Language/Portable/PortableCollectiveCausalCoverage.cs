namespace Ubytec.Language.Portable;

internal enum CollectiveCoverageResult { Unknown, NotCovered, Covered }

internal static class PortableCollectiveCausalCoverage
{
    // One shared proof budget for a provisional composite join.
    // Unknown never authorizes removal. Each attempted intersection,
    // including filtering, costs one unit. Scratch is bounded by the
    // normal provisional component and run budgets, not the domain.
    internal const int ProofBudget = 4096;
    private const int MaxGroups = 2 * PortableCompositeCausalBoundary.ComponentBudget;
    private const int MaxHits = MaxGroups * PortableSymbolicCausalBoundary.RunBudget;

    internal static CollectiveCoverageResult Prove(PortableSymbolicCausalBoundary target,
        ReadOnlySpan<PortableSymbolicCausalBoundary> components, int excluded, ref int budget)
    {
        if (components.Length > MaxGroups) return CollectiveCoverageResult.Unknown;
        Span<PortableFiniteProgression> hits = stackalloc PortableFiniteProgression[MaxHits];
        Span<int> offsets = stackalloc int[MaxGroups + 1];
        foreach (var run in target.Runs)
        {
            var p = PortableFiniteProgression.FromRun(target, run);
            UInt128 upper = 0;
            int used = 0, groups = 0;
            offsets[0] = 0;
            bool complete = false;
            for (int i = 0; i < components.Length && !complete; ++i)
            {
                if (i == excluded) continue;
                var state = components[i];
                if (state.Session != target.Session)
                    throw new InvalidOperationException("Incompatible causal sessions.");
                UInt128 groupCount = 0;
                foreach (var candidate in state.Runs)
                {
                    if (budget <= 0) return CollectiveCoverageResult.Unknown;
                    --budget;
                    if (candidate.Counter < run.Counter) continue;
                    if (p.Intersect(PortableFiniteProgression.FromRun(state, candidate)) is not { } hit)
                        continue;
                    // Disjoint within a component, so its counts sum
                    // exactly. A complete group needs no subset search.
                    groupCount += hit.Count;
                    if (groupCount == p.Count) { complete = true; break; }
                    if (used == hits.Length) return CollectiveCoverageResult.Unknown;
                    hits[used++] = hit;
                }
                upper += groupCount;
                if (used != offsets[groups]) offsets[++groups] = used;
            }
            if (complete) continue;
            if (upper < p.Count) return CollectiveCoverageResult.NotCovered;

            // Hits already lie in p. Reuse those intersections rather
            // than intersect each with p again. Recursion combines at
            // most one run from each group; no heap allocation.
            Int128 total = 0;
            for (int j = 0; j < groups; ++j)
                for (int i = offsets[j]; i < offsets[j + 1]; ++i)
                {
                    var hit = hits[i];
                    if (!TryCount(hit, hits[..used], offsets[..(groups + 1)], j + 1,
                        ref budget, out Int128 overlap)) return CollectiveCoverageResult.Unknown;
                    total += (Int128)hit.Count - overlap;
                }
            if (total != (Int128)p.Count) return CollectiveCoverageResult.NotCovered;
        }
        return CollectiveCoverageResult.Covered;
    }

    private static bool TryCount(PortableFiniteProgression p,
        ReadOnlySpan<PortableFiniteProgression> hits, ReadOnlySpan<int> offsets,
        int start, ref int budget, out Int128 count)
    {
        count = 0;
        for (int j = start; j + 1 < offsets.Length; ++j)
            for (int i = offsets[j]; i < offsets[j + 1]; ++i)
            {
                if (budget <= 0) return false;
                --budget;
                if (p.Intersect(hits[i]) is not { } hit) continue;
                if (!TryCount(hit, hits, offsets, j + 1, ref budget, out Int128 overlap)) return false;
                count += (Int128)hit.Count - overlap;
            }
        return true;
    }
}
