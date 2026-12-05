using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ubytec.Language.AST;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Scopes;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Action = Ubytec.Language.HighLevel.Action;

namespace Ubytec.Language.Portable;

/// <summary>Public callable interface associated with an opaque module slot.</summary>
/// <param name="Slot">Module slot ordinal.</param>
/// <param name="Interface">Public callable contract.</param>
[CLSCompliant(false)]
public sealed record ConfidentialPublicEntry(uint Slot, ConfidentialCallableInterface Interface);
/// <summary>Exact module-relative call site and target slot.</summary>
/// <param name="CallerSlot">Calling module slot.</param>
/// <param name="InstructionOrdinal">Instruction ordinal in the caller.</param>
/// <param name="TargetSlot">Target module slot.</param>
[CLSCompliant(false)]
public readonly record struct ConfidentialCallSite(uint CallerSlot, uint InstructionOrdinal, uint TargetSlot);

/// <summary>Exact private-origin call grant expressed in semantic declaration identities,
/// not a guest-visible address. Only trusted host policy may issue these grants.</summary>
[CLSCompliant(false)]
public readonly record struct ConfidentialProtectedCallGrant(Guid CallerId, uint InstructionOrdinal, Guid TargetId);

internal sealed record ConfidentialCatalogEntry(ConfidentialCallableInterface Interface, TypeModifiers Modifiers);
internal sealed record ConfidentialVerifiedCatalog(
    IReadOnlyList<ConfidentialCatalogEntry> Entries,
    IReadOnlyDictionary<ConfidentialProtectedCallGrant, ConfidentialCallSite> ProtectedCalls);

/// <summary>Non-executable mixed-module projection. Clear code is in module coordinates;
/// private tables and secret bodies share one explicitly selected protection group.
/// No invocation authority is conveyed by a slot or call site.</summary>
public sealed class ConfidentialMixedModule
{
    private readonly byte[][] clear;
    private readonly byte[] envelope, manifest;
    internal ConfidentialMixedModule(byte[][] clear, ConfidentialPublicEntry[] entries,
        ConfidentialCallSite[] sites, byte[] envelope, byte[] manifest)
    {
        this.clear = clear.Select(x => x.ToArray()).ToArray();
        this.envelope = envelope.ToArray();
        this.manifest = manifest.ToArray();
        PublicEntries = Array.AsReadOnly(entries.ToArray());
        BoundaryCalls = Array.AsReadOnly(sites.ToArray());
    }

    /// <summary>Number of slots in the mixed module.</summary>
    public int SlotCount => clear.Length;
    /// <summary>Public entry declarations; not invocation capabilities.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<ConfidentialPublicEntry> PublicEntries { get; }
    /// <summary>Recorded module-relative boundary call sites.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<ConfidentialCallSite> BoundaryCalls { get; }
    /// <summary>Determine whether a slot has no clear code body.</summary>
    [CLSCompliant(false)]
    public bool IsProtected(uint slot) => clear[checked((int)slot)].Length == 0;
    /// <summary>Return a copy of the clear code representation for the selected slot.</summary>
    [CLSCompliant(false)]
    public byte[] ExportClearCode(uint slot) => clear[checked((int)slot)].ToArray();
    /// <summary>Return a copy of the encrypted protection group.</summary>
    public byte[] ExportEnvelope() => envelope.ToArray();
    /// <summary>Return a copy of the public mixed-module manifest.</summary>
    public byte[] ExportManifest() => manifest.ToArray();
    /// <summary>Exact artifact identity; authenticate independently before consuming.</summary>
    public byte[] ExportDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-UBCG-ARTIFACT-V0\0"u8);
        hash.AppendData(SHA256.HashData(manifest));
        hash.AppendData(SHA256.HashData(envelope));
        return hash.GetHashAndReset();
    }
}

/// <summary>Compiler and verifier for mixed clear and protected callable packages.</summary>
public static class ConfidentialMixedModuleCompiler
{
    private static readonly ushort[] Tables = [0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x18];
    private const int MaxSlots = 4096;

