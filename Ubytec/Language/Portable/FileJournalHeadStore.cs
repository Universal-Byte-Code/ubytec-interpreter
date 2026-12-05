using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Authenticated immutable head checkpoint. Digest must be pinned
/// independently to establish a minimum accepted generation after restart.</summary>
internal sealed record JournalHeadCheckpoint(ulong Generation, ulong LastOrdinal,
    JournalStorageReference Root, string Digest);

/// <summary>Reference host head publication. One authenticated fixed-size
/// record per generation, linked to the preceding exact record digest.
/// The host supplies a dedicated secret authentication key and trusted
/// checkpoint; no key is persisted here. No directory scan on recovery.
/// A filesystem rollback cannot be detected without independent custody.</summary>
internal sealed class FileJournalHeadStore : IDisposable
{
    private const int BodyBytes = 108;
    private const int RecordBytes = BodyBytes + 32;
    private readonly string directory;
    private readonly PersistentJournalDirectory index;
    private readonly IJournalBlockStore blocks;
    private readonly IJournalDirectoryBarrier? directoryBarrier;
    private readonly Guid journal;
    private readonly int width;
    private readonly byte[] key;
    private readonly object gate = new();
    private bool disposed;

    internal FileJournalHeadStore(string directory, IJournalBlockStore blocks,
        Guid journal, int width, ReadOnlySpan<byte> authenticationKey,
        IJournalDirectoryBarrier? directoryBarrier = null)
    {
        if (authenticationKey.Length != 32)
            throw new ArgumentException("Expected a dedicated 256-bit journal head key.", nameof(authenticationKey));
        index = new(blocks, journal, width);
        this.blocks = blocks;
        this.directoryBarrier = directoryBarrier;
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        this.journal = journal;
        this.width = width;
        key = authenticationKey.ToArray();
    }

    internal int RowWidth => width;
    internal Guid JournalId => journal;

    internal CustodiedJournalBlockStore? Custody => blocks as CustodiedJournalBlockStore;

    // Acquire before taking the head lock, covering the whole head
    // transaction rather than individual backing block operations.
    internal IDisposable? EnterProviderOperation(bool mutation = false) => Custody?.EnterOperation(mutation);

