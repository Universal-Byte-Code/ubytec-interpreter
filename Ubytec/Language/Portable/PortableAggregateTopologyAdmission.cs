using Ubytec.Language.Syntax.TypeSystem;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

/// <summary>One bounded admission pass for multiple static and dynamic aggregate media.</summary>
internal static class PortableAggregateTopologyAdmission
{
    internal static void Verify(IReadOnlyList<PortableTypedFunction> functions,
        IReadOnlyList<PortableTypedCommonMedium> scalarMedia, int contexts,
        IReadOnlyList<PortableTypedPipeGrant> scalarEdges, IReadOnlyList<PortableTypedAggregateMedium> aggregates)
    {
        if (aggregates.Count == 0) return;
        if (aggregates.Count + scalarMedia.Count > 128 ||
            aggregates.Sum(m => (long)m.Creators.Count) > 16384 ||
            aggregates.Sum(m => (long)m.Receivers.Count) > 16384 ||
            aggregates.Sum(m => (long)m.Edges.Count) + scalarEdges.Count > 1024 ||
            aggregates.Sum(m => (long)(m.Resources?.Count ?? 0)) + scalarMedia.Sum(m => (long)m.InitialValues.Count) > 1024 ||
            aggregates.Sum(m => (long)(m.Slots?.Count ?? 0)) + scalarMedia.Sum(m => (long)m.Grants.Count) > 131072)
            throw Invalid("Invalid aggregate topology extent.");
        var contracts = functions.SelectMany(f => f.Code).Where(i => i.AggregateContract is not null)
            .Select(i => i.AggregateContract!).DistinctBy(c => c.Fingerprint)
            .ToDictionary(c => c.Fingerprint, StringComparer.Ordinal);
        var binders = new Dictionary<(int Context, Guid Binder), int>();
        var slots = new HashSet<(int Context, int Slot)>();
        for (int i = 0; i < scalarMedia.Count; i++)
        {
            var m = scalarMedia[i];
            foreach (var g in m.Grants)
            {
                slots.Add((g.Context, g.Slot));
                if (g.DomainBinder is Guid b) binders[(g.Context, b)] = i;
            }
            foreach (var g in m.Creations ?? []) binders[(g.Context, g.Binder)] = i;
            foreach (var g in m.DynamicResolution ?? []) binders[(g.Context, g.Binder)] = i;
        }
        var edges = scalarEdges.Select(e => (e.Source, e.Destination)).ToHashSet();
        var anchors = new HashSet<int>();
        long contentBytes = 0;
        int leafGrantsLeft = 131072;
        const PortableSharedRights allowed = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Retire;
        void RequireContract(PortableAggregateContract contract)
        {
            if (contract is null || !contracts.TryGetValue(contract.Fingerprint, out var declared) ||
                !contract.EncodeDescriptor().AsSpan().SequenceEqual(declared.EncodeDescriptor()))
                throw Invalid("Aggregate topology contract not admitted.");
        }
        for (int index = 0; index < aggregates.Count; index++)
        {
            var aggregate = aggregates[index];
            if (aggregate.ScalarMediumIndex is int anchor && ((uint)anchor >= (uint)scalarMedia.Count || !anchors.Add(anchor)))
                throw Invalid("Invalid or duplicate scalar medium anchor.");
            int medium = aggregate.ScalarMediumIndex ?? (-1 - index);
            var resources = aggregate.Resources ?? [];
            var grants = aggregate.Slots ?? [];
            if (resources.Count == 0 && aggregate.Creators.Count == 0)
                throw Invalid("Empty aggregate medium.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var resource in resources)
            {
                RequireContract(resource.Contract);
                if (string.IsNullOrEmpty(resource.Name) || resource.Name.Length > 63 ||
                    !(char.IsAsciiLetter(resource.Name[0]) || resource.Name[0] == '_') ||
                    resource.Name.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '_')) ||
                    !names.Add(resource.Name) || resource.Initial.Fingerprint != resource.Contract.Fingerprint)
                    throw Invalid("Invalid aggregate resource.");
                resource.Contract.Validate(resource.Initial.Bytes);
                contentBytes += resource.Contract.ByteCount;
                if (contentBytes > PortableTemporalCoordinator.MaxAggregateLifetimeBytes)
                    throw Invalid("Aggregate initial content budget.");
            }
            var creators = new HashSet<(int Context, Guid Binder, string Contract)>();
            var receivers = new HashSet<(int Context, Guid Binder, string Contract)>();
            var domains = new HashSet<(int Context, Guid Binder, string Contract)>();
            void Bind(int context, Guid binder, PortableAggregateContract contract, PortableSharedRights rights)
            {
                RequireContract(contract);
                if ((uint)context >= (uint)contexts || binder == Guid.Empty || (rights & ~allowed) != 0 ||
                    binders.TryGetValue((context, binder), out int existing) && existing != medium)
                    throw Invalid("Invalid or conflicting aggregate authority.");
                binders[(context, binder)] = medium;
                domains.Add((context, binder, contract.Fingerprint));
            }
            void RequireLeaves(PortableAggregateContract contract, IReadOnlyList<PortableTypedAggregateLeafGrant>? policy)
            {
                var leaves = policy ?? [];
                if (leaves.Count > leafGrantsLeft) throw Invalid("Aggregate leaf grant budget.");
                leafGrantsLeft -= leaves.Count;
                var seen = new HashSet<int>();
                foreach (var leaf in leaves)
                    if ((uint)leaf.Leaf >= (uint)contract.CellCount || !seen.Add(leaf.Leaf) ||
                        leaf.Rights == 0 || (leaf.Rights & ~(PortableSharedRights.Read | PortableSharedRights.Write)) != 0)
                        throw Invalid("Invalid aggregate leaf grant.");
            }
            var resolutions = new HashSet<(int Context, Guid Binder, int Location)>();
            foreach (var g in grants)
            {
                if ((uint)g.Slot >= 1024 || (uint)g.Location >= (uint)resources.Count ||
                    !slots.Add((g.Context, g.Slot)) || !resolutions.Add((g.Context, g.Binder, g.Location)))
                    throw Invalid("Invalid or duplicate aggregate slot.");
                Bind(g.Context, g.Binder, resources[g.Location].Contract, g.Rights);
                RequireLeaves(resources[g.Location].Contract, g.Leaves);
            }
            foreach (var g in aggregate.Creators)
            {
                Bind(g.Context, g.Binder, g.Contract, g.Rights);
                RequireLeaves(g.Contract, g.Leaves);
                if (g.Limit is < 1 or > 1024 || !creators.Add((g.Context, g.Binder, g.Contract.Fingerprint)))
                    throw Invalid("Invalid aggregate creation quota or duplicate.");
            }
            foreach (var g in aggregate.Receivers)
            {
                Bind(g.Context, g.Binder, g.Contract, g.Rights);
                RequireLeaves(g.Contract, g.Leaves);
                if (!receivers.Add((g.Context, g.Binder, g.Contract.Fingerprint)))
                    throw Invalid("Duplicate aggregate resolution policy.");
            }
            foreach (var e in aggregate.Edges)
            {
                RequireContract(e.Contract);
                if (e.Component) _ = e.Contract.ArrayElementType;
                if (e.Source == e.Destination ||
                    !domains.Contains((e.Source, e.From, e.Contract.Fingerprint)) ||
                    !domains.Contains((e.Destination, e.To, e.Contract.Fingerprint)) ||
                    e.AllowCreated && !receivers.Contains((e.Destination, e.To, e.Contract.Fingerprint)) ||
                    !edges.Add((e.Source, e.Destination)))
                    throw Invalid("Invalid aggregate edge or destination resolution.");
            }
        }
    }

    internal static void RequireOperation(IReadOnlyList<PortableTypedAggregateMedium> media, int root,
        PortableTypedInstruction instruction, PortableEntityTypeEntry type)
    {
        if (type.Domains?.Domain is not EntityDomain.CommonMedium domain)
            throw Invalid("Aggregate operation requires admitted common medium.");
        string fingerprint = type.AggregateFingerprint!;
        foreach (var medium in media)
        {
            bool creator = medium.Creators.Any(g => g.Context == root && g.Binder == domain.Binder && g.Contract.Fingerprint == fingerprint);
            bool receiver = medium.Receivers.Any(g => g.Context == root && g.Binder == domain.Binder && g.Contract.Fingerprint == fingerprint);
            bool Static(PortableTypedAggregateSlot g) => g.Context == root && g.Binder == domain.Binder &&
                medium.Resources![g.Location].Contract.Fingerprint == fingerprint;
            bool admitted = instruction.Operation switch
            {
                Op.CreateDesignation => creator,
                Op.RetireDesignation => creator || receiver || (medium.Slots ?? []).Any(Static),
                Op.SharedDesignate => (medium.Slots ?? []).Any(g => g.Slot == instruction.Argument && Static(g)),
                Op.SendDesignation or Op.SendComponent => medium.Edges.Any(e => e.Component == (instruction.Operation == Op.SendComponent) && e.Source == root && e.Destination == instruction.Argument &&
                    e.From == domain.Binder && e.Contract.Fingerprint == fingerprint),
                Op.ReceiveDesignation or Op.ReceiveComponent => medium.Edges.Any(e => e.Component == (instruction.Operation == Op.ReceiveComponent) && e.Destination == root && e.Source == instruction.Argument &&
                    e.To == domain.Binder && e.Contract.Fingerprint == fingerprint),
                _ => false
            };
            if (admitted) return;
        }
        throw Invalid("Aggregate operation has no declared authority or relation.");
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
