namespace Ubytec.Language.Portable;

/// <summary>Exact maximal antichain of a topologically admitted event prefix.
/// Not an event validator or a second history: the owner must validate the
/// event identity, commit order and ALL immediate incoming causal edges,
/// including local order and context creation, before calling Advance.
/// No payload or classified authority is retained here.</summary>
internal sealed class PortableCausalFrontier(Guid session)
{
    private readonly HashSet<PortableRuntimeEventId> maxima = new();

    internal int Count => maxima.Count;
    internal bool Contains(PortableRuntimeEventId id) => maxima.Contains(id);

    // Every old maximal event subsumed by a newly admitted event must be
    // an immediate predecessor: a longer path contains an intermediate old
    // event, contradicting maximality. Thus no reachability query or scan
    // of unrelated maxima is required. Expected O(number of direct edges).
    internal void Advance(PortableRuntimeEventId id, ReadOnlySpan<PortableRuntimeEventId> incoming)
    {
        if (session == Guid.Empty || id.Context.Session != session || id.Sequence == 0 || maxima.Contains(id))
            throw new InvalidDataException("Invalid causal frontier admission.");
        foreach (var parent in incoming)
            if (parent.Context.Session != session || parent.Sequence == 0 || parent == id)
                throw new InvalidDataException("Invalid causal frontier predecessor.");
        foreach (var parent in incoming) maxima.Remove(parent);
        maxima.Add(id);
    }

    // Hash iteration order is not a deterministic journal format.
    // Canonicalize only at the explicit observation boundary.
    internal PortableRuntimeEventId[] Snapshot() =>
        maxima.OrderBy(id => id.Context.Ordinal).ThenBy(id => id.Sequence).ToArray();
}
