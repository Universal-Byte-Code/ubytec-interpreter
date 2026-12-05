using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Operations;
using Ubytec.Language.HighLevel;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Portable;

/// <summary>Independent recipient policy selected by trusted authoring code.</summary>
public sealed record ConfidentialEntityPolicy(ConfidentialProtectionProfile Profile,
    ConfidentialRecipient Device, ConfidentialRecipient Authority);

/// <summary>Trusted policy and adapters for opening a protected partition.</summary>
/// <param name="Policy">Required recipient policy.</param>
/// <param name="Device">Device decapsulation adapter.</param>
/// <param name="Authority">Authority decapsulation adapter.</param>
/// <param name="Authorize">Trusted authorization callback.</param>
public sealed record ConfidentialEntityOpenPolicy(ConfidentialEntityPolicy Policy,
    IConfidentialKemDecapsulator Device, IConfidentialKemDecapsulator Authority,
    Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> Authorize)
{
    /// <summary>Required staging-memory policy for partition directory/body decryption.
    /// This does not protect later managed verifier and interpreter representations.</summary>
    public ConfidentialPlaintextMemory PlaintextMemory { get; init; } = ConfidentialPlaintextMemory.Managed;
}

internal sealed record ConfidentialEntitySelection(uint Slot, Guid DeclarationId, ConfidentialEntityOpenPolicy Policy);

/// <summary>Non-executable package with separately encrypted directory and code bodies.
/// Opaque slot positions and encrypted sizes are visible, not private identities.</summary>
[CLSCompliant(false)]
public abstract class ConfidentialPartitionSource
{
    private protected ConfidentialPartitionSource() { }
    /// <summary>Opaque protected slot positions in canonical order.</summary>
    public abstract IReadOnlyList<uint> ProtectedSlots { get; }
    /// <summary>Return the pinned source artifact identity.</summary>
    public abstract byte[] ExportSourcePin();
    /// <summary>Return the public partition manifest.</summary>
    public abstract byte[] ExportManifest();
    /// <summary>Return the encrypted partition directory.</summary>
    public abstract byte[] ExportDirectory();
    /// <summary>Return the encrypted body at the requested protected slot.</summary>
    public abstract byte[] ExportEntity(uint slot);
    /// <summary>Return the partitioned artifact identity.</summary>
    public abstract byte[] ExportDigest();
}

