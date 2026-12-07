using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Derived public vector archive. The event journal is authoritative;
/// the archive may lag and can be rebuilt. No independent execution or
/// acknowledgement is authorized by an archive head. Exclusive trusted
/// custody and independent anti-rollback pins are required.</summary>
internal sealed class MediumJournalVectorArchive
{
    internal const int ArchiveWidth = 19; // dedicated directory identity, not a row codec
    private const int SourceWidth = PublicMediumJournalBridge.Width;
    private const int HeaderBytes = 44; // VJA0 + source generation + source head digest
    private readonly FileJournalHeadStore source, archive;
    private readonly JournalHeadCheckpoint sourcePin;
    internal JournalHeadCheckpoint Checkpoint { get; private set; }
    private MediumCheckpointStore? retained;
    private JournalHeadCheckpoint? retainedPin;
    private ulong retainedThrough;

    // Attach once before extending. Missing older vectors must fail
    // closed even when the original archive blocks still exist.
    internal void UseRetainedPrefix(MediumCheckpointStore checkpoint, JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (retained is not null) throw new InvalidOperationException("Vector prefix already bound.");
        ulong through = checkpoint.BindVectorPrefix(pin, source, sourcePin, archive, Checkpoint, null);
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

    // Public evidence construction must obey exactly the same retained
    // prefix boundary as vector derivation. No source-payload fallback.
    internal void ReadCheckpointEvent(ulong ordinal, Span<ulong> destination)
    {
        if (destination.Length != SourceWidth)
            throw new ArgumentException("Wrong checkpoint event extent.");
        destination.Clear();
        if (ordinal == 0 || ordinal > Checkpoint.LastOrdinal)
            throw new InvalidDataException("Checkpoint event outside the vector frontier.");
        try
        {
            if (retained is not null && ordinal <= retainedThrough)
            {
                if (!retained.TryReadRetainedDependency(retainedPin!, ordinal, destination))
                    throw new InvalidDataException("Missing retained public checkpoint event.");
            }
            else
            {
                var range = source.FindRange(sourcePin, ordinal)
                    ?? throw new InvalidDataException("Missing public checkpoint event range.");
                var block = source.ReadBlock(range.Block);
                if (block.Reference.Kind != JournalStorageKind.Public ||
                    ConfidentialJournalRange.IsDescriptor(block) ||
                    !new PublicJournalSegment.Reader(block, SourceWidth, range.First,
                        range.Last - range.First + 1).TryRead(ordinal, destination))
                    throw new InvalidDataException("Invalid public checkpoint event.");
            }
            if (destination[4] != ordinal || destination[3] == 0)
                throw new InvalidDataException("Invalid public checkpoint event identity.");
        }
        catch { destination.Clear(); throw; }
    }

    internal static FileJournalHeadStore OpenBound(string directory, IJournalBlockStore blocks,
        FileJournalHeadStore source, Guid archiveJournal, string sourceGenesisDigest,
        ReadOnlySpan<byte> masterKey, IJournalDirectoryBarrier? barrier = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.RowWidth != SourceWidth || archiveJournal == Guid.Empty ||
            source.JournalId == archiveJournal || masterKey.Length != 32)
            throw new ArgumentException("Invalid vector archive identity.");
        var genesis = source.OpenCheckpoint(0, sourceGenesisDigest);
        Span<byte> binding = stackalloc byte[64];
        Span<byte> key = stackalloc byte[32];
        try
        {
            source.JournalId.TryWriteBytes(binding[..16]);
            archiveJournal.TryWriteBytes(binding[16..32]);
            Convert.FromHexString(genesis.Digest).CopyTo(binding[32..]);
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
            mac.AppendData("UBYTEC-MEDIUM-VECTOR-ARCHIVE-KEY-V0\0"u8);
            mac.AppendData(binding);
            if (!mac.TryGetHashAndReset(key, out int written) || written != 32)
                throw new CryptographicException("Cannot derive vector archive key.");
            return new(directory, blocks, archiveJournal, ArchiveWidth, key, barrier);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(binding);
        }
    }

    // Explicit sidecar recovery from an independently trusted minimum.
    // Normal constructor semantics remain exact-pin (not latest).
    internal static MediumJournalVectorArchive Recover(FileJournalHeadStore source,
        JournalHeadCheckpoint sourcePin, FileJournalHeadStore archive, JournalHeadCheckpoint archiveMinimum) =>
        new(source, sourcePin, archive,
            MediumJournalRecovery.RecoverDerivedLatest(source, sourcePin, archive, archiveMinimum));

