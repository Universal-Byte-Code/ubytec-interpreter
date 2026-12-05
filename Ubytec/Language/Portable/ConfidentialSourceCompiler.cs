using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ubytec.Language.AST;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Action = Ubytec.Language.HighLevel.Action;

namespace Ubytec.Language.Portable;

/// <summary>Public kind of a protected callable.</summary>
public enum ConfidentialCallableKind : byte
{
    /// <summary>Function declaration.</summary>
    Function = 1,
    /// <summary>Void action declaration.</summary>
    Action = 2
}

/// <summary>Public, scalar callable contract. No parameter names, frame layout,
/// source, body digest, or private table content is published.</summary>
public sealed class ConfidentialCallableInterface
{
    private readonly byte[] canonical;
    /// <summary>Authority component of the public callable identity.</summary>
    public string Authority { get; }
    /// <summary>Module component of the public callable identity.</summary>
    public string Module { get; }
    /// <summary>Version component of the public callable identity.</summary>
    public string Version { get; }
    /// <summary>Stable semantic declaration identifier.</summary>
    public Guid DeclarationId { get; }
    /// <summary>Public callable name.</summary>
    public string Name { get; }
    /// <summary>Declared callable kind.</summary>
    public ConfidentialCallableKind Kind { get; }
    /// <summary>Declared scalar result type, or void.</summary>
    public PrimitiveType ReturnType { get; }
    /// <summary>Ordered scalar argument types.</summary>
    public IReadOnlyList<PrimitiveType> Arguments { get; }

    /// <summary>Validate and encode the exact public callable contract.</summary>
    public ConfidentialCallableInterface(string authority, string module, string version,
        Guid declarationId, string name, ConfidentialCallableKind kind,
        PrimitiveType returnType, IEnumerable<PrimitiveType> arguments)
    {
        string id = declarationId.ToString("N");
        if (id[12] != '8' || !"89ab".Contains(id[16]) ||
            kind is not (ConfidentialCallableKind.Function or ConfidentialCallableKind.Action) ||
            !Allowed(returnType, true) || kind == ConfidentialCallableKind.Action && returnType != PrimitiveType.Void)
            throw new InvalidDataException("Unsupported confidential callable interface.");
        var args = arguments.Take(1025).ToArray();
        if (args.Length > 1024 || args.Any(x => !Allowed(x, false)))
            throw new InvalidDataException("Unsupported confidential callable parameters.");
        Authority = authority; Module = module; Version = version; DeclarationId = declarationId;
        Name = name; Kind = kind; ReturnType = returnType; Arguments = Array.AsReadOnly(args);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("UBYTEC-SECRET-CALLABLE-INTERFACE-V0\0"u8);
        foreach (string value in new[] {authority, module, version, name})
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || !value.IsNormalized(NormalizationForm.FormC))
                throw new InvalidDataException("Invalid confidential callable identity component.");
            byte[] bytes = new UTF8Encoding(false, true).GetBytes(value);
            writer.Write((uint)bytes.Length); writer.Write(bytes);
        }
        writer.Write(Encoding.ASCII.GetBytes(id));
        writer.Write((byte)kind); writer.Write((byte)returnType); writer.Write((uint)args.Length);
        foreach (var arg in args) writer.Write((byte)arg);
        writer.Flush();
        canonical = stream.ToArray();
    }

    internal static bool Allowed(PrimitiveType type, bool allowVoid) =>
        type == PrimitiveType.Void ? allowVoid : FunctionCode.IsCellType(new UType(type));

    internal static ConfidentialCallableInterface DecodeCanonical(ReadOnlySpan<byte> bytes)
    {
        var reader = new InterfaceReader(bytes);
        if (!reader.Take("UBYTEC-SECRET-CALLABLE-INTERFACE-V0\0"u8.Length)
            .SequenceEqual("UBYTEC-SECRET-CALLABLE-INTERFACE-V0\0"u8))
            throw new InvalidDataException("Invalid callable interface domain.");
        string authority = reader.Name(), module = reader.Name(), version = reader.Name(), name = reader.Name();
        string id = Encoding.ASCII.GetString(reader.Take(32));
        if (!Guid.TryParseExact(id, "N", out Guid uuid))
            throw new InvalidDataException("Invalid callable declaration ID.");
        var kind = (ConfidentialCallableKind)reader.Take(1)[0];
        var result = (PrimitiveType)reader.Take(1)[0];
        uint count = reader.U32();
        if (count > 1024) throw new InvalidDataException("Excessive callable parameters.");
        var args = reader.Take((int)count).ToArray().Select(x => (PrimitiveType)x);
        var value = new ConfidentialCallableInterface(authority, module, version, uuid, name, kind, result, args);
        if (!reader.End || !bytes.SequenceEqual(value.canonical))
            throw new InvalidDataException("Noncanonical callable interface.");
        return value;
    }

    private ref struct InterfaceReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> rest = data;
        internal bool End => rest.IsEmpty;
        internal ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > rest.Length) throw new InvalidDataException("Truncated callable interface.");
            var value = rest[..length]; rest = rest[length..]; return value;
        }
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal string Name()
        {
            uint length = U32();
            if (length is 0 or > 4096) throw new InvalidDataException("Invalid callable name frame.");
            return new UTF8Encoding(false, true).GetString(Take((int)length));
        }
    }

    /// <summary>Return a defensive copy of the canonical interface encoding.</summary>
    public byte[] ExportCanonical() => canonical.ToArray();
    /// <summary>Compute the digest of the canonical interface encoding.</summary>
    public byte[] ExportDigest() => SHA256.HashData(canonical);
}