    /// <summary>Compile a mixed-module projection under the specified protection policy.</summary>
    public static ConfidentialMixedModule Compile(string source, string authority,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile, ConfidentialRecipient device,
        ConfidentialRecipient authorizer, IConfidentialKemEncapsulator sender) =>
        WithSourceProjection(source, authority, (image, executable, catalog, clear, entries, sites, manifest, privateTables) =>
        {
            byte[]? objectBytes = null, payload = null;
            try
            {
                var hidden = executable.Functions.Where((_, i) => clear[i].Length == 0)
                    .Select(fn => (IReadOnlyList<RelocatableInstruction>)fn.Instructions
                        .Select(x => (RelocatableInstruction)new FixedRelocatableInstruction(x)).ToArray()).ToArray();
                objectBytes = PortableCodeObject.Encode(hidden, link);
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                writer.Write("UBCG"u8); writer.Write(1u);
                writer.Write((uint)catalog.Length);
                foreach (var entry in catalog)
                {
                    writer.Write((uint)entry.Modifiers);
                    Frame(writer, entry.Interface.ExportCanonical());
                }
                foreach (ushort kind in Tables) Frame(writer, privateTables[kind]);
                Frame(writer, objectBytes); writer.Flush();
                if (stream.Length > PortableConfidentialEnvelope.MaxPayloadBytes)
                    throw new InvalidDataException("Protected group exceeds envelope limit.");
                payload = stream.ToArray();
                var context = Context(manifest, link, profile, device, authorizer);
                byte[] envelope = PortableConfidentialProtection.Seal(payload, context, sender);
                return new ConfidentialMixedModule(clear, entries, sites, envelope, manifest);
            }
            finally
            {
                if (objectBytes is not null) CryptographicOperations.ZeroMemory(objectBytes);
                if (payload is not null) CryptographicOperations.ZeroMemory(payload);
            }
        });