    internal MediumJournalVectorArchive(FileJournalHeadStore source, JournalHeadCheckpoint sourcePin,
        FileJournalHeadStore archive, JournalHeadCheckpoint archivePin)
    {
        if (source.RowWidth != SourceWidth || archive.RowWidth != ArchiveWidth ||
            source.JournalId == archive.JournalId)
            throw new ArgumentException("Invalid vector archive binding.");
        this.source = source; this.archive = archive;
        this.sourcePin = source.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        Checkpoint = archive.OpenCheckpoint(archivePin.Generation, archivePin.Digest);
        if (Checkpoint.LastOrdinal > this.sourcePin.LastOrdinal)
            throw new InvalidDataException("Vector archive is ahead of its source.");
        if (Checkpoint.LastOrdinal != 0)
        {
            // The final archived chunk records the exact source checkpoint
            // under which it was derived. Verify ancestry, not just ordinal.
            var range = archive.FindRange(Checkpoint, Checkpoint.LastOrdinal)
                ?? throw new InvalidDataException("Missing vector archive frontier.");
            var (generation, digest) = archive.ReadPublic(range.Block, Anchor);
            var anchor = source.OpenCheckpoint(generation, digest);
            if (anchor.LastOrdinal < range.Last || anchor.Generation > this.sourcePin.Generation)
                throw new InvalidDataException("Invalid vector source anchor.");
            while (anchor.Generation < this.sourcePin.Generation)
                anchor = source.ReadNext(anchor)
                    ?? throw new InvalidDataException("Source checkpoint ancestry is incomplete.");
            if (anchor.Digest != this.sourcePin.Digest)
                throw new CryptographicException("Vector archive source lineage mismatch.");
        }
    }

    // Require the very same source store and independently admitted
    // checkpoint; ordinal equality alone is not a lineage proof.
    internal void RequireCheckpointSource(FileJournalHeadStore expected, JournalHeadCheckpoint pin)
    {
        if (!ReferenceEquals(source, expected) || sourcePin.Generation != pin.Generation ||
            sourcePin.Digest != pin.Digest || sourcePin.LastOrdinal != pin.LastOrdinal)
            throw new InvalidDataException("Vector archive is bound to another checkpoint source.");
    }

