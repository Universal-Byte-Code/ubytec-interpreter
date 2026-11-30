using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

internal sealed record PortableTypedAggregateValueEdge(int Source, int Destination, PortableAggregateContract Contract);
internal sealed record PortableTypedProcessEntry(string Name, int Function);
internal sealed record PortableTypedProcessResource(string Name, ulong Initial, PrimitiveType Primitive = PrimitiveType.UInt64);
internal sealed record PortableTypedProcessMedium(string Name, IReadOnlyList<PortableTypedProcessResource> Resources,
    IReadOnlyList<PortableTypedSharedGrant> Grants, IReadOnlyList<PortableTypedCreationGrant>? Creations = null,
    IReadOnlyList<PortableTypedDynamicResolutionGrant>? DynamicResolution = null)
{
    internal PortableTypedCommonMedium Runtime() =>
        new(Array.AsReadOnly(Resources.Select(r => r.Initial).ToArray()), Grants, Creations, DynamicResolution,
            Array.AsReadOnly(Resources.Select(r => r.Primitive).ToArray()));
}

/// <summary>Closed public scalar process topology, part of executable
/// admission rather than a detached host-supplied list of grants. Order
/// of the process table determines batch-local slots. Edges are directed.
/// Explicit host execution admits only fresh contexts of this batch.</summary>
internal sealed record PortableTypedProcessTopology(IReadOnlyList<PortableTypedProcessEntry> Processes,
    IReadOnlyList<PortableTypedPipeGrant> Pipes, IReadOnlyList<PortableTypedProcessMedium>? Media = null,
    PortableTypedAggregateMedium? AggregateMedium = null, IReadOnlyList<PortableTypedAggregateMedium>? AggregateMedia = null,
    IReadOnlyList<PortableTypedAggregateValueEdge>? AggregateValuePipes = null)
{
    internal IReadOnlyList<PortableTypedAggregateMedium> AllAggregateMedia() =>
        AggregateMedium is not null && AggregateMedia is not null ? throw new InvalidDataException("Ambiguous aggregate topology.") :
        AggregateMedia ?? (AggregateMedium is null ? [] : new[] { AggregateMedium });

    internal static void VerifyValuePipes(IReadOnlyList<PortableTypedFunction> functions, IReadOnlyList<int> roots,
        IReadOnlyList<PortableTypedPipeGrant> scalar, IReadOnlyList<PortableTypedAggregateMedium> media,
        IReadOnlyList<PortableTypedAggregateValueEdge> values)
    {
        if (values.Count == 0 && !functions.Any(f => f.Code.Any(i =>
            i.Operation is Op.SendAggregateValue or Op.ReceiveAggregateValue))) return;
        var occupied = scalar.Select(e => (e.Source, e.Destination))
            .Concat(media.SelectMany(m => m.Edges).Select(e => (e.Source, e.Destination))).ToHashSet();
        if (occupied.Count + values.Count > 1024) throw new InvalidDataException("Aggregate value relation extent.");
        var contracts = functions.SelectMany(f => f.Code).Where(i => i.AggregateContract is not null)
            .Select(i => i.AggregateContract!.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var admitted = new Dictionary<(int, int), string>();
        foreach (var edge in values)
            if ((uint)edge.Source >= (uint)roots.Count || (uint)edge.Destination >= (uint)roots.Count ||
                edge.Source == edge.Destination || !occupied.Add((edge.Source, edge.Destination)) ||
                !contracts.Contains(edge.Contract.Fingerprint) ||
                PortableAggregateContract.DecodeStructural(edge.Contract.EncodeDescriptor()).Fingerprint != edge.Contract.Fingerprint ||
                !admitted.TryAdd((edge.Source, edge.Destination), edge.Contract.Fingerprint))
                throw new InvalidDataException("Invalid aggregate value relation.");
        long budget = 128L * PortableTypedFlow.MaxInstructions * 2;
        for (int root = 0; root < roots.Count; root++)
        {
            var seen = new HashSet<int>();
            var pending = new Stack<int>(); pending.Push(roots[root]);
            while (pending.TryPop(out int index))
            {
                if (!seen.Add(index)) continue;
                if ((uint)index >= (uint)functions.Count) throw new InvalidDataException("Invalid aggregate value call target.");
                var code = functions[index].Code;
                budget -= 1L + code.Count;
                if (budget < 0) throw new InvalidDataException("Aggregate value relation evidence limit.");
                foreach (var ins in code)
                {
                    if (ins.Operation == Op.Call) pending.Push(ins.Argument);
                    if (ins.Operation is not (Op.SendAggregateValue or Op.ReceiveAggregateValue)) continue;
                    var pair = ins.Operation == Op.SendAggregateValue ? (root, ins.Argument) : (ins.Argument, root);
                    if (!admitted.TryGetValue(pair, out var fingerprint) || fingerprint != ins.LiteralType!.AggregateFingerprint)
                        throw new InvalidDataException("Process has no exact aggregate value relation.");
                }
            }
        }
    }

    private static bool ValidName(string name) => !string.IsNullOrEmpty(name) && name.Length <= 63 &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');
    internal static void Verify(PortableTypedBinaryPlan plan)
    {
        if (plan.Topology is not { } topology) return;
        if (plan.Entry != PortableTypedBinary.NoEntry || plan.Imports is { Count: > 0 } ||
            topology.Processes.Count is < 1 or > 128 || topology.Pipes.Count > 1024)
            throw new InvalidDataException("Invalid closed process batch extent.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var process in topology.Processes)
        {
            if (string.IsNullOrEmpty(process.Name) || process.Name.Length > 63 ||
                !(char.IsAsciiLetter(process.Name[0]) || process.Name[0] == '_') ||
                process.Name.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '_')) ||
                !names.Add(process.Name) || (uint)process.Function >= (uint)plan.Functions.Count)
                throw new InvalidDataException("Invalid or duplicate process root.");
            var f = plan.Functions[process.Function];
            if (f.ArgumentCount != 0 || f.Result.IsDesignation || f.Result.IsAggregate)
                throw new InvalidDataException("Process root requires zero arguments and scalar or void result.");
        }
        var media = topology.Media ?? [];
        if (media.Count > 128 || media.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != media.Count ||
            media.Any(m => !ValidName(m.Name) || m.Resources.Any(r => !ValidName(r.Name)) ||
                m.Resources.Select(r => r.Name).Distinct(StringComparer.Ordinal).Count() != m.Resources.Count))
            throw new InvalidDataException("Invalid named process media.");
        PortableTypedMediumAdmission.Verify(media.Select(m => m.Runtime()).ToArray(),
            topology.Processes.Count, topology.Pipes);
        PortableAggregateTopologyAdmission.Verify(plan.Functions, media.Select(m => m.Runtime()).ToArray(),
            topology.Processes.Count, topology.Pipes, topology.AllAggregateMedia());
        VerifyValuePipes(plan.Functions, topology.Processes.Select(p => p.Function).ToArray(),
            topology.Pipes, topology.AllAggregateMedia(), topology.AggregateValuePipes ?? []);
        var slots = media.SelectMany(m => m.Grants).ToDictionary(g => (g.Context, g.Slot));
        var slotTypes = media.SelectMany(m => m.Grants.Select(g => (g.Context, g.Slot, m.Resources[g.Location].Primitive)))
            .ToDictionary(g => (g.Context, g.Slot), g => g.Primitive);
        var creators = media.SelectMany(m => m.Creations ?? []).ToDictionary(g => (g.Context, g.Binder, g.Primitive));
        var domains = slots.Values.Where(g => g.DomainBinder.HasValue)
            .Select(g => (g.Context, g.DomainBinder!.Value, slotTypes[(g.Context, g.Slot)]))
            .Concat(creators.Keys).Concat(media.SelectMany(m => m.DynamicResolution ?? []).Select(g => (g.Context, g.Binder, g.Primitive))).ToHashSet();
        var edges = new Dictionary<(int Source, int Destination), PortableTypedPipeGrant>();
        foreach (var edge in topology.Pipes)
            if ((uint)edge.Source >= (uint)topology.Processes.Count ||
                (uint)edge.Destination >= (uint)topology.Processes.Count ||
                edge.Source == edge.Destination ||
                edge.SourceBinder.HasValue != edge.DestinationBinder.HasValue ||
                edge.SourceBinder == Guid.Empty || edge.DestinationBinder == Guid.Empty ||
                
                !PortableCallableTable.IsScalarSignatureType(edge.PayloadType, 0, 1, false) ||
                !edges.TryAdd((edge.Source, edge.Destination), edge))
                throw new InvalidDataException("Invalid or duplicate scalar process relation.");

        // Recheck the transitive call graph from EVERY process root. A
        // binary cannot claim a different topology to gain access. Bound
        // work even for adversarial repeated roots and recursion.
        long budget = 128L * PortableTypedFlow.MaxInstructions * 2;
        for (int root = 0; root < topology.Processes.Count; root++)
        {
            var visited = new HashSet<int>();
            var pending = new Stack<int>();
            pending.Push(topology.Processes[root].Function);
            while (pending.TryPop(out int function))
            {
                if (!visited.Add(function)) continue;
                if ((uint)function >= (uint)plan.Functions.Count)
                    throw new InvalidDataException("Invalid process call target.");
                var code = plan.Functions[function].Code;
                budget -= 1L + code.Count;
                if (budget < 0) throw new InvalidDataException("Process relation evidence limit.");
                foreach (var ins in code)
                {
                    
                    if (ins.LiteralType is { IsAggregate: true, HasCommonDomains: true } aggregate)
                    {
                        PortableAggregateTopologyAdmission.RequireOperation(topology.AllAggregateMedia(), root, ins, aggregate);
                        continue;
                    }
                    switch (ins.Operation)
                    {
                        case Op.Call: pending.Push(ins.Argument); break;
                        case Op.Send:
                            if (!edges.TryGetValue((root, ins.Argument), out var outgoing) || outgoing.SourceBinder is not null || outgoing.PayloadType != ins.PipeType)
                                throw new InvalidDataException("Process has no declared outgoing relation.");
                            break;
                        case Op.Receive: case Op.TryReceive:
                            if (!edges.TryGetValue((ins.Argument, root), out var incoming) || incoming.DestinationBinder is not null || incoming.PayloadType != ins.PipeType)
                                throw new InvalidDataException("Process has no declared incoming relation.");
                            break;
                        case Op.SharedRead: case Op.SharedWrite: case Op.SharedAdd: case Op.SharedCompareExchange:
                        {
                            var required = ins.Operation switch
                            {
                                Op.SharedRead => PortableSharedRights.Read,
                                Op.SharedWrite => PortableSharedRights.Write,
                                _ => PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic
                            };
                            if (!slots.TryGetValue((root, ins.Argument), out var grant) || (grant.Rights & required) != required || slotTypes[(root, ins.Argument)] != PrimitiveType.UInt64)
                                throw new InvalidDataException("Process has no declared shared resource authority.");
                            break;
                        }
                        case Op.CreateDesignation:
                            if (ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium createdDomain ||
                                !creators.ContainsKey((root, createdDomain.Binder, ins.LiteralType.Primitive)))
                                throw new InvalidDataException("Process has no declared creation authority.");
                            break;
                        case Op.RetireDesignation:
                            // Identity-specific authority is checked on the actual
                            // operand at commit, not inferred from its type.
                            if (ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium retiredDomain ||
                                !domains.Contains((root, retiredDomain.Binder, ins.LiteralType.Primitive)))
                                throw new InvalidDataException("Process has no declared retirement domain.");
                            break;
                        case Op.SharedDesignate:
                            if (!slots.TryGetValue((root, ins.Argument), out var designation) ||
                                ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium domain ||
                                designation.DomainBinder != domain.Binder || slotTypes[(root, ins.Argument)] != ins.LiteralType.Primitive)
                                throw new InvalidDataException("Process has no declared medium resolution.");
                            break;
                        case Op.SendDesignation:
                            if (!edges.TryGetValue((root, ins.Argument), out var outgoingDesignation) ||
                                ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium source ||
                                outgoingDesignation.SourceBinder != source.Binder || outgoingDesignation.PayloadType != ins.LiteralType.Primitive)
                                throw new InvalidDataException("Process has no declared outgoing designation relation.");
                            break;
                        case Op.ReceiveDesignation:
                            if (!edges.TryGetValue((ins.Argument, root), out var incomingDesignation) ||
                                ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium destination ||
                                incomingDesignation.DestinationBinder != destination.Binder || incomingDesignation.PayloadType != ins.LiteralType.Primitive)
                                throw new InvalidDataException("Process has no declared incoming designation relation.");
                            break;
                    }
                }
            }
        }
    }
}
