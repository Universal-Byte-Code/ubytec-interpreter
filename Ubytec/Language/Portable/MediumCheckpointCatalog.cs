using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

// Host-owned handle. The evidence store must outlive the checkpoint.
internal sealed class MediumCheckpointCatalogLease : IDisposable
{
    internal MediumCheckpointStore Checkpoint { get; }
    private readonly MediumCheckpointEvidenceStore evidence;

    internal MediumCheckpointCatalogLease(MediumCheckpointStore checkpoint, MediumCheckpointEvidenceStore evidence)
    { Checkpoint = checkpoint; this.evidence = evidence; }

    public void Dispose()
    {
        try { Checkpoint.Dispose(); }
        finally { evidence.Dispose(); }
    }
}

/// <summary>Immutable authenticated reopening records, addressed by
/// checkpoint ID. The trusted host supplies the independent admission
/// layout, master key and current protection authority. Only metadata
/// needed to reconstruct the stores is persisted. Keys and private
/// state never enter the catalog. No scan or mutable "latest" pointer:
/// the independently pinned retirement log selects the exact record.
/// </summary>
internal sealed class MediumCheckpointCatalog : IDisposable
{
    private const int PinBytes = 88, BodyBytes = 560, RecordBytes = BodyBytes + 32;
    private readonly string directory;
    private readonly IJournalBlockStore blocks;
    private readonly Guid source;
    private readonly byte[] master;
    private readonly IJournalDirectoryBarrier barrier;
    private bool disposed;

    internal MediumCheckpointCatalog(string directory, IJournalBlockStore blocks,
        Guid source, ReadOnlySpan<byte> masterKey, IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(barrier);
        if (source == Guid.Empty || masterKey.Length != 32)
            throw new ArgumentException("Invalid checkpoint catalog binding.");
        this.directory = Path.GetFullPath(directory);
        this.blocks = blocks; this.source = source; this.barrier = barrier;
        Directory.CreateDirectory(this.directory);
        master = masterKey.ToArray();
    }

