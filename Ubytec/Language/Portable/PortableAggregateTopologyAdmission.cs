using Ubytec.Language.Syntax.TypeSystem;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

/// <summary>Dynamic aggregate authority admission, shared by decoded batches
/// and host batches. A scalar anchor is an admitted medium index, never a
/// guest address or a second witness for the same contextual binder.</summary>
internal static class PortableAggregateTopologyAdmission
{
    internal static void Verify(IReadOnlyList<PortableTypedFunction> functions,
        IReadOnlyList<PortableTypedCommonMedium> scalarMedia, int contexts,
        IReadOnlyList<PortableTypedPipeGrant> scalarEdges, PortableTypedAggregateMedium? aggregate)
    {
        if (aggregate is null) return;
        if (aggregate.ScalarMediumIndex is int anchor && (uint)anchor >= (uint)scalarMedia.Count ||
            aggregate.Creators.Count > 16384 || aggregate.Receivers.Count > 16384 ||
            aggregate.Edges.Count + scalarEdges.Count > 1024 ||
            aggregate.Creators.Count == 0 && aggregate.Receivers.Count == 0)
            throw Invalid("Invalid aggregate topology extent.");
        var contracts = functions.SelectMany(f => f.Code).Where(i => i.AggregateContract is not null)
            .Select(i => i.AggregateContract!).DistinctBy(c => c.Fingerprint)
            .ToDictionary(c => c.Fingerprint, StringComparer.Ordinal);
        var binders = new Dictionary<(int Context, Guid Binder), int>();
        for (int i = 0; i < scalarMedia.Count; i++)
        {
            var m = scalarMedia[i];
            foreach (var g in m.Grants)
                if (g.DomainBinder is Guid b) binders[(g.Context, b)] = i;
            foreach (var g in m.Creations ?? []) binders[(g.Context, g.Binder)] = i;
            foreach (var g in m.DynamicResolution ?? []) binders[(g.Context, g.Binder)] = i;
        }
        int medium = aggregate.ScalarMediumIndex ?? -1;
        const PortableSharedRights allowed = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Retire;
        var creators = new HashSet<(int Context, Guid Binder, string Contract)>();
        var receivers = new HashSet<(int Context, Guid Binder, string Contract)>();
        var domains = new HashSet<(int Context, Guid Binder, string Contract)>();
        void Bind(int context, Guid binder, PortableAggregateContract contract, PortableSharedRights rights)
        {
            if ((uint)context >= (uint)contexts || binder == Guid.Empty || (rights & ~allowed) != 0 ||
                contract is null || !contracts.TryGetValue(contract.Fingerprint, out var declared) ||
                !contract.EncodeDescriptor().AsSpan().SequenceEqual(declared.EncodeDescriptor()) ||
                binders.TryGetValue((context, binder), out int existing) && existing != medium)
                throw Invalid("Invalid or conflicting aggregate authority.");
            binders[(context, binder)] = medium;
            domains.Add((context, binder, contract.Fingerprint));
        }
        foreach (var g in aggregate.Creators)
        {
            Bind(g.Context, g.Binder, g.Contract, g.Rights);
            if (g.Limit is < 1 or > 1024 || !creators.Add((g.Context, g.Binder, g.Contract.Fingerprint)))
                throw Invalid("Invalid aggregate creation quota or duplicate.");
        }
        foreach (var g in aggregate.Receivers)
        {
            Bind(g.Context, g.Binder, g.Contract, g.Rights);
            if (!receivers.Add((g.Context, g.Binder, g.Contract.Fingerprint)))
                throw Invalid("Duplicate aggregate resolution policy.");
        }
        var edges = scalarEdges.Select(e => (e.Source, e.Destination)).ToHashSet();
        foreach (var e in aggregate.Edges)
            if (e.Source == e.Destination || e.Contract is null ||
                !domains.Contains((e.Source, e.From, e.Contract.Fingerprint)) ||
                !receivers.Contains((e.Destination, e.To, e.Contract.Fingerprint)) ||
                !edges.Add((e.Source, e.Destination)))
                throw Invalid("Invalid aggregate edge or destination resolution.");
    }

    internal static void RequireOperation(PortableTypedAggregateMedium? medium, int root,
        PortableTypedInstruction instruction, PortableEntityTypeEntry type)
    {
        if (medium is null || type.Domains?.Domain is not EntityDomain.CommonMedium domain)
            throw Invalid("Aggregate operation requires admitted common medium.");
        string fingerprint = type.AggregateFingerprint!;
        bool creator = medium.Creators.Any(g => g.Context == root && g.Binder == domain.Binder && g.Contract.Fingerprint == fingerprint);
        bool receiver = medium.Receivers.Any(g => g.Context == root && g.Binder == domain.Binder && g.Contract.Fingerprint == fingerprint);
        bool admitted = instruction.Operation switch
        {
            Op.CreateDesignation => creator,
            Op.RetireDesignation => creator || receiver,
            Op.SendDesignation => medium.Edges.Any(e => e.Source == root && e.Destination == instruction.Argument &&
                e.From == domain.Binder && e.Contract.Fingerprint == fingerprint),
            Op.ReceiveDesignation => medium.Edges.Any(e => e.Destination == root && e.Source == instruction.Argument &&
                e.To == domain.Binder && e.Contract.Fingerprint == fingerprint),
            _ => false
        };
        if (!admitted) throw Invalid("Aggregate operation has no declared authority or relation.");
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