    // Trusted authoring callback. The verified projection, private tables and
    // catalog must not escape; public consumers only return encrypted artifacts.
    internal static T WithSourceProjection<T>(string source, string authority,
        Func<byte[], PortableExecutableModule, ConfidentialCatalogEntry[], byte[][],
            ConfidentialPublicEntry[], ConfidentialCallSite[], byte[], SortedDictionary<ushort, byte[]>, T> consume)
    {
        var contracts = new ModuleContracts();
        string body = contracts.Read(source.ReplaceLineEndings("\n"));
        if (contracts.Imports.Count != 0 || contracts.Exports.Count != 0)
            throw new NotSupportedException("Mixed confidential v0 excludes boundary directives.");
        Module module = SourceCompiler.ParseReferenceDeclarations(body);
        int count = module.Functions.Length + module.Actions.Length;
        if (count is < 2 or > MaxSlots || module.Requires is {Length: > 0} ||
            module.Modifiers != TypeModifiers.None || module.LocalContext is not null ||
            module.GlobalContext is not null || module.Fields.Length + module.Properties.Length +
            module.Interfaces.Length + module.Classes.Length + module.Structs.Length +
            module.Records.Length + module.Enums.Length + module.SubModules.Length != 0)
            throw new NotSupportedException("Mixed confidential v0 requires a flat callable-only module.");

        var entries = new List<ConfidentialPublicEntry>();
        var flags = new List<TypeModifiers>();
        var catalog = new List<ConfidentialCatalogEntry>();
        var functions = new List<Func>();
        var actions = new List<Action>();
        void Declare(string name, Guid id, TypeModifiers modifiers, Argument[] args, UType result,
            LocalContext? locals, ConfidentialCallableKind kind)
        {
            var visibility = modifiers & DeclarationModifiers.Visibility;
            bool secret = (modifiers & TypeModifiers.Secret) != 0;
            if ((modifiers & ~(DeclarationModifiers.Visibility | TypeModifiers.Secret)) != 0 ||
                visibility is not (TypeModifiers.Public or TypeModifiers.Private or TypeModifiers.Internal or TypeModifiers.Protected or TypeModifiers.None) ||
                !secret && visibility != TypeModifiers.Public ||
                locals is { } local && (local.Functions.Length != 0 || local.Actions.Length != 0) ||
                !Plain(result, true) || args.Any(a => a.Modifiers != TypeModifiers.None || !Plain(a.Type, false)))
                throw new NotSupportedException("Mixed confidential v0 supports public clear and scalar secret top-level callables only.");
            uint slot = (uint)flags.Count;
            flags.Add(modifiers);
            var signature = new ConfidentialCallableInterface(authority, module.Name, module.Version, id, name,
                kind, result.Type, args.Select(a => a.Type.Type));
            catalog.Add(new(signature, modifiers));
            if (visibility == TypeModifiers.Public)
                entries.Add(new(slot, signature));
        }

        foreach (var f in module.Functions)
        {
            Declare(f.Name, f.ID, f.Modifiers, f.Arguments, f.ReturnType, f.Locals, ConfidentialCallableKind.Function);
            functions.Add(new(f.Name, f.ReturnType, f.ID, f.Arguments, f.Locals, TypeModifiers.Public, f.Definition));
        }
        foreach (var a in module.Actions)
        {
            Declare(a.Name, a.ID, a.Modifiers, a.Arguments, new UType(PrimitiveType.Void), a.Locals, ConfidentialCallableKind.Action);
            actions.Add(new(a.Name, a.ID, a.Arguments, a.Locals, TypeModifiers.Public, a.Definition));
        }
        bool[] protectedSlots = flags.Select(x => (x & TypeModifiers.Secret) != 0).ToArray();
        if (!protectedSlots.Contains(true) || !protectedSlots.Contains(false))
            throw new NotSupportedException("Expected both clear and secret declarations.");
        var projection = new Module(module.Name, module.Version, [], module.Author, [], [],
            functions.ToArray(), actions.ToArray(), [], [], [], [], [], [], module.ID);
        var sections = IndexedExecutableFormat.EncodeSections(projection, PortableModuleContracts.Empty,
            PortableExecutionProfile.DirectOnly);
        byte[]? verification = null;
        var privateTables = new SortedDictionary<ushort, byte[]>();
        try
        {
            foreach (var section in sections) privateTables.Add((ushort)section.Kind, section.Payload);
            verification = Image(privateTables);
            PortableBinaryVerifier.Verify(verification, PortableExecutionProfile.DirectOnly);
            var executable = PortableBinaryCodec.Decode(verification).Executable!;
            if (executable.Functions.Count != count)
                throw new InvalidDataException("Unexpected callable projection.");
            // Top-level declarations share the exact module owner. No inferred derivation.
            foreach (var fn in executable.Functions)
                foreach (var call in fn.Instructions.OfType<PortableCallInstruction>())
                    if (call.TargetKind != PortableCallTargetKind.LocalFunction ||
                        ContextualAccess.EvaluateVisibility(flags[(int)call.TargetIndex],
                            new(SameModule: true, SameOwner: true)) != ContextAccessDecision.Allowed)
                        throw new InvalidDataException("Inaccessible mixed module target.");

            var clear = new byte[count][];
            for (int i = 0; i < count; i++)
                clear[i] = protectedSlots[i] ? [] : PortableBinaryCodec.EncodeInstructions(executable.Functions[i].Instructions);
            var sites = BoundarySites(executable, protectedSlots);
            byte[] manifest = Manifest(clear, entries);
            return consume(verification, executable, catalog.ToArray(), clear, entries.ToArray(), sites, manifest, privateTables);
        }
        finally
        {
            foreach (var section in sections) CryptographicOperations.ZeroMemory(section.Payload);
            if (verification is not null) CryptographicOperations.ZeroMemory(verification);
        }
    }

