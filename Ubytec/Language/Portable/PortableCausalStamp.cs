namespace Ubytec.Language.Portable;

/// <summary>A causal event stamp constructed from admitted predecessor stamps.
/// Each stamp covers its own event and its complete past. The caller must
/// enforce unique identities and supply all immediate causal predecessors.
/// This is a trusted reference index, not a journal admission boundary.</summary>
internal sealed class PortableCausalStamp
{
    internal PortableRuntimeEventId Id { get; }
    internal PortableCausalBoundary Boundary { get; }

    private PortableCausalStamp(PortableRuntimeEventId id, PortableCausalBoundary boundary)
    {
        Id = id; Boundary = boundary;
    }

    internal static PortableCausalStamp Commit(PortableRuntimeEventId id,
        IEnumerable<PortableCausalStamp> predecessors) =>
        new(id, PortableCausalBoundary.Commit(id, predecessors.Select(p => p.Boundary)));

    // For admitted events, A precedes B iff B covers A's unique event
    // identity. Two single-lane lookups replace a full vector comparison.
    internal CausalRelation Compare(PortableCausalStamp other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Id.Context.Session != other.Id.Context.Session)
            throw new InvalidOperationException("Incompatible causal sessions.");
        if (Id == other.Id) return CausalRelation.Equal;
        bool before = other.Boundary.Covers(Id);
        bool after = Boundary.Covers(other.Id);
        if (before && after) throw new InvalidDataException("Inconsistent causal event stamps.");
        return before ? CausalRelation.Before : after ? CausalRelation.After : CausalRelation.Concurrent;
    }
}