/// <summary>Only the public contract and encrypted bytes cross the authoring boundary.</summary>
public sealed record ConfidentialCallableArtifact(ConfidentialCallableInterface Interface, byte[] Envelope);

/// <summary>Initial source producer for independent public secret top-level callables.
/// UBCS payload combines private indexed tables and fixed-ISA UBCO inside UBCE.
/// No executable admission or mixed-module dispatch is performed.</summary>
public static class ConfidentialSourceCompiler
{
    private static readonly ushort[] TableKinds = [0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x18];

    /// <summary>Compile supported protected callables into independently sealed artifacts.</summary>
    public static IReadOnlyList<ConfidentialCallableArtifact> Compile(string source, string authority,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile, ConfidentialRecipient device,
        ConfidentialRecipient authorizer, IConfidentialKemEncapsulator sender)
    {
        ArgumentNullException.ThrowIfNull(source);
        var contracts = new ModuleContracts();
        string body = contracts.Read(source.ReplaceLineEndings("\n"));
        if (contracts.Imports.Count != 0 || contracts.Exports.Count != 0)
            throw new NotSupportedException("Confidential source v0 does not support import/export directives.");
        Module module = SourceCompiler.ParseReferenceDeclarations(body);
        if (module.Requires is {Length: > 0} || module.Modifiers != TypeModifiers.None ||
            module.LocalContext is not null || module.GlobalContext is not null ||
            module.Fields.Length + module.Properties.Length + module.Classes.Length + module.Structs.Length +
            module.Records.Length + module.Interfaces.Length + module.Enums.Length + module.SubModules.Length != 0 ||
            module.Functions.Length + module.Actions.Length == 0)
            throw new NotSupportedException("Confidential source v0 requires a callable-only module without dependencies.");
        var result = new List<ConfidentialCallableArtifact>();
        foreach (var function in module.Functions)
        {
            Check(function.Modifiers, function.Locals, function.Arguments, function.ReturnType);
            var signature = new ConfidentialCallableInterface(authority, module.Name, module.Version,
                function.ID, function.Name, ConfidentialCallableKind.Function, function.ReturnType.Type,
                function.Arguments.Select(a => a.Type.Type));
            // A private in-memory lowering projection only: never serialize its AST.
            var lowered = new Func(function.Name, function.ReturnType, function.ID, function.Arguments,
                function.Locals, TypeModifiers.Public, function.Definition);
            result.Add(Seal(Project(module, [lowered], []), signature, link, profile, device, authorizer, sender));
        }
        foreach (var action in module.Actions)
        {
            Check(action.Modifiers, action.Locals, action.Arguments, new UType(PrimitiveType.Void));
            var signature = new ConfidentialCallableInterface(authority, module.Name, module.Version,
                action.ID, action.Name, ConfidentialCallableKind.Action, PrimitiveType.Void,
                action.Arguments.Select(a => a.Type.Type));
            var lowered = new Action(action.Name, action.ID, action.Arguments,
                action.Locals, TypeModifiers.Public, action.Definition);
            result.Add(Seal(Project(module, [], [lowered]), signature, link, profile, device, authorizer, sender));
        }
        return result.AsReadOnly();
    }

