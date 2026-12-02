using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Public routing metadata for one contiguous secret range.
/// Only the deliberately public projection and encrypted payload references
/// are published. The authenticated directory pins this descriptor; its
/// projection digest is also bound into the confidential envelope.</summary>
internal sealed record ConfidentialJournalRange(Guid Domain, int BlockBytes, string PolicyDigest,
    JournalStorageReference Projection, JournalStorageReference Ciphertext)
{
    private const int Bytes = 164;

    internal static JournalStorageBlock Encode(Guid journal, int width, ulong first, ulong count,
        Guid domain, int blockBytes, ConfidentialProtectionContext policy,
        JournalStorageBlock projection, JournalStorageBlock ciphertext)
    {
        if (domain == Guid.Empty || projection.Reference.Kind != JournalStorageKind.Public ||
            ciphertext.Reference.Kind != JournalStorageKind.Confidential ||
            blockBytes <= ConfidentialJournalProtection.LengthBytes ||
            blockBytes > PortableConfidentialEnvelope.MaxPayloadBytes ||
            ciphertext.Reference.Length != blockBytes + PortableConfidentialEnvelope.HeaderBytes + 64)
            throw new InvalidDataException("Invalid confidential journal range.");
        JournalSegmentCodec.Validate(projection.Bytes, width, first, count);
        byte[] image = new byte[Bytes];
        var bytes = image.AsSpan();
        "JSC0"u8.CopyTo(bytes);
        journal.TryWriteBytes(bytes[4..20]);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[20..], width);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[24..], first);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[32..], count);
        domain.TryWriteBytes(bytes[40..56]);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[56..], blockBytes);
        policy.ExportDigest().CopyTo(bytes[60..92]);
        WriteReference(bytes[92..128], projection.Reference);
        WriteReference(bytes[128..164], ciphertext.Reference);
        return JournalStorageBlock.FromPublic(image);
    }

    private static void WriteReference(Span<byte> bytes, JournalStorageReference reference)
    {
        BinaryPrimitives.WriteInt32LittleEndian(bytes, reference.Length);
        Convert.FromHexString(reference.Digest).CopyTo(bytes[4..]);
    }

    private static JournalStorageReference ReadReference(ReadOnlySpan<byte> bytes, JournalStorageKind kind) =>
        new(kind, BinaryPrimitives.ReadInt32LittleEndian(bytes), Convert.ToHexString(bytes[4..]));

    internal static bool IsDescriptor(JournalStorageBlock block) =>
        block.Reference.Kind == JournalStorageKind.Public && block.Bytes.Length >= 4 &&
        block.Bytes[..4].SequenceEqual("JSC0"u8);

    internal static ConfidentialJournalRange Decode(JournalStorageBlock block, Guid journal,
        int width, ulong first, ulong count)
    {
        var bytes = block.Bytes;
        if (!IsDescriptor(block) || bytes.Length != Bytes || new Guid(bytes[4..20]) != journal ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]) != width ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]) != first ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]) != count)
            throw new InvalidDataException("Confidential journal descriptor identity mismatch.");
        Guid domain = new(bytes[40..56]);
        int blockBytes = BinaryPrimitives.ReadInt32LittleEndian(bytes[56..]);
        var projection = ReadReference(bytes[92..128], JournalStorageKind.Public);
        var ciphertext = ReadReference(bytes[128..164], JournalStorageKind.Confidential);
        if (domain == Guid.Empty || blockBytes <= ConfidentialJournalProtection.LengthBytes ||
            blockBytes > PortableConfidentialEnvelope.MaxPayloadBytes ||
            ciphertext.Length != blockBytes + PortableConfidentialEnvelope.HeaderBytes + 64)
            throw new InvalidDataException("Invalid confidential journal descriptor extent.");
        return new(domain, blockBytes, Convert.ToHexString(bytes[60..92]), projection, ciphertext);
    }
}

/// <summary>Explicit trusted route. An identity change rotates the active
/// segment, even when two routes use the same domain. No implicit downgrade.
/// Public metadata exposes the chosen domain/policy identity and range.</summary>
internal sealed record ConfidentialJournalRoute(Guid Domain, ConfidentialProtectionContext Policy,
    IConfidentialKemEncapsulator Encapsulator, ConfidentialPlaintextMemory Memory, int Capacity);

/// <summary>Reference coordinator for mixed visibility in a single ordinal
/// stream. It consumes already classified full rows and explicit public
/// projections, not guest-provided visibility labels. A sealed secret
/// range publishes both auxiliary blocks before its descriptor and head.
/// Single owner; unflushed rows are not crash-durable.</summary>
internal sealed class MixedJournalWriter : IDisposable
{
    private readonly FileJournalHeadStore heads;
    private readonly string staging;
    private readonly JournalStorageAccess access;
    private readonly int width, extent;
    private JournalHeadCheckpoint checkpoint;
    private PublicJournalSegment? projection;
    private ConfidentialJournalSegment? secret;
    private ConfidentialJournalRoute? route;
    private JournalStorageBlock? pendingProjection, pendingCiphertext, pendingRange;
    private bool flushing, disposed;

