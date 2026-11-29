using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Operations;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Portable;

/// <summary>Independent recipient policy selected by trusted authoring code.</summary>
public sealed record ConfidentialEntityPolicy(ConfidentialProtectionProfile Profile,
    ConfidentialRecipient Device, ConfidentialRecipient Authority);

public sealed record ConfidentialEntityOpenPolicy(ConfidentialEntityPolicy Policy,
    IConfidentialKemDecapsulator Device, IConfidentialKemDecapsulator Authority,
    Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> Authorize);

/// <summary>Non-executable package with separately encrypted directory and code bodies.
/// Opaque slot positions and encrypted sizes are visible, not private identities.</summary>
public sealed class ConfidentialPartitionedModule
{
    private readonly byte[] sourcePin, manifest, directory;
    private readonly SortedDictionary<uint, byte[]> bodies;
    internal ConfidentialPartitionedModule(byte[] sourcePin, byte[] manifest, byte[] directory,
        SortedDictionary<uint, byte[]> bodies)
    {
        this.sourcePin = sourcePin.ToArray(); this.manifest = manifest.ToArray();
        this.directory = directory.ToArray();
        this.bodies = new();
        foreach (var body in bodies) this.bodies.Add(body.Key, body.Value.ToArray());
        ProtectedSlots = Array.AsReadOnly(this.bodies.Keys.ToArray());
    }
    public IReadOnlyList<uint> ProtectedSlots { get; }
    public byte[] ExportSourcePin() => sourcePin.ToArray();
    public byte[] ExportManifest() => manifest.ToArray();
    public byte[] ExportDirectory() => directory.ToArray();
    public byte[] ExportEntity(uint slot) => bodies.TryGetValue(slot, out var body)
        ? body.ToArray() : throw new InvalidDataException("Unknown protected slot.");
    public byte[] ExportDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-PARTITIONED-ARTIFACT-V0\0"u8);
        hash.AppendData(sourcePin);
        hash.AppendData(SHA256.HashData(manifest));
        hash.AppendData(SHA256.HashData(directory));
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)bodies.Count); hash.AppendData(word);
        foreach (var body in bodies)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, body.Key); hash.AppendData(word);
            hash.AppendData(SHA256.HashData(body.Value));
        }
        return hash.GetHashAndReset();
    }
}