    private static Module Project(Module module, Func[] functions, Action[] actions) =>
        new(module.Name, module.Version, [], module.Author, [], [], functions, actions,
            [], [], [], [], [], [], module.ID);

    private static void Check(TypeModifiers modifiers, LocalContext? locals, Argument[] arguments, UType result)
    {
        if (modifiers != (TypeModifiers.Public | TypeModifiers.Secret) ||
            locals is { } context && (context.Functions.Length != 0 || context.Actions.Length != 0) ||
            !Plain(result, true) || arguments.Any(a => a.Modifiers != TypeModifiers.None || !Plain(a.Type, false)))
            throw new NotSupportedException("Confidential source v0 supports independent public secret scalar callables only.");
    }

    private static bool Plain(UType type, bool allowVoid) => type.Modifiers == TypeModifiers.None &&
        type.FixedArraySize == 1 && type.DesignationDepth == 0 && ConfidentialCallableInterface.Allowed(type.Type, allowVoid);

    /// <summary>Bind a callable interface and extension link to the required protection policy.</summary>
    public static ConfidentialProtectionContext Context(ConfidentialCallableInterface signature,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile, ConfidentialRecipient device,
        ConfidentialRecipient authority)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-UBCS-CONTEXT-V0\0"u8);
        hash.AppendData(signature.ExportDigest());
        hash.AppendData(PortableCodeObject.ContextDigest(link));
        return new(hash.GetHashAndReset(), profile, device, authority);
    }

    private static ConfidentialCallableArtifact Seal(Module module, ConfidentialCallableInterface signature,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile, ConfidentialRecipient device,
        ConfidentialRecipient authority, IConfidentialKemEncapsulator sender)
    {
        var sections = IndexedExecutableFormat.EncodeSections(module, PortableModuleContracts.Empty,
            PortableExecutionProfile.DirectOnly);
        byte[]? objectBytes = null, payload = null;
        try
        {
            var code = sections.Single(s => s.Kind == PortableModuleSectionKind.IndexedCode).Payload;
            var instructions = PortableBinaryCodec.DecodeInstructions(code)
                .Select(x => (RelocatableInstruction)new FixedRelocatableInstruction(x)).ToArray();
            objectBytes = PortableCodeObject.Encode([instructions], link);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("UBCS"u8); writer.Write(0u);
            foreach (ushort kind in TableKinds)
            {
                var table = sections.Single(s => (ushort)s.Kind == kind).Payload;
                writer.Write((uint)table.Length); writer.Write(table);
            }
            writer.Write((uint)objectBytes.Length); writer.Write(objectBytes); writer.Flush();
            if (stream.Length > PortableConfidentialEnvelope.MaxPayloadBytes)
                throw new InvalidDataException("Confidential source payload exceeds envelope limit.");
            payload = stream.ToArray();
            ValidatePayload(payload, signature, link);
            return new(signature, PortableConfidentialProtection.Seal(payload,
                Context(signature, link, profile, device, authority), sender));
        }
        finally
        {
            foreach (var section in sections) CryptographicOperations.ZeroMemory(section.Payload);
            if (objectBytes is not null) CryptographicOperations.ZeroMemory(objectBytes);
            if (payload is not null) CryptographicOperations.ZeroMemory(payload);
        }
    }

    /// <summary>Authenticate and validate the protected callable against the supplied contract and policy.</summary>
    public static void Validate(ConfidentialCallableInterface signature, ReadOnlySpan<byte> envelope,
        ReadOnlySpan<byte> expectedDigest, ExtensionOpcodeLink link, ConfidentialProtectionProfile profile,
        ConfidentialRecipient device, ConfidentialRecipient authority,
        IConfidentialKemDecapsulator deviceProvider, IConfidentialKemDecapsulator authorityProvider,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize)
    {
        byte[] payload = PortableConfidentialProtection.Open(envelope, expectedDigest,
            Context(signature, link, profile, device, authority), deviceProvider, authorityProvider, authorize);
        try { ValidatePayload(payload, signature, link); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    internal static void ValidatePayload(ReadOnlySpan<byte> payload, ConfidentialCallableInterface signature,
        ExtensionOpcodeLink link)
    {
        var reader = new Reader(payload);
        if (!reader.Take(4).SequenceEqual("UBCS"u8) || reader.U32() != 0)
            throw new InvalidDataException("Invalid confidential source payload.");
        var sections = new SortedDictionary<ushort, byte[]> { [1] = "{}"u8.ToArray() };
        byte[]? image = null;
        try
        {
            foreach (ushort kind in TableKinds) sections.Add(kind, reader.Frame().ToArray());
            var functions = PortableCodeObject.Decode(reader.Frame(), link);
            if (!reader.End || functions.Count != 1 ||
                functions[0].Any(x => x is not FixedRelocatableInstruction))
                throw new InvalidDataException("Expected exactly one fixed-ISA protected callable.");
            sections.Add(0x16, PortableBinaryCodec.EncodeInstructions(functions[0]
                .Cast<FixedRelocatableInstruction>().Select(x => x.Instruction).ToArray()));
            // Reconstruct a private verifier input with an empty non-source AST.
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("UBCM"u8); writer.Write((ushort)0); writer.Write((ushort)0);
            writer.Write((uint)sections.Count);
            foreach (var section in sections)
            {
                writer.Write(section.Key); writer.Write((ushort)1);
                writer.Write((ulong)section.Value.Length); writer.Write(section.Value);
            }
            writer.Flush(); image = stream.ToArray();
            PortableBinaryVerifier.Verify(image, PortableExecutionProfile.DirectOnly);
            var executable = PortableBinaryCodec.Decode(image).Executable
                ?? throw new InvalidDataException("Missing protected executable tables.");
            if (executable.Functions.Count != 1 || executable.Imports.Count != 0 || executable.Exports.Count != 0)
                throw new InvalidDataException("Confidential callable must be self-contained.");
            var fn = executable.Functions[0];
            bool Matches(uint index, PrimitiveType expected)
            {
                var type = executable.Types[(int)index];
                return type.Primitive == expected && type.Modifiers == TypeModifiers.None &&
                    type.FixedArraySize == 1 && type.NameStringIndex is null;
            }
            if (!Matches(fn.ReturnTypeIndex, signature.ReturnType) ||
                fn.ArgumentTypeIndices.Count != signature.Arguments.Count ||
                fn.ArgumentTypeIndices.Where((index, i) => !Matches(index, signature.Arguments[i])).Any())
                throw new InvalidDataException("Protected callable does not match its public signature.");
        }
        finally
        {
            foreach (var section in sections.Values) CryptographicOperations.ZeroMemory(section);
            if (image is not null) CryptographicOperations.ZeroMemory(image);
        }
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        internal bool End => remaining.IsEmpty;
        internal ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > remaining.Length) throw new InvalidDataException("Truncated confidential source payload.");
            var value = remaining[..length]; remaining = remaining[length..]; return value;
        }
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ReadOnlySpan<byte> Frame()
        {
            uint length = U32();
            if (length > (uint)remaining.Length) throw new InvalidDataException("Invalid confidential payload frame.");
            return Take((int)length);
        }
    }
}