    internal MixedJournalWriter(FileJournalHeadStore heads, JournalHeadCheckpoint trustedHead,
        string staging, JournalStorageAccess access, int extent)
    {
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(trustedHead);
        width = heads.RowWidth;
        if (extent < 6 + width + 2 || extent > JournalStorageReference.MaximumBytes / 8 ||
            access is not (JournalStorageAccess.Buffered or JournalStorageAccess.Mapped))
            throw new ArgumentException("Invalid journal staging policy.");
        this.heads = heads; this.staging = staging; this.access = access; this.extent = extent;
        checkpoint = heads.OpenCheckpoint(trustedHead.Generation, trustedHead.Digest);
        if (heads.ReadNext(checkpoint) is not null)
            throw new InvalidOperationException("Recover latest journal checkpoint first.");
    }

    internal Guid JournalId => heads.JournalId;
    internal JournalHeadCheckpoint Published => checkpoint;
    internal ulong LastAccepted => projection is { Count: > 0 } chunk
        ? chunk.First + ((ulong)chunk.Count - 1) : checkpoint.LastOrdinal;

    internal void AppendPublic(ReadOnlySpan<ulong> row) => Append(row, ReadOnlySpan<ulong>.Empty, null);

    internal void AppendSecret(ReadOnlySpan<ulong> publicProjection, ReadOnlySpan<ulong> privateRow,
        ConfidentialJournalRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        Append(publicProjection, privateRow, route);
    }

