using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

/// <summary>Immutable semantic checkpoint transaction. Sections occupy
/// consecutive physical slots in the admitted layout; the final public
/// manifest marker commits their authenticated root and the exact causal
/// evidence head. No private section digest is made public in secret mode.
/// Only trusted exclusive custody can create a checkpoint. Opening it
/// does not validate semantic restorability or authorize pruning.</summary>
internal sealed record MediumCheckpointPredecessor(Guid CheckpointId,
    JournalHeadCheckpoint ManifestPin, ulong SourceOrdinal);

// Public admission metadata only. The checkpoint layout and protection
// authority are independently supplied at reopening; no keys, pointers,
// occupancy information or private state belong in this descriptor.
internal sealed record MediumCheckpointReopenDescriptor(Guid SourceJournal, Guid CheckpointId,
    Guid EvidenceId, JournalHeadCheckpoint Source, JournalHeadCheckpoint Vector,
    JournalHeadCheckpoint Evidence, JournalHeadCheckpoint Manifest,
    string LayoutDigest, int LaneCapacity, ConfidentialPlaintextMemory Memory,
    bool Confidential, MediumCheckpointPredecessor? Predecessor);

internal sealed class MediumCheckpointStore : IDisposable
{
    private const int Width = 19;
    private readonly FileJournalHeadStore heads;
    private readonly Guid source;
    private readonly JournalHeadCheckpoint sourcePin, vectorPin, evidencePin;
    private readonly MediumCheckpointEvidenceStore evidence;
    private readonly MediumCheckpointLayout layout;
    private readonly IJournalDirectoryBarrier barrier;
    private readonly ConfidentialPlaintextMemory memory;
    private readonly ConfidentialMediumReplayAuthority? access;
    private readonly Func<Guid, JournalHeadCheckpoint, bool>? authorizeState;
    private readonly byte[] binding;
    private readonly MediumCheckpointPredecessor? predecessor;
    private bool busy;

