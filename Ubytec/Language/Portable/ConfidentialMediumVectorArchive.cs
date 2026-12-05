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
    private readonly int capacity, segmentRecords;
    private bool busy;
    internal JournalHeadCheckpoint Checkpoint { get; private set; }
    internal int LaneCapacity => capacity;
    private MediumCheckpointStore? retained;
    private JournalHeadCheckpoint? retainedPin;
    private ulong retainedThrough;

    internal void UseRetainedPrefix(MediumCheckpointStore checkpoint, JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (busy || retained is not null)
            throw new InvalidOperationException("Protected vector prefix already bound or archive busy.");
        ulong through = checkpoint.BindVectorPrefix(pin, source, sourcePin, archive, Checkpoint, access, capacity);
        retained = checkpoint; retainedPin = pin; retainedThrough = through;
    }


    internal void RequireRetainedPrefix(MediumCheckpointStore? checkpoint, JournalHeadCheckpoint? pin)
    {
        if (!ReferenceEquals(retained, checkpoint) ||
            (retained is null ? pin is not null : pin is null || retainedPin is null ||
                pin.Generation != retainedPin.Generation || pin.LastOrdinal != retainedPin.LastOrdinal ||
                pin.Digest != retainedPin.Digest || pin.Root.Kind != retainedPin.Root.Kind ||
                pin.Root.Length != retainedPin.Root.Length || pin.Root.Digest != retainedPin.Root.Digest))
            throw new InvalidDataException("Archive retained prefix differs from checkpoint predecessor.");
    }
    internal void RequireEvidenceAuthority(ConfidentialMediumReplayAuthority expected)
    {
        if (!ReferenceEquals(access, expected))
            throw new UnauthorizedAccessException("Evidence must retain the admitted vector authority.");
    }

    internal static FileJournalHeadStore OpenBound(string directory, IJournalBlockStore blocks,
        FileJournalHeadStore source, Guid archiveId, string genesisDigest, Guid domain,
        ConfidentialProtectionContext policy, int publicCapacity, ReadOnlySpan<byte> masterKey,
        IJournalDirectoryBarrier? barrier = null, int recordsPerSegment = 1)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(policy);
        if (source.RowWidth != Width || archiveId == Guid.Empty || archiveId == source.JournalId ||
            domain == Guid.Empty || masterKey.Length != 32)
            throw new ArgumentException("Invalid confidential archive identity.");
        _ = recordsPerSegment == 1
            ? ConfidentialVectorBlock.BlockBytes(publicCapacity)
            : ConfidentialVectorSegment.BlockBytes(publicCapacity, recordsPerSegment);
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
            // Retain exact legacy singleton key; batching is an explicitly
            // admitted archive policy, not an automatic reinterpretation.
            if (recordsPerSegment != 1)
            {
                Span<byte> grouping = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(grouping, recordsPerSegment);
                mac.AppendData("UVS0"u8);
                mac.AppendData(grouping);
            }
            if (!mac.TryGetHashAndReset(key, out int written) || written != 32)
                throw new CryptographicException("Cannot derive confidential vector archive key.");
            return new(directory, blocks, archiveId, MediumJournalVectorArchive.ArchiveWidth, key, barrier);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // Recover authenticated sidecar metadata and validate its final
    // encrypted range against the independently admitted source leaves.
    // No implicit declassification or replacement of a denied/corrupt
    // range. Historical ranges retain per-read verification.
    internal static ConfidentialMediumVectorArchive Recover(FileJournalHeadStore source,
        JournalHeadCheckpoint sourcePin, FileJournalHeadStore archive, JournalHeadCheckpoint archiveMinimum,
        ConfidentialMediumReplayAuthority access, NativeMediumJournalSession.InvokeEntry invoke,
        int publicCapacity, int recordsPerSegment = 1)
    {
        var current = MediumJournalRecovery.RecoverDerivedLatest(source, sourcePin, archive, archiveMinimum);
        var result = new ConfidentialMediumVectorArchive(source, sourcePin, archive, current,
            access, invoke, publicCapacity, recordsPerSegment);
        if (current.LastOrdinal != 0)
        {
            using var frontier = result.Read(current.LastOrdinal);
        }
        return result;
    }

    internal ConfidentialMediumVectorArchive(FileJournalHeadStore source, JournalHeadCheckpoint sourcePin,
        FileJournalHeadStore archive, JournalHeadCheckpoint archivePin, ConfidentialMediumReplayAuthority access,
        NativeMediumJournalSession.InvokeEntry invoke, int publicCapacity, int recordsPerSegment = 1)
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
        _ = recordsPerSegment == 1
            ? ConfidentialVectorBlock.BlockBytes(publicCapacity)
            : ConfidentialVectorSegment.BlockBytes(publicCapacity, recordsPerSegment);
        segmentRecords = recordsPerSegment;
        this.source = source; this.archive = archive; this.access = access;
        this.invoke = invoke; capacity = publicCapacity;
        this.sourcePin = source.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        Checkpoint = archive.OpenCheckpoint(archivePin.Generation, archivePin.Digest);
        if (Checkpoint.LastOrdinal > this.sourcePin.LastOrdinal)
            throw new InvalidDataException("Confidential vector archive exceeds source pin.");
    }

    internal void RequireCheckpointSource(FileJournalHeadStore expected, JournalHeadCheckpoint pin,
        ConfidentialPlaintextMemory memory)
    {
        if (!ReferenceEquals(source, expected) || sourcePin.Generation != pin.Generation ||
            sourcePin.Digest != pin.Digest || sourcePin.LastOrdinal != pin.LastOrdinal)
            throw new InvalidDataException("Confidential vector archive is bound to another checkpoint source.");
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked) ||
            memory != access.Memory)
            throw new InvalidOperationException("Checkpoint evidence requires the admitted protected memory policy.");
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

    private byte[] SegmentOrder(ulong first, ulong count)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-SECRET-VECTOR-SOURCE-SEGMENT-V0\0"u8);
        for (ulong i = 0; i < count; i++) hash.AppendData(Order(SourceRange(first + i)));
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
        if (retained is not null && ordinal <= retainedThrough)
            return retained.ReadRetainedProtectedClock(retainedPin!, ordinal, access, capacity);
        var range = archive.FindRange(Checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing confidential vector range.");
        if (segmentRecords != 1)
        {
            return ReadGroup(range, stackalloc ulong[] { ordinal })[0];
        }
        if (range.First != ordinal || range.Last != ordinal || range.Block.Kind != JournalStorageKind.Confidential ||
            range.Block.Length != ConfidentialVectorBlock.BlockBytes(capacity) + PortableConfidentialEnvelope.HeaderBytes + 64)
            throw new InvalidDataException("Invalid confidential vector range identity.");
        return ConfidentialVectorBlock.Open(invoke, archive.ReadBlock(range.Block), range.Block,
            source.JournalId, archive.JournalId, access.Domain, ordinal, capacity,
            Order(SourceRange(ordinal)), access.Policy, access.Device, access.Authority,
            access.AuthorizeOpen, access.Memory);
    }

    private ConfidentialVectorLanes[] ReadGroup(JournalRangeReference range, ReadOnlySpan<ulong> ordinals)
    {
        ulong count = range.Last - range.First + 1;
        if (range.First == 0 || range.Last > Checkpoint.LastOrdinal || range.Last < range.First ||
            count > (ulong)segmentRecords || range.Block.Kind != JournalStorageKind.Confidential ||
            range.Block.Length != ConfidentialVectorSegment.BlockBytes(capacity, segmentRecords) + PortableConfidentialEnvelope.HeaderBytes + 64)
            throw new InvalidDataException("Invalid protected vector segment range.");
        return ConfidentialVectorSegment.OpenMany(invoke, archive.ReadBlock(range.Block), range.Block,
            source.JournalId, archive.JournalId, access.Domain, range.First, count, ordinals,
            capacity, segmentRecords, SegmentOrder(range.First, count), access);
    }

    internal ConfidentialVectorLanes Read(ulong ordinal)
    {
        if (busy) throw new InvalidOperationException("Reentrant confidential archive operation.");
        busy = true;
        try { return ReadCore(ordinal); }
        finally { busy = false; }
    }

    // Trusted checkpoint capture only. The existing source pin, domain,
    // ordinal grant and dual-KEM open policy remain mandatory.
    internal void ReadCheckpointEvent(ulong ordinal, Span<ulong> destination)
    {
        if (busy || ordinal == 0 || ordinal > Checkpoint.LastOrdinal || destination.Length != Width)
            throw new InvalidOperationException("Invalid checkpoint source event read.");
        busy = true;
        try
        {
            Authorize(ordinal);
            if (retained is not null && ordinal <= retainedThrough)
            {
                if (!retained.TryReadRetainedDependency(retainedPin!, ordinal, destination))
                    throw new InvalidDataException("Missing retained protected event dependency.");
            }
            else ReadSource(SourceRange(ordinal), ordinal, destination);
        }
        catch
        {
            destination.Clear();
            throw;
        }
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

    private ConfidentialVectorLanes Derive(ulong ordinal, JournalRangeReference sourceRange,
        Func<ulong, ConfidentialVectorLanes> resolve)
    {
        Authorize(ordinal);
        using var owner = new ConfidentialPlaintextBuffer(Width * 8, access.Memory);
        ReadSource(sourceRange, ordinal, MemoryMarshal.Cast<byte, ulong>(owner.Span));
        owner.SealReadOnly();
        var row = MemoryMarshal.Cast<byte, ulong>(owner.ReadOnlySpan);
        var parents = new ConfidentialVectorLanes?[5];
        try
        {
            // Admit every edge before opening any predecessor segment.
            for (int i = 0; i < parents.Length; i++)
            {
                ulong edge = row[NativeMediumVectorProjector.EdgeFields[i]];
                if (edge >= ordinal) throw new InvalidDataException("Future protected dependency.");
                if (edge != 0) Authorize(edge);
            }
            Span<ulong> requested = stackalloc ulong[5];
            Span<int> slots = stackalloc int[5];
            for (int i = 0; i < parents.Length; i++)
            {
                ulong edge = row[NativeMediumVectorProjector.EdgeFields[i]];
                if (edge == 0 || parents[i] is not null) continue;
                // The exact committed range is resolved under the same
                // authenticated archive pin; no range supplied by the guest.
                if (segmentRecords != 1 && edge <= Checkpoint.LastOrdinal &&
                    (retained is null || edge > retainedThrough))
                {
                    var range = archive.FindRange(Checkpoint, edge)
                        ?? throw new InvalidDataException("Missing confidential vector range.");
                    int requests = 0;
                    for (int j = i; j < parents.Length; j++)
                    {
                        ulong other = row[NativeMediumVectorProjector.EdgeFields[j]];
                        if (other < range.First || other > range.Last || parents[j] is not null ||
                            requested[..requests].Contains(other)) continue;
                        requested[requests] = other;
                        slots[requests++] = j;
                    }
                    var values = ReadGroup(range, requested[..requests]);
                    for (int j = 0; j < requests; j++) parents[slots[j]] = values[j];
                    // Preserve duplicate semantic slots as aliases to the
                    // same exact lease, including those after other edges.
                    for (int j = i; j < parents.Length; j++)
                    {
                        if (parents[j] is not null) continue;
                        ulong other = row[NativeMediumVectorProjector.EdgeFields[j]];
                        int match = requested[..requests].IndexOf(other);
                        if (match >= 0) parents[j] = values[match];
                    }
                }
                else
                {
                    parents[i] = resolve(edge);
                    for (int j = i + 1; j < parents.Length; j++)
                        if (row[NativeMediumVectorProjector.EdgeFields[j]] == edge)
                            parents[j] = parents[i];
                }
            }
            return ConfidentialMediumVectorProjector.Project(invoke, source.JournalId,
                row, parents, capacity, access.Memory);
        }
        finally
        {
            // All leases must be retired even if an individual retirement fails.
            List<Exception>? failures = null;
            for (int i = 0; i < parents.Length; i++)
            {
                var parent = parents[i];
                if (parent is null) continue;
                bool alreadyRetired = false;
                for (int j = 0; j < i; j++)
                    if (ReferenceEquals(parent, parents[j])) { alreadyRetired = true; break; }
                if (alreadyRetired) continue;
                try { parent.Dispose(); }
                catch (Exception ex) { (failures ??= new()).Add(ex); }
            }
            if (failures is not null) throw new AggregateException("Protected vector retirement failed.", failures);
        }
    }

    // Fixed public group capacity; never rotate on private sparsity.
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
                int count = (int)Math.Min((ulong)segmentRecords, through - ordinal + 1);
                JournalStorageBlock block;
                // Public frontier and policy alone choose group boundaries.
                for (int i = 0; i < count; i++) Authorize(ordinal + (ulong)i);
                if (segmentRecords == 1)
                {
                    using var vector = Derive(ordinal, SourceRange(ordinal), ReadCore);
                    block = ConfidentialVectorBlock.Seal(invoke, vector, archive.JournalId, access.Domain,
                        ordinal, Order(SourceRange(ordinal)), access.Policy, encapsulator);
                }
                else
                {
                    block = ConfidentialVectorSegment.SealStreaming(invoke, source.JournalId, archive.JournalId,
                        access.Domain, ordinal, count,
                        (current, readPending) => Derive(current, SourceRange(current),
                            edge => edge >= ordinal ? readPending(edge) : ReadCore(edge)),
                        capacity, segmentRecords, SegmentOrder(ordinal, (ulong)count),
                        access.Policy, encapsulator, access.Memory);
                }
                Checkpoint = archive.Append(Checkpoint, ordinal, (ulong)count, block);
            }
            return Checkpoint;
        }
        finally { busy = false; }
    }
}