/// <summary>Trusted offline repartitioning and selective verification, not runtime admission.
/// The directory holds a trap-only projection of secret bodies, shared metadata and catalog.
/// Distinct authority keys are required across the directory and all protected entities;
/// device recipients may be shared. No unselected body is opened during validation.</summary>
public static class ConfidentialEntityPartitioner
{
    public static ConfidentialPartitionedModule Partition(ConfidentialMixedModule source,
        ReadOnlySpan<byte> expectedSourceDigest, ExtensionOpcodeLink link,
        ConfidentialEntityOpenPolicy sourcePolicy, ConfidentialEntityPolicy directoryPolicy,
        Func<ConfidentialCallableInterface, ConfidentialEntityPolicy> selectEntityPolicy,
        IConfidentialKemEncapsulator sender)
    {
        ArgumentNullException.ThrowIfNull(selectEntityPolicy);
        byte[] pin = expectedSourceDigest.ToArray(), manifest = source.ExportManifest();
        return ConfidentialMixedModuleCompiler.WithVerifiedImage(source, pin, link,
            sourcePolicy.Policy.Profile, sourcePolicy.Policy.Device, sourcePolicy.Policy.Authority,
            sourcePolicy.Device, sourcePolicy.Authority, sourcePolicy.Authorize, (image, catalog) =>
            {
                var decoded = PortableBinaryCodec.Decode(image);
                var executable = decoded.Executable!;
                var slots = Enumerable.Range(0, source.SlotCount).Where(i => source.IsProtected((uint)i)).ToArray();
                var policies = new Dictionary<uint, ConfidentialEntityPolicy>();
                var authorityIds = new HashSet<string>(StringComparer.Ordinal) { directoryPolicy.Authority.KeyId };
                // Prevent an authority key from appearing as any device key, too.
                var deviceIds = new HashSet<string>(StringComparer.Ordinal) { directoryPolicy.Device.KeyId };
                foreach (int i in slots)
                {
                    var policy = selectEntityPolicy(catalog.Entries[i].Interface)
                        ?? throw new InvalidDataException("Missing entity protection policy.");
                    if (!authorityIds.Add(policy.Authority.KeyId))
                        throw new InvalidDataException("Partition requires distinct authority keys.");
                    deviceIds.Add(policy.Device.KeyId);
                    policies.Add((uint)i, policy);
                }
                if (authorityIds.Overlaps(deviceIds))
                    throw new InvalidDataException("Device and authority key roles must be disjoint.");
                var stubs = executable.Functions.Select((fn, i) => source.IsProtected((uint)i)
                    ? fn with { Instructions = [new PortableOperandFreeInstruction(TRAP.OP)] } : fn).ToArray();
                byte[] template = PortableBinaryCodec.Encode(decoded with
                    { Executable = executable with { Functions = stubs } });
                byte[]? directoryPlain = null;
                try
                {
                    PortableBinaryVerifier.Verify(template, PortableExecutionProfile.DirectOnly);
                    using var stream = new MemoryStream();
                    using var writer = new BinaryWriter(stream);
                    writer.Write("UBCD"u8); writer.Write(0u);
                    writer.Write((uint)catalog.Entries.Count);
                    foreach (var entry in catalog.Entries)
                    {
                        writer.Write((uint)entry.Modifiers);
                        WriteFrame(writer, entry.Interface.ExportCanonical());
                    }
                    WriteFrame(writer, template); writer.Flush();
                    directoryPlain = stream.ToArray();
                    byte[] directory = PortableConfidentialProtection.Seal(directoryPlain,
                        Context(pin, manifest, link, directoryPolicy, null, null), sender);
                    byte[] directoryDigest = SHA256.HashData(directory);
                    var bodies = new SortedDictionary<uint, byte[]>();
                    foreach (int i in slots)
                    {
                        var instructions = executable.Functions[i].Instructions
                            .Select(x => (RelocatableInstruction)new FixedRelocatableInstruction(x)).ToArray();
                        byte[] obj = PortableCodeObject.Encode([instructions], link);
                        try
                        {
                            bodies.Add((uint)i, PortableConfidentialProtection.Seal(obj,
                                Context(pin, manifest, link, policies[(uint)i], (uint)i, directoryDigest), sender));
                        }
                        finally { CryptographicOperations.ZeroMemory(obj); }
                    }
                    return new ConfidentialPartitionedModule(pin, manifest, directory, bodies);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(template);
                    if (directoryPlain is not null) CryptographicOperations.ZeroMemory(directoryPlain);
                }
            });
    }