/// <summary>In-memory immutable partition package backed by defensive copies.</summary>
[CLSCompliant(false)]
public sealed class ConfidentialPartitionedModule : ConfidentialPartitionSource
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
    /// <summary>Opaque protected slot positions in canonical order.</summary>
    public override IReadOnlyList<uint> ProtectedSlots { get; }
    /// <summary>Return a copy of the source artifact pin.</summary>
    public override byte[] ExportSourcePin() => sourcePin.ToArray();
    /// <summary>Return a copy of the public manifest.</summary>
    public override byte[] ExportManifest() => manifest.ToArray();
    /// <summary>Return a copy of the encrypted directory.</summary>
    public override byte[] ExportDirectory() => directory.ToArray();
    /// <summary>Return a copy of an encrypted body or reject an unknown slot.</summary>
    public override byte[] ExportEntity(uint slot) => bodies.TryGetValue(slot, out var body)
        ? body.ToArray() : throw new InvalidDataException("Unknown protected slot.");
    /// <summary>Compute the domain-separated partitioned artifact digest.</summary>
    public override byte[] ExportDigest()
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
    /// <summary>Convert an authenticated mixed module into independently protected entity partitions.</summary>
    [CLSCompliant(false)]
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
                return SealProjection(image, catalog.Entries, pin, manifest, link,
                    directoryPolicy, selectEntityPolicy, sender);
            });
    }

    /// <summary>Direct source authoring. Never produces or opens a grouped
    /// protection envelope. The source pin is a fresh randomized origin
    /// commitment, not a digest of plaintext or a prior UBCG artifact.</summary>
    [CLSCompliant(false)]
    public static ConfidentialPartitionedModule Compile(string source, string authority,
        ExtensionOpcodeLink link, ConfidentialEntityPolicy directoryPolicy,
        Func<ConfidentialCallableInterface, ConfidentialEntityPolicy> selectEntityPolicy,
        IConfidentialKemEncapsulator sender)
    {
        ArgumentNullException.ThrowIfNull(selectEntityPolicy);
        return ConfidentialMixedModuleCompiler.WithSourceProjection(source, authority,
            (image, executable, catalog, clear, entries, sites, manifest, tables) =>
            {
                return SealProjection(image, catalog, null, manifest, link,
                    directoryPolicy, selectEntityPolicy, sender);
            });
    }

    private static ConfidentialPartitionedModule SealProjection(byte[] image,
        IReadOnlyList<ConfidentialCatalogEntry> catalog, byte[]? pin, byte[] manifest,
        ExtensionOpcodeLink link, ConfidentialEntityPolicy directoryPolicy,
        Func<ConfidentialCallableInterface, ConfidentialEntityPolicy> selectEntityPolicy,
        IConfidentialKemEncapsulator sender)
    {
        var decoded = PortableBinaryCodec.Decode(image);
        var executable = decoded.Executable!;
        var slots = Enumerable.Range(0, catalog.Count).Where(i => (catalog[i].Modifiers & TypeModifiers.Secret) != 0).ToArray();
        var publicManifest = ConfidentialPartitionCodec.ReadManifest(manifest);
        ConfidentialPartitionCodec.RequireDirectoryMatch(publicManifest, catalog, executable);
        executable = ConfidentialEntityLayout.Normalize(executable);
        decoded = decoded with { Executable = executable };
        byte[] normalizedImage = PortableBinaryCodec.Encode(decoded);
        try { PortableBinaryVerifier.Verify(normalizedImage, PortableExecutionProfile.DirectOnly); }
        finally { CryptographicOperations.ZeroMemory(normalizedImage); }
        var clear = executable.Functions.Select((fn, i) => slots.Contains(i)
            ? Array.Empty<byte>() : PortableBinaryCodec.EncodeInstructions(fn.Instructions)).ToArray();
        manifest = ConfidentialMixedModuleCompiler.Manifest(clear,
            catalog.Select((entry, i) => (entry, i))
                .Where(x => (x.entry.Modifiers & DeclarationModifiers.Visibility) == TypeModifiers.Public)
                .Select(x => new ConfidentialPublicEntry((uint)x.i, x.entry.Interface)).ToArray());
        if (pin is null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("UBYTEC-DIRECT-PARTITION-ORIGIN-V0\0"u8);
            hash.AppendData(RandomNumberGenerator.GetBytes(32));
            hash.AppendData(SHA256.HashData(manifest));
            hash.AppendData(PortableCodeObject.ContextDigest(link));
            pin = hash.GetHashAndReset();
        }
        var policies = new Dictionary<uint, ConfidentialEntityPolicy>();
        var authorityIds = new HashSet<string>(StringComparer.Ordinal) { directoryPolicy.Authority.KeyId };
        // Prevent an authority key from appearing as any device key, too.
        var deviceIds = new HashSet<string>(StringComparer.Ordinal) { directoryPolicy.Device.KeyId };
        foreach (int i in slots)
        {
            var policy = selectEntityPolicy(catalog[i].Interface)
                ?? throw new InvalidDataException("Missing entity protection policy.");
            if (!authorityIds.Add(policy.Authority.KeyId))
                throw new InvalidDataException("Partition requires distinct authority keys.");
            deviceIds.Add(policy.Device.KeyId);
            policies.Add((uint)i, policy);
        }
        if (authorityIds.Overlaps(deviceIds))
            throw new InvalidDataException("Device and authority key roles must be disjoint.");
        var stubs = executable.Functions.Select((fn, i) => (catalog[i].Modifiers & TypeModifiers.Secret) != 0
            ? fn with { LocalTypeIndices = [], Instructions = [new PortableOperandFreeInstruction(TRAP.OP)] } : fn).ToArray();
        byte[] template = PortableBinaryCodec.Encode(decoded with
            { Executable = executable with { Functions = stubs } });
        byte[]? directoryPlain = null;
        try
        {
            PortableBinaryVerifier.Verify(template, PortableExecutionProfile.DirectOnly);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("UBCD"u8); writer.Write(1u);
            writer.Write((uint)catalog.Count);
            foreach (var entry in catalog)
            {
                writer.Write((uint)entry.Modifiers);
                WriteFrame(writer, entry.Interface.ExportCanonical());
            }
            WriteFrame(writer, template); writer.Flush();
            if (stream.Length > PortableConfidentialEnvelope.MaxPayloadBytes)
                throw new InvalidDataException("Partition directory exceeds envelope limit.");
            directoryPlain = stream.ToArray();
            byte[] directory = PortableConfidentialProtection.Seal(directoryPlain,
                Context(pin, manifest, link, directoryPolicy, null, null), sender);
            byte[] directoryDigest = SHA256.HashData(directory);
            var bodies = new SortedDictionary<uint, byte[]>();
            long wireLength = 52L + manifest.Length + directory.Length;
            if (wireLength > ConfidentialPartitionCodec.MaxPackageBytes)
                throw new InvalidDataException("Partition exceeds package size limit.");
            foreach (int i in slots)
            {
                byte[] obj = ConfidentialEntityLayout.Encode(executable.Functions[i], link);
                try
                {
                    byte[] sealedBody = PortableConfidentialProtection.Seal(obj,
                        Context(pin, manifest, link, policies[(uint)i], (uint)i, directoryDigest), sender);
                    wireLength += 8L + sealedBody.Length;
                    if (wireLength > ConfidentialPartitionCodec.MaxPackageBytes)
                        throw new InvalidDataException("Partition exceeds package size limit.");
                    bodies.Add((uint)i, sealedBody);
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
    }

    /// <summary>Verify only the selected body against the authenticated directory.
    /// Other bodies remain encrypted and their verifier substitutes are TRAP.
    /// Successful validation does not admit any invocation.</summary>
    [CLSCompliant(false)]
    public static void ValidateEntity(ConfidentialPartitionSource package, ReadOnlySpan<byte> expectedDigest,
        uint slot, Guid expectedDeclarationId, ExtensionOpcodeLink link,
        ConfidentialEntityOpenPolicy directoryPolicy, ConfidentialEntityOpenPolicy entityPolicy)
    {
        _ = WithSelectedImage(package, expectedDigest, link, directoryPolicy,
            _ => [new ConfidentialEntitySelection(slot, expectedDeclarationId, entityPolicy)],
            (_, _, _, _, _) => true);
    }

    // Trusted host only. Selections are made after verifying the directory,
    // before any selected body opens. The callback must not retain plaintext.
    internal static T WithSelectedImage<T>(ConfidentialPartitionSource package,
        ReadOnlySpan<byte> expectedDigest, ExtensionOpcodeLink link,
        ConfidentialEntityOpenPolicy directoryPolicy,
        Func<IReadOnlyList<ConfidentialCatalogEntry>, IReadOnlyList<ConfidentialEntitySelection>> select,
        Func<byte[], IReadOnlyList<ConfidentialCatalogEntry>, IReadOnlySet<uint>, uint, byte[], T> useImage)
    {
        if (expectedDigest.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(expectedDigest, package.ExportDigest()))
            throw new CryptographicException("Partitioned artifact identity mismatch.");
        byte[] directory = package.ExportDirectory();
        byte[] pin = package.ExportSourcePin(), manifest = package.ExportManifest();
        var publicManifest = ConfidentialPartitionCodec.ReadManifest(manifest);
        if (!publicManifest.ProtectedSlots.SequenceEqual(package.ProtectedSlots))
            throw new InvalidDataException("Manifest protected slots mismatch.");
        byte[] directoryDigest = SHA256.HashData(directory);
        using var plain = Open(directory, Context(pin, manifest, link, directoryPolicy.Policy, null, null), directoryPolicy);
        byte[]? template = null, rebuilt = null;
        try
        {
            var reader = new Reader(plain.Span);
            if (!reader.Take(4).SequenceEqual("UBCD"u8))
                throw new InvalidDataException("Invalid partition directory.");
            uint directoryVersion = reader.U32();
            if (directoryVersion > 1) throw new InvalidDataException("Unsupported directory revision.");
            uint count = reader.U32();
            if (count is < 2 or > 4096)
                throw new InvalidDataException("Invalid partition catalog count.");
            var protectedSlots = new List<uint>();
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var catalog = new ConfidentialCatalogEntry[(int)count];
            for (uint i = 0; i < count; i++)
            {
                var modifiers = (TypeModifiers)reader.U32();
                var signature = ConfidentialCallableInterface.DecodeCanonical(reader.Frame());
                bool secret = (modifiers & TypeModifiers.Secret) != 0;
                var visibility = modifiers & DeclarationModifiers.Visibility;
                if (!ids.Add(signature.DeclarationId) || !names.Add(signature.Name) ||
                    (modifiers & ~(DeclarationModifiers.Visibility | TypeModifiers.Secret)) != 0 ||
                    visibility is not (TypeModifiers.Public or TypeModifiers.Private or TypeModifiers.Internal or TypeModifiers.Protected or TypeModifiers.None) ||
                    !secret && visibility != TypeModifiers.Public ||
                    i != 0 && (signature.Authority != catalog[0].Interface.Authority ||
                    signature.Module != catalog[0].Interface.Module || signature.Version != catalog[0].Interface.Version))
                    throw new InvalidDataException("Invalid partition catalog identity or visibility.");
                if (secret) protectedSlots.Add(i);
                catalog[(int)i] = new(signature, modifiers);
            }
            if (!protectedSlots.SequenceEqual(package.ProtectedSlots))
                throw new CryptographicException("Partition protected slot mismatch.");
            template = reader.Frame().ToArray();
            if (!reader.End) throw new InvalidDataException("Trailing directory bytes.");
            plain.Dispose(); // raw plaintext no longer needed, before executing any body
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
            for (int i = 0; i < catalog.Length; i++)
            {
                var signature = catalog[i].Interface;
                var fn = executable.Functions[i];
                bool Matches(uint index, PrimitiveType expected)
                {
                    var type = executable.Types[(int)index];
                    return type.Primitive == expected && type.Modifiers == TypeModifiers.None &&
                        type.FixedArraySize == 1 && type.NameStringIndex is null;
                }
                if (!Matches(fn.ReturnTypeIndex, signature.ReturnType) ||
                    fn.ArgumentTypeIndices.Count != signature.Arguments.Count ||
                    fn.ArgumentTypeIndices.Where((x,j) => !Matches(x,signature.Arguments[j])).Any())
                    throw new InvalidDataException("Partition signature mismatch.");
            }
            if (directoryVersion == 1) ConfidentialEntityLayout.RequireDirectory(executable, package.ProtectedSlots);
            ConfidentialPartitionCodec.RequireDirectoryMatch(publicManifest, catalog, executable);
            var entries = Array.AsReadOnly(catalog);
            var requests = select(entries).Take(catalog.Length + 1).ToArray();
            var selected = new HashSet<uint>();
            // Validate the entire selection before invoking any body provider.
            foreach (var request in requests)
                if (request.Slot >= count || !protectedSlots.Contains(request.Slot) ||
                    !selected.Add(request.Slot) ||
                    catalog[(int)request.Slot].Interface.DeclarationId != request.DeclarationId)
                    throw new CryptographicException("Partition entity identity mismatch.");
            var restored = executable.Functions.ToArray();
            foreach (var request in requests.OrderBy(x => x.Slot))
            {
                byte[] envelope = package.ExportEntity(request.Slot);
                using var obj = Open(envelope, Context(pin, manifest, link, request.Policy.Policy,
                    request.Slot, directoryDigest), request.Policy);
                restored[(int)request.Slot] = ConfidentialEntityLayout.Restore(restored[(int)request.Slot],
                    obj.Span, link, directoryVersion);
            }
            rebuilt = PortableBinaryCodec.Encode(decoded with { Executable = executable with { Functions = restored } });
            PortableBinaryVerifier.Verify(rebuilt, PortableExecutionProfile.DirectOnly);
            return useImage(rebuilt, entries, selected, directoryVersion, directoryDigest);
        }
        finally
        {
            if (template is not null) CryptographicOperations.ZeroMemory(template);
            if (rebuilt is not null) CryptographicOperations.ZeroMemory(rebuilt);
        }
    }

    // Called only by trusted lazy admission after the directory and package
    // have been authenticated. Return a fresh verifier image for one body.
    internal static ConfidentialPlaintextBuffer OpenResidentImage(ConfidentialPartitionSource package, byte[] directoryImage,
        uint slot, ExtensionOpcodeLink link, ConfidentialEntityOpenPolicy policy, uint directoryVersion,
        byte[] directoryDigest)
    {
        if (!package.ProtectedSlots.Contains(slot))
            throw new InvalidDataException("Unknown resident slot.");
        byte[] envelope = package.ExportEntity(slot);
        using var obj = Open(envelope, Context(package.ExportSourcePin(), package.ExportManifest(), link,
            policy.Policy, slot, directoryDigest), policy);
        try
        {
            return ConfidentialResidentImage.RebuildOwned(directoryImage, slot, obj.ReadOnlySpan, link, directoryVersion, policy.PlaintextMemory);
        }
        finally { GC.KeepAlive(obj); }
    }

    private static ConfidentialPlaintextBuffer Open(byte[] envelope, ConfidentialProtectionContext context,
        ConfidentialEntityOpenPolicy policy) =>
        PortableConfidentialProtection.OpenOwned(envelope, SHA256.HashData(envelope), context,
            policy.Device, policy.Authority, policy.Authorize, policy.PlaintextMemory);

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