    internal MediumCheckpointStore(string directory, IJournalBlockStore blocks,
        Guid checkpointId, Guid source, JournalHeadCheckpoint sourcePin,
        JournalHeadCheckpoint vectorPin, MediumCheckpointEvidenceStore evidence,
        JournalHeadCheckpoint evidencePin, MediumCheckpointLayout layout,
        ReadOnlySpan<byte> masterKey, ConfidentialPlaintextMemory memory,
        IJournalDirectoryBarrier barrier, ConfidentialMediumReplayAuthority? access = null,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState = null,
        MediumCheckpointPredecessor? predecessor = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(barrier);
        ArgumentNullException.ThrowIfNull(sourcePin);
        ArgumentNullException.ThrowIfNull(vectorPin);
        ArgumentNullException.ThrowIfNull(evidencePin);
        if (!BitConverter.IsLittleEndian || source == Guid.Empty || checkpointId == Guid.Empty ||
            checkpointId == source || checkpointId == evidence.JournalId || masterKey.Length != 32 ||
            sourcePin.LastOrdinal == 0 || vectorPin.LastOrdinal > sourcePin.LastOrdinal ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked) ||
            (access is null) != (authorizeState is null) ||
            (access is not null && (access.Domain == Guid.Empty || access.Memory != memory)))
            throw new ArgumentException("Invalid semantic checkpoint storage binding.");
        if (predecessor is not null &&
            (predecessor.CheckpointId == Guid.Empty || predecessor.CheckpointId == checkpointId ||
             predecessor.CheckpointId == source || predecessor.CheckpointId == evidence.JournalId ||
             predecessor.ManifestPin is null || predecessor.ManifestPin.LastOrdinal == 0 ||
             predecessor.SourceOrdinal == 0 || predecessor.SourceOrdinal >= sourcePin.LastOrdinal))
            throw new ArgumentException("Invalid checkpoint predecessor binding.");
        this.predecessor = predecessor;
        evidence.RequireBinding(source, sourcePin, vectorPin, access is not null, memory);
        evidence.RequireCheckpointAuthority(access);
        if (evidence.PublicSlots != layout.EvidenceSlots)
            throw new InvalidDataException("Causal evidence capacity differs from checkpoint layout.");
        this.source = source; this.sourcePin = sourcePin; this.vectorPin = vectorPin;
        this.evidence = evidence; this.evidencePin = evidencePin; this.layout = layout;
        this.barrier = barrier; this.memory = memory; this.access = access;
        this.authorizeState = authorizeState;
        // V9/V10 require publication-bound capture; older manifests were
        // generated before the session checked exact journal/head identity.
        // Bind only public admission metadata and authenticated pins. The
        // source and vector payloads need not exist to reopen this store.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(predecessor is null
            ? "UBYTEC-MEDIUM-CHECKPOINT-MANIFEST-V9\0"u8
            : "UBYTEC-MEDIUM-CHECKPOINT-MANIFEST-V10\0"u8);
        Span<byte> id = stackalloc byte[16];
        foreach (Guid value in new[] { source, checkpointId, evidence.JournalId })
        {
            value.TryWriteBytes(id);
            hash.AppendData(id);
        }
        AppendPin(hash, sourcePin);
        AppendPin(hash, vectorPin);
        AppendPin(hash, evidencePin);
        if (predecessor is not null)
        {
            predecessor.CheckpointId.TryWriteBytes(id);
            hash.AppendData(id);
            AppendPin(hash, predecessor.ManifestPin);
            Span<byte> ordinal = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(ordinal, predecessor.SourceOrdinal);
            hash.AppendData(ordinal);
        }
        hash.AppendData(layout.Digest());
        hash.AppendData(new byte[] { access is null ? (byte)0 : (byte)1 });
        if (access is not null)
        {
            access.Domain.TryWriteBytes(id);
            hash.AppendData(id);
            hash.AppendData(access.Policy.ExportDigest());
        }
        binding = hash.GetHashAndReset();
        Span<byte> key = stackalloc byte[32];
        try
        {
            HMACSHA256.HashData(masterKey, binding, key);
            heads = new(directory, blocks, checkpointId, Width, key, barrier);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void AppendPin(IncrementalHash hash, JournalHeadCheckpoint pin)
    {
        Span<byte> fields = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(fields, pin.Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[8..], pin.LastOrdinal);
        BinaryPrimitives.WriteInt32LittleEndian(fields[16..], (int)pin.Root.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(fields[20..], pin.Root.Length);
        hash.AppendData(fields);
        hash.AppendData(Convert.FromHexString(pin.Digest));
        hash.AppendData(Convert.FromHexString(pin.Root.Digest));
    }

    private static bool SamePin(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    internal ulong SourceOrdinal => sourcePin.LastOrdinal;

    internal MediumCheckpointReopenDescriptor DescribeReopen(JournalHeadCheckpoint pin)
    {
        if (busy) throw new InvalidOperationException("Checkpoint storage busy.");
        _ = OpenComplete(pin);
        return new(source, heads.JournalId, evidence.JournalId,
            sourcePin, vectorPin, evidencePin, pin, Convert.ToHexString(layout.Digest()),
            evidence.LaneCapacity, memory, access is not null, predecessor);
    }

    // This descriptor is public authenticated lineage metadata, not an
    // execution receipt. A reopened successor needs the descriptor but
    // does not need to reopen or keep the predecessor's private sections.
    internal MediumCheckpointPredecessor DescribePredecessor(JournalHeadCheckpoint pin)
    {
        if (busy) throw new InvalidOperationException("Checkpoint predecessor busy.");
        _ = OpenComplete(pin);
        return new(heads.JournalId, pin, SourceOrdinal);
    }

    private ulong RequirePredecessor(MediumCheckpointStore? previous, JournalHeadCheckpoint? pin)
    {
        if (predecessor is null)
        {
            if (previous is not null || pin is not null)
                throw new InvalidDataException("Full checkpoint has no predecessor binding.");
            return 0;
        }
        if (previous is null || pin is null || ReferenceEquals(previous, this) ||
            previous.heads.JournalId != predecessor.CheckpointId ||
            !SamePin(pin, predecessor.ManifestPin) || previous.SourceOrdinal != predecessor.SourceOrdinal ||
            previous.source != source || !ReferenceEquals(previous.access, access) || previous.memory != memory ||
            !CryptographicOperations.FixedTimeEquals(previous.layout.Digest(), layout.Digest()))
            throw new InvalidDataException("Incremental checkpoint predecessor differs from its manifest binding.");
        _ = previous.OpenComplete(pin);
        return predecessor.SourceOrdinal;
    }
    internal ConfidentialPlaintextMemory RestoreMemory => memory;

    internal void RequireRestoreLayout(MediumCheckpointLayout fresh, bool confidential)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if ((access is not null) != confidential ||
            !CryptographicOperations.FixedTimeEquals(fresh.Digest(), layout.Digest()))
            throw new InvalidDataException("Stored checkpoint layout differs from fresh admission.");
    }

    private void RequireStateAuthority()
    {
        // An event ordinal grant is NOT authority to read a complete
        // private state image containing the whole protection domain.
        if (access is not null && !authorizeState!(source, sourcePin))
            throw new UnauthorizedAccessException("Complete confidential checkpoint state denied.");
    }

    private byte[] SectionOrder(int index)
    {
        Span<byte> fields = stackalloc byte[48];
        binding.CopyTo(fields);
        var section = layout[index];
        BinaryPrimitives.WriteUInt32LittleEndian(fields[32..], (uint)section.Kind);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[36..], section.Index);
        BinaryPrimitives.WriteInt32LittleEndian(fields[44..], section.Cells);
        return SHA256.HashData(fields);
    }


    // Authenticated source scan under the existing complete-state and
    // per-event authority. No public substitute for a protected row.
    private void ReadHistoryEvent(FileJournalHeadStore sourceHeads, ulong ordinal, Span<ulong> row)
    {
        if (ordinal == 0 || ordinal > sourcePin.LastOrdinal || row.Length != PublicMediumJournalBridge.Width)
            throw new InvalidDataException("Invalid checkpoint history event identity.");
        var range = sourceHeads.FindRange(sourcePin, ordinal)
            ?? throw new InvalidDataException("Missing checkpoint transport source event.");
        var block = sourceHeads.ReadBlock(range.Block);
        ulong count = range.Last - range.First + 1;
        row.Clear();
        if (access is not null && !access.AuthorizeOrdinal(ordinal))
            throw new UnauthorizedAccessException("Checkpoint transport event denied.");
        if (ConfidentialJournalRange.IsDescriptor(block))
        {
            if (access is null)
                throw new UnauthorizedAccessException("Public checkpoint cannot inspect secret transport history.");
            var descriptor = ConfidentialJournalRange.Decode(block, source, PublicMediumJournalBridge.Width, range.First, count);
            if (descriptor.Domain != access.Domain || descriptor.PolicyDigest != access.Policy.Digest)
                throw new UnauthorizedAccessException("Transport history domain differs.");
            var projection = sourceHeads.ReadBlock(descriptor.Projection);
            JournalSegmentCodec.Validate(projection.Bytes, PublicMediumJournalBridge.Width, range.First, count);
            if (!ConfidentialJournalSegment.TryRead(sourceHeads.ReadBlock(descriptor.Ciphertext),
                descriptor.Ciphertext, source, access.Domain, PublicMediumJournalBridge.Width, range.First, count,
                descriptor.BlockBytes, Convert.FromHexString(descriptor.Projection.Digest), access.Policy,
                access.Device, access.Authority, access.AuthorizeOpen, memory, ordinal, row))
                throw new InvalidDataException("Missing protected checkpoint transport event.");
        }
        else
        {
            if (!new PublicJournalSegment.Reader(block, PublicMediumJournalBridge.Width, range.First, count).TryRead(ordinal, row) ||
                (access is not null && (row[5] != 8 || row[2] != 1 || row[0] != 0)))
                throw new InvalidDataException("Invalid public transport history event.");
        }
        if (row[4] != ordinal)
            throw new InvalidDataException("Checkpoint history source ordinal differs.");
    }

    private void ReadHistoryOrRetained(FileJournalHeadStore sourceHeads, ulong ordinal,
        Span<ulong> destination, MediumCheckpointStore? previous, JournalHeadCheckpoint? previousPin)
    {
        if (previous is not null && ordinal <= previous.SourceOrdinal)
        {
            if (!previous.TryReadRetainedDependency(previousPin!, ordinal, destination))
                throw new InvalidDataException("Missing retained causal event in predecessor.");
        }
        else ReadHistoryEvent(sourceHeads, ordinal, destination);
    }

    // Only the independently authenticated previous manifest seeds the
    // projections. Its complete state is streamed in canonical order;
    // no historical execution or native dispatch is authorized here.
    private void SeedHistory(MediumCheckpointStore previous, JournalHeadCheckpoint pin,
        MediumCheckpointTransportHistory history, NativeMediumJournalSession.CheckpointMediumHistory media,
        MediumCheckpointContextHistory contexts, MediumCheckpointVectorHistory vectors,
        ConfidentialPlaintextBuffer admission)
    {
        using var frontier = new ConfidentialPlaintextBuffer(11 * sizeof(ulong), memory);
        bool hasAdmission = false, hasFrontier = false, hasContexts = false;
        previous.Visit(pin, (section, bytes) =>
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(bytes);
            switch (section.Kind)
            {
                case MediumCheckpointSectionKind.Admission:
                    if (hasAdmission || !CryptographicOperations.FixedTimeEquals(bytes, admission.ReadOnlySpan))
                        throw new InvalidDataException("Predecessor executable identity differs.");
                    hasAdmission = true;
                    break;
                case MediumCheckpointSectionKind.Frontier:
                    if (!hasAdmission || hasFrontier || cells.Length != 11 || cells[0] != previous.SourceOrdinal)
                        throw new InvalidDataException("Invalid predecessor frontier.");
                    bytes.CopyTo(frontier.Span);
                    hasFrontier = true;
                    break;
                case MediumCheckpointSectionKind.Contexts:
                    if (!hasFrontier || hasContexts)
                        throw new InvalidDataException("Invalid predecessor context order.");
                    contexts.Seed(MemoryMarshal.Cast<byte, ulong>(frontier.ReadOnlySpan), cells);
                    history.BeginSeed(previous.SourceOrdinal, cells);
                    hasContexts = true;
                    break;
                case MediumCheckpointSectionKind.SharedStatic:
                case MediumCheckpointSectionKind.SharedDynamic:
                    if (!hasContexts) throw new InvalidDataException("Missing predecessor context seed.");
                    media.SeedSection(section, bytes, previous.SourceOrdinal);
                    break;
                case MediumCheckpointSectionKind.ScalarQueue:
                case MediumCheckpointSectionKind.DesignationQueue:
                    if (!hasContexts) throw new InvalidDataException("Missing predecessor context seed.");
                    history.SeedSection(section, cells);
                    break;
            }
        });
        if (!hasAdmission || !hasFrontier || !hasContexts)
            throw new InvalidDataException("Incomplete predecessor frontier seed.");
        history.CompleteSeed();
        media.RequireCompleteSeed();
        vectors.Seed(previous.SourceOrdinal);
    }

    private void VerifyHistory(FileJournalHeadStore sourceHeads,
        MediumCheckpointTransportHistory history, NativeMediumJournalSession.CheckpointMediumHistory media,
        MediumCheckpointContextHistory contexts, MediumCheckpointVectorHistory vectors,
        MediumCheckpointStore? previous, JournalHeadCheckpoint? previousPin, ulong prefix)
    {
        using var owner = new ConfidentialPlaintextBuffer(PublicMediumJournalBridge.Width * sizeof(ulong), memory);
        using var dependency = new ConfidentialPlaintextBuffer(PublicMediumJournalBridge.Width * sizeof(ulong), memory);
        ulong ReadClock(ulong ordinal)
        {
            var parent = MemoryMarshal.Cast<byte, ulong>(dependency.Span);
            ReadHistoryOrRetained(sourceHeads, ordinal, parent, previous, previousPin);
            ulong clock = parent[3];
            parent.Clear();
            return clock;
        }
        for (ulong ordinal = checked(prefix + 1); ; ++ordinal)
        {
            var row = MemoryMarshal.Cast<byte, ulong>(owner.Span);
            ReadHistoryEvent(sourceHeads, ordinal, row);
            contexts.Apply(row, history, ReadClock);
            vectors.Apply(row);
            history.Apply(row);
            media.Apply(row);
            row.Clear();
            if (ordinal == sourcePin.LastOrdinal) break;
        }
        history.RequireFrontier(sourcePin.LastOrdinal);
        vectors.RequireFrontier(sourcePin.LastOrdinal);
    }

    // One new checkpoint identity per transaction attempt. If interrupted,
    // a partial head cannot pass OpenComplete. A final rename with an
    // uncertain barrier can be recovered using its exact external pin.
    internal JournalHeadCheckpoint Build(FileJournalHeadStore sourceHeads,
        NativeMediumJournalSession session, MediumJournalVectorArchive archive,
        MediumCheckpointStore? previous = null, JournalHeadCheckpoint? previousPin = null)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (access is not null) throw new UnauthorizedAccessException("Public archive cannot verify a confidential checkpoint.");
        archive.RequireCheckpointSource(sourceHeads, sourcePin);
        archive.RequireRetainedPrefix(previous, previousPin);
        if (!SamePin(archive.Checkpoint, vectorPin) || vectorPin.LastOrdinal != sourcePin.LastOrdinal)
            throw new InvalidDataException("Checkpoint requires the exact complete vector prefix.");
        void Read(ulong ordinal, Span<ulong> destination)
        {
            if (!SamePin(archive.Checkpoint, vectorPin) ||
                !archive.TryRead(ordinal, out var clock) || clock is null || clock.Session != source)
                throw new InvalidDataException("Missing pinned public checkpoint vector.");
            destination.Clear();
            ulong previousDimension = 0;
            foreach (var lane in clock.Components)
            {
                if (lane.Dimension <= previousDimension || lane.Dimension > (ulong)destination.Length || lane.Counter == 0)
                    throw new InvalidDataException("Invalid checkpoint vector dimension.");
                destination[(int)lane.Dimension - 1] = lane.Counter;
                previousDimension = lane.Dimension;
            }
        }
        return BuildCore(sourceHeads, session, Read, null, previous, previousPin);
    }

    internal JournalHeadCheckpoint Build(FileJournalHeadStore sourceHeads,
        NativeMediumJournalSession session, ConfidentialMediumVectorArchive archive, IConfidentialKemEncapsulator sender,
        MediumCheckpointStore? previous = null, JournalHeadCheckpoint? previousPin = null)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (access is null) throw new UnauthorizedAccessException("Protected archive requires confidential checkpoint authority.");
        archive.RequireCheckpointSource(sourceHeads, sourcePin, memory);
        archive.RequireEvidenceAuthority(access);
        archive.RequireRetainedPrefix(previous, previousPin);
        if (!SamePin(archive.Checkpoint, vectorPin) || vectorPin.LastOrdinal != sourcePin.LastOrdinal)
            throw new InvalidDataException("Checkpoint requires the exact complete protected vector prefix.");
        void Read(ulong ordinal, Span<ulong> destination)
        {
            if (!SamePin(archive.Checkpoint, vectorPin))
                throw new InvalidDataException("Protected checkpoint vector pin changed.");
            using var clock = archive.Read(ordinal);
            if (clock.Session != source) throw new InvalidDataException("Protected vector session differs.");
            MediumCheckpointVectorHistory.Decode(clock.Cells, clock.Count, destination);
        }
        return BuildCore(sourceHeads, session, Read, sender, previous, previousPin);
    }

    private JournalHeadCheckpoint BuildCore(FileJournalHeadStore sourceHeads,
        NativeMediumJournalSession session, MediumCheckpointVectorHistory.ReadVector readVector,
        IConfidentialKemEncapsulator? sender, MediumCheckpointStore? previous,
        JournalHeadCheckpoint? previousPin)
    {
        ArgumentNullException.ThrowIfNull(sourceHeads);
        ArgumentNullException.ThrowIfNull(session);
        if (busy || (access is null) != (sender is null) || sourceHeads.JournalId != source)
            throw new InvalidOperationException("Invalid or reentrant checkpoint publication.");
        busy = true;
        try
        {
            RequireStateAuthority();
            session.RequireCheckpointVisibility(access is not null);
            ulong prefix = RequirePredecessor(previous, previousPin);
            sourceHeads.SynchronizeCheckpoint(sourcePin, barrier);
            evidence.SynchronizeComplete(evidencePin, barrier);
            using var scalarHeader = session.CaptureCheckpointQueueChunk(sourceHeads, sourcePin, memory, false, 0);
            using var designationHeader = session.CaptureCheckpointQueueChunk(sourceHeads, sourcePin, memory, true, 0);
            var scalarCells = MemoryMarshal.Cast<byte, ulong>(scalarHeader.ReadOnlySpan);
            using var history = new MediumCheckpointTransportHistory(layout.Contexts, checked((int)scalarCells[2]),
                MemoryMarshal.Cast<byte, ulong>(designationHeader.ReadOnlySpan), memory);
            using var media = session.CreateCheckpointMediumHistory(sourceHeads, sourcePin, memory);
            using var frontier = session.CaptureCheckpointFrontier(sourceHeads, sourcePin, memory);
            using var contexts = new MediumCheckpointContextHistory(layout.Contexts,
                MemoryMarshal.Cast<byte, ulong>(frontier.ReadOnlySpan)[4], memory);
            using var vectors = new MediumCheckpointVectorHistory(layout.Contexts, memory, readVector);
            using var admission = session.CaptureCheckpointAdmission(sourceHeads, sourcePin, memory);
            if (previous is not null) SeedHistory(previous, previousPin!, history, media, contexts, vectors, admission);
            VerifyHistory(sourceHeads, history, media, contexts, vectors, previous, previousPin, prefix);
            // Bind every persisted evidence event and vector to the
            // independently validated source and archive, before the
            // manifest is reachable. Match exact ordered root coverage
            // against the independently captured native state as well.
            using (var original = new ConfidentialPlaintextBuffer(PublicMediumJournalBridge.Width * sizeof(ulong), memory))
            {
                evidence.VerifyOrderedRoots(evidencePin,
                    emit => session.VisitCheckpointCausalRoots(sourceHeads, sourcePin, memory, emit), record =>
                {
                    var row = MemoryMarshal.Cast<byte, ulong>(original.Span);
                    ReadHistoryOrRetained(sourceHeads, record[0], row, previous, previousPin);
                    if (!row.SequenceEqual(MediumCheckpointCausalEvidence.Event(record)))
                        throw new InvalidDataException("Checkpoint evidence differs from its authenticated source event.");
                    vectors.VerifyEvidence(record);
                    row.Clear();
                });
            }
            var current = heads.Create();
            int index = 0;
            session.VisitCheckpointSections(sourceHeads, sourcePin, memory, layout, (section, bytes) =>
            {
                if (index >= layout.Count || section != layout[index] ||
                    bytes.Length != checked(section.Cells * sizeof(ulong)))
                    throw new InvalidDataException("Unexpected checkpoint section.");
                if (section.Kind == MediumCheckpointSectionKind.Admission &&
                    !CryptographicOperations.FixedTimeEquals(bytes, admission.ReadOnlySpan))
                    throw new InvalidDataException("Checkpoint executable identity changed during capture.");
                if (section.Kind is MediumCheckpointSectionKind.Frontier or MediumCheckpointSectionKind.Contexts)
                    contexts.Compare(section, MemoryMarshal.Cast<byte, ulong>(bytes));
                if (section.Kind is MediumCheckpointSectionKind.ScalarQueue or MediumCheckpointSectionKind.DesignationQueue)
                    history.Compare(section, MemoryMarshal.Cast<byte, ulong>(bytes));
                if (section.Kind is MediumCheckpointSectionKind.SharedStatic or MediumCheckpointSectionKind.SharedDynamic)
                    media.Compare(section, bytes);
                ulong ordinal = (ulong)index + 1;
                var block = access is null ? JournalStorageBlock.FromPublic(bytes) :
                    JournalStorageBlock.SealSecret(bytes, heads.JournalId, access.Domain, ordinal, 1, Width,
                        bytes.Length + ConfidentialJournalProtection.LengthBytes, SectionOrder(index),
                        access.Policy, sender!, memory);
                current = heads.Append(current, ordinal, 1, block);
                ++index;
            });
            if (index != layout.Count)
                throw new InvalidDataException("Incomplete semantic checkpoint capture.");
            // Recheck the exact source and evidence pins before making a
            // complete checkpoint reachable. Head publication itself
            // synchronizes every referenced block before its rename.
            sourceHeads.SynchronizeCheckpoint(sourcePin, barrier);
            evidence.SynchronizeComplete(evidencePin, barrier);
            RequireStateAuthority();
            byte[] marker = new byte[68];
            (predecessor is null ? "MCP9"u8 : "MC10"u8).CopyTo(marker);
            binding.CopyTo(marker, 4);
            Convert.FromHexString(current.Digest).CopyTo(marker, 36);
            return heads.Append(current, (ulong)layout.Count + 1, 1,
                JournalStorageBlock.FromPublic(marker));
        }
        finally { busy = false; }
    }

    // Non-destructive preflight. The exact current semantic checkpoint
    // must be independently admitted; read every section and its retained
    // evidence before offering even one candidate. A physical sweep still
    // needs a durable retirement record, exclusive provider custody and a
    // complete inventory of all other live pins. Do not delete in visitor.
    // Keep source directory metadata and secret descriptors: their stable
    // identities support ancestry, vector binding and restart discovery.
    internal ulong PlanSourcePayloadRetirement(FileJournalHeadStore sourceHeads,
        JournalHeadCheckpoint frontier, JournalHeadCheckpoint pin,
        MediumJournalRetention retention, Action<JournalRangeReference, JournalStorageReference> visit,
        ulong previousThrough = 0)
    {
        ArgumentNullException.ThrowIfNull(sourceHeads);
        ArgumentNullException.ThrowIfNull(frontier);
        ArgumentNullException.ThrowIfNull(visit);
        if (busy || sourceHeads.JournalId != source ||
            sourceHeads.RowWidth != PublicMediumJournalBridge.Width ||
            !SamePin(sourcePin, frontier))
            throw new InvalidDataException("Retirement requires the exact source checkpoint frontier.");
        ulong requested = retention.PlanRetireThrough(frontier.LastOrdinal,
            sourcePin.LastOrdinal, vectorPin.LastOrdinal);
        if (previousThrough > frontier.LastOrdinal)
            throw new InvalidDataException("Previous retirement exceeds source frontier.");
        if (requested <= previousThrough) return previousThrough;
        var admitted = sourceHeads.OpenCheckpoint(frontier.Generation, frontier.Digest);
        if (!SamePin(admitted, frontier) || sourceHeads.ReadNext(admitted) is not null)
            throw new InvalidOperationException("Retirement planning requires the latest clean source head.");
        sourceHeads.SynchronizeCheckpoint(admitted, barrier);
        Visit(pin, (_, _) => { });
        VisitRestoreEvidence(pin, _ => { });
        ulong through = previousThrough;
        sourceHeads.VisitCompleteRanges(admitted, previousThrough, requested, range =>
        {
            // No private row is opened or exported during planning.
            var block = sourceHeads.ReadBlock(range.Block);
            if (ConfidentialJournalRange.IsDescriptor(block))
            {
                if (access is null)
                    throw new InvalidDataException("Confidential range in public source.");
                var descriptor = ConfidentialJournalRange.Decode(block, source,
                    PublicMediumJournalBridge.Width, range.First, range.Last - range.First + 1);
                if (descriptor.Domain != access.Domain || descriptor.PolicyDigest != access.Policy.Digest)
                    throw new UnauthorizedAccessException("Retirement range protection differs.");
                _ = sourceHeads.ReadBlock(descriptor.Projection);
                _ = sourceHeads.ReadBlock(descriptor.Ciphertext);
                visit(range, descriptor.Projection);
                visit(range, descriptor.Ciphertext);
            }
            else
            {
                if (block.Reference.Kind != JournalStorageKind.Public)
                    throw new InvalidDataException("Invalid source payload classification.");
                JournalSegmentCodec.Validate(block.Bytes, PublicMediumJournalBridge.Width,
                    range.First, range.Last - range.First + 1);
                visit(range, range.Block);
            }
            through = range.Last;
        });
        return through;
    }

    // Revalidate the exact semantic recovery anchor before physical sweep,
    // without consulting retired event payloads.
    internal void RequireRetirementAnchor(Guid journal, JournalHeadCheckpoint frontier,
        Guid checkpointId, JournalHeadCheckpoint pin)
    {
        if (busy || source != journal || heads.JournalId != checkpointId ||
            !SamePin(sourcePin, frontier) || vectorPin.LastOrdinal != frontier.LastOrdinal)
            throw new InvalidDataException("Retirement recovery anchor differs.");
        Visit(pin, (_, _) => { });
        VisitRestoreEvidence(pin, _ => { });
    }

    internal void RequireCustody(CustodiedJournalBlockStore custody)
    {
        if (!ReferenceEquals(heads.Custody, custody))
            throw new InvalidOperationException("Checkpoint belongs to another provider.");
        evidence.RequireCustody(custody);
    }

    internal void MarkRetirementAnchorLive(JournalHeadCheckpoint pin, JournalLiveReferenceIndex live)
    {
        _ = OpenComplete(pin);
        live.MarkHead(heads, pin, 0, (_, _) => { });
        evidence.MarkLiveReferences(evidencePin, live);
        // OpenComplete independently reads the immediately previous root.
        var marker = heads.FindRange(pin, pin.LastOrdinal)
            ?? throw new InvalidDataException("Missing checkpoint manifest.");
        var block = heads.ReadBlock(marker.Block);
        var previous = heads.OpenCheckpoint(pin.Generation - 1, Convert.ToHexString(block.Bytes[36..]));
        live.Mark(previous.Root);
    }

    internal JournalHeadCheckpoint OpenComplete(JournalHeadCheckpoint pin)
    {
        RequireStateAuthority();
        var current = heads.OpenCheckpoint(pin.Generation, pin.Digest);
        ulong final = (ulong)layout.Count + 1;
        if (!SamePin(current, pin) || current.LastOrdinal != final || current.Generation != final ||
            heads.ReadNext(current) is not null)
            throw new InvalidDataException("Semantic checkpoint is incomplete.");
        var range = heads.FindRange(current, final)
            ?? throw new InvalidDataException("Missing checkpoint manifest.");
        var marker = heads.ReadBlock(range.Block);
        if (range.First != final || range.Last != final || marker.Reference.Kind != JournalStorageKind.Public ||
            marker.Bytes.Length != 68 || !marker.Bytes[..4].SequenceEqual(predecessor is null ? "MCP9"u8 : "MC10"u8) ||
            !CryptographicOperations.FixedTimeEquals(marker.Bytes[4..36], binding))
            throw new InvalidDataException("Invalid checkpoint manifest binding.");
        var previous = heads.OpenCheckpoint(final - 1, Convert.ToHexString(marker.Bytes[36..]));
        var successor = heads.ReadNext(previous);
        if (successor is null || !SamePin(successor, current) || previous.LastOrdinal != final - 1)
            throw new InvalidDataException("Checkpoint manifest lineage differs.");
        evidence.SynchronizeComplete(evidencePin, barrier);
        return current;
    }

    // Staging-only visitor. A failed read or authorization requires
    // discarding ALL staged sections; no execution during this callback.
    internal void Visit(JournalHeadCheckpoint pin, NativeMediumJournalSession.CheckpointSectionVisitor visit,
        bool typesFirst = false)
    {
        ArgumentNullException.ThrowIfNull(visit);
        if (busy) throw new InvalidOperationException("Reentrant checkpoint read.");
        busy = true;
        try
        {
            var current = OpenComplete(pin);

            // Restore verifies executable identity before importing any
            // type or state, then reads the exact type DAG ahead of its
            // dependents. Each section is authenticated only once.
            if (typesFirst && (layout[0].Kind != MediumCheckpointSectionKind.Admission ||
                layout[layout.Count - 1].Kind != MediumCheckpointSectionKind.Types))
                throw new InvalidDataException("Missing checkpoint admission or type section.");
            for (int position = 0; position < layout.Count; position++)
            {
                int i = !typesFirst || position == 0 ? position :
                    position == 1 ? layout.Count - 1 : position - 1;
                var section = layout[i];
                ulong ordinal = (ulong)i + 1;
                int length = checked(section.Cells * sizeof(ulong));
                var range = heads.FindRange(current, ordinal)
                    ?? throw new InvalidDataException("Missing checkpoint section.");
                if (range.First != ordinal || range.Last != ordinal)
                    throw new InvalidDataException("Invalid checkpoint section identity.");
                var block = heads.ReadBlock(range.Block);
                if (access is null)
                {
                    if (block.Reference.Kind != JournalStorageKind.Public || block.Bytes.Length != length)
                        throw new InvalidDataException("Invalid public checkpoint section.");
                    using var owner = new ConfidentialPlaintextBuffer(length, memory);
                    block.Bytes.CopyTo(owner.Span);
                    owner.SealReadOnly();
                    visit(section, owner.ReadOnlySpan);
                }
                else
                {
                    RequireStateAuthority();
                    if (block.Reference.Kind != JournalStorageKind.Confidential)
                        throw new InvalidDataException("Invalid confidential checkpoint section.");
                    using var opened = ConfidentialJournalProtection.Open(block.Bytes,
                        Convert.FromHexString(range.Block.Digest), heads.JournalId, access.Domain,
                        ordinal, 1, Width, length + ConfidentialJournalProtection.LengthBytes, SectionOrder(i),
                        access.Policy, access.Device, access.Authority, access.AuthorizeOpen, memory);
                    if (opened.Payload.Length != length)
                        throw new InvalidDataException("Invalid confidential checkpoint section extent.");
                    visit(section, opened.Payload);
                }
            }
            RequireStateAuthority();
        }
        finally { busy = false; }
    }

    // The evidence head is fixed by the authenticated manifest binding.
    // Never accept a separately supplied evidence pin at restore.
    internal void VisitRestoreEvidence(JournalHeadCheckpoint pin, MediumCheckpointCausalEvidence.Visitor visit)
    {
        if (busy) throw new InvalidOperationException("Reentrant checkpoint evidence read.");
        busy = true;
        try
        {
            _ = OpenComplete(pin);
            RequireStateAuthority();
            evidence.VisitOrdered(evidencePin, visit);
            RequireStateAuthority();
        }
        finally { busy = false; }
    }


    // A compacted prefix must never silently consult the deleted source
    // journal or accept an ordinal-only claim to a different checkpoint.
    // These are trusted host dependency readers, not guest capabilities
    // and not permission to promote or physically delete the prefix.
    private bool ReadRetained(JournalHeadCheckpoint pin, ulong ordinal,
        Span<ulong> destination, bool vector)
    {
        int extent = vector ? layout.Contexts : MediumCheckpointCausalEvidence.EventCells;
        if (destination.Length != extent)
            throw new ArgumentException("Invalid retained dependency destination extent.");
        destination.Clear();
        if (ordinal == 0 || ordinal > sourcePin.LastOrdinal || busy)
            throw new InvalidOperationException("Retained dependency outside the admitted prefix.");
        busy = true;
        try
        {
            _ = OpenComplete(pin);
            RequireStateAuthority();
            using var selected = new ConfidentialPlaintextBuffer(extent * sizeof(ulong), memory);
            selected.Span.Clear();
            bool found = evidence.TryVisit(evidencePin, ordinal, record =>
            {
                var cells = MemoryMarshal.Cast<byte, ulong>(selected.Span);
                if (vector)
                    MediumCheckpointVectorHistory.Decode(MediumCheckpointCausalEvidence.Vector(record),
                        checked((int)record[5]), cells);
                else
                    MediumCheckpointCausalEvidence.Event(record).CopyTo(cells);
            });
            RequireStateAuthority();
            if (!found) return false;
            MemoryMarshal.Cast<byte, ulong>(selected.ReadOnlySpan).CopyTo(destination);
            // Do not return plaintext success if guarded retirement fails.
            selected.Dispose();
            return true;
        }
        catch
        {
            destination.Clear();
            throw;
        }
        finally { busy = false; }
    }

    internal bool TryReadRetainedDependency(JournalHeadCheckpoint pin, ulong ordinal, Span<ulong> destination) =>
        ReadRetained(pin, ordinal, destination, vector: false);

    internal bool TryReadRetainedVector(JournalHeadCheckpoint pin, ulong ordinal, Span<ulong> destination) =>
        ReadRetained(pin, ordinal, destination, vector: true);


    // The scheduler's scalar dependency resolver needs only clock and
    // ordinal. Never materialize the full protected event in its stack
    // scratch. All checkpoint, state and per-ordinal checks still apply.
    private bool TryReadRetainedClock(JournalHeadCheckpoint pin, ulong ordinal, Span<ulong> destination)
    {
        if (destination.Length != PublicMediumJournalBridge.Width)
            throw new ArgumentException("Invalid retained clock destination.");
        destination.Clear();
        if (ordinal == 0 || ordinal > sourcePin.LastOrdinal || busy)
            throw new InvalidOperationException("Retained clock outside the admitted prefix.");
        busy = true;
        try
        {
            _ = OpenComplete(pin);
            RequireStateAuthority();
            ulong clock = 0;
            bool found = evidence.TryVisit(evidencePin, ordinal, record =>
            {
                if (record[0] != ordinal || record[1] == 0 || record[1] == ulong.MaxValue)
                    throw new InvalidDataException("Invalid retained dependency clock.");
                clock = record[1];
            });
            RequireStateAuthority();
            if (!found) return false;
            destination[3] = clock;
            destination[4] = ordinal;
            return true;
        }
        catch
        {
            destination.Clear();
            throw;
        }
        finally { busy = false; }
    }

    // Bind once at the exact independently recovered clean publication
    // frontier. Prefix ordinals always use the authenticated checkpoint;
    // suffix ordinals always use the existing published-journal reader.
    // Missing prefix evidence is terminal to that dependency lookup,
    // never a reason to fall back to the original journal.
    // This does not authorize restoring an unexecuted native candidate.
    internal MediumJournalReplayDriver.ReadDependency BindRetainedClockReader(
        JournalHeadCheckpoint pin, Guid journal, JournalHeadCheckpoint frontier,
        ConfidentialJournalRoute? route, MediumJournalReplayDriver.ReadDependency suffix)
    {
        ArgumentNullException.ThrowIfNull(suffix);
        if (busy || journal != source || !SamePin(sourcePin, frontier))
            throw new InvalidDataException("Retained dependency source frontier differs.");
        if ((access is null) != (route is null) ||
            (access is not null && (route!.Domain != access.Domain ||
                route.Policy.Digest != access.Policy.Digest || route.Memory != memory)))
            throw new UnauthorizedAccessException("Retained dependency publication policy differs.");
        _ = OpenComplete(pin);
        return ComposeRetainedClockReader(pin, suffix);
    }

    // The target may be a later committed head. The source prefix is
    // authenticated through metadata alone; its payloads may be gone.
    internal JournalHeadCheckpoint RequireReplayAncestor(JournalHeadCheckpoint pin,
        FileJournalHeadStore sourceHeads, JournalHeadCheckpoint target)
    {
        if (busy || sourceHeads.JournalId != source ||
            sourceHeads.RowWidth != PublicMediumJournalBridge.Width ||
            vectorPin.LastOrdinal != sourcePin.LastOrdinal ||
            sourcePin.Generation > target.Generation || sourcePin.LastOrdinal > target.LastOrdinal)
            throw new InvalidDataException("Invalid checkpoint replay ancestry.");
        _ = OpenComplete(pin);
        var current = sourceHeads.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        if (!SamePin(current, sourcePin))
            throw new InvalidDataException("Checkpoint replay source differs.");
        while (current.Generation < target.Generation)
            current = sourceHeads.ReadNext(current)
                ?? throw new InvalidDataException("Checkpoint replay ancestry incomplete.");
        if (!SamePin(current, target) || sourceHeads.ReadNext(current) is not null)
            throw new InvalidOperationException("Checkpoint replay requires exact latest target.");
        return sourcePin;
    }

    internal MediumJournalReplayDriver.ReadDependency BindReplayClockReader(
        JournalHeadCheckpoint pin, FileJournalHeadStore sourceHeads, JournalHeadCheckpoint target,
        ConfidentialMediumReplayAuthority? authority, MediumJournalReplayDriver.ReadDependency suffix,
        out JournalHeadCheckpoint basis)
    {
        ArgumentNullException.ThrowIfNull(suffix);
        if (!ReferenceEquals(access, authority))
            throw new UnauthorizedAccessException("Checkpoint replay authority differs.");
        basis = RequireReplayAncestor(pin, sourceHeads, target);
        return ComposeRetainedClockReader(pin, suffix);
    }

    internal MediumJournalReplayDriver.ReadDependency BindDescendantClockReader(
        JournalHeadCheckpoint pin, FileJournalHeadStore sourceHeads, Guid journal,
        JournalHeadCheckpoint frontier, ConfidentialJournalRoute? route,
        MediumJournalReplayDriver.ReadDependency suffix)
    {
        ArgumentNullException.ThrowIfNull(suffix);
        if (journal != source || (access is null) != (route is null) ||
            (access is not null && (route!.Domain != access.Domain ||
                route.Policy.Digest != access.Policy.Digest || route.Memory != memory)))
            throw new UnauthorizedAccessException("Checkpoint continuation policy differs.");
        _ = RequireReplayAncestor(pin, sourceHeads, frontier);
        return ComposeRetainedClockReader(pin, suffix);
    }

    private MediumJournalReplayDriver.ReadDependency ComposeRetainedClockReader(
        JournalHeadCheckpoint pin, MediumJournalReplayDriver.ReadDependency suffix)
    {
        return (ordinal, destination) =>
        {
            if (destination.Length != PublicMediumJournalBridge.Width)
                throw new ArgumentException("Invalid publication dependency extent.");
            destination.Clear();
            if (ordinal == 0) return false;
            if (ordinal <= sourcePin.LastOrdinal)
                return TryReadRetainedClock(pin, ordinal, destination);
            try
            {
                if (!suffix(ordinal, destination))
                {
                    destination.Clear();
                    return false;
                }
                ulong clock = destination[3];
                if (destination[4] != ordinal || clock == 0 || clock == ulong.MaxValue)
                    throw new InvalidDataException("Invalid suffix dependency clock.");
                destination.Clear();
                destination[3] = clock;
                destination[4] = ordinal;
                return true;
            }
            catch
            {
                destination.Clear();
                throw;
            }
        };
    }


    // The old source and vector heads must be authenticated ancestors of
    // the exact heads admitted by the extending archive. This only uses
    // directory lineage, not historical event or vector payloads.
    internal ulong BindVectorPrefix(JournalHeadCheckpoint pin,
        FileJournalHeadStore sourceHeads, JournalHeadCheckpoint sourceFrontier,
        FileJournalHeadStore vectorHeads, JournalHeadCheckpoint vectorFrontier,
        ConfidentialMediumReplayAuthority? authority, int protectedCapacity = 0)
    {
        if (busy || sourceHeads.JournalId != source || !ReferenceEquals(access, authority) ||
            (authority is not null && protectedCapacity < layout.Contexts))
            throw new UnauthorizedAccessException("Retained vector prefix authority differs.");
        _ = OpenComplete(pin);
        static void RequireAncestor(FileJournalHeadStore store, JournalHeadCheckpoint basis,
            JournalHeadCheckpoint frontier)
        {
            if (basis.Generation > frontier.Generation || basis.LastOrdinal > frontier.LastOrdinal)
                throw new InvalidDataException("Retained prefix exceeds extending head.");
            var current = store.OpenCheckpoint(basis.Generation, basis.Digest);
            if (!SamePin(current, basis))
                throw new InvalidDataException("Retained prefix head differs.");
            while (current.Generation < frontier.Generation)
                current = store.ReadNext(current)
                    ?? throw new InvalidDataException("Retained prefix ancestry is incomplete.");
            if (!SamePin(current, frontier))
                throw new InvalidDataException("Retained prefix ancestry differs.");
        }
        RequireAncestor(sourceHeads, sourcePin, sourceFrontier);
        RequireAncestor(vectorHeads, vectorPin, vectorFrontier);
        if (vectorPin.LastOrdinal != sourcePin.LastOrdinal)
            throw new InvalidDataException("Incomplete retained vector prefix.");
        RequireStateAuthority();
        return sourcePin.LastOrdinal;
    }

    internal PortableVectorClock ReadRetainedPublicClock(JournalHeadCheckpoint pin, ulong ordinal)
    {
        if (access is not null)
            throw new UnauthorizedAccessException("Cannot export protected checkpoint vector.");
        using var owner = new ConfidentialPlaintextBuffer(layout.Contexts * sizeof(ulong), memory);
        var dense = MemoryMarshal.Cast<byte, ulong>(owner.Span);
        if (!TryReadRetainedVector(pin, ordinal, dense))
            throw new InvalidDataException("Missing retained public vector dependency.");
        Span<ulong> sparse = stackalloc ulong[layout.Contexts * 2];
        int count = 0;
        for (int i = 0; i < dense.Length; ++i)
            if (dense[i] != 0)
            {
                sparse[count++] = (ulong)i + 1;
                sparse[count++] = dense[i];
            }
        return PortableVectorClock.FromNativePublicCells(source, sparse[..count]);
    }

    internal ConfidentialVectorLanes ReadRetainedProtectedClock(JournalHeadCheckpoint pin,
        ulong ordinal, ConfidentialMediumReplayAuthority authority, int capacity)
    {
        if (access is null || !ReferenceEquals(access, authority) || capacity < layout.Contexts)
            throw new UnauthorizedAccessException("Cannot borrow checkpoint vector under a different authority.");
        using var owner = new ConfidentialPlaintextBuffer(layout.Contexts * sizeof(ulong), memory);
        var dense = MemoryMarshal.Cast<byte, ulong>(owner.Span);
        if (!TryReadRetainedVector(pin, ordinal, dense))
            throw new InvalidDataException("Missing retained protected vector dependency.");
        var result = new ConfidentialVectorLanes(source, capacity, memory);
        try
        {
            var sparse = result.WritableCells;
            int count = 0;
            for (int i = 0; i < dense.Length; ++i)
                if (dense[i] != 0)
                {
                    sparse[count * 2] = (ulong)i + 1;
                    sparse[count * 2 + 1] = dense[i];
                    ++count;
                }
            result.Seal(count);
            owner.Dispose();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (busy) throw new InvalidOperationException("Cannot dispose active checkpoint storage.");
        heads.Dispose();
    }
}
