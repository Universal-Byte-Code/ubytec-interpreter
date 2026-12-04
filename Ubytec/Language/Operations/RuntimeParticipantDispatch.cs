using Ubytec.Language.Portable;

namespace Ubytec.Language.Operations;

// The closed session admits its participants once. Contiguous ordinals
// permit direct dispatch, including subsequent batches with nonzero bases.
// A non-contiguous or reordered admission retains exact dictionary lookup.
internal sealed class RuntimeParticipantDispatch<T>
{
    private readonly T[] states;
    private readonly PortableRuntimeContextId first;
    private readonly Dictionary<PortableRuntimeContextId, T>? sparse;

    // Arrays are owned by the session and are never mutated after admission.
    internal RuntimeParticipantDispatch(PortableRuntimeContextId[] participants, T[] states)
    {
        if (participants.Length == 0 || participants.Length != states.Length)
            throw new ArgumentException("Participant/state extent mismatch.");
        this.states = states;
        first = participants[0];
        for (int i = 0; i < participants.Length; i++)
        {
            var id = participants[i];
            if (id.Session == first.Session && id.Ordinal >= first.Ordinal &&
                id.Ordinal - first.Ordinal == (ulong)i)
                continue;
            sparse = new(participants.Length);
            for (int j = 0; j < participants.Length; j++)
                sparse.Add(participants[j], states[j]);
            break;
        }
    }

    internal bool IsDense => sparse is null;

    internal T Resolve(PortableRuntimeContextId id)
    {
        if (sparse is not null) return sparse[id];
        if (id.Session != first.Session || id.Ordinal < first.Ordinal ||
            id.Ordinal - first.Ordinal >= (ulong)states.Length)
            throw new KeyNotFoundException("Context is not admitted in this execution session.");
        return states[(int)(id.Ordinal - first.Ordinal)];
    }
}
