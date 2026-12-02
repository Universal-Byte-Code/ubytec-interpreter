namespace Ubytec.Language.Portable;

internal enum CollectiveCoverageResult { Unknown, NotCovered, Covered }

internal static class PortableCollectiveCausalCoverage
{
    // One shared proof budget for a provisional composite join.
    // Unknown never authorizes removal. Each attempted intersection,
    // including filtering, costs one unit; recursion depth is bounded
    // by the number of provisional components (at most sixteen).
    internal const int ProofBudget = 4096;

    internal static CollectiveCoverageResult Prove(PortableSymbolicCausalBoundary target,
        ReadOnlySpan<PortableSymbolicCausalBoundary> components, int excluded, ref int budget)
    {
        foreach (var run in target.Runs)
        {
            var p = PortableFiniteProgression.FromRun(target, run);
            var groups = new List<PortableFiniteProgression[]>();
            UInt128 upper = 0;
            bool complete = false;
            for (int i = 0; i < components.Length && !complete; ++i)
            {
                if (i == excluded) continue;
                var state = components[i];
                if (state.Session != target.Session)
                    throw new InvalidOperationException("Incompatible causal sessions.");
                var hits = new List<PortableFiniteProgression>();
                foreach (var candidate in state.Runs)
                {
                    if (budget <= 0) return CollectiveCoverageResult.Unknown;
                    --budget;
                    if (candidate.Counter < run.Counter) continue;
                    if (p.Intersect(PortableFiniteProgression.FromRun(state, candidate)) is not { } hit)
                        continue;
                    if (hit.Count == p.Count) { complete = true; break; }
                    upper += hit.Count;
                    hits.Add(hit);
                }
                if (hits.Count != 0) groups.Add(hits.ToArray());
            }
            if (complete) continue;
            if (upper < p.Count) return CollectiveCoverageResult.NotCovered;
            // Each group's progressions are disjoint. Inclusion-exclusion
            // needs at most one progression per group, not all subsets
            // of runs. Exact signed arithmetic: <= budget * 2^64.
            if (!TryCount(p, groups, 0, ref budget, out Int128 total))
                return CollectiveCoverageResult.Unknown;
            if (total != (Int128)p.Count) return CollectiveCoverageResult.NotCovered;
        }
        return CollectiveCoverageResult.Covered;
    }

    private static bool TryCount(PortableFiniteProgression p,
        List<PortableFiniteProgression[]> groups, int start, ref int budget, out Int128 count)
    {
        count = 0;
        for (int j = start; j < groups.Count; ++j)
            foreach (var q in groups[j])
            {
                if (budget <= 0) return false;
                --budget;
                if (p.Intersect(q) is not { } hit) continue;
                if (!TryCount(hit, groups, j + 1, ref budget, out Int128 overlap)) return false;
                count += (Int128)hit.Count - overlap;
            }
        return true;
    }
}
