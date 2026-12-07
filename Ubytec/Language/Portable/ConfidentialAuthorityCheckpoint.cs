using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Host-owned authoritative read surface. Implementations must return
/// the latest authenticated checkpoint for the configured artifact, or fail.
/// Durable compare-and-swap, custody and anti-rollback are store obligations.
/// A cached or guest-selected checkpoint is not a trusted implementation.</summary>
public interface IConfidentialAuthorityStore
{
    /// <summary>Read the current authenticated checkpoint or fail closed.</summary>
    ConfidentialAuthorityCheckpoint ReadCurrent();
}

/// <summary>Canonical, monotonic, artifact-scoped revocation checkpoint.
/// The digest is not a signature. Import requires an independently trusted
/// current digest; accepting a pin from the same untrusted file is unsafe.</summary>
public sealed class ConfidentialAuthorityCheckpoint
{
    private const int Header = 84, EntrySize = 17, MaxEntries = 4096;
    private readonly byte[] artifact, predecessor, canonical;
    private readonly SortedDictionary<Guid, ConfidentialRevocationKind> rules;
    /// <summary>Monotonically increasing checkpoint revision.</summary>
    [CLSCompliant(false)]
    public ulong Revision { get; }

    private ConfidentialAuthorityCheckpoint(byte[] artifact, ulong revision, byte[] predecessor,
        SortedDictionary<Guid, ConfidentialRevocationKind> rules)
    {
        this.artifact = artifact.ToArray(); this.predecessor = predecessor.ToArray();
        this.rules = new(rules); Revision = revision;
        canonical = new byte[Header + EntrySize * rules.Count];
        "UBCA"u8.CopyTo(canonical);
        BinaryPrimitives.WriteUInt32LittleEndian(canonical.AsSpan(4), 0);
        artifact.CopyTo(canonical, 8);
        BinaryPrimitives.WriteUInt64LittleEndian(canonical.AsSpan(40), revision);
        predecessor.CopyTo(canonical, 48);
        BinaryPrimitives.WriteUInt32LittleEndian(canonical.AsSpan(80), (uint)rules.Count);
        int offset = Header;
        foreach (var rule in rules)
        {
            if (!rule.Key.TryWriteBytes(canonical.AsSpan(offset, 16), bigEndian: true, out int written) || written != 16)
                throw new InvalidOperationException("Cannot encode authority identity.");
            canonical[offset + 16] = (byte)rule.Value;
            offset += EntrySize;
        }
    }

    /// <summary>Create the initial checkpoint for the exact artifact.</summary>
    public static ConfidentialAuthorityCheckpoint Create(ReadOnlySpan<byte> artifactDigest)
    {
        if (artifactDigest.Length != 32) throw new ArgumentException("Expected SHA-256 artifact identity.");
        return new(artifactDigest.ToArray(), 0, new byte[32], new());
    }

    /// <summary>Return a copy of the bound artifact digest.</summary>
    public byte[] ExportArtifactDigest() => artifact.ToArray();
    /// <summary>Return a copy of the predecessor checkpoint digest.</summary>
    public byte[] ExportPredecessorDigest() => predecessor.ToArray();
    /// <summary>Return a copy of the canonical checkpoint encoding.</summary>
    public byte[] ExportCanonical() => canonical.ToArray();
    /// <summary>Compute the SHA-256 digest of the canonical checkpoint.</summary>
    public byte[] ExportDigest() => SHA256.HashData(canonical);
    /// <summary>Return the effective revocation rule for the declaration.</summary>
    public ConfidentialRevocationKind Get(Guid id) => rules.GetValueOrDefault(id);
    internal ConfidentialRevocation[] AtRoot() =>
        rules.Select(x => new ConfidentialRevocation(x.Key, 0, x.Value)).ToArray();

    /// <summary>Produce the next checkpoint. Trusted host policy must validate
    /// declaration identity and atomically publish the new current digest.</summary>
    public ConfidentialAuthorityCheckpoint Revoke(Guid id, ConfidentialRevocationKind kind)
    {
        if (id == Guid.Empty || !ConfidentialRevocationSchedule.ValidKind(kind))
            throw new ArgumentException("Invalid revocation identity or flags.");
        var nextKind = Get(id) | kind;
        if (nextKind == Get(id)) return this;
        if (rules.Count == MaxEntries && !rules.ContainsKey(id))
            throw new InvalidOperationException("Authority checkpoint capacity reached.");
        var next = new SortedDictionary<Guid, ConfidentialRevocationKind>(rules) { [id] = nextKind };
        return new(artifact, checked(Revision + 1), ExportDigest(), next);
    }

    /// <summary>Decode and authenticate a checkpoint against the supplied artifact and checkpoint pins.</summary>
    public static ConfidentialAuthorityCheckpoint Import(ReadOnlySpan<byte> encoded,
        ReadOnlySpan<byte> expectedArtifactDigest, ReadOnlySpan<byte> expectedCurrentDigest)
    {
        if (encoded.Length < Header || encoded.Length > Header + MaxEntries * EntrySize ||
            expectedArtifactDigest.Length != 32 || expectedCurrentDigest.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(encoded), expectedCurrentDigest))
            throw new CryptographicException("Invalid or stale authority checkpoint.");
        if (!encoded[..4].SequenceEqual("UBCA"u8) || BinaryPrimitives.ReadUInt32LittleEndian(encoded[4..]) != 0 ||
            !CryptographicOperations.FixedTimeEquals(encoded.Slice(8, 32), expectedArtifactDigest))
            throw new InvalidDataException("Authority checkpoint domain mismatch.");
        ulong revision = BinaryPrimitives.ReadUInt64LittleEndian(encoded[40..]);
        byte[] previous = encoded.Slice(48, 32).ToArray();
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(encoded[80..]);
        if (count > MaxEntries || encoded.Length != Header + (int)count * EntrySize ||
            revision == 0 && (count != 0 || previous.Any(x => x != 0)) ||
            revision != 0 && (count == 0 || revision < count || previous.All(x => x == 0)))
            throw new InvalidDataException("Invalid authority checkpoint framing.");
        var rules = new SortedDictionary<Guid, ConfidentialRevocationKind>();
        for (int offset = Header; offset < encoded.Length; offset += EntrySize)
        {
            Guid id = new(encoded.Slice(offset, 16), bigEndian: true);
            var kind = (ConfidentialRevocationKind)encoded[offset + 16];
            if (id == Guid.Empty || !ConfidentialRevocationSchedule.ValidKind(kind) || !rules.TryAdd(id, kind))
                throw new InvalidDataException("Invalid authority checkpoint entry.");
        }
        var checkpoint = new ConfidentialAuthorityCheckpoint(expectedArtifactDigest.ToArray(), revision, previous, rules);
        if (!encoded.SequenceEqual(checkpoint.canonical))
            throw new InvalidDataException("Noncanonical authority checkpoint.");
        return checkpoint;
    }
}