    /// <summary>Validate exact package identity, open the protection group, reconstruct
    /// the private verifier input and recheck public signatures and boundary call sites.
    /// Never return an executable image or dispatch a call.</summary>
    public static void Validate(ConfidentialMixedModule module, ReadOnlySpan<byte> expectedDigest,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile, ConfidentialRecipient device,
        ConfidentialRecipient authority, IConfidentialKemDecapsulator deviceProvider,
        IConfidentialKemDecapsulator authorityProvider,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize)
    {
        _ = WithVerifiedImage(module, expectedDigest, link, profile, device, authority, deviceProvider,
            authorityProvider, authorize, (_, _) => true);
    }

    // Trusted host only. The image is ephemeral and must not escape the callback.
    internal static T WithVerifiedImage<T>(ConfidentialMixedModule module, ReadOnlySpan<byte> expectedDigest,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile, ConfidentialRecipient device,
        ConfidentialRecipient authority, IConfidentialKemDecapsulator deviceProvider,
        IConfidentialKemDecapsulator authorityProvider,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize,
        Func<byte[], ConfidentialVerifiedCatalog, T> useVerifiedImage)
    {
        if (expectedDigest.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(expectedDigest, module.ExportDigest()))
            throw new CryptographicException("Mixed module identity mismatch.");
        byte[] manifest = module.ExportManifest(), envelope = module.ExportEnvelope();
        byte[][] clear = Enumerable.Range(0, module.SlotCount).Select(i => module.ExportClearCode((uint)i)).ToArray();
        if (!manifest.AsSpan().SequenceEqual(Manifest(clear, module.PublicEntries)))
            throw new InvalidDataException("Mixed module public manifest mismatch.");
        byte[] payload = PortableConfidentialProtection.Open(envelope, SHA256.HashData(envelope),
            Context(manifest, link, profile, device, authority), deviceProvider, authorityProvider, authorize);
        var sections = new SortedDictionary<ushort, byte[]>();
        byte[]? image = null;
        try
        {
            var reader = new Reader(payload);
            if (!reader.Take(4).SequenceEqual("UBCG"u8) || reader.U32() != 1)
                throw new InvalidDataException("Invalid protected group framing.");
            if (reader.U32() != (uint)clear.Length)
                throw new InvalidDataException("Protected catalog count mismatch.");
            var catalog = new ConfidentialCatalogEntry[clear.Length];
            for (int i = 0; i < catalog.Length; i++)
            {
                var modifiers = (TypeModifiers)reader.U32();
                catalog[i] = new(ConfidentialCallableInterface.DecodeCanonical(reader.Frame()), modifiers);
            }
            foreach (ushort kind in Tables) sections.Add(kind, reader.Frame().ToArray());
            var hidden = PortableCodeObject.Decode(reader.Frame(), link);
            bool[] protectedSlots = clear.Select(x => x.Length == 0).ToArray();
            if (!reader.End || hidden.Count != protectedSlots.Count(x => x))
                throw new InvalidDataException("Protected slot count mismatch.");
            using var code = new MemoryStream();
            int next = 0;
            var lengths = new int[clear.Length];
            for (int slot = 0; slot < clear.Length; slot++)
            {
                byte[] body = clear[slot];
                if (body.Length != 0) { lengths[slot] = body.Length; code.Write(body); continue; }
                var instructions = hidden[next++];
                if (instructions.Any(x => x is not FixedRelocatableInstruction))
                    throw new InvalidDataException("Mixed group requires fixed typed instructions.");
                byte[] bytes = PortableBinaryCodec.EncodeInstructions(instructions.Cast<FixedRelocatableInstruction>()
                    .Select(x => x.Instruction).ToArray());
                try { lengths[slot] = bytes.Length; code.Write(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                if (code.Length > PortableModuleFormat.MaxModuleBytes)
                    throw new InvalidDataException("Mixed code exceeds size limit.");
            }
            sections.Add(0x16, code.ToArray());
            image = Image(sections);
            PortableBinaryVerifier.Verify(image, PortableExecutionProfile.DirectOnly);
            var executable = PortableBinaryCodec.Decode(image).Executable!;
            if (executable.Functions.Count != clear.Length || executable.Imports.Count != 0 ||
                executable.Exports.Count != 0 || executable.Contexts.ParentFunctionIndices.Any(x => x != PortableContextTable.NoIndex))
                throw new InvalidDataException("Invalid mixed callable topology.");
            var publicEntries = module.PublicEntries.ToDictionary(x => x.Slot);
            var origin = catalog[0].Interface;
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            int publicCount = 0;
            for (int slot = 0; slot < catalog.Length; slot++)
            {
                var entry = catalog[slot];
                var signature = entry.Interface;
                var visibility = entry.Modifiers & DeclarationModifiers.Visibility;
                bool secret = (entry.Modifiers & TypeModifiers.Secret) != 0;
                if ((entry.Modifiers & ~(DeclarationModifiers.Visibility | TypeModifiers.Secret)) != 0 ||
                    visibility is not (TypeModifiers.Public or TypeModifiers.Private or TypeModifiers.Internal or TypeModifiers.Protected or TypeModifiers.None) ||
                    secret != protectedSlots[slot] || !secret && visibility != TypeModifiers.Public ||
                    signature.Authority != origin.Authority || signature.Module != origin.Module ||
                    signature.Version != origin.Version || !ids.Add(signature.DeclarationId) || !names.Add(signature.Name))
                    throw new InvalidDataException("Invalid protected declaration catalog.");
                if (visibility == TypeModifiers.Public)
                {
                    publicCount++;
                    if (!publicEntries.TryGetValue((uint)slot, out var published) ||
                        !published.Interface.ExportCanonical().AsSpan().SequenceEqual(signature.ExportCanonical()))
                        throw new InvalidDataException("Protected catalog public entry mismatch.");
                }
                var fn = executable.Functions[slot];
                byte[] bodyBytes = PortableBinaryCodec.EncodeInstructions(fn.Instructions);
                try
                {
                    if (bodyBytes.Length != lengths[slot])
                        throw new InvalidDataException("Mixed body boundary mismatch.");
                }
                finally { CryptographicOperations.ZeroMemory(bodyBytes); }
                bool Matches(uint index, PrimitiveType primitive)
                {
                    var t = executable.Types[(int)index];
                    return t.Primitive == primitive && t.Modifiers == TypeModifiers.None &&
                        t.FixedArraySize == 1 && t.NameStringIndex is null;
                }
                if (!Matches(fn.ReturnTypeIndex, signature.ReturnType) ||
                    fn.ArgumentTypeIndices.Count != signature.Arguments.Count ||
                    fn.ArgumentTypeIndices.Where((x, i) => !Matches(x, signature.Arguments[i])).Any())
                    throw new InvalidDataException("Mixed declaration signature mismatch.");
            }
            if (publicCount != publicEntries.Count ||
                !module.BoundaryCalls.SequenceEqual(BoundarySites(executable, protectedSlots)))
                throw new InvalidDataException("Mixed public entry or boundary call plan mismatch.");
            var privateSites = new Dictionary<ConfidentialProtectedCallGrant, ConfidentialCallSite>();
            for (int caller = 0; caller < catalog.Length; caller++)
            {
                var ops = executable.Functions[caller].Instructions;
                for (int ordinal = 0; ordinal < ops.Count; ordinal++)
                {
                    if (ops[ordinal] is not PortableCallInstruction call) continue;
                    if (call.TargetKind != PortableCallTargetKind.LocalFunction ||
                        ContextualAccess.EvaluateVisibility(catalog[(int)call.TargetIndex].Modifiers,
                            new(SameModule: true, SameOwner: true)) != ContextAccessDecision.Allowed)
                        throw new InvalidDataException("Inaccessible protected declaration target.");
                    if (protectedSlots[caller] && protectedSlots[(int)call.TargetIndex])
                        privateSites.Add(new(catalog[caller].Interface.DeclarationId, (uint)ordinal,
                            catalog[(int)call.TargetIndex].Interface.DeclarationId),
                            new((uint)caller, (uint)ordinal, call.TargetIndex));
                }
            }
            return useVerifiedImage(image, new(Array.AsReadOnly(catalog),
                new System.Collections.ObjectModel.ReadOnlyDictionary<ConfidentialProtectedCallGrant, ConfidentialCallSite>(privateSites)));
        }
        finally
        {
            foreach (var section in sections.Values) CryptographicOperations.ZeroMemory(section);
            if (image is not null) CryptographicOperations.ZeroMemory(image);
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private static bool Plain(UType type, bool allowVoid) => type.Modifiers == TypeModifiers.None &&
        type.FixedArraySize == 1 && type.DesignationDepth == 0 &&
        ConfidentialCallableInterface.Allowed(type.Type, allowVoid);

    private static ConfidentialCallSite[] BoundarySites(PortableExecutableModule executable, bool[] protectedSlots)
    {
        var sites = new List<ConfidentialCallSite>();
        for (int i = 0; i < protectedSlots.Length; i++)
        {
            if (protectedSlots[i]) continue; // do not expose private control flow
            var ops = executable.Functions[i].Instructions;
            for (int j = 0; j < ops.Count; j++)
                if (ops[j] is PortableCallInstruction { TargetKind: PortableCallTargetKind.LocalFunction } call &&
                    protectedSlots[(int)call.TargetIndex])
                    sites.Add(new((uint)i, (uint)j, call.TargetIndex));
        }
        return sites.ToArray();
    }

    internal static byte[] Manifest(byte[][] clear, IReadOnlyList<ConfidentialPublicEntry> entries)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("UBYTEC-UBCG-MANIFEST-V0\0"u8);
        writer.Write((uint)clear.Length);
        foreach (var body in clear)
        {
            writer.Write((byte)(body.Length == 0 ? 1 : 0));
            if (body.Length != 0) writer.Write(SHA256.HashData(body));
        }
        writer.Write((uint)entries.Count);
        foreach (var entry in entries)
        {
            writer.Write(entry.Slot);
            Frame(writer, entry.Interface.ExportCanonical());
        }
        writer.Flush(); return stream.ToArray();
    }

    private static ConfidentialProtectionContext Context(byte[] manifest, ExtensionOpcodeLink link,
        ConfidentialProtectionProfile profile, ConfidentialRecipient device, ConfidentialRecipient authority)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-UBCG-CONTEXT-V0\0"u8);
        hash.AppendData(SHA256.HashData(manifest));
        hash.AppendData(PortableCodeObject.ContextDigest(link));
        return new(hash.GetHashAndReset(), profile, device, authority);
    }

    private static byte[] Image(SortedDictionary<ushort, byte[]> sections)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("UBCM"u8); writer.Write((ushort)0); writer.Write((ushort)0);
        writer.Write((uint)sections.Count + 1); writer.Write((ushort)1); writer.Write((ushort)1);
        writer.Write(2UL); writer.Write("{}"u8);
        foreach (var section in sections)
        {
            writer.Write(section.Key); writer.Write((ushort)1);
            writer.Write((ulong)section.Value.Length); writer.Write(section.Value);
        }
        writer.Flush();
        if (stream.Length > PortableModuleFormat.MaxModuleBytes)
            throw new InvalidDataException("Mixed verification image exceeds size limit.");
        return stream.ToArray();
    }

    private static void Frame(BinaryWriter writer, byte[] data)
    { writer.Write((uint)data.Length); writer.Write(data); }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> rest = data;
        internal bool End => rest.IsEmpty;
        internal ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > rest.Length) throw new InvalidDataException("Truncated protected group.");
            var bytes = rest[..length]; rest = rest[length..]; return bytes;
        }
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ReadOnlySpan<byte> Frame()
        {
            uint length = U32();
            if (length > (uint)rest.Length) throw new InvalidDataException("Invalid protected group frame.");
            return Take((int)length);
        }
    }
}