    private string PathFor(Guid id, string kind)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (id == Guid.Empty || id == source) throw new InvalidDataException("Invalid catalog object identity.");
        return Path.Combine(directory, kind + "-" + id.ToString("N"));
    }

    private void Derive(Guid id, ReadOnlySpan<byte> purpose, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Span<byte> ids = stackalloc byte[32];
        source.TryWriteBytes(ids[..16]);
        id.TryWriteBytes(ids[16..]);
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, master);
        mac.AppendData("UBYTEC-MEDIUM-CHECKPOINT-CATALOG-V0\0"u8);
        mac.AppendData(purpose);
        mac.AppendData(ids);
        if (!mac.TryGetHashAndReset(destination, out int written) || written != 32)
            throw new CryptographicException("Checkpoint catalog key derivation failed.");
    }

    internal MediumCheckpointEvidenceStore OpenEvidence(Guid id, JournalHeadCheckpoint sourcePin,
        JournalHeadCheckpoint vectorPin, int laneCapacity, MediumCheckpointLayout layout,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority? authority = null)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            Derive(id, "evidence"u8, key);
            return new(PathFor(id, "evidence"), blocks, id, source, sourcePin, vectorPin,
                laneCapacity, layout.EvidenceSlots, key, memory, authority, barrier);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal MediumCheckpointStore OpenCheckpoint(Guid id, JournalHeadCheckpoint sourcePin,
        JournalHeadCheckpoint vectorPin, MediumCheckpointEvidenceStore evidence,
        JournalHeadCheckpoint evidencePin, MediumCheckpointLayout layout,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority? authority = null,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState = null,
        MediumCheckpointPredecessor? predecessor = null)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            Derive(id, "manifest"u8, key);
            return new(PathFor(id, "checkpoint"), blocks, id, source, sourcePin, vectorPin,
                evidence, evidencePin, layout, key, memory, barrier, authority, authorizeState, predecessor);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static bool Same(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    private static void WritePin(Span<byte> bytes, JournalHeadCheckpoint pin)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, pin.Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], pin.LastOrdinal);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[16..], (int)pin.Root.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[20..], pin.Root.Length);
        Convert.FromHexString(pin.Digest).CopyTo(bytes[24..56]);
        Convert.FromHexString(pin.Root.Digest).CopyTo(bytes[56..88]);
    }

    private static JournalHeadCheckpoint ReadPin(ReadOnlySpan<byte> bytes) =>
        new(BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]),
            new((JournalStorageKind)BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]),
                BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]), Convert.ToHexString(bytes[56..88])),
            Convert.ToHexString(bytes[24..56]));

    private void Tag(Guid id, ReadOnlySpan<byte> body, Span<byte> tag)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            Derive(id, "record"u8, key);
            HMACSHA256.HashData(key, body, tag);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private byte[] Encode(MediumCheckpointReopenDescriptor d)
    {
        byte[] image = new byte[RecordBytes];
        var bytes = image.AsSpan();
        "MCR0"u8.CopyTo(bytes);
        d.SourceJournal.TryWriteBytes(bytes[4..20]);
        d.CheckpointId.TryWriteBytes(bytes[20..36]);
        d.EvidenceId.TryWriteBytes(bytes[36..52]);
        WritePin(bytes.Slice(52, PinBytes), d.Source);
        WritePin(bytes.Slice(140, PinBytes), d.Vector);
        WritePin(bytes.Slice(228, PinBytes), d.Evidence);
        WritePin(bytes.Slice(316, PinBytes), d.Manifest);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[404..], d.LaneCapacity);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[408..], (int)d.Memory);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[412..], d.Confidential ? 1U : 0U);
        Convert.FromHexString(d.LayoutDigest).CopyTo(bytes[416..448]);
        if (d.Predecessor is { } p)
        {
            p.CheckpointId.TryWriteBytes(bytes[448..464]);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[464..], p.SourceOrdinal);
            WritePin(bytes.Slice(472, PinBytes), p.ManifestPin);
        }
        Tag(d.CheckpointId, bytes[..BodyBytes], bytes[BodyBytes..]);
        return image;
    }

    private byte[] ReadImage(Guid id)
    {
        using var stream = new FileStream(PathFor(id, "record"), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != RecordBytes) throw new InvalidDataException("Invalid checkpoint catalog record extent.");
        byte[] bytes = new byte[RecordBytes];
        stream.ReadExactly(bytes);
        if (stream.Length != RecordBytes) throw new InvalidDataException("Checkpoint catalog record changed extent.");
        return bytes;
    }

    internal MediumCheckpointReopenDescriptor Read(Guid id)
    {
        var bytes = ReadImage(id).AsSpan();
        Span<byte> tag = stackalloc byte[32];
        Tag(id, bytes[..BodyBytes], tag);
        if (!CryptographicOperations.FixedTimeEquals(tag, bytes[BodyBytes..]))
            throw new CryptographicException("Checkpoint catalog authentication failed.");
        if (!bytes[..4].SequenceEqual("MCR0"u8) || new Guid(bytes[4..20]) != source ||
            new Guid(bytes[20..36]) != id)
            throw new InvalidDataException("Checkpoint catalog identity differs.");
        Guid predecessorId = new(bytes[448..464]);
        MediumCheckpointPredecessor? predecessor = predecessorId == Guid.Empty
            ? null : new(predecessorId, ReadPin(bytes.Slice(472, PinBytes)),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[464..]));
        uint confidential = BinaryPrimitives.ReadUInt32LittleEndian(bytes[412..]);
        if (confidential > 1 || (predecessor is null && bytes[448..BodyBytes].IndexOfAnyExcept((byte)0) >= 0))
            throw new InvalidDataException("Invalid checkpoint catalog record framing.");
        return new(source, id, new Guid(bytes[36..52]), ReadPin(bytes.Slice(52, PinBytes)),
            ReadPin(bytes.Slice(140, PinBytes)), ReadPin(bytes.Slice(228, PinBytes)),
            ReadPin(bytes.Slice(316, PinBytes)), Convert.ToHexString(bytes[416..448]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[404..]),
            (ConfidentialPlaintextMemory)BinaryPrimitives.ReadInt32LittleEndian(bytes[408..]),
            confidential == 1, predecessor);
    }

    private MediumCheckpointCatalogLease Reopen(MediumCheckpointReopenDescriptor d, MediumCheckpointLayout layout,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority? authority,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState)
    {
        if (d.SourceJournal != source || d.EvidenceId == d.CheckpointId ||
            d.Confidential != (authority is not null) || d.Memory != memory ||
            d.LayoutDigest != Convert.ToHexString(layout.Digest()) ||
            d.LaneCapacity < layout.Contexts || (!d.Confidential && d.LaneCapacity != layout.Contexts))
            throw new InvalidDataException("Checkpoint catalog admission differs.");
        var evidence = OpenEvidence(d.EvidenceId, d.Source, d.Vector, d.LaneCapacity, layout, memory, authority);
        MediumCheckpointStore? checkpoint = null;
        try
        {
            checkpoint = OpenCheckpoint(d.CheckpointId, d.Source, d.Vector, evidence, d.Evidence,
                layout, memory, authority, authorizeState, d.Predecessor);
            checkpoint.RequireRetirementAnchor(source, d.Source, d.CheckpointId, d.Manifest);
            return new(checkpoint, evidence);
        }
        catch
        {
            try { checkpoint?.Dispose(); }
            finally { evidence.Dispose(); }
            throw;
        }
    }

    // Register before publishing the retirement intent. Reopen using the
    // catalog-derived keys and deterministic paths before trusting it.
    // Thus an unregistered/foreign store cannot become a recovery anchor
    // through this API. An interrupted registration leaves only an orphan
    // pending file or a complete authenticated record.
    internal void Register(MediumCheckpointStore checkpoint, JournalHeadCheckpoint manifest,
        MediumCheckpointLayout layout, ConfidentialPlaintextMemory memory,
        ConfidentialMediumReplayAuthority? authority = null,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState = null)
    {
        var d = checkpoint.DescribeReopen(manifest);
        using var verified = Reopen(d, layout, memory, authority, authorizeState);
        byte[] image = Encode(d);
        string destination = PathFor(d.CheckpointId, "record");
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(image); stream.Flush(flushToDisk: true); }
            try { File.Move(temporary, destination, overwrite: false); }
            catch (IOException) when (File.Exists(destination))
            {
                if (!CryptographicOperations.FixedTimeEquals(ReadImage(d.CheckpointId), image))
                    throw new InvalidDataException("Checkpoint catalog record already differs.");
            }
            barrier.Synchronize(directory);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Durable ordering: recovery metadata must be published before the
    // retirement head can name it. A failure before the retirement head
    // leaves a harmless registered checkpoint, never an unreopenable intent.
    internal JournalHeadCheckpoint PublishRetirement(MediumJournalRetirementLog retirement,
        JournalHeadCheckpoint expected, FileJournalHeadStore sourceHeads, JournalHeadCheckpoint frontier,
        MediumCheckpointStore checkpoint, JournalHeadCheckpoint manifest, MediumJournalRetention retention,
        MediumCheckpointLayout layout, ConfidentialPlaintextMemory memory,
        ConfidentialMediumReplayAuthority? authority = null,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState = null)
    {
        ArgumentNullException.ThrowIfNull(retirement);
        ArgumentNullException.ThrowIfNull(sourceHeads);
        if (retirement.SourceJournal != source || sourceHeads.JournalId != source)
            throw new InvalidDataException("Catalog retirement source differs.");
        Register(checkpoint, manifest, layout, memory, authority, authorizeState);
        return retirement.Publish(expected, sourceHeads, frontier, checkpoint, manifest, retention);
    }

    internal MediumCheckpointCatalogLease Resolve(MediumJournalRetirementRecord record,
        MediumCheckpointLayout layout, ConfidentialPlaintextMemory memory,
        ConfidentialMediumReplayAuthority? authority = null,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState = null)
    {
        var d = Read(record.CheckpointId);
        if (!Same(d.Source, record.Source) || !Same(d.Manifest, record.Manifest) ||
            record.Through > d.Source.LastOrdinal)
            throw new InvalidDataException("Catalog record differs from pinned retirement anchor.");
        return Reopen(d, layout, memory, authority, authorizeState);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(master);
    }
}