    /// <summary>Verify only the selected body against the authenticated directory.
    /// Other bodies remain encrypted and their verifier substitutes are TRAP.
    /// Successful validation does not admit any invocation.</summary>
    public static void ValidateEntity(ConfidentialPartitionedModule package, ReadOnlySpan<byte> expectedDigest,
        uint slot, Guid expectedDeclarationId, ExtensionOpcodeLink link,
        ConfidentialEntityOpenPolicy directoryPolicy, ConfidentialEntityOpenPolicy entityPolicy)
    {
        if (expectedDigest.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(expectedDigest, package.ExportDigest()))
            throw new CryptographicException("Partitioned artifact identity mismatch.");
        byte[] body = package.ExportEntity(slot), directory = package.ExportDirectory();
        byte[] pin = package.ExportSourcePin(), manifest = package.ExportManifest();
        byte[] directoryDigest = SHA256.HashData(directory);
        byte[] plain = Open(directory, Context(pin, manifest, link, directoryPolicy.Policy, null, null), directoryPolicy);
        byte[]? template = null, obj = null, rebuilt = null;
        try
        {
            var reader = new Reader(plain);
            if (!reader.Take(4).SequenceEqual("UBCD"u8) || reader.U32() != 0)
                throw new InvalidDataException("Invalid partition directory.");
            uint count = reader.U32();
            if (count is < 2 or > 4096 || slot >= count)
                throw new InvalidDataException("Invalid partition catalog count.");
            var protectedSlots = new List<uint>();
            var ids = new HashSet<Guid>();
            ConfidentialCallableInterface? selected = null;
            for (uint i = 0; i < count; i++)
            {
                var modifiers = (Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers)reader.U32();
                var signature = ConfidentialCallableInterface.DecodeCanonical(reader.Frame());
                if (!ids.Add(signature.DeclarationId)) throw new InvalidDataException("Duplicate directory identity.");
                if ((modifiers & Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.Secret) != 0)
                    protectedSlots.Add(i);
                if (i == slot) selected = signature;
            }
            if (!protectedSlots.SequenceEqual(package.ProtectedSlots) || selected!.DeclarationId != expectedDeclarationId)
                throw new CryptographicException("Partition entity identity mismatch.");
            template = reader.Frame().ToArray();
            if (!reader.End) throw new InvalidDataException("Trailing directory bytes.");
            PortableBinaryVerifier.Verify(template, PortableExecutionProfile.DirectOnly);
            var decoded = PortableBinaryCodec.Decode(template);
            var executable = decoded.Executable!;
            if (executable.Functions.Count != count || executable.Imports.Count != 0 ||
                executable.Exports.Count != 0 || executable.Contexts.ParentFunctionIndices.Any(x => x != PortableContextTable.NoIndex))
                throw new InvalidDataException("Invalid partition topology.");
            foreach (uint i in protectedSlots)
            {
                var ops = executable.Functions[(int)i].Instructions;
                if (ops.Count != 1 || ops[0] is not PortableOperandFreeInstruction trap || trap.OpCode != TRAP.OP)
                    throw new InvalidDataException("Directory contains an unprotected secret body.");
            }
            var fn = executable.Functions[(int)slot];
            bool Matches(uint index, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType expected)
            {
                var type = executable.Types[(int)index];
                return type.Primitive == expected && (uint)type.Modifiers == 0 &&
                    type.FixedArraySize == 1 && type.NameStringIndex is null;
            }
            if (!Matches(fn.ReturnTypeIndex, selected.ReturnType) ||
                fn.ArgumentTypeIndices.Count != selected.Arguments.Count ||
                fn.ArgumentTypeIndices.Where((x,i) => !Matches(x,selected.Arguments[i])).Any())
                throw new InvalidDataException("Partition signature mismatch.");
            obj = Open(body, Context(pin, manifest, link, entityPolicy.Policy, slot, directoryDigest), entityPolicy);
            var functions = PortableCodeObject.Decode(obj, link);
            if (functions.Count != 1 || functions[0].Any(x => x is not FixedRelocatableInstruction))
                throw new InvalidDataException("Invalid partition code object.");
            var restored = executable.Functions.ToArray();
            restored[(int)slot] = fn with { Instructions = functions[0].Cast<FixedRelocatableInstruction>()
                .Select(x => x.Instruction).ToArray() };
            rebuilt = PortableBinaryCodec.Encode(decoded with { Executable = executable with { Functions = restored } });
            PortableBinaryVerifier.Verify(rebuilt, PortableExecutionProfile.DirectOnly);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (template is not null) CryptographicOperations.ZeroMemory(template);
            if (obj is not null) CryptographicOperations.ZeroMemory(obj);
            if (rebuilt is not null) CryptographicOperations.ZeroMemory(rebuilt);
        }
    }

    private static byte[] Open(byte[] envelope, ConfidentialProtectionContext context, ConfidentialEntityOpenPolicy policy) =>
        PortableConfidentialProtection.Open(envelope, SHA256.HashData(envelope), context,
            policy.Device, policy.Authority, policy.Authorize);

    private static ConfidentialProtectionContext Context(byte[] sourcePin, byte[] manifest,
        ExtensionOpcodeLink link, ConfidentialEntityPolicy policy, uint? slot, byte[]? directoryDigest)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-PARTITIONED-CONTEXT-V0\0"u8);
        hash.AppendData(sourcePin); hash.AppendData(SHA256.HashData(manifest));
        hash.AppendData(PortableCodeObject.ContextDigest(link));
        hash.AppendData(new byte[] { slot.HasValue ? (byte)1 : (byte)0 });
        if (slot.HasValue)
        {
            Span<byte> word = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(word, slot.Value);
            hash.AppendData(word); hash.AppendData(directoryDigest!);
        }
        return new(hash.GetHashAndReset(), policy.Profile, policy.Device, policy.Authority);
    }

    private static void WriteFrame(BinaryWriter writer, byte[] bytes)
    { writer.Write((uint)bytes.Length); writer.Write(bytes); }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> rest = data;
        internal bool End => rest.IsEmpty;
        internal ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > rest.Length) throw new InvalidDataException("Truncated partition directory.");
            var value = rest[..count]; rest = rest[count..]; return value;
        }
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ReadOnlySpan<byte> Frame()
        {
            uint count = U32();
            if (count > (uint)rest.Length) throw new InvalidDataException("Invalid directory frame.");
            return Take((int)count);
        }
    }
}
