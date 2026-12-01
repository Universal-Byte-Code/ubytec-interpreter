using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Derived confidential archive under exclusive trusted custody.
/// Every vector, including initial public roots, is encrypted. The
/// authoritative source journal remains independently recoverable.
/// No vector plaintext or private codec size enters the block store.
/// </summary>
internal sealed class ConfidentialMediumVectorArchive
{
    private const int Width = PublicMediumJournalBridge.Width;
    private readonly FileJournalHeadStore source, archive;
    private readonly JournalHeadCheckpoint sourcePin;
    private readonly ConfidentialMediumReplayAuthority access;
    private readonly NativeMediumJournalSession.InvokeEntry invoke;
    private readonly int capacity;
    private bool busy;
    internal JournalHeadCheckpoint Checkpoint { get; private set; }

    internal static FileJournalHeadStore OpenBound(string directory, IJournalBlockStore blocks,
        FileJournalHeadStore source, Guid archiveId, string genesisDigest, Guid domain,
        ConfidentialProtectionContext policy, int publicCapacity, ReadOnlySpan<byte> masterKey,
        IJournalDirectoryBarrier? barrier = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(policy);
        if (source.RowWidth != Width || archiveId == Guid.Empty || archiveId == source.JournalId ||
            domain == Guid.Empty || masterKey.Length != 32)
            throw new ArgumentException("Invalid confidential archive identity.");
        _ = ConfidentialVectorBlock.BlockBytes(publicCapacity);
        var genesis = source.OpenCheckpoint(0, genesisDigest);
        Span<byte> binding = stackalloc byte[116];
        source.JournalId.TryWriteBytes(binding[..16]);
        archiveId.TryWriteBytes(binding[16..32]);
        domain.TryWriteBytes(binding[32..48]);
        Convert.FromHexString(genesis.Digest).CopyTo(binding[48..80]);
        policy.ExportDigest().CopyTo(binding[80..112]);
        BinaryPrimitives.WriteInt32LittleEndian(binding[112..], publicCapacity);
        Span<byte> key = stackalloc byte[32];
        try
        {
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
            mac.AppendData("UBYTEC-CONFIDENTIAL-VECTOR-ARCHIVE-KEY-V0\0"u8);
            mac.AppendData(binding);
            if (!mac.TryGetHashAndReset(key, out int written) || written != 32)
                throw new CryptographicException("Cannot derive confidential vector archive key.");
            return new(directory, blocks, archiveId, MediumJournalVectorArchive.ArchiveWidth, key, barrier);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal ConfidentialMediumVectorArchive(FileJournalHeadStore source, JournalHeadCheckpoint sourcePin,
        FileJournalHeadStore archive, JournalHeadCheckpoint archivePin, ConfidentialMediumReplayAuthority access,
        NativeMediumJournalSession.InvokeEntry invoke, int publicCapacity)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(invoke);
        ArgumentNullException.ThrowIfNull(access.Policy);
        ArgumentNullException.ThrowIfNull(access.Device);
        ArgumentNullException.ThrowIfNull(access.Authority);
        ArgumentNullException.ThrowIfNull(access.AuthorizeOrdinal);
        ArgumentNullException.ThrowIfNull(access.AuthorizeOpen);
        if (source.RowWidth != Width || archive.RowWidth != MediumJournalVectorArchive.ArchiveWidth ||
            source.JournalId == archive.JournalId || access.Domain == Guid.Empty ||
            access.Memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentException("Invalid protected archive binding.");
        _ = ConfidentialVectorBlock.BlockBytes(publicCapacity);
        this.source = source; this.archive = archive; this.access = access;
        this.invoke = invoke; capacity = publicCapacity;
        this.sourcePin = source.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        Checkpoint = archive.OpenCheckpoint(archivePin.Generation, archivePin.Digest);
        if (Checkpoint.LastOrdinal > this.sourcePin.LastOrdinal)
            throw new InvalidDataException("Confidential vector archive exceeds source pin.");
    }

    private JournalRangeReference SourceRange(ulong ordinal) =>
        source.FindRange(sourcePin, ordinal) ?? throw new InvalidDataException("Missing authenticated source range.");

    // Stable across later source checkpoints: the immutable source leaf
    // identity is resolved under the admitted source pin on EVERY read.
    // The source genesis, domain, capacity and policy bind the head key.
    // Ciphertext identity additionally binds the exact event ordinal.
    private static byte[] Order(JournalRangeReference range)
    {
        Span<byte> identity = stackalloc byte[52];
        BinaryPrimitives.WriteUInt64LittleEndian(identity[..8], range.First);
        BinaryPrimitives.WriteUInt64LittleEndian(identity[8..16], range.Last);
        BinaryPrimitives.WriteInt32LittleEndian(identity[16..20], range.Block.Length);
        Convert.FromHexString(range.Block.Digest).CopyTo(identity[20..]);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-SECRET-VECTOR-SOURCE-RANGE-V0\0"u8);
        hash.AppendData(identity);
        return hash.GetHashAndReset();
    }

    private void Authorize(ulong ordinal)
    {
        if (!access.AuthorizeOrdinal(ordinal))
            throw new UnauthorizedAccessException("Protected vector ordinal is not authorized.");
    }

    private ConfidentialVectorLanes ReadCore(ulong ordinal)
    {
        if (ordinal == 0 || ordinal > Checkpoint.LastOrdinal)
            throw new InvalidDataException("Missing committed confidential vector.");
        Authorize(ordinal);
        var range = archive.FindRange(Checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing confidential vector range.");
        if (range.First != ordinal || range.Last != ordinal || range.Block.Kind != JournalStorageKind.Confidential ||
            range.Block.Length != ConfidentialVectorBlock.BlockBytes(capacity) + PortableConfidentialEnvelope.HeaderBytes + 64)
            throw new InvalidDataException("Invalid confidential vector range identity.");
        return ConfidentialVectorBlock.Open(invoke, archive.ReadBlock(range.Block), range.Block,
            source.JournalId, archive.JournalId, access.Domain, ordinal, capacity,
            Order(SourceRange(ordinal)), access.Policy, access.Device, access.Authority,
            access.AuthorizeOpen, access.Memory);
    }

    internal ConfidentialVectorLanes Read(ulong ordinal)
    {
        if (busy) throw new InvalidOperationException("Reentrant confidential archive operation.");
        busy = true;
        try { return ReadCore(ordinal); }
        finally { busy = false; }
    }

    private void ReadSource(JournalRangeReference range, ulong ordinal, Span<ulong> destination)
    {
        var block = source.ReadBlock(range.Block);
        ulong count = range.Last - range.First + 1;
        if (ConfidentialJournalRange.IsDescriptor(block))
        {
            var descriptor = ConfidentialJournalRange.Decode(block, source.JournalId, Width, range.First, count);
            if (descriptor.Domain != access.Domain || descriptor.PolicyDigest != access.Policy.Digest)
                throw new UnauthorizedAccessException("Source event protection domain differs.");
            var projection = source.ReadBlock(descriptor.Projection);
            JournalSegmentCodec.Validate(projection.Bytes, Width, range.First, count);
            if (!ConfidentialJournalSegment.TryRead(source.ReadBlock(descriptor.Ciphertext),
                descriptor.Ciphertext, source.JournalId, access.Domain, Width, range.First, count,
                descriptor.BlockBytes, Convert.FromHexString(descriptor.Projection.Digest), access.Policy,
                access.Device, access.Authority, access.AuthorizeOpen, access.Memory, ordinal, destination))
                throw new InvalidDataException("Missing confidential source event.");
        }
        else
        {
            // Only initial public roots are allowed in this conservative
            // confidential-medium policy. Never derive from redacted rows.
            if (!new PublicJournalSegment.Reader(block, Width, range.First, count).TryRead(ordinal, destination) ||
                destination[5] != 8 || destination[2] != 1 || destination[0] != 0)
                throw new InvalidDataException("Unexpected public execution row in confidential archive.");
        }
        if (destination[4] != ordinal || destination[3] == 0)
            throw new InvalidDataException("Invalid protected source event identity.");
    }

    private JournalStorageBlock Derive(ulong ordinal, JournalRangeReference sourceRange,
        IConfidentialKemEncapsulator encapsulator)
    {
        Authorize(ordinal);
        using var owner = new ConfidentialPlaintextBuffer(Width * 8, access.Memory);
        ReadSource(sourceRange, ordinal, MemoryMarshal.Cast<byte, ulong>(owner.Span));
        owner.SealReadOnly();
        var row = MemoryMarshal.Cast<byte, ulong>(owner.ReadOnlySpan);
        var parents = new ConfidentialVectorLanes?[5];
        try
        {
            for (int i = 0; i < parents.Length; i++)
            {
                ulong edge = row[NativeMediumVectorProjector.EdgeFields[i]];
                if (edge >= ordinal) throw new InvalidDataException("Future protected dependency.");
                if (edge != 0) parents[i] = ReadCore(edge);
            }
            using var vector = ConfidentialMediumVectorProjector.Project(invoke, source.JournalId,
                row, parents, capacity, access.Memory);
            return ConfidentialVectorBlock.Seal(invoke, vector, archive.JournalId, access.Domain,
                ordinal, Order(sourceRange), access.Policy, encapsulator);
        }
        finally
        {
            // All leases must be retired even if an individual retirement fails.
            List<Exception>? failures = null;
            foreach (var parent in parents)
            {
                try { parent?.Dispose(); }
                catch (Exception ex) { (failures ??= new()).Add(ex); }
            }
            if (failures is not null) throw new AggregateException("Protected vector retirement failed.", failures);
        }
    }

    // One fixed-size ciphertext per event; no batching based on sparsity.
    // Recover the latest independently pinned head before retrying an
    // uncertain append. Already committed ciphertext is never re-encrypted
    // or replaced. Source execution/acknowledgement is independent.
    internal JournalHeadCheckpoint Extend(ulong through, IConfidentialKemEncapsulator encapsulator)
    {
        ArgumentNullException.ThrowIfNull(encapsulator);
        if (busy) throw new InvalidOperationException("Reentrant confidential archive operation.");
        busy = true;
        try
        {
            if (through < Checkpoint.LastOrdinal || through > sourcePin.LastOrdinal)
                throw new ArgumentOutOfRangeException(nameof(through));
            if (archive.ReadNext(Checkpoint) is not null)
                throw new InvalidOperationException("Recover latest confidential archive checkpoint first.");
            while (Checkpoint.LastOrdinal < through)
            {
                ulong ordinal = Checkpoint.LastOrdinal + 1;
                var block = Derive(ordinal, SourceRange(ordinal), encapsulator);
                Checkpoint = archive.Append(Checkpoint, ordinal, 1, block);
            }
            return Checkpoint;
        }
        finally { busy = false; }
    }
}
