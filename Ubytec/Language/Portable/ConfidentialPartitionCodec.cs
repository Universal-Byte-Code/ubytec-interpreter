using System.Buffers.Binary;
using System.Security.Cryptography;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Ubytec.Language.HighLevel;

namespace Ubytec.Language.Portable;

/// <summary>UBCP v0: canonical encrypted partition transport, never executable
/// admission. The expected artifact digest must come from trusted custody.</summary>
public static class ConfidentialPartitionCodec
{
    /// <summary>Maximum serialized partition package size in bytes.</summary>
    public const int MaxPackageBytes = 64 * 1024 * 1024;
    /// <summary>Maximum serialized manifest size in bytes.</summary>
    public const int MaxManifestBytes = 16 * 1024 * 1024;
    private const int MaxSlots = 4096;
    private const int EnvelopeOverhead = PortableConfidentialEnvelope.HeaderBytes + 64;
    internal const int MaxEnvelopeBytes = EnvelopeOverhead + PortableConfidentialEnvelope.MaxPayloadBytes;

    /// <summary>Encode the partition package without decrypting its protected bodies.</summary>
    [CLSCompliant(false)]
    public static byte[] Encode(ConfidentialPartitionSource package)
    {
        ArgumentNullException.ThrowIfNull(package);
        byte[] pin = package.ExportSourcePin(), manifest = package.ExportManifest(), directory = package.ExportDirectory();
        var parsed = ReadManifest(manifest);
        if (pin.Length != 32 || !parsed.ProtectedSlots.SequenceEqual(package.ProtectedSlots))
            throw new InvalidDataException("Partition manifest mismatch.");
        var authorities = new HashSet<string>(StringComparer.Ordinal);
        var devices = new HashSet<string>(StringComparer.Ordinal);
        CheckEnvelope(directory, authorities, devices);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("UBCP"u8); writer.Write(0u); writer.Write(pin);
        Frame(manifest); Frame(directory);
        writer.Write((uint)package.ProtectedSlots.Count);
        foreach (uint slot in package.ProtectedSlots)
        {
            byte[] body = package.ExportEntity(slot);
            CheckEnvelope(body, authorities, devices);
            writer.Write(slot); Frame(body);
        }
        if (authorities.Overlaps(devices)) throw new InvalidDataException("Partition recipient roles overlap.");
        writer.Flush();
        if (stream.Length > MaxPackageBytes) throw new InvalidDataException("Partition exceeds size limit.");
        return stream.ToArray();

        void Frame(byte[] bytes)
        {
            if (stream.Length + 4L + bytes.Length > MaxPackageBytes)
                throw new InvalidDataException("Partition exceeds size limit.");
            writer.Write((uint)bytes.Length); writer.Write(bytes);
        }
    }

    /// <summary>Parse bounded canonical public framing, validate the manifest
    /// and distinct recipient IDs, and check the exact semantic artifact pin.
    /// No keys or provider callbacks are used. Ciphertext authenticity and
    /// private metadata consistency require later authorized verification.</summary>
    [CLSCompliant(false)]
    public static ConfidentialPartitionedModule Decode(ReadOnlySpan<byte> encoded, ReadOnlySpan<byte> expectedDigest)
    {
        if (encoded.Length > MaxPackageBytes || expectedDigest.Length != 32)
            throw new InvalidDataException("Invalid partition size or pin.");
        // Own the input so concurrent mutation cannot change the pinned artifact.
        byte[] owned = encoded.ToArray();
        var reader = new Reader(owned);
        if (!reader.Take(4).SequenceEqual("UBCP"u8) || reader.U32() != 0)
            throw new InvalidDataException("Unsupported partition format.");
        byte[] sourcePin = reader.Take(32).ToArray();
        byte[] manifest = reader.Frame(MaxManifestBytes).ToArray();
        var parsed = ReadManifest(manifest);
        byte[] directory = reader.Frame(MaxEnvelopeBytes).ToArray();
        var authorities = new HashSet<string>(StringComparer.Ordinal);
        var devices = new HashSet<string>(StringComparer.Ordinal);
        CheckEnvelope(directory, authorities, devices);
        uint count = reader.U32();
        if (count != (uint)parsed.ProtectedSlots.Length)
            throw new InvalidDataException("Partition body count mismatch.");
        var bodies = new SortedDictionary<uint, byte[]>();
        for (int i = 0; i < (int)count; i++)
        {
            uint slot = reader.U32();
            if (slot != parsed.ProtectedSlots[i]) throw new InvalidDataException("Noncanonical partition slot order.");
            var body = reader.Frame(MaxEnvelopeBytes);
            CheckEnvelope(body, authorities, devices);
            bodies.Add(slot, body.ToArray());
        }
        if (!reader.End || authorities.Overlaps(devices))
            throw new InvalidDataException("Trailing partition bytes or overlapping recipient roles.");
        var result = new ConfidentialPartitionedModule(sourcePin, manifest, directory, bodies);
        if (!CryptographicOperations.FixedTimeEquals(expectedDigest, result.ExportDigest()))
            throw new CryptographicException("Partition artifact digest mismatch.");
        return result;
    }

    /// <summary>Open a file-backed partition package against the expected artifact digest.</summary>
    [CLSCompliant(false)]
    public static ConfidentialFilePartitionSource OpenFile(string path, ReadOnlySpan<byte> expectedDigest) =>
        ConfidentialFilePartitionSource.Open(path, expectedDigest);

    internal sealed record ManifestInfo(byte[]?[] ClearDigests, uint[] ProtectedSlots,
        IReadOnlyDictionary<uint, ConfidentialCallableInterface> PublicEntries);

