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
    internal sealed record Relation(string Left, Direction Operator, string Right, PrimitiveType PayloadType);
    internal sealed record Topology(IReadOnlyList<Process> Processes, IReadOnlyList<Relation> Relations);
    internal sealed record Batch(Topology Source, PortableTypedBinaryPlan Plan,
        IReadOnlyList<int> Entries, IReadOnlyList<PortableTypedPipeGrant> Pipes, byte[] Image);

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
                    $@"^\s*({Alias})\s*(<->|<-<|>->)\s*({Alias})\s*:\s*(t_[A-Za-z0-9_]+)\s*$");
                if (relation.Success)
                {
                    if (relations.Count >= 1024) throw new InvalidDataException("Process relation limit.");
                    string type = relation.Groups[4].Value;
                    if (!Enum.TryParse<PrimitiveType>(type[2..], true, out var primitive) ||
                        type != TypeName(primitive) ||
                        !PortableCallableTable.IsScalarSignatureType(primitive, 0, 1, false))
                        throw new InvalidDataException("Unsupported scalar process payload type.");
                    relations.Add(new(relation.Groups[1].Value, relation.Groups[2].Value switch
                    {
                        "<->" => Direction.Both, "<-<" => Direction.In, _ => Direction.Out
                    }, relation.Groups[3].Value, primitive));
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
        var edges = new Dictionary<(int Source, int Destination), PortableTypedPipeGrant>();
        void Edge(int from, int to, PrimitiveType type)
        {
            if (from == to || edges.Count >= 1024 ||
                !edges.TryAdd((from, to), new(from, to, PayloadType: type)))
                throw new InvalidDataException("Self, duplicate or excessive process relation.");
        }
        foreach (var relation in relations)
        {
            int left = Slot(relation.Left), right = Slot(relation.Right);
            if (relation.Operator != Direction.In) Edge(left, right, relation.PayloadType);
            if (relation.Operator != Direction.Out) Edge(right, left, relation.PayloadType);
        }

        // Compiler-owned signatures use the existing function type checker.
        // They are not linkable imports in the resulting executable.
        var preamble = new StringBuilder();
        var intrinsics = new Dictionary<string, PortableTypedInstruction>(StringComparer.Ordinal);
        for (int i = 0; i < processes.Count; i++)
        {
            string alias = processes[i].Name;
            preamble.AppendLine($"export {processes[i].Function} as process_{alias}");
            void Declare(bool send, PrimitiveType[] types)
            {
                string prefix = (send ? "send_" : "receive_") + alias;
                foreach (var type in types)
                {
                    // A homogeneous endpoint has the short spelling. A
                    // heterogeneous endpoint uses explicit type suffixes.
                    string name = types.Length == 1 ? prefix : prefix + "_" + TypeName(type)[2..];
                    if (!intrinsics.TryAdd(name, new(send ? Op.Send : Op.Receive, i, PipeType: type)))
                        throw new InvalidDataException("Ambiguous generated process operation name.");
                    preamble.AppendLine(send
                        ? $"import {name} from pipe_intrinsic.send ({TypeName(type)}) -> t_void"
                        : $"import {name} from pipe_intrinsic.receive () -> {TypeName(type)}");
                }
            }
            Declare(true, edges.Values.Where(e => e.Destination == i).Select(e => e.PayloadType).Distinct().OrderBy(t => t).ToArray());
            Declare(false, edges.Values.Where(e => e.Source == i).Select(e => e.PayloadType).Distinct().OrderBy(t => t).ToArray());
        }
        var image = PortableTypedSourceContracts.CompileCore(preamble.ToString() + body.ToString(), null, intrinsics);
        var plan = PortableTypedBinary.DecodeModule(image);
        if (plan.Imports is { Count: > 0 }) throw new InvalidDataException("Unexpected unresolved process imports.");
        var exports = plan.Exports!.ToDictionary(e => e.Symbol, e => e.Function, StringComparer.Ordinal);
        var entries = processes.Select(p => exports["process_" + p.Name]).ToArray();
        var topology = new PortableTypedProcessTopology(
            Array.AsReadOnly(processes.Select((p, i) => new PortableTypedProcessEntry(p.Name, entries[i])).ToArray()),
            Array.AsReadOnly(edges.Values.OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray()));
        plan = plan with { Topology = topology };
        // Preserve the compiler's semantic AST, replace only the admitted
        // typed section. The topology is now part of the executable bytes.
        var module = PortableModuleFormat.Decode(image);
        byte[] ast = PortableBinaryCodec.Encode(new(module.MajorVersion, module.MinorVersion,
            [module.GetRequiredSection(PortableModuleSectionKind.SemanticAst)], null));
        byte[] binary = PortableTypedBinary.EncodeModule(ast, plan);
        return new(new(processes.AsReadOnly(), relations.AsReadOnly()), plan, Array.AsReadOnly(entries),
            topology.Pipes, binary);
    }

    private static string TypeName(PrimitiveType type) => "t_" + type.ToString().ToLowerInvariant();

    // Explicit host admission. The declarations do not create external
    // endpoints or confer access to any pre-existing session.
    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> Run(Batch batch,
        int fuel = 100_000, bool parallel = false) =>
        PortableTypedTemporal.RunProcessModule(batch.Image, fuel: fuel, parallel: parallel);
}
