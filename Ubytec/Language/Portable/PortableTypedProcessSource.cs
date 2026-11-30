using System.Text;
using System.Text.RegularExpressions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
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
    internal sealed record Relation(string Left, Direction Operator, string Right, PrimitiveType PayloadType,
        string? Domain = null, bool AllowCreated = false);
    internal sealed record Resource(string Medium, string Name, ulong Initial, PrimitiveType Primitive = PrimitiveType.UInt64);
    internal sealed record Grant(string Process, string Medium, string Resource, PortableSharedRights Rights);
    internal sealed record Creation(string Process, string Medium, int Limit, PortableSharedRights Rights, PrimitiveType Primitive = PrimitiveType.UInt64);
    internal sealed record Resolution(string Process, string Medium, PortableSharedRights Rights, PrimitiveType Primitive = PrimitiveType.UInt64);
    internal sealed record Topology(IReadOnlyList<Process> Processes, IReadOnlyList<Relation> Relations,
        IReadOnlyList<string>? Media = null, IReadOnlyList<Resource>? Resources = null, IReadOnlyList<Grant>? Grants = null,
        IReadOnlyList<Creation>? Creations = null, IReadOnlyList<Resolution>? Resolutions = null);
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
        var mediumNames = new List<string>();
        var mediumSet = new HashSet<string>(StringComparer.Ordinal);
        var resources = new List<Resource>();
        var resourceNames = new HashSet<(string Medium, string Resource)>();
        var sourceGrants = new List<Grant>();
        var creations = new List<Creation>();
        var resolutions = new List<Resolution>();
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
                var medium = Regex.Match(line, $@"^\s*medium\s+({Alias})\s*$");
                if (medium.Success)
                {
                    string name = medium.Groups[1].Value;
                    if (mediumNames.Count >= 128 || !mediumSet.Add(name))
                        throw new InvalidDataException("Duplicate or excessive declared media.");
                    mediumNames.Add(name);
                    continue;
                }
                var resource = Regex.Match(line,
                    $@"^\s*shared\s+({Alias})\.({Alias})\s*:\s*(t_[A-Za-z0-9_]+)\s*=\s*(.+?)\s*$");
                if (resource.Success)
                {
                    if (!mediumSet.Contains(resource.Groups[1].Value) || resources.Count >= 1024 ||
                        !resourceNames.Add((resource.Groups[1].Value, resource.Groups[2].Value)))
                        throw new InvalidDataException("Invalid or duplicate shared resource.");
                    var resourceType = ParsePrimitive(resource.Groups[3].Value);
                    string literal = resource.Groups[4].Value;
                    resources.Add(new(resource.Groups[1].Value, resource.Groups[2].Value,
                        ScalarLiterals.TypedSharedCell(literal, resourceType), resourceType));
                    continue;
                }
                var dynamicGrant = Regex.Match(line,
                    $@"^\s*grant\s+({Alias})\s+({Alias})\s+(create\s+([0-9]{{1,4}})|resolve)\s+(identity|read|write|readwrite|atomic|retire)(\+retire)?(?:\s*:\s*(t_[A-Za-z0-9_]+))?\s*$");
                if (dynamicGrant.Success)
                {
                    string processName = dynamicGrant.Groups[1].Value, mediumName = dynamicGrant.Groups[2].Value;
                    if (!mediumSet.Contains(mediumName)) throw new InvalidDataException("Unknown dynamic grant medium.");
                    var rights = ParseRights(dynamicGrant.Groups[5].Value, dynamicGrant.Groups[6].Success);
                    var grantType = dynamicGrant.Groups[7].Success ? ParsePrimitive(dynamicGrant.Groups[7].Value) : PrimitiveType.UInt64;
                    if (dynamicGrant.Groups[4].Success)
                    {
                        if (creations.Count >= 16384 || !int.TryParse(dynamicGrant.Groups[4].Value, out int limit) || limit is < 1 or > 1024)
                            throw new InvalidDataException("Invalid creation quota.");
                        creations.Add(new(processName, mediumName, limit, rights, grantType));
                    }
                    else
                    {
                        if (resolutions.Count >= 16384) throw new InvalidDataException("Dynamic resolution grant limit.");
                        resolutions.Add(new(processName, mediumName, rights, grantType));
                    }
                    continue;
                }
                var grant = Regex.Match(line,
                    $@"^\s*grant\s+({Alias})\s+({Alias})\.({Alias})\s+(identity|read|write|readwrite|atomic|retire)(\+retire)?\s*$");
                if (grant.Success)
                {
                    if (!mediumSet.Contains(grant.Groups[2].Value) || sourceGrants.Count >= 131072)
                        throw new InvalidDataException("Invalid shared grant.");
                    var rights = ParseRights(grant.Groups[4].Value, grant.Groups[5].Success);
                    sourceGrants.Add(new(grant.Groups[1].Value, grant.Groups[2].Value, grant.Groups[3].Value, rights));
                    continue;
                }
                var relation = Regex.Match(line,
                    $@"^\s*({Alias})\s*(<->|<-<|>->)\s*({Alias})\s*:\s*(t_[A-Za-z0-9_]+)(?:&\[({Name})\])?(?:\s+(dynamic))?\s*$");
                if (relation.Success)
                {
                    if (relations.Count >= 1024) throw new InvalidDataException("Process relation limit.");
                    string type = relation.Groups[4].Value;
                    if (!System.Enum.TryParse<PrimitiveType>(type[2..], true, out var primitive) ||
                        type != TypeName(primitive) ||
                        !PortableCallableTable.IsScalarSignatureType(primitive, 0, 1, false))
                        throw new InvalidDataException("Unsupported scalar process payload type.");
                    string? domain = relation.Groups[5].Success ? relation.Groups[5].Value : null;
                    
                    if (relation.Groups[6].Success && domain is null)
                        throw new InvalidDataException("Dynamic relation requires a designation domain.");
                    relations.Add(new(relation.Groups[1].Value, relation.Groups[2].Value switch
                    {
                        "<->" => Direction.Both, "<-<" => Direction.In, _ => Direction.Out
                    }, relation.Groups[3].Value, primitive, domain, relation.Groups[6].Success));
                    continue;
                }
                if (Regex.IsMatch(line, @"^\s*(process|medium|shared|grant|import|export)\b") ||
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
        void Edge(int from, int to, PrimitiveType type, string? domain, bool allowCreated)
        {
            if (domain is not null && !mediumSet.Contains(domain))
                throw new InvalidDataException("Designation relation requires its declared common medium.");
            Guid? binder = domain is null ? null : EntityDomain.SourceBinder(domain);
            if (from == to || edges.Count >= 1024 ||
                !edges.TryAdd((from, to), new(from, to, binder, binder, type, allowCreated)))
                throw new InvalidDataException("Self, duplicate or excessive process relation.");
        }
        foreach (var relation in relations)
        {
            int left = Slot(relation.Left), right = Slot(relation.Right);
            if (relation.Operator != Direction.In) Edge(left, right, relation.PayloadType, relation.Domain, relation.AllowCreated);
            if (relation.Operator != Direction.Out) Edge(right, left, relation.PayloadType, relation.Domain, relation.AllowCreated);
        }

        var media = new List<PortableTypedProcessMedium>();
        var domainNames = new Dictionary<Guid, string>();
        int slotBase = 0;
        foreach (string mediumName in mediumNames)
        {
            var members = resources.Where(r => r.Medium == mediumName).ToArray();
            var resourceIndex = members.Select((item, i) => (item.Name, i))
                .ToDictionary(x => x.Name, x => x.i, StringComparer.Ordinal);
            var binder = EntityDomain.SourceBinder(mediumName);
            if (!domainNames.TryAdd(binder, mediumName))
                throw new InvalidDataException("Nominal medium binder collision.");
            var grants = sourceGrants.Where(g => g.Medium == mediumName).Select(g =>
            {
                if (!resourceIndex.TryGetValue(g.Resource, out int location))
                    throw new InvalidDataException("Unknown shared resource: " + g.Resource);
                return new PortableTypedSharedGrant(Slot(g.Process), slotBase + location, location, g.Rights, binder);
            }).OrderBy(g => g.Context).ThenBy(g => g.Slot).ToArray();
            var creatorGrants = creations.Where(g => g.Medium == mediumName)
                .Select(g => new PortableTypedCreationGrant(Slot(g.Process), binder, g.Rights, g.Limit, g.Primitive)).ToArray();
            var resolutionGrants = resolutions.Where(g => g.Medium == mediumName)
                .Select(g => new PortableTypedDynamicResolutionGrant(Slot(g.Process), binder, g.Rights, g.Primitive)).ToArray();
            media.Add(new(mediumName, Array.AsReadOnly(members.Select(x =>
                new PortableTypedProcessResource(x.Name, x.Initial, x.Primitive)).ToArray()), Array.AsReadOnly(grants),
                Array.AsReadOnly(creatorGrants), Array.AsReadOnly(resolutionGrants)));
            slotBase += members.Length;
        }
        PortableTypedMediumAdmission.Verify(media.Select(m => m.Runtime()).ToArray(), processes.Count,
            edges.Values.ToArray());

        // Compiler-owned signatures use the existing function type checker.
        // They are not linkable imports in the resulting executable.
        var preamble = new StringBuilder();
        var intrinsics = new Dictionary<string, PortableTypedInstruction>(StringComparer.Ordinal);
        for (int i = 0; i < processes.Count; i++)
        {
            string alias = processes[i].Name;
            preamble.AppendLine($"export {processes[i].Function} as process_{alias}");
            void Declare(bool send, (PrimitiveType Type, Guid? Binder)[] types)
            {
                string prefix = (send ? "send_" : "receive_") + alias;
                foreach (var (type, binder) in types)
                {
                    bool designation = binder.HasValue;
                    string spelling = TypeName(type) + (designation ? $"&[{domainNames[binder!.Value]}]" : "");
                    string suffix = TypeName(type)[2..] + (designation ? "_designation_" + domainNames[binder!.Value] : "");
                    string name = types.Length == 1 ? prefix : prefix + "_" + suffix;
                    var instruction = designation
                        ? new PortableTypedInstruction(send ? Op.SendDesignation : Op.ReceiveDesignation, i,
                            LiteralType: new PortableEntityTypeEntry(type, TypeModifiers.None, 0)
                                .Designate(new EntityDomain.CommonMedium(binder!.Value)))
                        : new PortableTypedInstruction(send ? Op.Send : Op.Receive, i, PipeType: type);
                    if (name.Length > 63 || !intrinsics.TryAdd(name, instruction))
                        throw new InvalidDataException("Ambiguous generated process operation name.");
                    // Identity annotation is a typing signature, not a
                    // transferable read/write loan. The intrinsic call is
                    // erased before executable loan admission.
                    preamble.AppendLine(send
                        ? $"import {name} from pipe_intrinsic.send ({spelling}{(designation ? " identity" : "")}) -> t_void"
                        : $"import {name} from pipe_intrinsic.receive () -> {spelling}{(designation ? " returns ()" : "")}");
                }
            }
            Declare(true, edges.Values.Where(e => e.Destination == i)
                .Select(e => (e.PayloadType, e.SourceBinder)).Distinct().OrderBy(t => t.PayloadType).ThenBy(t => t.SourceBinder).ToArray());
            Declare(false, edges.Values.Where(e => e.Source == i)
                .Select(e => (e.PayloadType, e.DestinationBinder)).Distinct().OrderBy(t => t.PayloadType).ThenBy(t => t.DestinationBinder).ToArray());
        }
        foreach (var common in media)
        {
            var types = common.Resources.Select(r => r.Primitive)
                .Concat((common.Creations ?? []).Select(g => g.Primitive))
                .Concat((common.DynamicResolution ?? []).Select(g => g.Primitive)).Distinct().OrderBy(t => t);
            foreach (var primitive in types)
            {
                string suffix = common.Name + (primitive == PrimitiveType.UInt64 ? "" : "_" + TypeName(primitive)[2..]);
                string spelling = TypeName(primitive);
                string name = "retire_" + suffix;
                var type = new PortableEntityTypeEntry(primitive, TypeModifiers.None, 0)
                    .Designate(new EntityDomain.CommonMedium(EntityDomain.SourceBinder(common.Name)));
                if (name.Length > 63 || !intrinsics.TryAdd(name, new(Op.RetireDesignation, LiteralType: type)))
                    throw new InvalidDataException("Ambiguous retirement operation name.");
                preamble.AppendLine($"import {name} from medium_intrinsic.retire ({spelling}&[{common.Name}] identity) -> t_void");
                if ((common.Creations ?? []).Any(g => g.Primitive == primitive))
                {
                    string create = "create_" + suffix;
                    if (create.Length > 63 || !intrinsics.TryAdd(create, new(Op.CreateDesignation, LiteralType: type)))
                        throw new InvalidDataException("Ambiguous creation operation name.");
                    preamble.AppendLine($"import {create} from medium_intrinsic.create ({spelling}) -> {spelling}&[{common.Name}] returns ()");
                }
            }
        }
        int sharedSlot = 0;
        foreach (var common in media)
            for (int i = 0; i < common.Resources.Count; i++, sharedSlot++)
            {
                if (common.Resources[i].Primitive != PrimitiveType.UInt64) continue;
                string suffix = common.Name + "_" + common.Resources[i].Name;
                void DeclareShared(string prefix, Op op, string parameters, string result)
                {
                    string name = prefix + "_" + suffix;
                    if (name.Length > 63 || !intrinsics.TryAdd(name, new(op, sharedSlot)))
                        throw new InvalidDataException("Invalid or ambiguous shared operation name.");
                    preamble.AppendLine($"import {name} from medium_intrinsic.{prefix} ({parameters}) -> {result}");
                }
                DeclareShared("read", Op.SharedRead, "", "t_uint64");
                DeclareShared("write", Op.SharedWrite, "t_uint64", "t_void");
                DeclareShared("add", Op.SharedAdd, "t_uint64", "t_uint64");
                DeclareShared("cas", Op.SharedCompareExchange, "t_uint64, t_uint64", "t_bool");
             }
        var image = PortableTypedSourceContracts.CompileCore(preamble.ToString() + body.ToString(), null, intrinsics,
            media.Count == 0 ? null : new PortableSourceMediumEnvironment(media));
        var plan = PortableTypedBinary.DecodeModule(image);
        if (plan.Imports is { Count: > 0 }) throw new InvalidDataException("Unexpected unresolved process imports.");
        var exports = plan.Exports!.ToDictionary(e => e.Symbol, e => e.Function, StringComparer.Ordinal);
        var entries = processes.Select(p => exports["process_" + p.Name]).ToArray();
        var topology = new PortableTypedProcessTopology(
            Array.AsReadOnly(processes.Select((p, i) => new PortableTypedProcessEntry(p.Name, entries[i])).ToArray()),
            Array.AsReadOnly(edges.Values.OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray()), media.AsReadOnly());
        plan = plan with { Topology = topology };
        // Preserve the compiler's semantic AST, replace only the admitted
        // typed section. The topology is now part of the executable bytes.
        var module = PortableModuleFormat.Decode(image);
        byte[] ast = PortableBinaryCodec.Encode(new(module.MajorVersion, module.MinorVersion,
            [module.GetRequiredSection(PortableModuleSectionKind.SemanticAst)], null));
        byte[] binary = PortableTypedBinary.EncodeModule(ast, plan);
        return new(new(processes.AsReadOnly(), relations.AsReadOnly(), mediumNames.AsReadOnly(), resources.AsReadOnly(), sourceGrants.AsReadOnly(), creations.AsReadOnly(), resolutions.AsReadOnly()), plan, Array.AsReadOnly(entries),
            topology.Pipes, binary);
    }

    private static PortableSharedRights ParseRights(string spelling, bool retire)
    {
        var rights = spelling switch
        {
            "identity" => (PortableSharedRights)0,
            "read" => PortableSharedRights.Read,
            "write" => PortableSharedRights.Write,
            "readwrite" => PortableSharedRights.Read | PortableSharedRights.Write,
            "retire" => PortableSharedRights.Retire,
            "atomic" => PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic,
            _ => throw new InvalidDataException("Unknown shared rights.")
        };
        if (retire && (rights == 0 || rights == PortableSharedRights.Retire))
            throw new InvalidDataException("Redundant retirement grant.");
        return retire ? rights | PortableSharedRights.Retire : rights;
    }

    private static PrimitiveType ParsePrimitive(string spelling)
    {
        if (!spelling.StartsWith("t_", StringComparison.Ordinal) ||
            !System.Enum.TryParse<PrimitiveType>(spelling[2..], true, out var primitive) ||
            TypeName(primitive) != spelling || !PortableCallableTable.IsScalarSignatureType(primitive, 0, 1, false))
            throw new InvalidDataException("Unsupported common-medium scalar type.");
        return primitive;
    }

    private static string TypeName(PrimitiveType type) => "t_" + type.ToString().ToLowerInvariant();

    // Explicit host admission. The declarations do not create external
    // endpoints or confer access to any pre-existing session.
    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> Run(Batch batch,
        int fuel = 100_000, bool parallel = false) =>
        PortableTypedTemporal.RunProcessModule(batch.Image, fuel: fuel, parallel: parallel);
}
