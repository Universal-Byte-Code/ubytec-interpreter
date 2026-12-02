using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Concrete local durable minimum-tuple store. One authenticated
/// fixed-size image, atomically replaced after file flush, with a directory
/// barrier before success. The caller must exclusively own this file and
/// bind the three independently admitted journal identities. Place it in
/// an independent trusted rollback domain if rollback resistance is needed;
/// an HMAC cannot detect restoration of an older authentic image.
/// </summary>
internal sealed class FileMediumJournalMinimumStore : IDisposable
{
    private const int PinBytes = 88, BodyBytes = 4 + 48 + 3 * PinBytes;
    private const int RecordBytes = BodyBytes + 32;
    private readonly string directory, path;
    private readonly FileJournalHeadStore source, vectors;
    private readonly MediumJournalRetirementLog retirement;
    private readonly IJournalDirectoryBarrier barrier;
    private readonly byte[] key = new byte[32];
    private readonly object gate = new();
    private bool disposed;

    internal FileMediumJournalMinimumStore(string directory, FileJournalHeadStore source,
        FileJournalHeadStore vectors, MediumJournalRetirementLog retirement,
        ReadOnlySpan<byte> masterKey, IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(vectors);
        ArgumentNullException.ThrowIfNull(retirement);
        ArgumentNullException.ThrowIfNull(barrier);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (masterKey.Length != 32 || source.JournalId != retirement.SourceJournal ||
            source.JournalId == vectors.JournalId || retirement.JournalId == vectors.JournalId ||
            source.RowWidth != PublicMediumJournalBridge.Width ||
            vectors.RowWidth != MediumJournalVectorArchive.ArchiveWidth)
            throw new ArgumentException("Invalid maintenance minimum store binding.");
        this.directory = Path.GetFullPath(directory);
        path = Path.Combine(this.directory, "minima.mjp");
        this.source = source; this.vectors = vectors; this.retirement = retirement; this.barrier = barrier;
        Directory.CreateDirectory(this.directory);
        Span<byte> ids = stackalloc byte[48];
        source.JournalId.TryWriteBytes(ids[..16]);
        vectors.JournalId.TryWriteBytes(ids[16..32]);
        retirement.JournalId.TryWriteBytes(ids[32..]);
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
        mac.AppendData("UBYTEC-MEDIUM-MAINTENANCE-MINIMA-V0\0"u8);
        mac.AppendData(ids);
        if (!mac.TryGetHashAndReset(key, out int written) || written != key.Length)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new CryptographicException("Cannot derive minimum store key.");
        }
    }

    private static bool Same(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    private static bool Same(MediumJournalMaintenancePins a, MediumJournalMaintenancePins b) =>
        Same(a.Source, b.Source) && Same(a.Vector, b.Vector) && Same(a.Retirement, b.Retirement);

    private static void WritePin(Span<byte> bytes, JournalHeadCheckpoint pin)
    {
        if (pin.Root.Kind != JournalStorageKind.Public || pin.Digest.Length != 64 ||
            pin.Digest.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')) ||
            (pin.Generation == 0 ? pin.LastOrdinal != 0 : pin.LastOrdinal < pin.Generation))
            throw new InvalidDataException("Invalid maintenance minimum pin.");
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

    private byte[] Encode(MediumJournalMaintenancePins pins)
    {
        byte[] record = new byte[RecordBytes];
        var bytes = record.AsSpan();
        "MJP0"u8.CopyTo(bytes);
        source.JournalId.TryWriteBytes(bytes[4..20]);
        vectors.JournalId.TryWriteBytes(bytes[20..36]);
        retirement.JournalId.TryWriteBytes(bytes[36..52]);
        WritePin(bytes.Slice(52, PinBytes), pins.Source);
        WritePin(bytes.Slice(52 + PinBytes, PinBytes), pins.Vector);
        WritePin(bytes.Slice(52 + 2 * PinBytes, PinBytes), pins.Retirement);
        HMACSHA256.HashData(key, bytes[..BodyBytes], bytes[BodyBytes..]);
        return record;
    }

    private MediumJournalMaintenancePins ReadImage()
    {
        byte[] image = new byte[RecordBytes];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length != RecordBytes)
                throw new InvalidDataException("Invalid minimum tuple extent.");
            stream.ReadExactly(image);
            if (stream.Length != RecordBytes)
                throw new InvalidDataException("Minimum tuple extent changed.");
        }
        ReadOnlySpan<byte> bytes = image;
        Span<byte> tag = stackalloc byte[32];
        HMACSHA256.HashData(key, bytes[..BodyBytes], tag);
        if (!CryptographicOperations.FixedTimeEquals(tag, bytes[BodyBytes..]))
            throw new CryptographicException("Maintenance minimum authentication failed.");
        if (!bytes[..4].SequenceEqual("MJP0"u8) || new Guid(bytes[4..20]) != source.JournalId ||
            new Guid(bytes[20..36]) != vectors.JournalId || new Guid(bytes[36..52]) != retirement.JournalId)
            throw new InvalidDataException("Maintenance minimum identity differs.");
        return new(ReadPin(bytes.Slice(52, PinBytes)), ReadPin(bytes.Slice(52 + PinBytes, PinBytes)),
            ReadPin(bytes.Slice(52 + 2 * PinBytes, PinBytes)));
    }

    private void Validate(MediumJournalMaintenancePins pins)
    {
        ArgumentNullException.ThrowIfNull(pins);
        _ = Encode(pins); // canonical pins before publication
        if (!Same(pins.Source, source.OpenCheckpoint(pins.Source.Generation, pins.Source.Digest)) ||
            !Same(pins.Vector, vectors.OpenCheckpoint(pins.Vector.Generation, pins.Vector.Digest)) ||
            pins.Vector.LastOrdinal > pins.Source.LastOrdinal)
            throw new InvalidDataException("Maintenance minimum frontier differs.");
        var record = retirement.Read(pins.Retirement);
        if (record is not null)
        {
            if (record.Source.LastOrdinal > pins.Vector.LastOrdinal ||
                record.Source.Generation > pins.Source.Generation)
                throw new InvalidDataException("Retirement exceeds the minimum tuple.");
            RequireAncestor(source, record.Source, pins.Source);
        }
    }

    private static void RequireAncestor(FileJournalHeadStore heads,
        JournalHeadCheckpoint prior, JournalHeadCheckpoint next)
    {
        var current = heads.OpenCheckpoint(prior.Generation, prior.Digest);
        if (!Same(current, prior) || current.Generation > next.Generation)
            throw new InvalidDataException("Maintenance minimum regressed.");
        while (current.Generation < next.Generation)
            current = heads.ReadNext(current)
                ?? throw new InvalidDataException("Maintenance minimum lineage incomplete.");
        if (!Same(current, next))
            throw new InvalidDataException("Maintenance minimum lineage differs.");
    }

    private void WriteImage(MediumJournalMaintenancePins pins, bool replace)
    {
        byte[] image = Encode(pins);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(image);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: replace);
            // On failure the new image may already be visible. Never
            // report success until retry/reopen has synchronized it.
            barrier.Synchronize(directory);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Explicit bootstrap only, with independently supplied trusted pins.
    // Never implicitly recreate a missing recovery minimum on restart.
    internal void Initialize(MediumJournalMaintenancePins initial)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var custody = source.EnterProviderOperation();
            Validate(initial);
            WriteImage(initial, replace: false);
        }
    }

    internal MediumJournalMaintenancePins Load()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var custody = source.EnterProviderOperation();
            var pins = ReadImage();
            Validate(pins);
            barrier.Synchronize(directory);
            return pins;
        }
    }

    // Coordinator-compatible callback. The source/vector/log heads must
    // be synchronized by the coordinator before this commit; recheck
    // their identity and exact latest frontiers here as well.
    internal void Commit(MediumJournalMaintenancePins next)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var custody = source.EnterProviderOperation();
            var prior = ReadImage(); // absent/corrupt is fatal, not bootstrap
            Validate(prior);
            Validate(next);
            RequireAncestor(source, prior.Source, next.Source);
            RequireAncestor(vectors, prior.Vector, next.Vector);
            if (!Same(retirement.RecoverLatest(prior.Retirement), next.Retirement) ||
                source.ReadNext(next.Source) is not null || vectors.ReadNext(next.Vector) is not null)
                throw new InvalidDataException("Minimum commit requires exact latest heads.");
            // Ensure durability even when used without the coordinator.
            source.SynchronizeCheckpoint(next.Source, barrier);
            vectors.SynchronizeCheckpoint(next.Vector, barrier);
            retirement.SynchronizeCheckpoint(next.Retirement, barrier);
            if (Same(prior, next))
            {
                barrier.Synchronize(directory); // retry uncertain rename
                return;
            }
            WriteImage(next, replace: true);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
