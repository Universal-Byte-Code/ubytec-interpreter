namespace Ubytec.Language.Portable;

/// <summary>One admission rule for both executable topologies and trusted
/// host batches. A context's nominal binder resolves to exactly one actual
/// medium. Sharing a session is not a common-medium witness.</summary>
internal static class PortableTypedMediumAdmission
{
    internal static void Verify(IReadOnlyList<PortableTypedCommonMedium> media, int contexts,
        IReadOnlyList<PortableTypedPipeGrant> pipes)
    {
        if (media.Count > 128 || media.Sum(m => (long)m.InitialValues.Count) > 1024 ||
            media.Sum(m => (long)m.Grants.Count) > 131072 ||
            media.Sum(m => (long)(m.Creations?.Count ?? 0)) > 16384)
            throw new InvalidDataException("Aggregate common-medium admission limit.");
        var slots = new HashSet<(int Context, int Slot)>();
        var creators = new HashSet<(int Context, Guid Binder)>();
        var binders = new Dictionary<(int Context, Guid Binder), int>();
        const PortableSharedRights all = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic | PortableSharedRights.Retire;
        for (int index = 0; index < media.Count; index++)
        {
            var medium = media[index];
            if (medium.InitialValues.Count == 0 && (medium.Creations?.Count ?? 0) == 0)
                throw new InvalidDataException("Empty admitted common medium.");
            foreach (var creation in medium.Creations ?? [])
            {
                var key = (creation.Context, creation.Binder);
                if ((uint)creation.Context >= (uint)contexts || creation.Binder == Guid.Empty ||
                    creation.Limit is < 1 or > 1024 || (creation.Rights & ~all) != 0 || !creators.Add(key) ||
                    binders.TryGetValue(key, out int existing) && existing != index)
                    throw new InvalidDataException("Invalid or conflicting creation authority.");
                binders[key] = index;
            }
            var locations = new HashSet<(int Context, int Location)>();
            foreach (var grant in medium.Grants)
            {
                if ((uint)grant.Context >= (uint)contexts || (uint)grant.Slot >= 1024 ||
                    (uint)grant.Location >= (uint)medium.InitialValues.Count ||
                    (grant.Rights & ~all) != 0 || grant.DomainBinder == Guid.Empty ||
                    (grant.Rights == 0 || (grant.Rights & PortableSharedRights.Retire) != 0) && grant.DomainBinder is null ||
                    !slots.Add((grant.Context, grant.Slot)) || !locations.Add((grant.Context, grant.Location)))
                    throw new InvalidDataException("Invalid or conflicting common-medium grant.");
                if (grant.DomainBinder is Guid binder)
                {
                    var key = (grant.Context, binder);
                    if (binders.TryGetValue(key, out int existing) && existing != index)
                        throw new InvalidDataException("A contextual binder cannot resolve to multiple media.");
                    binders[key] = index;
                }
            }
        }
        foreach (var pipe in pipes)
        {
            if (pipe.SourceBinder.HasValue != pipe.DestinationBinder.HasValue)
                throw new InvalidDataException("Incomplete medium relation.");
            if (pipe.SourceBinder is Guid from && pipe.DestinationBinder is Guid to &&
                (!binders.TryGetValue((pipe.Source, from), out int source) ||
                 !binders.TryGetValue((pipe.Destination, to), out int destination) || source != destination))
                throw new InvalidDataException("Designation pipe endpoints do not share an admitted medium.");
        }
    }
}
