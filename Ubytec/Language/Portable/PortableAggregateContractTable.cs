using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Portable;

/// <summary>Canonical bounded aggregate contract table, ready for a critical
/// executable section. A raw preflight validates framing, digest and ordering
/// independently of the object decoder. Semantic admission resolves every
/// descriptor against a host-selected trusted contract environment.</summary>
internal sealed class PortableAggregateContractTable
{
    internal const int MaxContracts = 4096;
    internal const int MaxBytes = 16 * 1024 * 1024;
    private readonly Dictionary<string, PortableAggregateContract> entries;

    internal PortableAggregateContractTable(IEnumerable<PortableAggregateContract> contracts)
    {
        ArgumentNullException.ThrowIfNull(contracts);
        entries = new(StringComparer.Ordinal);
        long bytes = 4;
        foreach (var contract in contracts.Take(MaxContracts + 1))
        {
            if (contract is null || entries.Count >= MaxContracts ||
                !entries.TryAdd(contract.Fingerprint, contract))
                throw Invalid("Invalid or duplicate aggregate contract.");
            bytes += 36L + contract.EncodeDescriptor().Length;
            if (bytes > MaxBytes) throw Invalid("Aggregate contract table byte limit.");
        }
    }

    internal IReadOnlyList<PortableAggregateContract> Contracts => Array.AsReadOnly(entries.Values.ToArray());

    internal PortableAggregateContract Resolve(PortableEntityTypeEntry type) =>
        type.AggregateFingerprint is string fingerprint && entries.TryGetValue(fingerprint, out var contract)
            ? contract : throw Invalid("Unadmitted aggregate type reference.");

    internal PortableAggregateContract ResolveFingerprint(string fingerprint) =>
        entries.TryGetValue(fingerprint, out var contract) ? contract : throw Invalid("Unknown aggregate topology contract.");

    internal byte[] Encode()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(entries.Count);
        foreach (var entry in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            byte[] descriptor = entry.Value.EncodeDescriptor();
            writer.Write(Convert.FromHexString(entry.Key));
            writer.Write(descriptor.Length);
            writer.Write(descriptor);
        }
        return stream.ToArray();
    }

    internal static void VerifyRaw(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 4 or > MaxBytes) throw Invalid("Invalid aggregate table extent.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        bytes = bytes[4..];
        if (count < 0 || count > MaxContracts || count > bytes.Length / 37)
            throw Invalid("Invalid aggregate table count.");
        ReadOnlySpan<byte> prior = default;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> actual = stackalloc byte[32];
        for (int i = 0; i < count; i++)
        {
            if (bytes.Length < 36) throw Invalid("Truncated aggregate contract entry.");
            var fingerprint = bytes[..32];
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]);
            bytes = bytes[36..];
            if (length <= 0 || length > PortableAggregateContract.MaxDescriptorBytes || length > bytes.Length ||
                !prior.IsEmpty && prior.SequenceCompareTo(fingerprint) >= 0)
                throw Invalid("Invalid or unsorted aggregate contract entry.");
            hash.AppendData("UBYTEC-AGGREGATE-CONTENT-V0\0"u8);
            hash.AppendData(bytes[..length]);
            if (!hash.TryGetHashAndReset(actual, out int written) || written != 32 || !actual.SequenceEqual(fingerprint))
                throw Invalid("Aggregate descriptor fingerprint mismatch.");
            prior = fingerprint;
            bytes = bytes[length..];
        }
        if (!bytes.IsEmpty) throw Invalid("Trailing aggregate contract table bytes.");
    }

    internal static PortableAggregateContractTable DecodeStructural(ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, PortableAggregateContract>? trusted = null)
    {
        VerifyRaw(bytes);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        bytes = bytes[4..];
        var contracts = new PortableAggregateContract[count];
        for (int i = 0; i < count; i++)
        {
            string fingerprint = Convert.ToHexString(bytes[..32]);
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]);
            bytes = bytes[36..];
            contracts[i] = trusted is not null && trusted.ContainsKey(fingerprint)
                ? PortableAggregateContract.ResolveDescriptor(bytes[..length], trusted)
                : PortableAggregateContract.DecodeStructural(bytes[..length]);
            contracts[i].RequireExecutable();
            bytes = bytes[length..];
        }
        return new(contracts);
    }

    internal static PortableAggregateContractTable Decode(ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, PortableAggregateContract> trusted)
    {
        VerifyRaw(bytes);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        bytes = bytes[4..];
        var contracts = new PortableAggregateContract[count];
        for (int i = 0; i < count; i++)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]);
            bytes = bytes[36..];
            contracts[i] = PortableAggregateContract.ResolveDescriptor(bytes[..length], trusted);
            bytes = bytes[length..];
        }
        return new(contracts);
    }

    // Operand declarations and instruction type operands must reference the
    // exact closed table; no unused contracts or implicit name lookup.
    internal void RequireExactReferences(IEnumerable<PortableEntityTypeEntry> types)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
            if (type.IsAggregate) used.Add(Resolve(type).Fingerprint);
        if (used.Count != entries.Count)
            throw Invalid("Unused aggregate contract table entry.");
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