    private void Append(ReadOnlySpan<ulong> publicRow, ReadOnlySpan<ulong> privateRow,
        ConfidentialJournalRoute? nextRoute)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ulong last = LastAccepted;
        if (last == ulong.MaxValue || publicRow.Length != width || publicRow[4] != last + 1 ||
            (nextRoute is not null && (privateRow.Length != width || privateRow[4] != publicRow[4])))
            throw new InvalidDataException("Invalid next journal event.");
        if (nextRoute is not null)
        {
            ArgumentNullException.ThrowIfNull(nextRoute.Policy);
            ArgumentNullException.ThrowIfNull(nextRoute.Encapsulator);
            long cells = 6L + (long)nextRoute.Capacity * (width + 1) + ((long)nextRoute.Capacity + 15) / 16;
            if (nextRoute.Domain == Guid.Empty || nextRoute.Capacity <= 0 ||
                cells * 8 + ConfidentialJournalProtection.LengthBytes > PortableConfidentialEnvelope.MaxPayloadBytes ||
                nextRoute.Memory is not (ConfidentialPlaintextMemory.Managed or ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
                throw new InvalidDataException("Invalid confidential journal route.");
        }
        if (flushing || (projection is not null && !ReferenceEquals(route, nextRoute))) Flush();
        if (projection is null) Start(publicRow[4], nextRoute);
        if (secret is not null)
        {
            // Both inputs are validated; the public projection is a
            // preallocated worst-case buffer. No file I/O between the two
            // mutations. Secret capacity, not private sparsity, rotates.
            if (!secret.TryAppend(privateRow))
            {
                Flush();
                Start(publicRow[4], nextRoute);
                if (!secret!.TryAppend(privateRow))
                    throw new InvalidOperationException("Confidential journal capacity mismatch.");
            }
            if (!projection!.TryAppend(publicRow))
                throw new InvalidOperationException("Confidential projection capacity mismatch.");
        }
        else if (!projection!.TryAppend(publicRow))
        {
            Flush();
            Start(publicRow[4], null);
            if (!projection!.TryAppend(publicRow))
                throw new InvalidOperationException("Public journal capacity mismatch.");
        }
    }

    private void Start(ulong first, ConfidentialJournalRoute? nextRoute)
    {
        if (nextRoute is null)
        {
            projection = new(staging, access, width, extent, first);
            route = null;
            return;
        }
        int capacity = (int)Math.Min((ulong)nextRoute.Capacity, ulong.MaxValue - first + 1);
        var privateChunk = new ConfidentialJournalSegment(heads.JournalId, nextRoute.Domain, width,
            capacity, first, nextRoute.Policy, nextRoute.Memory);
        try
        {
            int cells = (privateChunk.BlockBytes - ConfidentialJournalProtection.LengthBytes) / 8;
            projection = new(staging, JournalStorageAccess.Buffered, width, cells, first);
            secret = privateChunk;
            route = nextRoute;
        }
        catch { privateChunk.Dispose(); throw; }
    }

    internal JournalHeadCheckpoint Flush()
    {
        using var custody = heads.EnterProviderOperation(mutation: true);
        ObjectDisposedException.ThrowIf(disposed, this);
        if (projection is not { Count: > 0 } chunk) return checkpoint;
        flushing = true;
        pendingProjection ??= chunk.Seal();
        if (secret is not null)
        {
            if (secret.Count != chunk.Count)
                throw new InvalidOperationException("Confidential journal projection count mismatch.");
            pendingCiphertext ??= secret.Seal(Convert.FromHexString(pendingProjection.Reference.Digest),
                route!.Encapsulator);
            pendingRange ??= ConfidentialJournalRange.Encode(heads.JournalId, width, chunk.First,
                (ulong)chunk.Count, route!.Domain, secret.BlockBytes, route.Policy,
                pendingProjection, pendingCiphertext);
            // Write both objects before the descriptor can become reachable.
            heads.PutAuxiliary(pendingProjection);
            heads.PutAuxiliary(pendingCiphertext);
        }
        else pendingRange ??= pendingProjection;

        var successor = heads.ReadNext(checkpoint);
        if (successor is null)
            successor = heads.Append(checkpoint, chunk.First, (ulong)chunk.Count, pendingRange);
        else
        {
            var range = heads.FindRange(successor, chunk.First);
            ulong last = chunk.First + ((ulong)chunk.Count - 1);
            if (successor.LastOrdinal != last || range is null || range.First != chunk.First ||
                range.Last != last || range.Block.Kind != pendingRange.Reference.Kind ||
                range.Block.Length != pendingRange.Reference.Length ||
                range.Block.Digest != pendingRange.Reference.Digest)
                throw new CryptographicException("Published successor differs from pending journal range.");
            _ = heads.ReadBlock(range.Block);
        }
        checkpoint = successor;
        projection = null;
        var privateChunk = secret;
        secret = null; route = null;
        pendingProjection = null; pendingCiphertext = null; pendingRange = null;
        flushing = false;
        chunk.Dispose();
        privateChunk?.Dispose();
        return checkpoint;
    }

    /// <summary>Public view never opens a confidential envelope. Live
    /// projection is available even while an encrypted publication is pending.</summary>
    internal bool TryReadPublic(ulong ordinal, Span<ulong> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (destination.Length != width) throw new ArgumentException("Wrong destination width.");
        if (projection is not null && projection.TryRead(ordinal, destination)) return true;
        if (ordinal == 0 || ordinal > checkpoint.LastOrdinal) return false;
        var range = heads.FindRange(checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing committed journal range.");
        var block = heads.ReadBlock(range.Block);
        ulong count = range.Last - range.First + 1;
        if (ConfidentialJournalRange.IsDescriptor(block))
        {
            var descriptor = ConfidentialJournalRange.Decode(block, heads.JournalId, width, range.First, count);
            block = heads.ReadBlock(descriptor.Projection);
        }
        return new PublicJournalSegment.Reader(block, width, range.First, count).TryRead(ordinal, destination);
    }

    /// <summary>Authorized replay of a published secret row. Unpublished
    /// private staging is not exposed here; caller must retain execution state.
    /// The caller supplies independent authority and protected destination.</summary>
    internal bool TryReadSecret(ulong ordinal, Guid expectedDomain, ConfidentialProtectionContext policy,
        IConfidentialKemDecapsulator device, IConfidentialKemDecapsulator authority,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize,
        ConfidentialPlaintextMemory memory, Span<ulong> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (destination.Length != width) throw new ArgumentException("Wrong destination width.");
        if (ordinal == 0 || ordinal > checkpoint.LastOrdinal) return false;
        var range = heads.FindRange(checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing committed journal range.");
        var block = heads.ReadBlock(range.Block);
        if (!ConfidentialJournalRange.IsDescriptor(block)) return false;
        ulong count = range.Last - range.First + 1;
        var descriptor = ConfidentialJournalRange.Decode(block, heads.JournalId, width, range.First, count);
        if (descriptor.Domain != expectedDomain || descriptor.PolicyDigest != policy.Digest)
            throw new UnauthorizedAccessException("Confidential journal route mismatch.");
        var publicBlock = heads.ReadBlock(descriptor.Projection);
        JournalSegmentCodec.Validate(publicBlock.Bytes, width, range.First, count);
        return ConfidentialJournalSegment.TryRead(heads.ReadBlock(descriptor.Ciphertext), descriptor.Ciphertext,
            heads.JournalId, descriptor.Domain, width, range.First, count, descriptor.BlockBytes,
            Convert.FromHexString(descriptor.Projection.Digest), policy, device, authority,
            authorize, memory, ordinal, destination);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (projection is { Count: > 0 })
            throw new InvalidOperationException("Flush pending journal rows before disposing.");
        disposed = true;
        projection?.Dispose();
        secret?.Dispose();
    }
}
