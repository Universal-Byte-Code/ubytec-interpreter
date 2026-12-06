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
        string? Domain = null, bool AllowCreated = false, int Extent = 0, bool Component = false);
    internal sealed record Resource(string Medium, string Name, ulong Initial, PrimitiveType Primitive = PrimitiveType.UInt64, PortableAggregateValue? Aggregate = null, int Extent = 0);
    internal sealed record Grant(string Process, string Medium, string Resource, PortableSharedRights Rights, int? Leaf = null);
    internal sealed record Creation(string Process, string Medium, int Limit, PortableSharedRights Rights, PrimitiveType Primitive = PrimitiveType.UInt64, int Extent = 0, IReadOnlyList<PortableTypedAggregateLeafGrant>? Leaves = null);
    internal sealed record Resolution(string Process, string Medium, PortableSharedRights Rights, PrimitiveType Primitive = PrimitiveType.UInt64, int Extent = 0, IReadOnlyList<PortableTypedAggregateLeafGrant>? Leaves = null);
    internal sealed record Topology(IReadOnlyList<Process> Processes, IReadOnlyList<Relation> Relations,
        IReadOnlyList<string>? Media = null, IReadOnlyList<Resource>? Resources = null, IReadOnlyList<Grant>? Grants = null,
        IReadOnlyList<Creation>? Creations = null, IReadOnlyList<Resolution>? Resolutions = null);
    internal sealed record Batch(Topology Source, PortableTypedBinaryPlan Plan,
        IReadOnlyList<int> Entries, IReadOnlyList<PortableTypedPipeGrant> Pipes, byte[] Image);

    private const string Name = @"[A-Za-z_][A-Za-z0-9_]{0,62}";
    // Process aliases must also fit the generated source signature names.
    private const string Alias = @"[A-Za-z_][A-Za-z0-9_]{0,47}";
    private const string Payload = @"(?:t_[A-Za-z0-9_]+|\[t_[A-Za-z0-9_]+:[1-9][0-9]{0,3}\])";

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
                    $@"^\s*shared\s+({Alias})\.({Alias})\s*:\s*({Payload})\s*=\s*(.+?)\s*$");
                if (resource.Success)
                {
                    if (!mediumSet.Contains(resource.Groups[1].Value) || resources.Count >= 1024 ||
                        !resourceNames.Add((resource.Groups[1].Value, resource.Groups[2].Value)))
                        throw new InvalidDataException("Invalid or duplicate shared resource.");
                    var (resourceType, extent) = ParsePayload(resource.Groups[3].Value);
                    string literal = resource.Groups[4].Value;
                    if (extent == 0)
                        resources.Add(new(resource.Groups[1].Value, resource.Groups[2].Value,
                            ScalarLiterals.TypedSharedCell(literal, resourceType), resourceType));
                    else
                    {
                        if (!literal.StartsWith("pack(", StringComparison.Ordinal) || !literal.EndsWith(')'))
                            throw new InvalidDataException("Aggregate resource requires a constant pack initializer.");
                        var values = literal[5..^1].Split(',', StringSplitOptions.TrimEntries);
                        if (values.Length != extent) throw new InvalidDataException("Aggregate resource extent mismatch.");
                        var contract = Contract(resourceType, extent);
                        resources.Add(new(resource.Groups[1].Value, resource.Groups[2].Value, 0, resourceType,
                            new PortableAggregateValue(contract, values.Select(v => new RuntimeCellValue(resourceType,
                                unchecked((long)ScalarLiterals.TypedSharedCell(v, resourceType)))).ToArray()), extent));
                    }
                    continue;
                }
                var dynamicGrant = Regex.Match(line,
                    $@"^\s*grant\s+({Alias})\s+({Alias})\s+(create\s+([0-9]{{1,4}})|resolve)\s+(identity|read|write|readwrite|atomic|retire)(\+retire)?(?:\s*:\s*({Payload}))?(?:\s+leaves\s+([0-9,:a-z]+))?\s*$");
                if (dynamicGrant.Success)
                {
                    string processName = dynamicGrant.Groups[1].Value, mediumName = dynamicGrant.Groups[2].Value;
                    if (!mediumSet.Contains(mediumName)) throw new InvalidDataException("Unknown dynamic grant medium.");
                    var rights = ParseRights(dynamicGrant.Groups[5].Value, dynamicGrant.Groups[6].Success);
                    var (grantType, extent) = dynamicGrant.Groups[7].Success ? ParsePayload(dynamicGrant.Groups[7].Value) : (PrimitiveType.UInt64, 0);
                    var leaves = new List<PortableTypedAggregateLeafGrant>();
                    if (dynamicGrant.Groups[8].Success)
                    {
                        if (extent == 0) throw new InvalidDataException("Scalar policy cannot declare leaves.");
                        foreach (var entry in dynamicGrant.Groups[8].Value.Split(','))
                        {
                            var parts = entry.Split(':');
                            if (parts.Length != 2 || !int.TryParse(parts[0], out int leaf) || (uint)leaf >= (uint)extent ||
                                parts[1] is not ("read" or "write" or "readwrite"))
                                throw new InvalidDataException("Invalid dynamic leaf grant.");
                            leaves.Add(new(leaf, ParseRights(parts[1], false)));
                        }
                    }
                    if (dynamicGrant.Groups[4].Success)
                    {
                        if (creations.Count >= 16384 || !int.TryParse(dynamicGrant.Groups[4].Value, out int limit) || limit is < 1 or > 1024)
                            throw new InvalidDataException("Invalid creation quota.");
                        creations.Add(new(processName, mediumName, limit, rights, grantType, extent, leaves.AsReadOnly()));
                    }
                    else
                    {
                        if (resolutions.Count >= 16384) throw new InvalidDataException("Dynamic resolution grant limit.");
                        resolutions.Add(new(processName, mediumName, rights, grantType, extent, leaves.AsReadOnly()));
                    }
                    continue;
                }
                var grant = Regex.Match(line,
                    $@"^\s*grant\s+({Alias})\s+({Alias})\.({Alias})(?:\[([0-9]{{1,4}})\])?\s+(identity|read|write|readwrite|atomic|retire)(\+retire)?\s*$");
                if (grant.Success)
                {
                    if (!mediumSet.Contains(grant.Groups[2].Value) || sourceGrants.Count >= 131072)
                        throw new InvalidDataException("Invalid shared grant.");
                    var rights = ParseRights(grant.Groups[5].Value, grant.Groups[6].Success);
                    int? leaf = grant.Groups[4].Success ? int.Parse(grant.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
                    if (leaf.HasValue && (rights == 0 || (rights & ~(PortableSharedRights.Read | PortableSharedRights.Write)) != 0))
                        throw new InvalidDataException("Component grant requires read and/or write authority.");
                    sourceGrants.Add(new(grant.Groups[1].Value, grant.Groups[2].Value, grant.Groups[3].Value, rights, leaf));
                    continue;
                }
                var relation = Regex.Match(line,
                    $@"^\s*({Alias})\s*(<->|<-<|>->)\s*({Alias})\s*:\s*({Payload})(?:&\[({Name})\])?(?:\s+(dynamic))?(?:\s+(component))?\s*$");
                if (relation.Success)
                {
                    if (relations.Count >= 1024) throw new InvalidDataException("Process relation limit.");
                    string type = relation.Groups[4].Value;
                    var (primitive, extent) = ParsePayload(type);
                    string? domain = relation.Groups[5].Success ? relation.Groups[5].Value : null;
                    
                    if (relation.Groups[6].Success && domain is null)
                        throw new InvalidDataException("Dynamic relation requires a designation domain.");
                    if (relation.Groups[7].Success && (extent == 0 || domain is null))
                        throw new InvalidDataException("Component relation requires an aggregate common-medium contract.");
                    relations.Add(new(relation.Groups[1].Value, relation.Groups[2].Value switch
                    {
                        "<->" => Direction.Both, "<-<" => Direction.In, _ => Direction.Out
                    }, relation.Groups[3].Value, primitive, domain, relation.Groups[6].Success, extent, relation.Groups[7].Success));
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
        var aggregateEdges = new Dictionary<(int Source, int Destination), (string Medium, PortableTypedAggregateEdge Edge, PrimitiveType Primitive, int Extent)>();
        var valueEdges = new Dictionary<(int Source, int Destination), (PortableTypedAggregateValueEdge Edge, PrimitiveType Primitive, int Extent)>();
        void Edge(int from, int to, PrimitiveType type, string? domain, bool allowCreated, int extent, bool component)
        {
            if (domain is not null && !mediumSet.Contains(domain))
                throw new InvalidDataException("Designation relation requires its declared common medium.");
            Guid? binder = domain is null ? null : EntityDomain.SourceBinder(domain);
            if (from == to || edges.Count + aggregateEdges.Count + valueEdges.Count >= 1024 ||
                edges.ContainsKey((from, to)) || aggregateEdges.ContainsKey((from, to)) || valueEdges.ContainsKey((from, to)))
                throw new InvalidDataException("Self, duplicate or excessive process relation.");
            if (extent != 0 && domain is null)
            {
                if (allowCreated || component) throw new InvalidDataException("Value relation has no designation domain.");
                valueEdges.Add((from, to), (new(from, to, Contract(type, extent)), type, extent));
                return;
            }
            if (extent != 0)
            {
                if (domain is null ||
                    !aggregateEdges.TryAdd((from, to), (domain, new(from, to, binder!.Value, binder.Value, Contract(type, extent), allowCreated, component), type, extent)))
                    throw new InvalidDataException("Invalid or duplicate aggregate relation.");
                return;
            }
            if (!edges.TryAdd((from, to), new(from, to, binder, binder, type, allowCreated)))
                throw new InvalidDataException("Self, duplicate or excessive process relation.");
        }
        foreach (var relation in relations)
        {
            int left = Slot(relation.Left), right = Slot(relation.Right);
            if (relation.Operator != Direction.In) Edge(left, right, relation.PayloadType, relation.Domain, relation.AllowCreated, relation.Extent, relation.Component);
            if (relation.Operator != Direction.Out) Edge(right, left, relation.PayloadType, relation.Domain, relation.AllowCreated, relation.Extent, relation.Component);
        }

        var media = new List<PortableTypedProcessMedium>();
        var domainNames = new Dictionary<Guid, string>();
        int slotBase = 0;
        foreach (string mediumName in mediumNames)
        {
            var members = resources.Where(r => r.Medium == mediumName && r.Extent == 0).ToArray();
            var resourceIndex = members.Select((item, i) => (item.Name, i))
                .ToDictionary(x => x.Name, x => x.i, StringComparer.Ordinal);
            var binder = EntityDomain.SourceBinder(mediumName);
            if (!domainNames.TryAdd(binder, mediumName))
                throw new InvalidDataException("Nominal medium binder collision.");
            var grants = sourceGrants.Where(g => g.Medium == mediumName && resourceIndex.ContainsKey(g.Resource)).Select(g =>
            {
                if (!resourceIndex.TryGetValue(g.Resource, out int location))
                    throw new InvalidDataException("Unknown shared resource: " + g.Resource);
                if (g.Leaf.HasValue) throw new InvalidDataException("Scalar resource cannot have component grants.");
                return new PortableTypedSharedGrant(Slot(g.Process), slotBase + location, location, g.Rights, binder);
            }).OrderBy(g => g.Context).ThenBy(g => g.Slot).ToArray();
            var creatorGrants = creations.Where(g => g.Medium == mediumName && g.Extent == 0)
                .Select(g => new PortableTypedCreationGrant(Slot(g.Process), binder, g.Rights, g.Limit, g.Primitive)).ToArray();
            var resolutionGrants = resolutions.Where(g => g.Medium == mediumName && g.Extent == 0)
                .Select(g => new PortableTypedDynamicResolutionGrant(Slot(g.Process), binder, g.Rights, g.Primitive)).ToArray();
            if (members.Length != 0 || creatorGrants.Length != 0 || resolutionGrants.Length != 0)
                media.Add(new(mediumName, Array.AsReadOnly(members.Select(x =>
                new PortableTypedProcessResource(x.Name, x.Initial, x.Primitive)).ToArray()), Array.AsReadOnly(grants),
                Array.AsReadOnly(creatorGrants), Array.AsReadOnly(resolutionGrants)));
            slotBase += members.Length;
        }
        if (sourceGrants.Any(g => !resourceNames.Contains((g.Medium, g.Resource))))
            throw new InvalidDataException("Unknown shared resource.");
        var environment = new PortableSourceMediumEnvironment(media);
        var aggregateMedia = new List<PortableTypedAggregateMedium>();
        foreach (string mediumName in mediumNames)
        {
            var members = resources.Where(r => r.Medium == mediumName && r.Extent != 0).ToArray();
            Guid binder = EntityDomain.SourceBinder(mediumName);
            var locations = members.Select((r, i) => (r.Name, i)).ToDictionary(x => x.Name, x => x.i, StringComparer.Ordinal);
            var staticSlots = sourceGrants.Where(g => g.Medium == mediumName && locations.ContainsKey(g.Resource))
                .GroupBy(g => (g.Process, g.Resource)).Select(group =>
                {
                    var whole = group.Where(g => !g.Leaf.HasValue).ToArray();
                    if (whole.Length > 1) throw new InvalidDataException("Duplicate whole aggregate grant.");
                    int location = locations[group.Key.Resource];
                    return new PortableTypedAggregateSlot(Slot(group.Key.Process), slotBase + location, location, binder,
                        whole.Length == 0 ? 0 : whole[0].Rights,
                        group.Where(g => g.Leaf.HasValue).Select(g => new PortableTypedAggregateLeafGrant(g.Leaf!.Value, g.Rights)).ToArray());
                }).ToArray();
            var creatorGrants = creations.Where(g => g.Medium == mediumName && g.Extent != 0)
                .Select(g => new PortableTypedAggregateCreator(Slot(g.Process), binder, Contract(g.Primitive, g.Extent), g.Rights, g.Limit, g.Leaves)).ToArray();
            var resolutionGrants = resolutions.Where(g => g.Medium == mediumName && g.Extent != 0)
                .Select(g => new PortableTypedAggregateReceiver(Slot(g.Process), binder, Contract(g.Primitive, g.Extent), g.Rights, g.Leaves)).ToArray();
            var directed = aggregateEdges.Values.Where(e => e.Medium == mediumName).Select(e => e.Edge).ToArray();
            if (members.Length == 0 && creatorGrants.Length == 0 && resolutionGrants.Length == 0 && directed.Length == 0)
            {
                if (!media.Any(m => m.Name == mediumName)) throw new InvalidDataException("Empty declared medium.");
                continue;
            }
            var aggregateResources = members.Select(r => new PortableTypedAggregateResource(r.Name, Contract(r.Primitive, r.Extent), r.Aggregate!)).ToArray();
            int anchor = media.FindIndex(m => m.Name == mediumName);
            aggregateMedia.Add(new(creatorGrants, resolutionGrants, directed, anchor < 0 ? null : anchor, aggregateResources, staticSlots));
            for (int i = 0; i < aggregateResources.Length; i++)
                environment.AddAggregate(mediumName, aggregateResources[i].Name, slotBase + i, aggregateResources[i].Contract);
            slotBase += aggregateResources.Length;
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
            void Declare(bool send, (PrimitiveType Type, Guid? Binder, int Extent, bool Component)[] types)
            {
                string prefix = (send ? "send_" : "receive_") + alias;
                foreach (var (type, binder, extent, component) in types)
                {
                    bool designation = binder.HasValue;
                    string spelling = PayloadName(type, component ? 0 : extent) + (designation ? $"&[{domainNames[binder!.Value]}]" : "");
                    string suffix = (component ? "component_" : "") + TypeName(type)[2..] + (extent == 0 ? "" : "_" + extent) + (designation ? "_designation_" + domainNames[binder!.Value] : "");
                    string name = types.Length == 1 ? prefix : prefix + "_" + suffix;
                    var instruction = designation
                        ? new PortableTypedInstruction(component ? (send ? Op.SendComponent : Op.ReceiveComponent) : (send ? Op.SendDesignation : Op.ReceiveDesignation), i,
                            LiteralType: (extent == 0 ? new PortableEntityTypeEntry(type, TypeModifiers.None, 0) : PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(Contract(type, extent).Fingerprint)))
                                .Designate(new EntityDomain.CommonMedium(binder!.Value)), AggregateContract: extent == 0 ? null : Contract(type, extent))
                        : extent != 0
                            ? new PortableTypedInstruction(send ? Op.SendAggregateValue : Op.ReceiveAggregateValue, i,
                                LiteralType: PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(Contract(type, extent).Fingerprint)),
                                AggregateContract: Contract(type, extent))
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
                .Select(e => (Type: e.PayloadType, Binder: e.SourceBinder, Extent: 0, Component: false))
                .Concat(aggregateEdges.Values.Where(e => e.Edge.Destination == i).Select(e => (Type: e.Primitive, Binder: (Guid?)e.Edge.From, Extent: e.Extent, Component: e.Edge.Component)))
                .Concat(valueEdges.Values.Where(e => e.Edge.Destination == i).Select(e => (Type: e.Primitive, Binder: (Guid?)null, Extent: e.Extent, Component: false)))
                .Distinct().OrderBy(t => t.Type).ThenBy(t => t.Binder).ThenBy(t => t.Extent).ThenBy(t => t.Component).ToArray());
            Declare(false, edges.Values.Where(e => e.Source == i)
                .Select(e => (Type: e.PayloadType, Binder: e.DestinationBinder, Extent: 0, Component: false))
                .Concat(aggregateEdges.Values.Where(e => e.Edge.Source == i).Select(e => (Type: e.Primitive, Binder: (Guid?)e.Edge.To, Extent: e.Extent, Component: e.Edge.Component)))
                .Concat(valueEdges.Values.Where(e => e.Edge.Source == i).Select(e => (Type: e.Primitive, Binder: (Guid?)null, Extent: e.Extent, Component: false)))
                .Distinct().OrderBy(t => t.Type).ThenBy(t => t.Binder).ThenBy(t => t.Extent).ThenBy(t => t.Component).ToArray());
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
        foreach (string name in mediumNames)
        {
            var types = resources.Where(g => g.Medium == name && g.Extent != 0).Select(g => (g.Primitive, g.Extent))
                .Concat(creations.Where(g => g.Medium == name && g.Extent != 0).Select(g => (g.Primitive, g.Extent)))
                .Concat(resolutions.Where(g => g.Medium == name && g.Extent != 0).Select(g => (g.Primitive, g.Extent))).Distinct();
            foreach (var (primitive, extent) in types)
            {
                string suffix = name + "_" + TypeName(primitive)[2..] + "_" + extent;
                string spelling = PayloadName(primitive, extent);
                var contract = Contract(primitive, extent);
                var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint))
                    .Designate(new EntityDomain.CommonMedium(EntityDomain.SourceBinder(name)));
                string retire = "retire_" + suffix;
                if (retire.Length > 63 || !intrinsics.TryAdd(retire, new(Op.RetireDesignation, LiteralType: type, AggregateContract: contract)))
                    throw new InvalidDataException("Ambiguous aggregate retirement intrinsic.");
                preamble.AppendLine($"import {retire} from medium_intrinsic.retire ({spelling}&[{name}] identity) -> t_void");
                if (creations.Any(g => g.Medium == name && g.Primitive == primitive && g.Extent == extent))
                {
                    string create = "create_" + suffix;
                    if (create.Length > 63 || !intrinsics.TryAdd(create, new(Op.CreateDesignation, LiteralType: type, AggregateContract: contract)))
                        throw new InvalidDataException("Ambiguous aggregate creation intrinsic.");
                    preamble.AppendLine($"import {create} from medium_intrinsic.create ({spelling}) -> {spelling}&[{name}] returns ()");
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
            mediumNames.Count == 0 ? null : environment);
        var plan = PortableTypedBinary.DecodeModule(image);
        if (plan.Imports is { Count: > 0 }) throw new InvalidDataException("Unexpected unresolved process imports.");
        var exports = plan.Exports!.ToDictionary(e => e.Symbol, e => e.Function, StringComparer.Ordinal);
        var entries = processes.Select(p => exports["process_" + p.Name]).ToArray();
        var topology = new PortableTypedProcessTopology(
            Array.AsReadOnly(processes.Select((p, i) => new PortableTypedProcessEntry(p.Name, entries[i])).ToArray()),
            Array.AsReadOnly(edges.Values.OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray()), media.AsReadOnly(), AggregateMedia: aggregateMedia.AsReadOnly(),
            AggregateValuePipes: Array.AsReadOnly(valueEdges.Values.Select(e => e.Edge).OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray()));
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

    private static (PrimitiveType Primitive, int Extent) ParsePayload(string spelling)
    {
        if (!spelling.StartsWith('[')) return (ParsePrimitive(spelling), 0);
        var match = Regex.Match(spelling, @"^\[(t_[A-Za-z0-9_]+):([1-9][0-9]{0,3})\]$");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out int extent) || extent > PortableAggregateContract.MaxLeaves)
            throw new InvalidDataException("Invalid aggregate process payload extent.");
        return (ParsePrimitive(match.Groups[1].Value), extent);
    }

    private static PortableAggregateContract Contract(PrimitiveType primitive, int extent) =>
        PortableAggregateContract.Bind(StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(primitive), 1), checked((ulong)extent)),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());

    private static string PayloadName(PrimitiveType primitive, int extent) =>
        extent == 0 ? TypeName(primitive) : $"[{TypeName(primitive)}:{extent}]";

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
        int fuel = 100_000, bool parallel = false,
        PortableLiveCausalMode causalMode = PortableLiveCausalMode.Disabled) =>
        PortableTypedTemporal.RunProcessModule(batch.Image, fuel: fuel, parallel: parallel, causalMode: causalMode);
}