    internal static ManifestInfo ReadManifest(ReadOnlySpan<byte> manifest)
    {
        if (manifest.Length > MaxManifestBytes) throw new InvalidDataException("Partition manifest exceeds limit.");
        var reader = new Reader(manifest);
        if (!reader.Take("UBYTEC-UBCG-MANIFEST-V0\0"u8.Length).SequenceEqual("UBYTEC-UBCG-MANIFEST-V0\0"u8))
            throw new InvalidDataException("Invalid partition manifest domain.");
        uint count = reader.U32();
        if (count is < 2 or > MaxSlots) throw new InvalidDataException("Invalid manifest slot count.");
        var clear = new byte[]?[(int)count];
        var protectedSlots = new List<uint>();
        for (uint slot = 0; slot < count; slot++)
        {
            byte flag = reader.Take(1)[0];
            if (flag == 0) clear[(int)slot] = reader.Take(32).ToArray();
            else if (flag == 1) protectedSlots.Add(slot);
            else throw new InvalidDataException("Invalid partition slot flag.");
        }
        if (protectedSlots.Count == 0 || protectedSlots.Count == (int)count)
            throw new InvalidDataException("Expected mixed clear/protected slots.");
        uint publicCount = reader.U32();
        if (publicCount < count - (uint)protectedSlots.Count || publicCount > count)
            throw new InvalidDataException("Invalid public entry count.");
        var entries = new SortedDictionary<uint, ConfidentialCallableInterface>();
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        ConfidentialCallableInterface? origin = null;
        uint previous = 0;
        for (uint i = 0; i < publicCount; i++)
        {
            uint slot = reader.U32();
            if (slot >= count || i != 0 && slot <= previous)
                throw new InvalidDataException("Noncanonical public entry order.");
            previous = slot;
            var signature = ConfidentialCallableInterface.DecodeCanonical(reader.Frame(32 * 1024));
            origin ??= signature;
            if (signature.Authority != origin.Authority || signature.Module != origin.Module ||
                signature.Version != origin.Version || !ids.Add(signature.DeclarationId) || !names.Add(signature.Name))
                throw new InvalidDataException("Invalid public declaration identity.");
            entries.Add(slot, signature);
        }
        for (uint i = 0; i < count; i++)
            if (clear[(int)i] is not null && !entries.ContainsKey(i))
                throw new InvalidDataException("Clear slot has no public contract.");
        if (!reader.End) throw new InvalidDataException("Trailing manifest bytes.");
        return new(clear, protectedSlots.ToArray(), entries);
    }

    internal static void RequireDirectoryMatch(ManifestInfo manifest,
        IReadOnlyList<ConfidentialCatalogEntry> catalog, PortableExecutableModule executable)
    {
        if (catalog.Count != manifest.ClearDigests.Length || executable.Functions.Count != catalog.Count)
            throw new InvalidDataException("Manifest/catalog size mismatch.");
        for (int i = 0; i < catalog.Count; i++)
        {
            var entry = catalog[i];
            bool published = manifest.PublicEntries.TryGetValue((uint)i, out var signature);
            if (published != ((entry.Modifiers & DeclarationModifiers.Visibility) == TypeModifiers.Public) ||
                published && !signature!.ExportCanonical().AsSpan().SequenceEqual(entry.Interface.ExportCanonical()))
                throw new InvalidDataException("Manifest/catalog public identity mismatch.");
            bool secret = (entry.Modifiers & TypeModifiers.Secret) != 0;
            byte[]? digest = manifest.ClearDigests[i];
            if (secret != (digest is null))
                throw new InvalidDataException("Manifest/catalog protected slot mismatch.");
            if (digest is not null)
            {
                byte[] code = PortableBinaryCodec.EncodeInstructions(executable.Functions[i].Instructions);
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(code)))
                        throw new InvalidDataException("Manifest clear code digest mismatch.");
                }
                finally { CryptographicOperations.ZeroMemory(code); }
            }
        }
    }

    private static void CheckEnvelope(ReadOnlySpan<byte> bytes, HashSet<string> authorities, HashSet<string> devices)
    {
        CheckEnvelopeHeader(bytes, bytes.Length, authorities, devices);
    }

    internal static void CheckEnvelopeHeader(ReadOnlySpan<byte> bytes, int totalLength,
        HashSet<string> authorities, HashSet<string> devices)
    {
        int header = PortableConfidentialEnvelope.HeaderBytes;
        if (bytes.Length < header || totalLength <= EnvelopeOverhead || totalLength > MaxEnvelopeBytes ||
            !bytes[..4].SequenceEqual("UBCE"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[(header - 4)..]) != (uint)(totalLength - EnvelopeOverhead))
            throw new InvalidDataException("Invalid partition envelope framing.");
        var device = bytes.Slice(44, 32);
        var authority = bytes.Slice(76, 32);
        if (device.SequenceEqual(authority) ||
            bytes.Slice(108, PortableConfidentialEnvelope.EncapsulationBytes)
                .SequenceEqual(bytes.Slice(108 + PortableConfidentialEnvelope.EncapsulationBytes,
                    PortableConfidentialEnvelope.EncapsulationBytes)) ||
            !authorities.Add(Convert.ToHexString(authority)))
            throw new InvalidDataException("Invalid or repeated partition authority.");
        devices.Add(Convert.ToHexString(device));
    }

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal bool End => remaining.IsEmpty;
        internal ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > remaining.Length) throw new InvalidDataException("Truncated partition package.");
            var result = remaining[..length]; remaining = remaining[length..]; return result;
        }
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        internal ReadOnlySpan<byte> Frame(int limit)
        {
            uint length = U32();
            if (length == 0 || length > (uint)limit) throw new InvalidDataException("Invalid partition frame length.");
            return Take((int)length);
        }
    }
}