    private static (ulong Generation, string Digest) Anchor(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length <= HeaderBytes ||
            !bytes[..4].SequenceEqual("VJA0"u8))
            throw new InvalidDataException("Invalid vector archive block.");
        return (BinaryPrimitives.ReadUInt64LittleEndian(bytes[4..12]), Convert.ToHexString(bytes[12..44]));
    }

    // Read one independently decodable UVS0 range, retaining only the
    // requested vector and decoder's previous/current working values.
    internal bool TryRead(ulong ordinal, out PortableVectorClock? clock,
        NativeMediumJournalSession.InvokeEntry? native = null)
    {
        clock = null;
        if (ordinal == 0 || ordinal > Checkpoint.LastOrdinal) return false;
        if (retained is not null && ordinal <= retainedThrough)
        {
            clock = retained.ReadRetainedPublicClock(retainedPin!, ordinal);
            return true;
        }
        var range = archive.FindRange(Checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing vector archive range.");
        clock = archive.ReadPublic(range.Block, bytes =>
        {
            _ = Anchor(bytes);
            var payload = bytes[HeaderBytes..];
            ulong count = range.Last - range.First + 1;
            if (native is not null)
                return NativeVectorSegmentReader.Read(native, payload, source.JournalId, range.First, count, ordinal);
            PortableVectorClock? found = null;
            // The complete containing block was independently verified.
            PortableVectorClock.Segment.Read(payload, source.JournalId, range.First,
                count, SHA256.HashData(payload), (index, value) =>
                { if (index == ordinal) found = value; });
            return found ?? throw new InvalidDataException("Missing vector in admitted segment.");
        });
        return true;
    }

    private T?[] ResolveParents<T>(ReadOnlySpan<ulong> row, ulong ordinal,
        ulong first, List<T> pending, NativeMediumJournalSession.InvokeEntry? native,
        Func<PortableVectorClock, T> restore, Func<T, ulong, ulong> counter) where T : class
    {
        if (row[4] != ordinal || row[1] == 0 || row[2] == 0 || row[3] == 0 ||
            (row[2] == 1 ? row[13] != 0 : row[13] == 0))
            throw new InvalidDataException("Invalid source event identity.");
        var parents = new T?[5];
        for (int slot = 0; slot < parents.Length; slot++)
        {
            int field = NativeMediumVectorProjector.EdgeFields[slot];
            ulong edge = row[field];
            if (edge == 0) continue;
            if (edge >= ordinal) throw new InvalidDataException("Future vector dependency.");
            T parent;
            if (edge >= first)
                parent = pending[checked((int)(edge - first))];
            else
            {
                if (!TryRead(edge, out var saved, native))
                    throw new InvalidDataException("Missing committed vector dependency.");
                parent = restore(saved!);
            }
            if (field == 13 && counter(parent, row[1]) != row[2] - 1)
                throw new InvalidDataException("Inconsistent local vector predecessor.");
            parents[slot] = parent;
        }
        return parents;
    }

    private PortableCausalBoundary ProjectBoundary(ReadOnlySpan<ulong> row, ulong ordinal,
        ulong first, List<PortableCausalBoundary> pending)
    {
        var parents = ResolveParents(row, ordinal, first, pending, null,
            PortableCausalBoundary.FromVector, static (parent, lane) => parent.Counter(lane));
        return PortableCausalBoundary.Commit(new(new(source.JournalId, row[1]), row[2]),
            parents.OfType<PortableCausalBoundary>());
    }

    private PortableVectorClock ProjectNative(ReadOnlySpan<ulong> row, ulong ordinal,
        ulong first, List<PortableVectorClock> pending, NativeMediumJournalSession.InvokeEntry native)
    {
        var parents = ResolveParents(row, ordinal, first, pending, native,
            static parent => parent, static (parent, lane) => parent.Counter(lane));
        return NativeMediumVectorProjector.Project(native, source.JournalId, row, parents);
    }

    // Only already durable PUBLIC event rows may be materialized by this
    // managed implementation. Never fall back to a public projection of
    // a secret range; causal metadata itself may be sensitive.
    internal JournalHeadCheckpoint Extend(ulong through, int recordsPerChunk, int byteBudget,
        NativeMediumJournalSession.InvokeEntry? native = null,
        JournalStorageAccess nativeAccess = JournalStorageAccess.Buffered, string? stagingDirectory = null)
    {
        if (through < Checkpoint.LastOrdinal || through > sourcePin.LastOrdinal ||
            recordsPerChunk < 1 || byteBudget <= HeaderBytes + 22 ||
            byteBudget > JournalStorageReference.MaximumBytes)
            throw new ArgumentException("Invalid vector archive extension.");
        if (nativeAccess is not (JournalStorageAccess.Buffered or JournalStorageAccess.Mapped) ||
            (nativeAccess == JournalStorageAccess.Mapped && (native is null || string.IsNullOrEmpty(stagingDirectory))))
            throw new ArgumentException("Mapped vector staging requires the native writer and staging directory.");
        if (archive.ReadNext(Checkpoint) is not null)
            throw new InvalidOperationException("Reopen the latest archive head before retry.");
        JournalRangeReference? sourceRange = null;
        PublicJournalSegment.Reader? sourceReader = null;
        Span<ulong> row = stackalloc ulong[SourceWidth];
        Span<byte> archivePrefix = stackalloc byte[HeaderBytes];
        "VJA0"u8.CopyTo(archivePrefix);
        BinaryPrimitives.WriteUInt64LittleEndian(archivePrefix[4..12], sourcePin.Generation);
        Convert.FromHexString(sourcePin.Digest).CopyTo(archivePrefix[12..]);
        while (Checkpoint.LastOrdinal < through)
        {
            ulong first = Checkpoint.LastOrdinal + 1;
            // Managed projection retains shared immutable boundaries, not one
            // complete sparse array per event. Native ABI remains unchanged.
            var pendingBoundaries = new List<PortableCausalBoundary>();
            var pendingNative = new List<PortableVectorClock>();
            int acceptedCount = 0;
            using PortableVectorClock.Segment.IWriter writer = native is null
                ? new PortableVectorClock.Segment.Writer(source.JournalId, first, byteBudget - HeaderBytes)
                : new NativeVectorSegmentWriter(native, source.JournalId, first, byteBudget - HeaderBytes, nativeAccess, stagingDirectory);
            ulong ordinal = first;
            // Keep only this chunk's vectors for intra-chunk dependency
            // resolution. Each accepted record is encoded exactly once.
            while (acceptedCount < recordsPerChunk)
            {
                if (sourceRange is null || ordinal > sourceRange.Last)
                {
                    sourceRange = source.FindRange(sourcePin, ordinal)
                        ?? throw new InvalidDataException("Missing source event range.");
                    var block = source.ReadBlock(sourceRange.Block);
                    if (block.Reference.Kind != JournalStorageKind.Public ||
                        ConfidentialJournalRange.IsDescriptor(block))
                        throw new InvalidOperationException("Confidential vector archive requires protected custody.");
                    sourceReader = new PublicJournalSegment.Reader(block, SourceWidth, sourceRange.First,
                        sourceRange.Last - sourceRange.First + 1);
                }
                if (!sourceReader!.TryRead(ordinal, row))
                    throw new InvalidDataException("Missing source event row.");
                PortableCausalBoundary? boundary = native is null
                    ? ProjectBoundary(row, ordinal, first, pendingBoundaries) : null;
                var candidate = boundary is not null ? boundary.ToVector()
                    : ProjectNative(row, ordinal, first, pendingNative, native!);
                if (!writer.TryAppend(candidate))
                {
                    if (acceptedCount == 0)
                        throw new InvalidOperationException("One vector exceeds this archive block budget; source remains authoritative.");
                    break;
                }
                if (boundary is not null) pendingBoundaries.Add(boundary);
                else pendingNative.Add(candidate);
                acceptedCount++;
                if (ordinal == through) break;
                ++ordinal;
            }
            Span<byte> prefix = archivePrefix;
            if (writer is NativeVectorSegmentWriter nativeWriter)
                Checkpoint = nativeWriter.Publish(archive, Checkpoint, prefix);
            else
            {
                byte[] accepted = writer.Seal();
                byte[] framed = new byte[HeaderBytes + accepted.Length];
                prefix.CopyTo(framed);
                accepted.CopyTo(framed, HeaderBytes);
                Checkpoint = archive.Append(Checkpoint, first, (ulong)acceptedCount,
                    JournalStorageBlock.FromPublic(framed));
            }
        }
        return Checkpoint;
    }
}
