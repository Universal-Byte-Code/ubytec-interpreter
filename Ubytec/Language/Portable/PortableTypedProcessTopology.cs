using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

internal sealed record PortableTypedProcessEntry(string Name, int Function);

/// <summary>Closed public scalar process topology, part of executable
/// admission rather than a detached host-supplied list of grants. Order
/// of the process table determines batch-local slots. Edges are directed.
/// Explicit host execution admits only fresh contexts of this batch.</summary>
internal sealed record PortableTypedProcessTopology(IReadOnlyList<PortableTypedProcessEntry> Processes,
    IReadOnlyList<PortableTypedPipeGrant> Pipes)
{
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
        var edges = new Dictionary<(int Source, int Destination), PortableTypedPipeGrant>();
        foreach (var edge in topology.Pipes)
            if ((uint)edge.Source >= (uint)topology.Processes.Count ||
                (uint)edge.Destination >= (uint)topology.Processes.Count ||
                edge.Source == edge.Destination || edge.SourceBinder is not null ||
                edge.DestinationBinder is not null ||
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
                            if (!edges.TryGetValue((root, ins.Argument), out var outgoing) || outgoing.PayloadType != ins.PipeType)
                                throw new InvalidDataException("Process has no declared outgoing relation.");
                            break;
                        case Op.Receive: case Op.TryReceive:
                            if (!edges.TryGetValue((ins.Argument, root), out var incoming) || incoming.PayloadType != ins.PipeType)
                                throw new InvalidDataException("Process has no declared incoming relation.");
                            break;
                        case Op.SharedRead: case Op.SharedWrite: case Op.SharedAdd: case Op.SharedCompareExchange:
                        case Op.SharedDesignate: case Op.SendDesignation: case Op.ReceiveDesignation:
                            throw new InvalidDataException("Process topology does not declare a common medium.");
                    }
            }
        }
    }
}
