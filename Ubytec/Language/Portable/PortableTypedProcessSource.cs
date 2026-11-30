using System.Text;
using System.Text.RegularExpressions;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

/// <summary>Source-level topology, not a scalar expression or an authority
/// grant. Process aliases name batch instances, not callable functions.
/// The host explicitly selects this closed-batch execution profile.</summary>
internal static class PortableTypedProcessSource
{
    internal enum Direction { Both, In, Out }
    internal sealed record Process(string Name, string Function);
    internal sealed record Relation(string Left, Direction Operator, string Right);
    internal sealed record Topology(IReadOnlyList<Process> Processes, IReadOnlyList<Relation> Relations);
    internal sealed record Batch(Topology Source, PortableTypedBinaryPlan Plan,
        IReadOnlyList<int> Entries, IReadOnlyList<PortableTypedPipeGrant> Pipes);

    private const string Name = @"[A-Za-z_][A-Za-z0-9_]{0,62}";
    // Process aliases must also fit the generated source signature names.
    private const string Alias = @"[A-Za-z_][A-Za-z0-9_]{0,47}";

    internal static Batch Compile(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var processes = new List<Process>();
        var relations = new List<Relation>();
        var body = new StringBuilder();
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool moduleSeen = false;
        foreach (string line in source.ReplaceLineEndings("\n").Split('\n'))
        {
            if (Regex.IsMatch(line, @"^\s*(?:global\s+)?module\b")) moduleSeen = true;
            if (!moduleSeen)
            {
                var process = Regex.Match(line, $@"^\s*process\s+({Alias})\s*=\s*({Name})\s*$");
                if (process.Success)
                {
                    if (processes.Count >= 128 || !names.Add(process.Groups[1].Value))
                        throw new InvalidDataException("Duplicate or excessive process aliases.");
                    processes.Add(new(process.Groups[1].Value, process.Groups[2].Value));
                    continue;
                }
                var relation = Regex.Match(line,
                    $@"^\s*({Alias})\s*(<->|<-<|>->)\s*({Alias})\s*:\s*t_uint64\s*$");
                if (relation.Success)
                {
                    if (relations.Count >= 1024) throw new InvalidDataException("Process relation limit.");
                    relations.Add(new(relation.Groups[1].Value, relation.Groups[2].Value switch
                    {
                        "<->" => Direction.Both, "<-<" => Direction.In, _ => Direction.Out
                    }, relation.Groups[3].Value));
                    continue;
                }
                if (Regex.IsMatch(line, @"^\s*(process|import|export)\b") ||
                    line.Contains("<->") || line.Contains("<-<") || line.Contains(">->"))
                    throw new InvalidDataException("Invalid or unsupported typed process contract.");
            }
            body.AppendLine(line);
        }
        if (!moduleSeen || processes.Count == 0)
            throw new InvalidDataException("A typed process batch needs process declarations and a module.");
        // Declaration order defines batch-local slots and deterministic
        // scheduling order. Aliases may instantiate the same function.
        var index = processes.Select((p, i) => (p.Name, i)).ToDictionary(x => x.Name, x => x.i,
            StringComparer.Ordinal);
        int Slot(string name) => index.TryGetValue(name, out int i) ? i :
            throw new InvalidDataException("Unknown process endpoint: " + name);
        var edges = new HashSet<PortableTypedPipeGrant>();
        void Edge(int from, int to)
        {
            if (from == to || edges.Count >= 1024 || !edges.Add(new(from, to)))
                throw new InvalidDataException("Self, duplicate or excessive process relation.");
        }
        foreach (var relation in relations)
        {
            int left = Slot(relation.Left), right = Slot(relation.Right);
            if (relation.Operator != Direction.In) Edge(left, right);
            if (relation.Operator != Direction.Out) Edge(right, left);
        }

        // Compiler-owned signatures use the existing function type checker.
        // They are not linkable imports in the resulting executable.
        var preamble = new StringBuilder();
        var intrinsics = new Dictionary<string, PortableTypedInstruction>(StringComparer.Ordinal);
        for (int i = 0; i < processes.Count; i++)
        {
            string alias = processes[i].Name;
            preamble.AppendLine($"export {processes[i].Function} as process_{alias}");
            if (edges.Any(e => e.Destination == i))
            {
                preamble.AppendLine($"import send_{alias} from pipe_intrinsic.send (t_uint64) -> t_void");
                intrinsics.Add("send_" + alias, new(Op.Send, i));
            }
            if (edges.Any(e => e.Source == i))
            {
                preamble.AppendLine($"import receive_{alias} from pipe_intrinsic.receive () -> t_uint64");
                intrinsics.Add("receive_" + alias, new(Op.Receive, i));
            }
        }
        var image = PortableTypedSourceContracts.CompileCore(preamble.ToString() + body.ToString(), null, intrinsics);
        var plan = PortableTypedBinary.DecodeModule(image);
        if (plan.Imports is { Count: > 0 }) throw new InvalidDataException("Unexpected unresolved process imports.");
        var exports = plan.Exports!.ToDictionary(e => e.Symbol, e => e.Function, StringComparer.Ordinal);
        var entries = processes.Select(p => exports["process_" + p.Name]).ToArray();
        foreach (int entry in entries)
            if (plan.Functions[entry].ArgumentCount != 0 || plan.Functions[entry].Result.IsDesignation)
                throw new InvalidDataException("Process root requires zero arguments and scalar or void result.");
        // Verify that each root's transitive call graph uses only the
        // directional edges declared for that process instance. A helper
        // may be reused, but cannot smuggle another process's pipe access.
        for (int root = 0; root < entries.Length; root++)
        {
            var visited = new HashSet<int>();
            var pending = new Stack<int>();
            pending.Push(entries[root]);
            while (pending.TryPop(out int function))
            {
                if (!visited.Add(function)) continue;
                foreach (var ins in plan.Functions[function].Code)
                    switch (ins.Operation)
                    {
                        case Op.Call: pending.Push(ins.Argument); break;
                        case Op.Send:
                            if (!edges.Contains(new(root, ins.Argument)))
                                throw new InvalidDataException("Process has no declared outgoing relation.");
                            break;
                        case Op.Receive:
                            if (!edges.Contains(new(ins.Argument, root)))
                                throw new InvalidDataException("Process has no declared incoming relation.");
                            break;
                    }
            }
        }
        return new(new(processes.AsReadOnly(), relations.AsReadOnly()), plan, Array.AsReadOnly(entries),
            Array.AsReadOnly(edges.OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray()));
    }

    // Explicit host admission. The declarations do not create external
    // endpoints or confer access to any pre-existing session.
    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> Run(Batch batch,
        int fuel = 100_000, bool parallel = false) =>
        PortableTypedTemporal.Run(batch.Plan.Functions, batch.Entries, fuel: fuel,
            parallel: parallel, pipes: batch.Pipes);
}
