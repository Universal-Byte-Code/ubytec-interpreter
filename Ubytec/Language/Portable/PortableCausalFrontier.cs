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

    // Publication has already validated and frozen the complete incoming
    // graph. Keep the defensive identity checks, but avoid copying the
    // local and explicit predecessors into a temporary contiguous buffer.
    internal void AdvanceAdmitted(PortableRuntimeEventId id, PortableRuntimeEventId? local,
        IReadOnlyList<PortableRuntimeEventId> incoming)
    {
        if (session == Guid.Empty || id.Context.Session != session || id.Sequence == 0 || maxima.Contains(id))
            throw new InvalidDataException("Invalid causal frontier admission.");
        if (local is { } predecessor &&
            (predecessor.Context != id.Context || predecessor.Sequence == 0 ||
                predecessor.Sequence != id.Sequence - 1))
            throw new InvalidDataException("Invalid local causal frontier predecessor.");
        if (local is null && id.Sequence != 1)
            throw new InvalidDataException("Missing local causal frontier predecessor.");
        for (int i = 0; i < incoming.Count; ++i)
        {
            var parent = incoming[i];
            if (parent.Context.Session != session || parent.Sequence == 0 || parent == id)
                throw new InvalidDataException("Invalid causal frontier predecessor.");
        }
        // Validate every incoming identity before mutating the frontier.
        if (local is { } previous) maxima.Remove(previous);
        for (int i = 0; i < incoming.Count; ++i) maxima.Remove(incoming[i]);
        maxima.Add(id);
    }

    // The owner proves every intermediate occurrence is a fresh, contiguous
    // local successor without any explicit incoming edge. Such a chain
    // removes only its predecessor from the old frontier and contributes
    // only its final event. The predecessor need not itself be maximal.
    internal void AdvanceAdmittedLocalInterval(PortableRuntimeEventId first,
        PortableRuntimeEventId previous, int count)
    {
        if (count <= 0 || session == Guid.Empty || first.Context.Session != session ||
            first.Context != previous.Context || previous.Sequence == 0 ||
            first.Sequence == 0 || previous.Sequence != first.Sequence - 1)
            throw new InvalidDataException("Invalid local causal frontier interval.");
        var last = new PortableRuntimeEventId(first.Context,
            checked(first.Sequence + (ulong)(count - 1)));
        if (maxima.Contains(first) || maxima.Contains(last))
            throw new InvalidDataException("Duplicate local causal frontier interval.");
        maxima.Remove(previous);
        maxima.Add(last);
    }

    // Hash iteration order is not a deterministic journal format.
    // Canonicalize only at the explicit observation boundary.
    internal PortableRuntimeEventId[] Snapshot() =>
        maxima.OrderBy(id => id.Context.Ordinal).ThenBy(id => id.Sequence).ToArray();
}
