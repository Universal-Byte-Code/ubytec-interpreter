using System.Buffers.Binary;
using System.Text;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

// Explicit critical candidate profile. The section is a closed executable,
// not an extension to the untyped indexed instruction stream.
internal sealed record PortableTypedBinaryPlan(int Entry, IReadOnlyList<PortableTypedFunction> Functions,
    IReadOnlyList<PortableTypedImport>? Imports = null, IReadOnlyList<PortableTypedExport>? Exports = null,
    PortableTypedProcessTopology? Topology = null,
    IReadOnlyList<PortableAggregateContract>? AggregateContracts = null, string? AuthorityDigest = null);

internal static class PortableTypedBinary
{
    internal const uint Version = 20;
    internal const uint AuthorityVersion = 21;
    internal const uint SurrenderVersion = 22;
    internal const uint QueryVersion = 23;
    internal static bool HasAuthority(uint version) => version is AuthorityVersion or SurrenderVersion or QueryVersion;
    internal const int NoEntry = -1;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int Max = PortableTypedFlow.MaxInstructions;
    private const int MaxBytes = 16 * 1024 * 1024;
    internal static byte[] EncodeModule(ReadOnlySpan<byte> astOnlyModule, PortableTypedBinaryPlan plan,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null,
        PortableNominalAuthorityDescriptor? authority = null)
    {
        var image = PortableModuleFormat.Decode(astOnlyModule);
        if (image.Sections.Count != 1)
            throw new InvalidDataException("Typed executable producer requires an AST-only module.");
        var sections = image.Sections.ToList();
        if (authority is not null)
        {
            authority.Verify(plan.Functions);
            byte[] descriptor = authority.Encode();
            if (authority.Uses.Count == 0) throw new InvalidDataException("Empty nominal authority descriptor.");
            plan = plan with
            {
                AuthorityDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(descriptor)),
                Functions = Array.AsReadOnly(plan.Functions.Select(f => f with { RequiresOwnedAuthority = true }).ToArray())
            };
            sections.Add(new((ushort)PortableModuleSectionKind.NominalAuthorityDescriptor,
                PortableModuleSectionFlags.Critical, descriptor));
        }
        else if (plan.AuthorityDigest is not null)
            throw new InvalidDataException("Authority-bound executable requires its descriptor.");
        sections.Add(new((ushort)PortableModuleSectionKind.TypedDesignationExecutable,
            PortableModuleSectionFlags.Critical, EncodePayload(plan)));
        return PortableBinaryCodec.Encode(new(image.MajorVersion, image.MinorVersion, sections, null), trustedAggregates);
    }

    internal static void VerifyAuthoritySection(ReadOnlySpan<byte> typed, ReadOnlyMemory<byte>? descriptor,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates)
    {
        bool marked = HasAuthority(BinaryPrimitives.ReadUInt32LittleEndian(typed));
        if (marked != descriptor.HasValue)
            throw new InvalidDataException("Missing or unexpected nominal authority descriptor.");
        if (!marked) return;
        var payload = descriptor!.Value.Span;
        var plan = DecodePayload(typed, trustedAggregates);
        if (plan.AuthorityDigest != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)))
            throw new InvalidDataException("Nominal authority descriptor digest mismatch.");
        var requests = PortableNominalAuthorityDescriptor.Decode(payload);
        if (requests.Uses.Count == 0 || plan.Topology is not null ||
            plan.Imports is { Count: > 0 } || plan.Exports is { Count: > 0 })
            throw new InvalidDataException("Authority descriptor requires a closed nonempty contract.");
        requests.Verify(plan.Functions);
    }

    internal static PortableTypedBinaryPlan DecodeModule(ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null)
    {
        var image = PortableModuleFormat.Decode(bytes, trustedAggregates);
        return DecodePayload(image.GetRequiredSection(PortableModuleSectionKind.TypedDesignationExecutable).Payload.Span, trustedAggregates);
    }

    internal static PortableTypedExecutionResult RunModule(ReadOnlySpan<byte> bytes, int fuel = 100_000,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null)
    {
        var plan = DecodeModule(bytes, trustedAggregates);
        PortableNominalExecutionGate.RequireUnowned(plan.Functions, plan.AggregateContracts);
        if (plan.Topology is not null)
            throw new InvalidDataException("Typed process topology requires temporal batch execution.");
        if (plan.Entry == NoEntry)
            throw new InvalidDataException("Typed library has no execution entry.");
        if (plan.Imports is { Count: > 0 })
            throw new InvalidDataException("Unresolved typed imports require static linking before execution.");
        return PortableTypedReference.Run(plan.Functions, plan.Entry, fuel);
    }

    internal static PortableTypedExecutionResult RunOwnedModule(ReadOnlySpan<byte> image,
        PortableSourceNominalContracts nominal, PortableNominalCodeOwnership ownership, int fuel = 100_000,
        PortableNominalRuntimeAuthority? runtimeAuthority = null)
    {
        return PortableTypedReference.RunOwnedModule(image, nominal, ownership, fuel, runtimeAuthority);
    }

    private static IReadOnlyList<PortableLoanSummary> Verify(PortableTypedBinaryPlan plan)
    {
        if (plan.Entry != NoEntry &&
            ((uint)plan.Entry >= (uint)plan.Functions.Count ||
             plan.Functions[plan.Entry].ArgumentCount != 0 || plan.Functions[plan.Entry].Result.IsDesignation || plan.Functions[plan.Entry].Result.IsAggregate))
            throw new InvalidDataException("Typed entry must be a scalar/void zero-argument function.");
        var assumptions = PortableTypedModuleLinker.ValidateContracts(plan);
        var summaries = PortableDesignationProvenance.InferModule(plan.Functions, importAssumptions: assumptions);
        PortableTypedProcessTopology.Verify(plan);
        return summaries;
    }

    internal static byte[] EncodePayload(PortableTypedBinaryPlan plan)
    {
        Verify(plan);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Check()
        {
            if (stream.Length > MaxBytes) throw new InvalidDataException("Typed payload size limit.");
        }
        var entries = plan.Functions.SelectMany(f => f.Bindings
                .Append(f.Result).Concat(f.Code.Where(i => i.LiteralType is not null).Select(i => i.LiteralType!)))
            .Distinct().Select(type => (Type: type, Bytes: type.Encode()))
            .OrderBy(x => x.Bytes, IndexedExecutableFormat.ByteArrayComparer.Instance).ToArray();
        if (entries.Length > PortableTypedRawVerifier.MaxTypes)
            throw new InvalidDataException("Typed type table limit.");
        var indices = entries.Select((x, i) => (x.Type, Index: i)).ToDictionary(x => x.Type, x => x.Index);
        void Type(PortableEntityTypeEntry type) => writer.Write(indices[type]);
        if (plan.Functions.Any(f => f.RequiresOwnedAuthority != (plan.AuthorityDigest is not null)))
            throw new InvalidDataException("Typed authority marker mismatch.");
        bool surrender = plan.Functions.Any(f => f.Code.Any(i => i.Operation == Op.Surrender));
        bool query = plan.Functions.Any(f => f.Code.Any(i => i.Operation == Op.CapabilityActive));
        if ((surrender || query) && plan.AuthorityDigest is null)
            throw new InvalidDataException("Capability instructions require an authority descriptor.");
        uint version = query ? QueryVersion : surrender ? SurrenderVersion : plan.AuthorityDigest is null ? Version : AuthorityVersion;
        writer.Write(version);
        if (plan.AuthorityDigest is { } authorityDigest)
        {
            byte[] hash = Convert.FromHexString(authorityDigest);
            if (hash.Length != 32) throw new InvalidDataException("Invalid authority digest extent.");
            writer.Write(hash);
        }
        writer.Write(plan.Entry);
        writer.Write(plan.Functions.Count);
        writer.Write(entries.Length);
        foreach (var item in entries)
        {
            writer.Write(item.Bytes.Length);
            writer.Write(item.Bytes);
            Check();
        }
        if (entries.Any(e => e.Type.IsAggregate))
        {
            var referenced = entries.Where(e => e.Type.IsAggregate).Select(e => e.Type.AggregateFingerprint!).ToHashSet(StringComparer.Ordinal);
            var contracts = new PortableAggregateContractTable(plan.Functions.SelectMany(f => f.Code)
                .Where(i => i.AggregateContract is not null).Select(i => i.AggregateContract!)
                .Concat(plan.Functions.SelectMany(f => f.Code)
                    .Where(i => i.Operation == Op.SelectSubtree)
                    .Select(i => i.AggregateContract!.SelectSubtree(i.Argument).Contract!)
                    .Where(c => referenced.Contains(c.Fingerprint)))
                .Concat(plan.AggregateContracts ?? []).DistinctBy(c => c.Fingerprint));
            contracts.RequireExactReferences(entries.Select(e => e.Type));
            byte[] table = contracts.Encode();
            writer.Write(table.Length);
            writer.Write(table);
            Check();
        }
        foreach (var f in plan.Functions)
        {
            writer.Write(f.ArgumentCount);
            writer.Write(f.Bindings.Count);
            Type(f.Result);
            foreach (var type in f.Bindings) Type(type);
            writer.Write(f.Code.Count);
            foreach (var ins in f.Code)
            {
                writer.Write(PortableTypedOpcodeCatalog.Identity(ins.Operation, ins.Opcode).Encode());
                switch (ins.Operation)
                {
                    case Op.Pack: case Op.SelectElementDynamic:
                        Type(ins.LiteralType!); break;
                    case Op.Project: case Op.SelectElement: case Op.SelectSubtree:
                        Type(ins.LiteralType!); writer.Write(ins.Argument); break;
                    case Op.Push:
                        Type(ins.LiteralType!); writer.Write(ins.LiteralBits); break;
                    case Op.CreateDesignation: case Op.RetireDesignation:
                        Type(ins.LiteralType!); break;
                    case Op.SharedDesignate: case Op.SendDesignation: case Op.ReceiveDesignation: case Op.SendComponent: case Op.ReceiveComponent: case Op.SendAggregateValue: case Op.ReceiveAggregateValue:
                        writer.Write(ins.Argument); Type(ins.LiteralType!); break;
                    case Op.Send: case Op.TryReceive: case Op.Receive:
                        writer.Write(ins.Argument); writer.Write((byte)ins.PipeType); break;
                    case Op.CapabilityActive: case Op.Surrender: case Op.Designate: case Op.Initialize: case Op.Call: case Op.BranchFalse:
                    case Op.SharedRead: case Op.SharedWrite: case Op.SharedAdd: case Op.SharedCompareExchange:
                        writer.Write(ins.Argument); break;
                    case Op.Jump:
                        writer.Write(ins.Argument); writer.Write(ins.CompleteBlock ?? -1); break;
                    case Op.Stack:
                        if (PortableTypedOpcodeCatalog.HasStackIndex(ins.Opcode)) writer.Write(ins.Argument);
                        break;
                    case Op.Select:
                        var table = ins.Selection!;
                        writer.Write(table.Fallback); writer.Write(table.Cases.Count);
                        foreach (var (cell, target) in table.Cases)
                        { writer.Write(cell); writer.Write(target); Check(); }
                        break;
                    case Op.EnterBlock:
                        var block = ins.Block!;
                        writer.Write(block.Inputs?.Count ?? -1);
                        if (block.Inputs is { } inputs)
                            foreach (var type in inputs) writer.Write((byte)type);
                        writer.Write((byte)block.Result); writer.Write((byte)(block.Checked ? 1 : 0));
                        break;
                }
                Check();
            }
            // Root-only and explicit root-only layouts have one wire form.
            var layout = f.Lexical;
            foreach (int i in Enumerable.Range(0, f.Bindings.Count))
                writer.Write(layout?.BindingOwners[i] ?? -1);
            var iterations = layout?.IterationRegions.OrderBy(x => x).ToArray() ?? [];
            writer.Write(iterations.Length);
            foreach (int region in iterations) writer.Write(region);
            for (int pc = 0; pc < f.Code.Count; pc++)
            {
                var path = layout?.Paths[pc];
                writer.Write((byte)((path?.Count ?? 1) - 1));
                if (path is not null)
                    for (int i = 1; i < path.Count; i++) writer.Write(path[i]);
                Check();
            }
        }
        void Name(string name)
        {
            byte[] utf8 = Utf8.GetBytes(name);
            writer.Write(utf8.Length);
            writer.Write(utf8);
        }
        var imports = (plan.Imports ?? []).OrderBy(i => i.Stub).ToArray();
        writer.Write(imports.Length);
        foreach (var import in imports)
        {
            writer.Write(import.Stub);
            Name(import.Module);
            Name(import.Symbol);
            writer.Write(import.Limit.Access.Count);
            foreach (var access in import.Limit.Access) writer.Write((byte)access);
            // Existing origin indices remain byte-identical. Bit 30 tags
            // an explicitly declared descendant of the formal argument.
            writer.Write(import.Limit.ReturnArguments.Count + import.Limit.DerivedReturns.Count);
            foreach (int origin in import.Limit.ReturnArguments.OrderBy(i => i)) writer.Write(origin);
            foreach (int origin in import.Limit.DerivedReturns.OrderBy(i => i))
                writer.Write(origin | PortableTypedModuleLinker.DerivedOriginFlag);
            Check();
        }
        var exports = (plan.Exports ?? []).OrderBy(e => e.Symbol, StringComparer.Ordinal).ToArray();
        writer.Write(exports.Length);
        foreach (var export in exports)
        {
            Name(export.Symbol);
            writer.Write(export.Function);
            Check();
        }
        // Zero process count denotes a conventional module. A topology
        // is an executable closed batch and its order determines peer slots.
        writer.Write(plan.Topology?.Processes.Count ?? 0);
        if (plan.Topology is { } topology)
        {
            foreach (var process in topology.Processes)
            {
                Name(process.Name);
                writer.Write(process.Function);
            }
            writer.Write(topology.Media?.Count ?? 0);
            foreach (var medium in topology.Media ?? [])
            {
                Name(medium.Name);
                writer.Write(medium.Resources.Count);
                foreach (var resource in medium.Resources)
                {
                    Name(resource.Name); writer.Write((byte)resource.Primitive); writer.Write(resource.Initial); Check();
                }
                var grants = medium.Grants.OrderBy(g => g.Context).ThenBy(g => g.Slot).ToArray();
                writer.Write(grants.Length);
                foreach (var grant in grants)
                {
                    writer.Write(grant.Context); writer.Write(grant.Slot); writer.Write(grant.Location);
                    writer.Write((byte)grant.Rights);
                    writer.Write(grant.DomainBinder.HasValue ? (byte)1 : (byte)0);
                    if (grant.DomainBinder is Guid binder) writer.Write(binder.ToByteArray(bigEndian: true));
                    Check();
                }
                var creators = (medium.Creations ?? []).OrderBy(g => g.Context).ThenBy(g => g.Binder).ThenBy(g => g.Primitive).ToArray();
                writer.Write(creators.Length);
                foreach (var grant in creators)
                {
                    writer.Write(grant.Context); writer.Write(grant.Binder.ToByteArray(bigEndian: true));
                    writer.Write((byte)grant.Primitive); writer.Write((byte)grant.Rights); writer.Write(grant.Limit); Check();
                }
                var resolutions = (medium.DynamicResolution ?? []).OrderBy(g => g.Context).ThenBy(g => g.Binder).ThenBy(g => g.Primitive).ToArray();
                writer.Write(resolutions.Length);
                foreach (var grant in resolutions)
                {
                    writer.Write(grant.Context); writer.Write(grant.Binder.ToByteArray(bigEndian: true));
                    writer.Write((byte)grant.Primitive); writer.Write((byte)grant.Rights); Check();
                }
            }
            var edges = topology.Pipes.OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray();
            writer.Write(edges.Length);
            foreach (var edge in edges)
            {
                writer.Write(edge.Source);
                writer.Write(edge.Destination);
                writer.Write((byte)edge.PayloadType);
                writer.Write(edge.SourceBinder.HasValue ? (edge.AllowCreated ? (byte)2 : (byte)1) : (byte)0);
                if (edge.SourceBinder is Guid from)
                {
                    writer.Write(from.ToByteArray(bigEndian: true));
                    writer.Write(edge.DestinationBinder!.Value.ToByteArray(bigEndian: true));
                }
                Check();
            }
        }
        if (plan.Topology is { } batch && entries.Any(e => e.Type.IsAggregate))
        {
            var aggregates = batch.AllAggregateMedia();
            writer.Write(aggregates.Count);
            foreach (var aggregate in aggregates)
            {
                writer.Write(aggregate.ScalarMediumIndex ?? -1);
                var resources = aggregate.Resources ?? [];
                writer.Write(resources.Count);
                foreach (var resource in resources)
                {
                    Name(resource.Name); writer.Write(Convert.FromHexString(resource.Contract.Fingerprint));
                    writer.Write(resource.Initial.Bytes.Length); writer.Write(resource.Initial.Bytes); Check();
                }
                var slots = (aggregate.Slots ?? []).OrderBy(g => g.Context).ThenBy(g => g.Slot).ToArray();
                writer.Write(slots.Length);
                foreach (var g in slots)
                {
                    writer.Write(g.Context); writer.Write(g.Slot); writer.Write(g.Location);
                    writer.Write(g.Binder.ToByteArray(bigEndian: true)); writer.Write((byte)g.Rights);
                    var leaves = (g.Leaves ?? []).OrderBy(l => l.Leaf).ToArray();
                    writer.Write(leaves.Length);
                    foreach (var leaf in leaves) { writer.Write(leaf.Leaf); writer.Write((byte)leaf.Rights); Check(); }
                    Check();
                }
                var creators = aggregate.Creators.OrderBy(g => g.Context).ThenBy(g => g.Binder).ThenBy(g => g.Contract.Fingerprint, StringComparer.Ordinal).ToArray();
                writer.Write(creators.Length);
                foreach (var g in creators)
                {
                    writer.Write(g.Context); writer.Write(g.Binder.ToByteArray(bigEndian: true));
                    writer.Write(Convert.FromHexString(g.Contract.Fingerprint)); writer.Write((byte)g.Rights); writer.Write(g.Limit);
                    var leaves = (g.Leaves ?? []).OrderBy(l => l.Leaf).ToArray(); writer.Write(leaves.Length);
                    foreach (var leaf in leaves) { writer.Write(leaf.Leaf); writer.Write((byte)leaf.Rights); Check(); }
                }
                var receivers = aggregate.Receivers.OrderBy(g => g.Context).ThenBy(g => g.Binder).ThenBy(g => g.Contract.Fingerprint, StringComparer.Ordinal).ToArray();
                writer.Write(receivers.Length);
                foreach (var g in receivers)
                {
                    writer.Write(g.Context); writer.Write(g.Binder.ToByteArray(bigEndian: true));
                    writer.Write(Convert.FromHexString(g.Contract.Fingerprint)); writer.Write((byte)g.Rights);
                    var leaves = (g.Leaves ?? []).OrderBy(l => l.Leaf).ToArray(); writer.Write(leaves.Length);
                    foreach (var leaf in leaves) { writer.Write(leaf.Leaf); writer.Write((byte)leaf.Rights); Check(); }
                }
                var edges = aggregate.Edges.OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray();
                writer.Write(edges.Length);
                foreach (var e in edges)
                {
                    writer.Write(e.Source); writer.Write(e.Destination);
                    writer.Write(e.From.ToByteArray(bigEndian: true)); writer.Write(e.To.ToByteArray(bigEndian: true));
                    writer.Write(Convert.FromHexString(e.Contract.Fingerprint)); writer.Write((byte)((e.AllowCreated ? 1 : 0) | (e.Component ? 2 : 0)));
                }
                Check();
            }
        }
        if (plan.Topology is { } valueBatch && entries.Any(e => e.Type.IsAggregate))
        {
            var valuePipes = (valueBatch.AggregateValuePipes ?? []).OrderBy(e => e.Source).ThenBy(e => e.Destination).ToArray();
            writer.Write(valuePipes.Length);
            foreach (var e in valuePipes)
            {
                writer.Write(e.Source); writer.Write(e.Destination);
                writer.Write(Convert.FromHexString(e.Contract.Fingerprint)); Check();
            }
        }
        var binding = PortableTypedOpcodeCatalog.BindingFor(version);
        writer.Write(binding.Length);
        writer.Write(binding);
        Check();
        byte[] payload = stream.ToArray();
        PortableTypedRawVerifier.Verify(payload);
        return payload;
    }

    internal static PortableTypedBinaryPlan DecodePayload(ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null)
    {
        PortableTypedRawVerifier.Verify(bytes);
        return DecodePreflightedPayload(bytes, trustedAggregates);
    }

    // Static evidence is produced by the decoder itself, never by a caller.
    // It is local to this exact decoded plan and carries no runtime authority.
    internal readonly struct DecodedPayload
    {
        internal PortableTypedBinaryPlan Plan { get; }
        private readonly IReadOnlyList<PortableLoanSummary> summaries;

        private DecodedPayload(PortableTypedBinaryPlan plan, IReadOnlyList<PortableLoanSummary> summaries)
        {
            Plan = plan;
            this.summaries = summaries;
        }

        internal static DecodedPayload Decode(ReadOnlySpan<byte> bytes,
            IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null)
        {
            PortableTypedRawVerifier.Verify(bytes);
            var plan = DecodePreflightedPayload(bytes, out var summaries, trustedAggregates);
            return new(plan, summaries);
        }

        // Import assumptions and authority-specific analysis must never be
        // substituted for the closed execution analysis. A different stack
        // bound also needs its own verification, even if the code is identical.
        internal IReadOnlyList<PortableLoanSummary>? ClosedSummariesFor(
            IReadOnlyList<PortableTypedFunction> functions, int maxStack) =>
            maxStack == 4096 && Plan is not null && ReferenceEquals(Plan.Functions, functions) &&
            Plan.Imports is not { Count: > 0 } && Plan.AuthorityDigest is null
                ? summaries : null;
    }

    // Only the synchronous raw verifier may use this after its structural
    // preflight on the very same borrowed payload.
    internal static PortableTypedBinaryPlan DecodePreflightedPayload(ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null) =>
        DecodePreflightedPayload(bytes, out _, trustedAggregates);

    private static PortableTypedBinaryPlan DecodePreflightedPayload(ReadOnlySpan<byte> bytes,
        out IReadOnlyList<PortableLoanSummary> summaries,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates)
    {
        var read = new Reader(bytes);
        uint version = read.U32();
        if (version is not (Version or AuthorityVersion or SurrenderVersion or QueryVersion)) throw new InvalidDataException("Unknown typed executable version.");
        string? authorityDigest = HasAuthority(version) ? read.Fingerprint() : null;
        int entry = read.I32();
        int count = read.Count(Max, 22);
        if (count == 0) throw new InvalidDataException("Empty typed executable.");
        var table = new PortableEntityTypeEntry[read.Count(PortableTypedRawVerifier.MaxTypes, 4 + PortableEntityTypeEntry.MinEncodedSize)];
        for (int i = 0; i < table.Length; i++) table[i] = read.Type();
        var contracts = table.Any(t => t.IsAggregate)
            ? PortableAggregateContractTable.DecodeStructural(read.AggregateTable(), trustedAggregates) : null;
        contracts?.RequireExactReferences(table);
        var usedTypes = new bool[table.Length];
        var functions = new PortableTypedFunction[count];
        int remainingCode = Max, remainingPaths = PortableTypedFlow.MaxEvidenceCells;
        for (int n = 0; n < count; n++)
        {
            int args = read.I32();
            int bindingCount = read.Count(4096, 4);
            var result = read.TypeIndex(table, usedTypes);
            var bindings = new PortableEntityTypeEntry[bindingCount];
            for (int i = 0; i < bindings.Length; i++) bindings[i] = read.TypeIndex(table, usedTypes);
            int length = read.Count(remainingCode, 1);
            if (length == 0) throw new InvalidDataException("Empty typed function.");
            remainingCode -= length;
            var code = new PortableTypedInstruction[length];
            for (int pc = 0; pc < length; pc++)
            {
                var (op, opcode) = PortableTypedOpcodeCatalog.Resolve(read.Identity());
                if (op is Op.Pack or Op.Project or Op.SelectElement or Op.SelectElementDynamic or Op.SelectSubtree)
                {
                    var type = read.TypeIndex(table, usedTypes);
                    code[pc] = new(op, op is Op.Project or Op.SelectElement or Op.SelectSubtree ? read.I32() : 0, LiteralType: type,
                        AggregateContract: (contracts ?? throw new InvalidDataException("Missing aggregate table.")).Resolve(type));
                    continue;
                }
                code[pc] = op switch
                {
                    Op.Push => new(op, LiteralType: read.TypeIndex(table, usedTypes), LiteralBits: read.U64()),
                    Op.CreateDesignation or Op.RetireDesignation => new(op, LiteralType: read.TypeIndex(table, usedTypes)),
                    Op.SharedDesignate or Op.SendDesignation or Op.ReceiveDesignation or Op.SendComponent or Op.ReceiveComponent or Op.SendAggregateValue or Op.ReceiveAggregateValue => new(op, read.I32(), LiteralType: read.TypeIndex(table, usedTypes)),
                    Op.Send or Op.TryReceive or Op.Receive => new(op, read.I32(), PipeType: (PrimitiveType)read.Byte()),
                    Op.CapabilityActive or Op.Surrender or Op.Designate or Op.Initialize or Op.Call or Op.BranchFalse or
                    Op.SharedRead or Op.SharedWrite or Op.SharedAdd or Op.SharedCompareExchange => new(op, read.I32()),
                    Op.Jump => new(op, read.I32(), CompleteBlock: read.Optional()),
                    Op.Stack => new(op, PortableTypedOpcodeCatalog.HasStackIndex(opcode) ? read.I32() : 0, opcode),
                    Op.Scalar => new(op, Opcode: opcode),
                    Op.Select => new(op, Selection: ReadSelection(ref read)),
                    Op.EnterBlock => new(op, Block: ReadBlock(ref read)),
                    _ => new(op)
                };
                if (code[pc].LiteralType is { IsAggregate: true } aggregate)
                    code[pc] = code[pc] with { AggregateContract = (contracts ?? throw new InvalidDataException("Missing aggregate table.")).Resolve(aggregate) };
            }
            var owners = new int[bindingCount];
            for (int i = 0; i < owners.Length; i++) owners[i] = read.I32();
            var iterations = new int[read.Count(length, 4)];
            for (int i = 0; i < iterations.Length; i++)
            {
                iterations[i] = read.I32();
                if (i > 0 && iterations[i] <= iterations[i - 1])
                    throw new InvalidDataException("Noncanonical iteration order.");
            }
            var paths = new IReadOnlyList<int>[length];
            for (int pc = 0; pc < length; pc++)
            {
                int depth = read.Byte() + 1;
                if (depth > 128 || depth > remainingPaths)
                    throw new InvalidDataException("Typed lexical path extent.");
                remainingPaths -= depth;
                var path = new int[depth];
                path[0] = -1;
                for (int i = 1; i < depth; i++) path[i] = read.I32();
                paths[pc] = Array.AsReadOnly(path);
            }
            functions[n] = new(Array.AsReadOnly(bindings), args, result, Array.AsReadOnly(code),
                new PortableTypedLexicalLayout(Array.AsReadOnly(paths),
                    Array.AsReadOnly(owners), Array.AsReadOnly(iterations)), authorityDigest is not null);
        }
        var imports = new PortableTypedImport[read.Count(count, 22)];
        for (int i = 0; i < imports.Length; i++)
        {
            int stub = read.I32();
            if (i > 0 && stub <= imports[i - 1].Stub)
                throw new InvalidDataException("Noncanonical typed import order.");
            string module = read.Name(), symbol = read.Name();
            var access = new PortableLoanAccess[read.Count(4096, 1)];
            for (int a = 0; a < access.Length; a++) access[a] = (PortableLoanAccess)read.Byte();
            var origins = new int[read.Count(64, 4)];
            for (int o = 0; o < origins.Length; o++)
            {
                origins[o] = read.I32();
                if (o > 0 && origins[o] <= origins[o - 1])
                    throw new InvalidDataException("Noncanonical typed return origins.");
            }
            int[] direct = origins.Where(o => (o & PortableTypedModuleLinker.DerivedOriginFlag) == 0).ToArray();
            int[] derived = origins.Where(o => (o & PortableTypedModuleLinker.DerivedOriginFlag) != 0)
                .Select(o => o & ~PortableTypedModuleLinker.DerivedOriginFlag).ToArray();
            imports[i] = new(stub, module, symbol,
                new(Array.AsReadOnly(access), Array.AsReadOnly(direct), Array.AsReadOnly(derived)));
        }
        var exports = new PortableTypedExport[read.Count(Max, 9)];
        for (int i = 0; i < exports.Length; i++)
        {
            string symbol = read.Name();
            if (i > 0 && StringComparer.Ordinal.Compare(exports[i - 1].Symbol, symbol) >= 0)
                throw new InvalidDataException("Noncanonical typed export order.");
            exports[i] = new(symbol, read.I32());
        }
        int processes = read.Count(128, 9);
        PortableTypedProcessTopology? topology = null;
        if (processes != 0)
        {
            var roots = new PortableTypedProcessEntry[processes];
            for (int i = 0; i < roots.Length; i++) roots[i] = new(read.Name(), read.I32());
            var media = new PortableTypedProcessMedium[read.Count(128, 21)];
            int resourcesLeft = 1024, grantsLeft = 131072, creatorsLeft = 16384, resolutionsLeft = 16384;
            for (int m = 0; m < media.Length; m++)
            {
                string name = read.Name();
                var resources = new PortableTypedProcessResource[read.Count(resourcesLeft, 14)];
                resourcesLeft -= resources.Length;
                for (int i = 0; i < resources.Length; i++)
                {
                    string resourceName = read.Name();
                    var primitive = (PrimitiveType)read.Byte();
                    resources[i] = new(resourceName, read.U64(), primitive);
                }
                var grants = new PortableTypedSharedGrant[read.Count(grantsLeft, 14)];
                grantsLeft -= grants.Length;
                int previousGrant = -1;
                for (int i = 0; i < grants.Length; i++)
                {
                    int context = read.I32(), slot = read.I32(), location = read.I32();
                    if ((uint)context >= (uint)processes || (uint)slot >= 1024 ||
                        context * 1024 + slot <= previousGrant)
                        throw new InvalidDataException("Noncanonical medium grant.");
                    previousGrant = context * 1024 + slot;
                    var rights = (PortableSharedRights)read.Byte();
                    byte hasBinder = read.Byte();
                    if (hasBinder > 1) throw new InvalidDataException("Invalid medium binder flag.");
                    grants[i] = new(context, slot, location, rights, hasBinder == 1 ? read.Binder() : null);
                }
                var creators = new PortableTypedCreationGrant[read.Count(creatorsLeft, 26)];
                creatorsLeft -= creators.Length;
                for (int i = 0; i < creators.Length; i++)
                    {
                    int context = read.I32(); var binder = read.Binder(); var primitive = (PrimitiveType)read.Byte();
                    creators[i] = new(context, binder, (PortableSharedRights)read.Byte(), read.I32(), primitive);
                }
                var resolutions = new PortableTypedDynamicResolutionGrant[read.Count(resolutionsLeft, 22)];
                resolutionsLeft -= resolutions.Length;
                for (int i = 0; i < resolutions.Length; i++)
                    {
                    int context = read.I32(); var binder = read.Binder(); var primitive = (PrimitiveType)read.Byte();
                    resolutions[i] = new(context, binder, (PortableSharedRights)read.Byte(), primitive);
                }
                media[m] = new(name, Array.AsReadOnly(resources), Array.AsReadOnly(grants),
                    Array.AsReadOnly(creators), Array.AsReadOnly(resolutions));
            }
            var edges = new PortableTypedPipeGrant[read.Count(1024, 10)];
            int previous = -1;
            for (int i = 0; i < edges.Length; i++)
            {
                int source = read.I32(), destination = read.I32();
                if ((uint)source >= (uint)processes || (uint)destination >= (uint)processes ||
                    source == destination || source * 128 + destination <= previous)
                    throw new InvalidDataException("Noncanonical process relation.");
                previous = source * 128 + destination;
                var primitive = (PrimitiveType)read.Byte();
                byte kind = read.Byte();
                if (kind > 2) throw new InvalidDataException("Invalid process relation kind.");
                edges[i] = kind == 0 ? new(source, destination, PayloadType: primitive)
                    : new(source, destination, read.Binder(), read.Binder(), primitive, AllowCreated: kind == 2);
            }
            topology = new(Array.AsReadOnly(roots), Array.AsReadOnly(edges), Array.AsReadOnly(media));
        }
        if (topology is not null && contracts is not null)
        {
            var aggregates = new PortableTypedAggregateMedium[read.Count(128, 24)];
            for (int m = 0; m < aggregates.Length; m++)
            {
                int anchor = read.I32();
                var resources = new PortableTypedAggregateResource[read.Count(1024, 41)];
                for (int i = 0; i < resources.Length; i++)
                {
                    string name = read.Name();
                    var contract = contracts.ResolveFingerprint(read.Fingerprint());
                    byte[] content = read.AggregateContent(contract.ByteCount);
                    resources[i] = new(name, contract, PortableAggregateValue.FromCommitted(contract, content));
                }
                var slots = new PortableTypedAggregateSlot[read.Count(131072, 33)];
                for (int i = 0; i < slots.Length; i++)
                {
                    int context = read.I32(), slot = read.I32(), location = read.I32();
                    Guid binder = read.Binder(); var rights = (PortableSharedRights)read.Byte();
                    var leaves = new PortableTypedAggregateLeafGrant[read.Count(4096, 5)];
                    for (int j = 0; j < leaves.Length; j++) leaves[j] = new(read.I32(), (PortableSharedRights)read.Byte());
                    slots[i] = new(context, slot, location, binder, rights, Array.AsReadOnly(leaves));
                }
                var creators = new PortableTypedAggregateCreator[read.Count(16384, 61)];
                for (int i = 0; i < creators.Length; i++)
                    creators[i] = new(read.I32(), read.Binder(), contracts.ResolveFingerprint(read.Fingerprint()),
                        (PortableSharedRights)read.Byte(), read.I32(), read.LeafGrants());
                var receivers = new PortableTypedAggregateReceiver[read.Count(16384, 57)];
                for (int i = 0; i < receivers.Length; i++)
                    receivers[i] = new(read.I32(), read.Binder(), contracts.ResolveFingerprint(read.Fingerprint()),
                        (PortableSharedRights)read.Byte(), read.LeafGrants());
                var edges = new PortableTypedAggregateEdge[read.Count(1024, 73)];
                for (int i = 0; i < edges.Length; i++)
                {
                    int source = read.I32(), destination = read.I32(); Guid from = read.Binder(), to = read.Binder();
                    var contract = contracts.ResolveFingerprint(read.Fingerprint()); byte flags = read.Byte();
                    if (flags > 3) throw new InvalidDataException("Invalid aggregate edge mode.");
                    edges[i] = new(source, destination, from, to, contract, (flags & 1) != 0, (flags & 2) != 0);
                }
                aggregates[m] = new(Array.AsReadOnly(creators), Array.AsReadOnly(receivers),
                    Array.AsReadOnly(edges), anchor == -1 ? null : anchor, Array.AsReadOnly(resources), Array.AsReadOnly(slots));
            }
            topology = aggregates.Length == 1 ? topology with { AggregateMedium = aggregates[0] } :
                topology with { AggregateMedia = Array.AsReadOnly(aggregates) };
        }
        if (topology is not null && contracts is not null)
        {
            var valuePipes = new PortableTypedAggregateValueEdge[read.Count(1024, 40)];
            for (int i = 0; i < valuePipes.Length; i++)
                valuePipes[i] = new(read.I32(), read.I32(), contracts.ResolveFingerprint(read.Fingerprint()));
            topology = topology with { AggregateValuePipes = Array.AsReadOnly(valuePipes) };
        }
        read.RequireLinkBinding(version);
        bool query = functions.Any(f => f.Code.Any(i => i.Operation == Op.CapabilityActive));
        bool surrender = functions.Any(f => f.Code.Any(i => i.Operation == Op.Surrender));
        if ((version == QueryVersion) != query || !query && (version == SurrenderVersion) != surrender)
            throw new InvalidDataException("Noncanonical authority executable version.");
        if (!read.End) throw new InvalidDataException("Trailing typed executable payload.");
        if (usedTypes.Any(used => !used)) throw new InvalidDataException("Unused typed type table entry.");
        var plan = new PortableTypedBinaryPlan(entry, Array.AsReadOnly(functions),
            Array.AsReadOnly(imports), Array.AsReadOnly(exports), topology, contracts?.Contracts, authorityDigest);
        summaries = Verify(plan);
        return plan;
    }

    private static RuntimeSelection ReadSelection(ref Reader read)
    {
        int fallback = read.I32();
        var cases = new (ulong Cell, int Target)[read.Count(Max, 12)];
        for (int i = 0; i < cases.Length; i++) cases[i] = (read.U64(), read.I32());
        return new(fallback, Array.AsReadOnly(cases));
    }

    private static RuntimeBlockContract ReadBlock(ref Reader read)
    {
        int count = read.Optional() ?? -1;
        if (count > 4096) throw new InvalidDataException("Typed BLOCK input limit.");
        PrimitiveType[]? inputs = count < 0 ? null : new PrimitiveType[count];
        if (inputs is not null)
            for (int i = 0; i < inputs.Length; i++) inputs[i] = (PrimitiveType)read.Byte();
        var result = (PrimitiveType)read.Byte();
        byte check = read.Byte();
        if (check > 1) throw new InvalidDataException("Noncanonical BLOCK check flag.");
        return new(inputs is null ? null : Array.AsReadOnly(inputs), result, check == 1);
    }

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal bool End => remaining.IsEmpty;
        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > remaining.Length)
                throw new InvalidDataException("Truncated typed executable payload.");
            var value = remaining[..count];
            remaining = remaining[count..];
            return value;
        }
        internal ReadOnlySpan<byte> AggregateTable() => Take(Count(PortableAggregateContractTable.MaxBytes, 1));
        internal byte[] AggregateContent(int expected)
        {
            if (I32() != expected) throw new InvalidDataException("Invalid aggregate content extent.");
            return Take(expected).ToArray();
        }
        internal IReadOnlyList<PortableTypedAggregateLeafGrant> LeafGrants()
        {
            var leaves = new PortableTypedAggregateLeafGrant[Count(4096, 5)];
            for (int i = 0; i < leaves.Length; i++) leaves[i] = new(I32(), (PortableSharedRights)Byte());
            return Array.AsReadOnly(leaves);
        }
        internal string Fingerprint() => Convert.ToHexString(Take(32));
        internal byte Byte() => Take(1)[0];
        internal Guid Binder()
        {
            var binder = new Guid(Take(16), bigEndian: true);
            if (binder == Guid.Empty) throw new InvalidDataException("Empty medium binder.");
            return binder;
        }
        internal OpcodeId Identity()
        {
            byte first = Byte();
            if (first != OpcodeId.ESCAPE) return OpcodeId.Core(first);
            int depth = 1;
            byte group;
            while ((group = Byte()) == OpcodeId.ESCAPE)
                if (++depth > ExtendedOpcodeFactory.MAX_SUPPORTED_ESCAPE_DEPTH)
                    throw new InvalidDataException("Typed opcode depth limit.");
            byte opcode = Byte();
            if (opcode == OpcodeId.ESCAPE) throw new InvalidDataException("Reserved typed opcode byte.");
            return new(depth, group, opcode);
        }
        internal void RequireLinkBinding(uint version)
        {
            var trusted = PortableTypedOpcodeCatalog.BindingFor(version);
            if (I32() != trusted.Length || !Take(trusted.Length).SequenceEqual(trusted))
                throw new InvalidDataException("Typed extension binding differs from trusted link.");
        }
        internal string Name()
        {
            int length = Count(4096, 1);
            try { return Utf8.GetString(Take(length)); }
            catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid typed boundary UTF-8.", e); }
        }
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        internal PortableEntityTypeEntry Type() =>
            PortableEntityTypeEntry.Decode(Take(Count(PortableEntityTypeEntry.MaxEncodedSize, 1)));
        internal PortableEntityTypeEntry TypeIndex(PortableEntityTypeEntry[] table, bool[] used)
        {
            int index = I32();
            if ((uint)index >= (uint)table.Length) throw new InvalidDataException("Invalid typed type index.");
            used[index] = true;
            return table[index];
        }
        internal int? Optional()
        {
            int value = I32();
            if (value < -1) throw new InvalidDataException("Invalid optional typed index.");
            return value == -1 ? null : value;
        }
        internal int Count(int max, int minBytes)
        {
            int value = I32();
            if (value < 0 || value > max || (long)value * minBytes > remaining.Length)
                throw new InvalidDataException("Invalid typed executable count.");
            return value;
        }
    }
}
