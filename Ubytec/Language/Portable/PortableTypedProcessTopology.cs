using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

internal sealed record PortableTypedProcessEntry(string Name, int Function);
internal sealed record PortableTypedProcessResource(string Name, ulong Initial);
internal sealed record PortableTypedProcessMedium(string Name, IReadOnlyList<PortableTypedProcessResource> Resources,
    IReadOnlyList<PortableTypedSharedGrant> Grants)
{
    internal PortableTypedCommonMedium Runtime() =>
        new(Array.AsReadOnly(Resources.Select(r => r.Initial).ToArray()), Grants);
}

/// <summary>Closed public scalar process topology, part of executable
/// admission rather than a detached host-supplied list of grants. Order
/// of the process table determines batch-local slots. Edges are directed.
/// Explicit host execution admits only fresh contexts of this batch.</summary>
internal sealed record PortableTypedProcessTopology(IReadOnlyList<PortableTypedProcessEntry> Processes,
    IReadOnlyList<PortableTypedPipeGrant> Pipes, PortableTypedProcessMedium? Medium = null)
{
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
            if (f.ArgumentCount != 0 || f.Result.IsDesignation)
                throw new InvalidDataException("Process root requires zero arguments and scalar or void result.");
        }
        var slots = new Dictionary<(int Context, int Slot), PortableTypedSharedGrant>();
        var bindings = new HashSet<(int Context, Guid Binder)>();
        if (topology.Medium is { } medium)
        {
            if (!ValidName(medium.Name) || medium.Resources.Count is < 1 or > 1024 ||
                medium.Resources.Any(r => !ValidName(r.Name)) ||
                medium.Resources.Select(r => r.Name).Distinct(StringComparer.Ordinal).Count() != medium.Resources.Count ||
                medium.Grants.Count > 131072)
                throw new InvalidDataException("Invalid process common medium.");
            var locations = new HashSet<(int Context, int Location)>();
            const PortableSharedRights rights = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic;
            foreach (var grant in medium.Grants)
            {
                if ((uint)grant.Context >= (uint)topology.Processes.Count || (uint)grant.Slot >= 1024 ||
                    (uint)grant.Location >= (uint)medium.Resources.Count || (grant.Rights & ~rights) != 0 ||
                    grant.DomainBinder == Guid.Empty || grant.Rights == 0 && grant.DomainBinder is null ||
                    !slots.TryAdd((grant.Context, grant.Slot), grant) || !locations.Add((grant.Context, grant.Location)))
                    throw new InvalidDataException("Invalid or duplicate process medium grant.");
                if (grant.DomainBinder is Guid binder) bindings.Add((grant.Context, binder));
            }
        }
        var edges = new Dictionary<(int Source, int Destination), PortableTypedPipeGrant>();
        foreach (var edge in topology.Pipes)
            if ((uint)edge.Source >= (uint)topology.Processes.Count ||
                (uint)edge.Destination >= (uint)topology.Processes.Count ||
                edge.Source == edge.Destination ||
                edge.SourceBinder.HasValue != edge.DestinationBinder.HasValue ||
                edge.SourceBinder == Guid.Empty || edge.DestinationBinder == Guid.Empty ||
                edge.SourceBinder is Guid from && (edge.PayloadType != PrimitiveType.UInt64 ||
                    !bindings.Contains((edge.Source, from)) ||
                    !bindings.Contains((edge.Destination, edge.DestinationBinder!.Value))) ||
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
                            if (!slots.TryGetValue((root, ins.Argument), out var grant) || (grant.Rights & required) != required)
                                throw new InvalidDataException("Process has no declared shared resource authority.");
                            break;
                        }
                        case Op.SharedDesignate:
                            if (!slots.TryGetValue((root, ins.Argument), out var designation) ||
                                ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium domain ||
                                designation.DomainBinder != domain.Binder)
                                throw new InvalidDataException("Process has no declared medium resolution.");
                            break;
                        case Op.SendDesignation:
                            if (!edges.TryGetValue((root, ins.Argument), out var outgoingDesignation) ||
                                ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium source ||
                                outgoingDesignation.SourceBinder != source.Binder)
                                throw new InvalidDataException("Process has no declared outgoing designation relation.");
                            break;
                        case Op.ReceiveDesignation:
                            if (!edges.TryGetValue((ins.Argument, root), out var incomingDesignation) ||
                                ins.LiteralType!.Domains!.Domain is not EntityDomain.CommonMedium destination ||
                                incomingDesignation.DestinationBinder != destination.Binder)
                                throw new InvalidDataException("Process has no declared incoming designation relation.");
                            break;
                    }
            }
        }
    }
}