    // Auxiliary immutable objects must be written before the head which
    // references them. They participate in the same provider barrier.
    internal void PutAuxiliary(JournalStorageBlock block)
    {
        using var custody = EnterProviderOperation(mutation: true);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            blocks.Put(block);
        }
    }

    // Resolve only under the exact authenticated head, using the same
    // backing store as publication. This does not grant decryption rights.
    internal JournalRangeReference? FindRange(JournalHeadCheckpoint expected, ulong ordinal)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = RequireCheckpoint(expected.Generation, expected.Digest);
            return index.Find(current.Root, ordinal);
        }
    }

    // Observational, bounded traversal of complete segments. The
    // exact pin is checked, including supplied root metadata. This is
    // not a reference-count or garbage-collection operation.
    internal void VisitCompleteRanges(JournalHeadCheckpoint expected, ulong through,
        Action<JournalRangeReference> visit) => VisitCompleteRanges(expected, 0, through, visit);

    internal void VisitCompleteRanges(JournalHeadCheckpoint expected, ulong after, ulong through,
        Action<JournalRangeReference> visit)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(visit);
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = RequireCheckpoint(expected.Generation, expected.Digest);
            if (current.LastOrdinal != expected.LastOrdinal ||
                current.Root.Kind != expected.Root.Kind || current.Root.Length != expected.Root.Length ||
                current.Root.Digest != expected.Root.Digest)
                throw new InvalidDataException("Journal range traversal pin differs.");
            index.VisitCompleteRanges(current.Root, after, through, visit);
        }
    }

    // Full directory reference inventory under a caller-admitted pin.
    // The host must also retain every auxiliary reference reachable from
    // format-specific leaves. This method does not authorize deletion.
    internal void VisitLiveReferences(JournalHeadCheckpoint expected, ulong after,
        Action<JournalStorageReference> metadata, Action<JournalRangeReference> leaf,
        Action<JournalRangeReference>? retiredLeaf = null,
        Func<JournalRangeReference, bool, bool>? alreadyComplete = null,
        Action<JournalRangeReference, bool>? complete = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = RequireCheckpoint(expected.Generation, expected.Digest);
            if (current.LastOrdinal != expected.LastOrdinal ||
                current.Root.Kind != expected.Root.Kind || current.Root.Length != expected.Root.Length ||
                current.Root.Digest != expected.Root.Digest)
                throw new InvalidDataException("Journal inventory pin differs.");
            index.VisitLiveReferences(current.Root, after, metadata, leaf, retiredLeaf, alreadyComplete, complete);
        }
    }

    // Internal offline maintenance boundary, using the exact provider
    // owned by this head rather than an independently supplied store.
    internal void RetireUnreferenced(JournalStorageReference expected,
        JournalLiveReferenceIndex live, IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(live);
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!live.Contains(expected))
                blocks.RetireUnreferenced(expected, barrier);
        }
    }

    internal JournalStorageBlock ReadBlock(JournalStorageReference expected)
    {
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var block = blocks.Read(expected);
            if (block.Reference.Kind != expected.Kind || block.Bytes.Length != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(block.Bytes),
                    Convert.FromHexString(expected.Digest)))
                throw new CryptographicException("Journal payload identity mismatch.");
            return block;
        }
    }

    internal T ReadPublic<T>(JournalStorageReference expected, JournalPublicBlockReader<T> read)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(read);
        if (expected.Kind != JournalStorageKind.Public)
            throw new InvalidDataException("Expected public journal block.");
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return blocks.ReadPublic(expected, bytes =>
            {
                if (bytes.Length != expected.Length ||
                    !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(expected.Digest)))
                    throw new CryptographicException("Journal borrowed payload identity mismatch.");
                return read(bytes);
            });
        }
    }

    private string PathFor(ulong generation) =>
        Path.Combine(directory, generation.ToString("X16", System.Globalization.CultureInfo.InvariantCulture) + ".head");

    internal JournalHeadCheckpoint Create()
    {
        using var custody = EnterProviderOperation(mutation: true);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var root = index.Create();
            return Publish(0, 0, root, new byte[32]);
        }
    }

    internal JournalHeadCheckpoint OpenCheckpoint(ulong generation, string expectedDigest)
    {
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var checkpoint = RequireCheckpoint(generation, expectedDigest);
            SynchronizeRecovered();
            return checkpoint;
        }
    }

    private JournalHeadCheckpoint RequireCheckpoint(ulong generation, string expectedDigest)
    {
        var (actual, _) = Read(generation);
        if (!string.Equals(actual.Digest, expectedDigest, StringComparison.Ordinal))
            throw new CryptographicException("Journal checkpoint pin mismatch.");
        return actual;
    }

    /// <summary>Recover exactly the next committed generation from an
    /// independently pinned checkpoint. Missing successor is a clean
    /// frontier; invalid successor is an error, never silent rollback.
    /// Caller may advance repeatedly while keeping only one checkpoint.</summary>
    internal JournalHeadCheckpoint? ReadNext(JournalHeadCheckpoint expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var next = ReadNextCore(RequireCheckpoint(expected.Generation, expected.Digest));
            SynchronizeRecovered();
            return next;
        }
    }

    private JournalHeadCheckpoint? ReadNextCore(JournalHeadCheckpoint current)
    {
        if (current.Generation == ulong.MaxValue) return null;
        JournalHeadCheckpoint next;
        byte[] previous;
        try { (next, previous) = Read(current.Generation + 1); }
        catch (FileNotFoundException exception) when (
            string.Equals(exception.FileName, PathFor(current.Generation + 1), StringComparison.Ordinal))
        {
            return null;
        }
        if (!CryptographicOperations.FixedTimeEquals(previous, Convert.FromHexString(current.Digest)) ||
            next.LastOrdinal <= current.LastOrdinal)
            throw new CryptographicException("Journal successor does not extend the authenticated checkpoint.");
        return next;
    }

    /// <summary>Build the next root from the exact current checkpoint.
    /// Only after the payload and new routing nodes have been written
    /// is the next generation published by no-overwrite rename.
    /// Competing writers cannot replace an already published generation.</summary>
    internal JournalHeadCheckpoint Append(JournalHeadCheckpoint expected, ulong first,
        ulong count, JournalStorageBlock sealedBlock)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var custody = EnterProviderOperation(mutation: true);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = RequireCheckpoint(expected.Generation, expected.Digest);
            if (current.Generation == ulong.MaxValue)
                throw new InvalidOperationException("Journal head generation exhausted.");
            if (ReadNextCore(current) is not null)
                throw new InvalidOperationException("Journal checkpoint is stale; recover the successor first.");
            var root = index.Append(current.Root, first, count, sealedBlock);
            return Publish(current.Generation + 1, index.LastOrdinal(root), root,
                Convert.FromHexString(current.Digest));
        }
    }

    // Same head transaction and durability order as Append. The caller
    // retains exclusive immutable public staging custody until return.
    internal JournalHeadCheckpoint AppendPublicParts(JournalHeadCheckpoint expected, ulong first,
        ulong count, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var custody = EnterProviderOperation(mutation: true);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = RequireCheckpoint(expected.Generation, expected.Digest);
            if (current.Generation == ulong.MaxValue)
                throw new InvalidOperationException("Journal head generation exhausted.");
            if (ReadNextCore(current) is not null)
                throw new InvalidOperationException("Journal checkpoint is stale; recover the successor first.");
            var root = index.AppendPublicParts(current.Root, first, count, prefix, payload);
            return Publish(current.Generation + 1, index.LastOrdinal(root), root,
                Convert.FromHexString(current.Digest));
        }
    }

    // Upgrade an explicitly pinned clean frontier to the caller's
    // selected persistence barrier, even if it was originally published
    // under process-only durability. Never imply external anti-rollback.
    internal void SynchronizeCheckpoint(JournalHeadCheckpoint expected, IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(barrier);
        using var custody = EnterProviderOperation();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var actual = RequireCheckpoint(expected.Generation, expected.Digest);
            if (actual.LastOrdinal != expected.LastOrdinal || ReadNextCore(actual) is not null)
                throw new InvalidOperationException("Persistence requires the exact clean checkpoint frontier.");
            blocks.SynchronizePublished(barrier);
            barrier.Synchronize(directory);
        }
    }

    private void SynchronizeRecovered()
    {
        if (directoryBarrier is null) return;
        blocks.SynchronizePublished(directoryBarrier);
        directoryBarrier.Synchronize(directory);
    }

    private JournalHeadCheckpoint Publish(ulong generation, ulong last,
        JournalStorageReference root, ReadOnlySpan<byte> previous)
    {
        byte[] record = new byte[RecordBytes];
        var bytes = record.AsSpan();
        "JHD0"u8.CopyTo(bytes);
        journal.TryWriteBytes(bytes.Slice(4, 16));
        BinaryPrimitives.WriteInt32LittleEndian(bytes[20..], width);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[24..], generation);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[32..], last);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[40..], root.Length);
        Convert.FromHexString(root.Digest).CopyTo(bytes[44..76]);
        previous.CopyTo(bytes[76..108]);
        HMACSHA256.HashData(key, bytes[..BodyBytes], bytes[BodyBytes..]);
        var checkpoint = new JournalHeadCheckpoint(generation, last, root,
            Convert.ToHexString(SHA256.HashData(record)));
        // Every referenced object must precede publication of its root.
        if (directoryBarrier is not null) blocks.SynchronizePublished(directoryBarrier);
        string destination = PathFor(generation);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(record);
                stream.Flush(flushToDisk: true);
            }
            // Same-directory rename with no replacement. A crash before
            // this point leaves only an unreachable temporary record.
            File.Move(temporary, destination, overwrite: false);
            if (directoryBarrier is not null)
            {
                try { directoryBarrier.Synchronize(directory); }
                catch (Exception failure)
                {
                    throw new JournalPublicationUncertainException(checkpoint, failure);
                }
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return checkpoint;
    }

    private (JournalHeadCheckpoint Head, byte[] Previous) Read(ulong generation)
    {
        byte[] record = new byte[RecordBytes];
        using (var stream = new FileStream(PathFor(generation), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length != RecordBytes)
                throw new InvalidDataException("Invalid journal head extent.");
            stream.ReadExactly(record);
            if (stream.Length != RecordBytes)
                throw new InvalidDataException("Journal head extent changed.");
        }
        ReadOnlySpan<byte> bytes = record;
        Span<byte> tag = stackalloc byte[32];
        HMACSHA256.HashData(key, bytes[..BodyBytes], tag);
        if (!CryptographicOperations.FixedTimeEquals(tag, bytes[BodyBytes..]))
            throw new CryptographicException("Journal head authentication failed.");
        if (!bytes[..4].SequenceEqual("JHD0"u8) || new Guid(bytes.Slice(4, 16)) != journal ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]) != width ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]) != generation)
            throw new InvalidDataException("Journal head identity mismatch.");
        ulong last = BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]);
        byte[] previous = bytes[76..108].ToArray();
        if (generation == 0 ? last != 0 || previous.Any(b => b != 0)
            : last < generation || previous.All(b => b == 0))
            throw new InvalidDataException("Invalid journal head frontier.");
        var root = new JournalStorageReference(JournalStorageKind.Public,
            BinaryPrimitives.ReadInt32LittleEndian(bytes[40..]), Convert.ToHexString(bytes[44..76]));
        if (index.LastOrdinal(root) != last)
            throw new InvalidDataException("Journal head root frontier mismatch.");
        return (new(generation, last, root, Convert.ToHexString(SHA256.HashData(record))), previous);
    }

    public void Dispose()
    {
        using var custody = EnterProviderOperation(mutation: true);
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
