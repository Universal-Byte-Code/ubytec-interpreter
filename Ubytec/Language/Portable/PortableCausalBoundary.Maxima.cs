namespace Ubytec.Language.Portable;

/// <summary>One admitted predecessor surface. Identity is optional for
/// legacy/cold roots that do not encode the emitting event. A known identity
/// comes from the authenticated source event, never from a guest assertion.</summary>
internal readonly record struct CausalBoundaryPredecessor(
    PortableCausalBoundary Boundary, PortableRuntimeEventId? Id = null);

internal sealed partial class PortableCausalBoundary
{
    // Exact Pareto reduction of a small incoming edge set, not deletion
    // of journal edges. A known admitted event's past is contained in
    // another event's past iff the latter covers its identity.
    private static CausalRelation ComparePredecessors(CausalBoundaryPredecessor a,
        CausalBoundaryPredecessor b)
    {
        if (ReferenceEquals(a.Boundary, b.Boundary)) return CausalRelation.Equal;
        if (a.Id is { } ai && b.Id is { } bi)
        {
            if (ai == bi) return a.Boundary.Compare(b.Boundary);
            bool before = b.Boundary.Covers(ai), after = a.Boundary.Covers(bi);
            if (before && after) throw new InvalidDataException("Cyclic causal predecessor identities.");
            return before ? CausalRelation.Before : after ? CausalRelation.After : CausalRelation.Concurrent;
        }
        // A cold root has no emitting identity in VBP0. Do not invent
        // one from its largest lane or the physical commit ordinal.
        return a.Boundary.Compare(b.Boundary);
    }

    // Compact into the caller's scratch span. All candidates must already
    // have been admitted, including local edge validation; never use this
    // as a substitute for source or storage authentication. Keep the
    // complete union of all incoming histories, even for concurrent roots.
    internal static int ReduceMaxima(Guid session, Span<CausalBoundaryPredecessor> candidates)
    {
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        foreach (var candidate in candidates)
        {
            ArgumentNullException.ThrowIfNull(candidate.Boundary);
            if (candidate.Boundary.Session != session)
                throw new InvalidOperationException("Incompatible causal sessions.");
            if (candidate.Id is { } id &&
                (id.Context.Session != session || id.Sequence == 0 ||
                    candidate.Boundary.Counter(id.Context.Ordinal) != id.Sequence))
                throw new InvalidDataException("Invalid admitted causal predecessor identity.");
        }

        int count = 0;
        for (int i = 0; i < candidates.Length; ++i)
        {
            var candidate = candidates[i];
            bool dominated = false;
            for (int j = 0; j < count;)
            {
                var relation = ComparePredecessors(candidate, candidates[j]);
                if (relation is CausalRelation.Before or CausalRelation.Equal)
                {
                    dominated = true;
                    break;
                }
                if (relation == CausalRelation.After)
                {
                    candidates[j] = candidates[--count];
                    continue;
                }
                ++j;
            }
            if (!dominated) candidates[count++] = candidate;
        }
        candidates[count..].Clear();
        return count;
    }

    internal static PortableCausalBoundary JoinMaxima(Guid session, Span<CausalBoundaryPredecessor> scratch)
    {
        int count = ReduceMaxima(session, scratch);
        var combined = count == 0 ? Empty(session) : scratch[0].Boundary;
        for (int i = 1; i < count; ++i) combined = combined.Join(scratch[i].Boundary);
        return combined;
    }

    internal PortableCausalBoundary CommitJoined(PortableRuntimeEventId id)
    {
        if (id.Context.Session != Session || id.Sequence == 0 ||
            Counter(id.Context.Ordinal) != id.Sequence - 1)
            throw new InvalidDataException("Missing, future or inconsistent local predecessor.");
        return Tick(id.Context.Ordinal);
    }

    internal static PortableCausalBoundary CommitMaxima(PortableRuntimeEventId id,
        Span<CausalBoundaryPredecessor> scratch) =>
        JoinMaxima(id.Context.Session, scratch).CommitJoined(id);
}
