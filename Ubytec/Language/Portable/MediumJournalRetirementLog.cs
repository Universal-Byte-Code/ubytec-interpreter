using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

// Authenticated, monotonic retention intent. The digest commits the ordered
// candidate stream (range + storage identity), never secret plaintext.
// A record is NOT permission to delete: live-pin reachability and exclusive
// provider custody must be established separately before any physical sweep.
internal sealed record MediumJournalRetirementRecord(Guid CheckpointId,
    JournalHeadCheckpoint Source, JournalHeadCheckpoint Manifest,
    ulong PreviousThrough, ulong Through, ulong CandidateCount,
    MediumJournalRetentionMode Mode, ulong TailEvents, string CandidateDigest);

internal sealed class MediumJournalRetirementLog : IDisposable
{
    private const int Width = 19, PinBytes = 88, RecordBytes = 280;
    private readonly FileJournalHeadStore heads;
    private readonly Guid source;
    private readonly byte[] queueKey = new byte[32];
    private readonly MediumJournalRetirementQueue pending;

    internal MediumJournalRetirementLog(string directory, IJournalBlockStore blocks,
        Guid logId, Guid source, ReadOnlySpan<byte> masterKey, IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(barrier);
        if (logId == Guid.Empty || source == Guid.Empty || logId == source || masterKey.Length != 32)
            throw new ArgumentException("Invalid retirement log identity.");
        this.source = source;
        Span<byte> ids = stackalloc byte[32];
        source.TryWriteBytes(ids[..16]);
        logId.TryWriteBytes(ids[16..]);
        Span<byte> key = stackalloc byte[32];
        try
        {
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
            mac.AppendData("UBYTEC-MEDIUM-RETIREMENT-LOG-V0\0"u8);
            mac.AppendData(ids);
            if (!mac.TryGetHashAndReset(key, out int written) || written != 32)
                throw new CryptographicException("Retirement log key derivation failed.");
            heads = new(directory, blocks, logId, Width, key, barrier);
            HMACSHA256.HashData(key, "UBYTEC-MEDIUM-RETIREMENT-QUEUE-KEY-V0\0"u8, queueKey);
            pending = new(directory, queueKey);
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
        new(BinaryPrimitives.ReadUInt64LittleEndian(bytes),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]),
            new((JournalStorageKind)BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]),
                BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]), Convert.ToHexString(bytes[56..88])),
            Convert.ToHexString(bytes[24..56]));

    internal Guid SourceJournal => source;
    internal Guid JournalId => heads.JournalId;

    internal void RequireCustody(CustodiedJournalBlockStore custody)
    {
        if (!ReferenceEquals(heads.Custody, custody))
            throw new InvalidOperationException("Retirement log does not share source provider custody.");
    }

    internal JournalHeadCheckpoint Create() => heads.Create();

    internal void SynchronizeCheckpoint(JournalHeadCheckpoint pin, IJournalDirectoryBarrier barrier) =>
        heads.SynchronizeCheckpoint(pin, barrier);

    // Read metadata without opening the historical source payloads.
    internal MediumJournalRetirementRecord? Read(JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var actual = heads.OpenCheckpoint(pin.Generation, pin.Digest);
        if (!Same(actual, pin) || actual.Generation != actual.LastOrdinal)
            throw new InvalidDataException("Retirement log pin differs.");
        if (actual.Generation == 0) return null;
        var range = heads.FindRange(actual, actual.LastOrdinal)
            ?? throw new InvalidDataException("Missing retirement record.");
        if (range.First != actual.LastOrdinal || range.Last != range.First)
            throw new InvalidDataException("Invalid retirement record range.");
        return DecodeRecord(heads.ReadBlock(range.Block), actual.Generation);
    }

    private MediumJournalRetirementRecord DecodeRecord(JournalStorageBlock block, ulong generation)
    {
        var bytes = block.Bytes;
        if (block.Reference.Kind != JournalStorageKind.Public || bytes.Length != RecordBytes ||
            !bytes[..4].SequenceEqual("MRT0"u8) || new Guid(bytes[4..20]) != source)
            throw new InvalidDataException("Invalid retirement record framing.");
        var record = new MediumJournalRetirementRecord(new Guid(bytes[20..36]),
            ReadPin(bytes.Slice(72, PinBytes)), ReadPin(bytes.Slice(160, PinBytes)),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[36..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[44..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[52..]),
            (MediumJournalRetentionMode)BinaryPrimitives.ReadInt32LittleEndian(bytes[60..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[64..]), Convert.ToHexString(bytes[248..]));
        ulong requested = record.Mode switch
        {
            MediumJournalRetentionMode.RecoveryOnly when record.TailEvents == 0 => record.Source.LastOrdinal,
            MediumJournalRetentionMode.Tail => record.Source.LastOrdinal > record.TailEvents
                ? record.Source.LastOrdinal - record.TailEvents : 0,
            _ => throw new InvalidDataException("Invalid retirement policy.")
        };
        if (record.CheckpointId == Guid.Empty || record.CheckpointId == source ||
            record.CheckpointId == heads.JournalId ||
            record.Through <= record.PreviousThrough || record.Through > requested ||
            record.CandidateCount == 0 || record.Manifest.LastOrdinal == 0 ||
            record.Source.Root.Kind != JournalStorageKind.Public ||
            record.Manifest.Root.Kind != JournalStorageKind.Public ||
            record.Source.Generation == 0 || record.Manifest.Generation == 0 ||
            (generation == 1 && record.PreviousThrough != 0))
            throw new InvalidDataException("Invalid retirement record frontier.");
        return record;
    }

    private static void RequireSuccessor(MediumJournalRetirementRecord? previous,
        MediumJournalRetirementRecord next)
    {
        if (next.PreviousThrough != (previous?.Through ?? 0) ||
            (previous is not null &&
                (next.Source.Generation < previous.Source.Generation ||
                 next.Source.LastOrdinal < previous.Source.LastOrdinal ||
                 (next.Source.Generation == previous.Source.Generation && !Same(next.Source, previous.Source)))))
            throw new InvalidDataException("Retirement frontier regressed or changed identity.");
    }

    // The independently pinned minimum is the anti-rollback anchor. A
    // missing successor never proves freshness against hostile storage.
    internal JournalHeadCheckpoint RecoverLatest(JournalHeadCheckpoint minimum)
    {
        var current = minimum;
        var previous = Read(current);
        while (heads.ReadNext(current) is { } next)
        {
            var record = Read(next) ?? throw new InvalidDataException("Missing retirement successor.");
            RequireSuccessor(previous, record);
            previous = record;
            current = next;
        }
        return current;
    }

    // Full preflight precedes the immutable head transaction. No arbitrary
    // caller-supplied floor or candidate digest is accepted. A failed
    // publication leaves the preceding pinned record authoritative;
    // uncertain rename recovery uses the normal head-store protocol.
    // Exclusive custody of the source and log is required throughout.
    internal JournalHeadCheckpoint Publish(JournalHeadCheckpoint expected,
        FileJournalHeadStore sourceHeads, JournalHeadCheckpoint frontier,
        MediumCheckpointStore checkpoint, JournalHeadCheckpoint manifest,
        MediumJournalRetention retention)
    {
        ArgumentNullException.ThrowIfNull(sourceHeads);
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (sourceHeads.JournalId != source)
            throw new InvalidDataException("Retirement source identity differs.");
        var previous = Read(expected);
        if (heads.ReadNext(expected) is not null)
            throw new InvalidOperationException("Retirement log head is stale.");
        if (previous is not null)
        {
            var ancestor = sourceHeads.OpenCheckpoint(previous.Source.Generation, previous.Source.Digest);
            if (!Same(ancestor, previous.Source))
                throw new InvalidDataException("Retirement source ancestor differs.");
            while (ancestor.Generation < frontier.Generation)
                ancestor = sourceHeads.ReadNext(ancestor)
                    ?? throw new InvalidDataException("Retirement source ancestry incomplete.");
            if (!Same(ancestor, frontier))
                throw new InvalidDataException("Retirement source does not extend the preceding pin.");
        }
        ulong prior = previous?.Through ?? 0;
        if (retention.RequestedThrough(frontier.LastOrdinal) <= prior)
            return expected; // cannot undo a previously recorded floor
        ulong candidates = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-MEDIUM-RETIREMENT-CANDIDATES-V0\0"u8);
        ulong through = checkpoint.PlanSourcePayloadRetirement(sourceHeads, frontier, manifest,
            retention, (range, payload) =>
            {
                if (range.First <= prior)
                    throw new InvalidDataException("Retirement floor splits a segment.");
                AppendCandidate(hash, range, payload);
                candidates = checked(candidates + 1);
            }, previousThrough: prior);
        if (through <= prior) return expected;
        if (candidates == 0)
            throw new InvalidDataException("Retirement floor advanced without candidates.");
        var descriptor = checkpoint.DescribePredecessor(manifest);
        if (descriptor.CheckpointId == heads.JournalId)
            throw new InvalidDataException("Retirement log and checkpoint identities alias.");
        var record = new MediumJournalRetirementRecord(descriptor.CheckpointId, frontier, manifest,
            prior, through, candidates, retention.Mode, retention.TailEvents ?? 0,
            Convert.ToHexString(hash.GetHashAndReset()));
        RequireSuccessor(previous, record);
        byte[] image = new byte[RecordBytes];
        "MRT0"u8.CopyTo(image);
        source.TryWriteBytes(image.AsSpan(4, 16));
        record.CheckpointId.TryWriteBytes(image.AsSpan(20, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(36), prior);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(44), through);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(52), candidates);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(60), (int)record.Mode);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(64), record.TailEvents);
        WritePin(image.AsSpan(72, PinBytes), frontier);
        WritePin(image.AsSpan(160, PinBytes), manifest);
        Convert.FromHexString(record.CandidateDigest).CopyTo(image, 248);
        return heads.Append(expected, checked(expected.LastOrdinal + 1), 1,
            JournalStorageBlock.FromPublic(image));
    }

    private static void AppendCandidate(IncrementalHash hash, JournalRangeReference range,
        JournalStorageReference payload)
    {
        Span<byte> identity = stackalloc byte[92];
        BinaryPrimitives.WriteUInt64LittleEndian(identity, range.First);
        BinaryPrimitives.WriteUInt64LittleEndian(identity[8..], range.Last);
        Convert.FromHexString(range.Block.Digest).CopyTo(identity[16..48]);
        BinaryPrimitives.WriteInt32LittleEndian(identity[48..], (int)payload.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(identity[52..], payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(identity[56..], range.Block.Length);
        Convert.FromHexString(payload.Digest).CopyTo(identity[60..]);
        hash.AppendData(identity);
    }

    // Public segment bytes have an integral number of UInt64 cells.
    // JSC0 is exactly 164 bytes (not cell-aligned), and is retained as
    // metadata. Reconstruction never reads a candidate's payload.
    private void VisitRecordedCandidates(FileJournalHeadStore sourceHeads,
        MediumJournalRetirementRecord record,
        Action<JournalRangeReference, JournalStorageReference> visit)
    {
        ulong through = record.PreviousThrough;
        sourceHeads.VisitCompleteRanges(record.Source, record.PreviousThrough, record.Through, range =>
        {
            if (range.First != checked(through + 1) || range.Block.Kind != JournalStorageKind.Public)
                throw new InvalidDataException("Invalid recorded retirement range.");
            if (range.Block.Length == 164)
            {
                var descriptor = ConfidentialJournalRange.Decode(sourceHeads.ReadBlock(range.Block),
                    source, PublicMediumJournalBridge.Width, range.First, range.Last - range.First + 1);
                visit(range, descriptor.Projection);
                visit(range, descriptor.Ciphertext);
            }
            else
            {
                if (range.Block.Length % sizeof(ulong) != 0)
                    throw new InvalidDataException("Invalid recorded public payload extent.");
                visit(range, range.Block);
            }
            through = range.Last;
        });
        if (through != record.Through)
            throw new InvalidDataException("Retirement candidate coverage differs.");
    }

    // Walk the complete authenticated retirement history, ending at the
    // exact externally admitted intent. Keep only the current source/log
    // head and record. Genesis is recovered from the immutable log tree:
    // the trusted latest pin, not genesis, remains the rollback boundary.
    // The full successor chain must terminate at that exact latest pin.
    private void VisitHistory(JournalHeadCheckpoint intent, FileJournalHeadStore sourceHeads,
        Action<JournalHeadCheckpoint, MediumJournalRetirementRecord> visit,
        JournalHeadCheckpoint? after = null, Action<JournalStorageReference>? markSourceRoot = null)
    {
        // The latest head's tree commits every earlier retirement record.
        // Read records from that authenticated tree, not unauthenticated
        // directory enumeration or an independently chosen earlier pin.
        MediumJournalRetirementRecord? previous = after is null ? null : Read(after);
        JournalHeadCheckpoint? ancestor = previous is null ? null :
            sourceHeads.OpenCheckpoint(previous.Source.Generation, previous.Source.Digest);
        if (previous is not null && !Same(ancestor!, previous.Source))
            throw new InvalidDataException("Retirement queue source cursor differs.");
        ulong ordinal = after?.LastOrdinal ?? 0;
        heads.VisitCompleteRanges(intent, ordinal, intent.LastOrdinal, range =>
        {
            if (range.First != checked(ordinal + 1) || range.Last != range.First)
                throw new InvalidDataException("Retirement history has a gap.");
            ordinal = range.Last;
            var record = DecodeRecord(heads.ReadBlock(range.Block), ordinal);
            RequireSuccessor(previous, record);
            ancestor ??= sourceHeads.OpenCheckpoint(record.Source.Generation, record.Source.Digest);
            markSourceRoot?.Invoke(ancestor.Root);
            while (ancestor.Generation < record.Source.Generation)
            {
                ancestor = sourceHeads.ReadNext(ancestor)
                    ?? throw new InvalidDataException("Retirement source ancestry incomplete.");
                markSourceRoot?.Invoke(ancestor.Root);
            }
            if (!Same(ancestor, record.Source))
                throw new InvalidDataException("Retirement source history differs.");
            visit(ancestor, record);
            previous = record;
        });
        if (ordinal != intent.LastOrdinal || previous is null ||
            !Same(previous.Source, Read(intent)!.Source))
            throw new InvalidDataException("Retirement history does not reach the active intent.");
    }

    private void VerifyCandidates(FileJournalHeadStore sourceHeads, MediumJournalRetirementRecord record,
        Stream? staged = null)
    {
        ulong count = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-MEDIUM-RETIREMENT-CANDIDATES-V0\0"u8);
        VisitRecordedCandidates(sourceHeads, record, (range, payload) =>
        {
            AppendCandidate(hash, range, payload);
            count = checked(count + 1);
            if (staged is not null) MediumJournalRetirementQueue.WriteReference(staged, payload);
        });
        if (count != record.CandidateCount ||
            !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                Convert.FromHexString(record.CandidateDigest)))
            throw new InvalidDataException("Retirement candidate commitment differs.");
    }

    // Trusted offline primitive only. The caller must stop ALL owners of
    // this provider and independently inventory all live pins and auxiliary
    // objects, including checkpoint/evidence/sidecar stores and older head
    // roots. An incomplete root inventory cannot be detected by the log.
    // Repeated sweeps retry deferred work and authenticate new commitments.
    // The latest recovery anchor covers the whole retired prefix.
    internal void SweepOffline(JournalHeadCheckpoint intent,
        FileJournalHeadStore sourceHeads, MediumCheckpointStore checkpoint,
        string scratchDirectory, IJournalDirectoryBarrier barrier,
        Action<JournalLiveReferenceIndex> markAllOtherLive)
    {
        ArgumentNullException.ThrowIfNull(sourceHeads);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(barrier);
        ArgumentNullException.ThrowIfNull(markAllOtherLive);
        if (sourceHeads.Custody is { } custody)
        {
            RequireCustody(custody);
            custody.RequireSweep();
        }
        var record = Read(intent) ?? throw new InvalidDataException("No retirement intent.");
        if (sourceHeads.JournalId != source || sourceHeads.RowWidth != PublicMediumJournalBridge.Width ||
            heads.ReadNext(intent) is not null || sourceHeads.ReadNext(record.Source) is not null)
            throw new InvalidOperationException("Offline sweep requires exact latest clean heads.");
        sourceHeads.SynchronizeCheckpoint(record.Source, barrier);
        heads.SynchronizeCheckpoint(intent, barrier);
        checkpoint.RequireRetirementAnchor(source, record.Source, record.CheckpointId, record.Manifest);

        // Authenticate cached deferred work, then verify only the new
        // candidate commitments. Missing acceleration state falls back
        // to the complete authenticated history. No deletion until all
        // staged references and the live inventory have been validated.
        Directory.CreateDirectory(scratchDirectory);
        using var staged = new FileStream(Path.Combine(scratchDirectory,
            Guid.NewGuid().ToString("N") + ".retirement-stage"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        var cursor = pending.Load(staged);
        if (cursor is not null && (cursor.Generation > intent.Generation ||
            !Same(RecoverLatest(cursor), intent)))
            throw new InvalidDataException("Retirement queue cursor is not an ancestor of the active intent.");
        VisitHistory(intent, sourceHeads, (_, historical) => VerifyCandidates(sourceHeads, historical, staged), cursor);

        using var live = new JournalLiveReferenceIndex(scratchDirectory);
        sourceHeads.Custody?.MarkRegisteredRoots(live);
        markAllOtherLive(live);
        checkpoint.MarkRetirementAnchorLive(record.Manifest, live);
        // Preserve the historical source roots used for retry, including
        // intermediate roots needed by authenticated successor traversal.
        // No retired payload is marked merely because its identity is
        // present in an old root.
        VisitHistory(intent, sourceHeads, (_, _) => { }, markSourceRoot: live.Mark);
        // Automatically protect the source suffix, all its routing nodes,
        // and auxiliary objects in still-live confidential ranges.
        live.MarkHead(sourceHeads, record.Source, record.Through, (range, mark) =>
        {
            var block = sourceHeads.ReadBlock(range.Block);
            if (ConfidentialJournalRange.IsDescriptor(block))
            {
                var descriptor = ConfidentialJournalRange.Decode(block, source,
                    PublicMediumJournalBridge.Width, range.First, range.Last - range.First + 1);
                mark(descriptor.Projection);
                mark(descriptor.Ciphertext);
            }
        });
        // Preserve confidential descriptors even for the pruned prefix.
        sourceHeads.VisitCompleteRanges(record.Source, record.Through, range =>
        {
            if (range.Block.Length == 164) live.Mark(range.Block);
        });
        live.MarkHead(heads, intent, 0, (_, _) => { });
        live.Seal();
        // Rechecking clean heads is not a concurrency lock; exclusive
        // provider custody is a mandatory host precondition.
        if (heads.ReadNext(intent) is not null || sourceHeads.ReadNext(record.Source) is not null)
            throw new InvalidOperationException("Offline sweep frontier changed.");
        pending.Commit(intent, staged, live,
            payload => sourceHeads.RetireUnreferenced(payload, live, barrier), barrier);
    }

    public void Dispose()
    {
        heads.Dispose();
        CryptographicOperations.ZeroMemory(queueKey);
    }
}
