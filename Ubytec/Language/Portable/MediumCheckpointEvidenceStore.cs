using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Independent sparse checkpoint evidence pages. Physical keys
/// are page ordinals, never historical event ordinals. Confidential pages
/// have fixed public extents and a fixed public page count; membership,
/// duplicate roles and actual occupancy are encrypted. The final zero
/// page is a completion marker, published only after enumeration succeeds.
/// Exclusive trusted custody and an externally pinned final head required.
/// This is not a semantic restore receipt or deletion authority.</summary>
internal sealed class MediumCheckpointEvidenceStore : IDisposable
{
    private const int Width = 19, RecordsPerPage = 256;
    private readonly FileJournalHeadStore heads;
    private readonly Guid source;
    private readonly JournalHeadCheckpoint sourcePin, vectorPin;
    private readonly ConfidentialMediumReplayAuthority? access;
    private readonly ConfidentialPlaintextMemory memory;
    private readonly int recordCells, pageBytes;
    private readonly ulong slots, pages;
    private readonly byte[] binding;
    private bool busy;

    internal MediumCheckpointEvidenceStore(string directory, IJournalBlockStore blocks,
        Guid evidenceId, Guid source, JournalHeadCheckpoint sourcePin, JournalHeadCheckpoint vectorPin,
        int laneCapacity, ulong publicSlots, ReadOnlySpan<byte> masterKey,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority? access = null,
        IJournalDirectoryBarrier? barrier = null)
    {
        ArgumentNullException.ThrowIfNull(sourcePin);
        ArgumentNullException.ThrowIfNull(vectorPin);
        if (!BitConverter.IsLittleEndian || source == Guid.Empty || evidenceId == Guid.Empty || source == evidenceId ||
            masterKey.Length != 32 || laneCapacity < 1 || publicSlots == 0 ||
            sourcePin.LastOrdinal == 0 || vectorPin.LastOrdinal > sourcePin.LastOrdinal ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked) ||
            (access is not null && (access.Domain == Guid.Empty || access.Memory != memory)))
            throw new ArgumentException("Invalid checkpoint evidence storage policy.");
        if (access is not null)
        {
            ArgumentNullException.ThrowIfNull(access.Policy);
            ArgumentNullException.ThrowIfNull(access.AuthorizeOrdinal);
            ArgumentNullException.ThrowIfNull(access.AuthorizeOpen);
            ArgumentNullException.ThrowIfNull(access.Device);
            ArgumentNullException.ThrowIfNull(access.Authority);
        }
        recordCells = checked(MediumCheckpointCausalEvidence.HeaderCells + laneCapacity * 2 + MediumCheckpointCausalEvidence.EventCells);
        pageBytes = checked(recordCells * sizeof(ulong) * RecordsPerPage);
        if (pageBytes > PortableConfidentialEnvelope.MaxPayloadBytes - ConfidentialJournalProtection.LengthBytes)
            throw new ArgumentOutOfRangeException(nameof(laneCapacity), "Use a smaller physical evidence page profile.");
        this.source = source; this.sourcePin = sourcePin; this.vectorPin = vectorPin;
        this.access = access; this.memory = memory; slots = publicSlots;
        pages = (slots - 1) / RecordsPerPage + 1;
        // Only public admission metadata is hashed. Source and vector
        // pins can be retained after the original payloads are retired.
        Span<byte> fields = stackalloc byte[16 + 16 + 8 + 8 + 32 + 8 + 8 + 32 + 4 + 8 + 1];
        source.TryWriteBytes(fields[..16]);
        evidenceId.TryWriteBytes(fields[16..32]);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[32..40], sourcePin.Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[40..48], sourcePin.LastOrdinal);
        Convert.FromHexString(sourcePin.Digest).CopyTo(fields[48..80]);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[80..88], vectorPin.Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[88..96], vectorPin.LastOrdinal);
        Convert.FromHexString(vectorPin.Digest).CopyTo(fields[96..128]);
        BinaryPrimitives.WriteInt32LittleEndian(fields[128..132], laneCapacity);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[132..140], slots);
        fields[140] = access is null ? (byte)0 : (byte)1;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-CHECKPOINT-EVIDENCE-V1\0"u8);
        hash.AppendData(fields);
        if (access is not null)
        {
            Span<byte> domain = stackalloc byte[16];
            access.Domain.TryWriteBytes(domain);
            hash.AppendData(domain);
            hash.AppendData(access.Policy.ExportDigest());
        }
        binding = hash.GetHashAndReset();
        Span<byte> key = stackalloc byte[32];
        try
        {
            HMACSHA256.HashData(masterKey, binding, key);
            heads = new(directory, blocks, evidenceId, Width, key, barrier);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal ulong PublicSlots => slots;
    internal int LaneCapacity => (recordCells - MediumCheckpointCausalEvidence.HeaderCells -
        MediumCheckpointCausalEvidence.EventCells) / 2;
    internal Guid JournalId => heads.JournalId;

    // Evidence pages are self-contained leaves, not source descriptors.
    internal void RequireCustody(CustodiedJournalBlockStore custody)
    {
        if (!ReferenceEquals(heads.Custody, custody))
            throw new InvalidOperationException("Evidence belongs to another provider.");
    }

    internal void MarkLiveReferences(JournalHeadCheckpoint pin, JournalLiveReferenceIndex live) =>
        live.MarkHead(heads, pin, 0, (_, _) => { });

    private static bool SamePin(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    internal void RequireBinding(Guid journal, JournalHeadCheckpoint sourceHead,
        JournalHeadCheckpoint vectorHead, bool confidential, ConfidentialPlaintextMemory custody)
    {
        if (source != journal || !SamePin(sourcePin, sourceHead) || !SamePin(vectorPin, vectorHead) ||
            (access is not null) != confidential || memory != custody)
            throw new InvalidDataException("Sparse evidence binding differs from the admitted checkpoint.");
    }

    internal void RequireCheckpointAuthority(ConfidentialMediumReplayAuthority? expected)
    {
        if (!ReferenceEquals(access, expected))
            throw new UnauthorizedAccessException("Checkpoint evidence authority differs.");
    }

    internal void SynchronizeComplete(JournalHeadCheckpoint pin, IJournalDirectoryBarrier barrier)
    {
        var complete = OpenComplete(pin);
        heads.SynchronizeCheckpoint(complete, barrier);
    }

    private bool Validate(ReadOnlySpan<ulong> record)
    {
        if (record.Length != recordCells)
            throw new InvalidDataException("Invalid evidence record extent.");
        if (record[0] == 0)
        {
            foreach (ulong cell in record)
                if (cell != 0) throw new InvalidDataException("Noncanonical empty evidence slot.");
            return false;
        }
        ulong count = record[5], previous = 0;
        if (record[0] > sourcePin.LastOrdinal || record[0] > vectorPin.LastOrdinal ||
            record[1] == 0 || record[2] is < 1 or > 7 || record[3] == 0 ||
            record[4] == 0 || count == 0 || count > (ulong)MediumCheckpointCausalEvidence.Vector(record).Length / 2)
            throw new InvalidDataException("Invalid sparse evidence header.");
        var eventRow = MediumCheckpointCausalEvidence.Event(record);
        if (eventRow[4] != record[0] || eventRow[3] != record[1] ||
            eventRow[1] != record[3] || eventRow[2] != record[4] || eventRow[5] == 0)
            throw new InvalidDataException("Checkpoint evidence event identity differs.");
        foreach (int field in NativeMediumVectorProjector.EdgeFields)
            if (eventRow[field] >= eventRow[4])
                throw new InvalidDataException("Checkpoint event has a future dependency.");
        bool local = false;
        for (int i = 6; i < record.Length - MediumCheckpointCausalEvidence.EventCells; i += 2)
        {
            if ((ulong)((i - 6) / 2) >= count)
            {
                if (record[i] != 0 || record[i + 1] != 0)
                    throw new InvalidDataException("Noncanonical evidence padding.");
                continue;
            }
            if (record[i] <= previous || record[i + 1] == 0)
                throw new InvalidDataException("Invalid sparse evidence vector lane.");
            previous = record[i];
            if (record[i] == record[3] && record[i + 1] == record[4]) local = true;
        }
        if (!local) throw new InvalidDataException("Missing emitting vector lane.");
        return true;
    }

    private JournalHeadCheckpoint Publish(JournalHeadCheckpoint current, ReadOnlySpan<byte> bytes,
        IConfidentialKemEncapsulator? sender)
    {
        ulong page = current.LastOrdinal + 1;
        var block = access is null ? JournalStorageBlock.FromPublic(bytes) :
            JournalStorageBlock.SealSecret(bytes, heads.JournalId, access.Domain, page, 1, Width,
                pageBytes + ConfidentialJournalProtection.LengthBytes, binding, access.Policy,
                sender!, memory);
        return heads.Append(current, page, 1, block);
    }

    // One new evidence identity per attempt. An abandoned partial build
    // remains unreachable from a completed checkpoint manifest.
    internal JournalHeadCheckpoint Build(Action<MediumCheckpointCausalEvidence.Visitor> enumerate,
        IConfidentialKemEncapsulator? sender = null)
    {
        ArgumentNullException.ThrowIfNull(enumerate);
        if ((access is null) != (sender is null) || busy)
            throw new InvalidOperationException("Invalid or reentrant sparse evidence build.");
        busy = true;
        try
        {
            using var owner = new ConfidentialPlaintextBuffer(pageBytes, memory);
            owner.Span.Clear();
            var current = heads.Create();
            ulong used = 0;
            int offset = 0;
            bool accepting = true;
            try
            {
                enumerate(record =>
                {
                    if (!accepting || !Validate(record) || used == slots)
                        throw new InvalidDataException("Invalid or exhausted checkpoint evidence staging.");
                    if (access is not null && !access.AuthorizeOrdinal(record[0]))
                        throw new UnauthorizedAccessException("Checkpoint evidence ordinal denied.");
                    MemoryMarshal.AsBytes(record).CopyTo(owner.Span[offset..]);
                    offset += recordCells * sizeof(ulong);
                    ++used;
                    if (offset == pageBytes)
                    {
                        current = Publish(current, owner.ReadOnlySpan, sender);
                        owner.Span.Clear();
                        offset = 0;
                    }
                });
            }
            finally { accepting = false; }
            // Even the confidential final partial page and unused pages
            // have exactly the public capacity-sized physical extent.
            while (current.LastOrdinal < pages)
            {
                current = Publish(current, owner.ReadOnlySpan, sender);
                owner.Span.Clear();
            }
            // Retire private staging before the completion marker becomes
            // reachable. No success is returned after a retirement failure.
            owner.Dispose();
            // The marker is public all-zero data, still sealed with
            // the same confidential page format when required.
            return Publish(current, new byte[pageBytes], sender);
        }
        finally { busy = false; }
    }

    internal JournalHeadCheckpoint OpenComplete(JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var actual = heads.OpenCheckpoint(pin.Generation, pin.Digest);
        if (!SamePin(actual, pin) || actual.LastOrdinal != pages + 1 || actual.Generation != pages + 1 ||
            heads.ReadNext(actual) is not null)
            throw new InvalidDataException("Sparse checkpoint evidence is not complete.");
        return actual;
    }


    // Ordered dense evidence stream, including validation of every
    // vacant slot and the completion page. One page lease at a time.
    // The consumer must discard provisional state on ANY failure.
    internal void VisitOrdered(JournalHeadCheckpoint pin, MediumCheckpointCausalEvidence.Visitor visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        if (busy) throw new InvalidOperationException("Reentrant sparse evidence read.");
        busy = true;
        try
        {
            var current = OpenComplete(pin);
            ulong seen = 0;
            bool emptySeen = false;
            void Scan(ReadOnlySpan<byte> bytes, ulong page)
            {
                if (bytes.Length != pageBytes)
                    throw new InvalidDataException("Invalid sparse evidence page extent.");
                var cells = MemoryMarshal.Cast<byte, ulong>(bytes);
                for (int i = 0; i < cells.Length; i += recordCells)
                {
                    var row = cells.Slice(i, recordCells);
                    if (!Validate(row)) { emptySeen = true; continue; }
                    if (emptySeen || page > pages ||
                        (page - 1) * RecordsPerPage + (ulong)(i / recordCells) >= slots || ++seen > slots)
                        throw new InvalidDataException("Unexpected populated sparse evidence slot.");
                    if (access is not null && !access.AuthorizeOrdinal(row[0]))
                        throw new UnauthorizedAccessException("Checkpoint evidence ordinal denied.");
                    visit(row);
                }
            }
            for (ulong page = 1; page <= current.LastOrdinal; page++)
            {
                var range = heads.FindRange(current, page)
                    ?? throw new InvalidDataException("Missing sparse evidence page.");
                if (range.First != page || range.Last != page)
                    throw new InvalidDataException("Invalid sparse evidence page identity.");
                var block = heads.ReadBlock(range.Block);
                if (access is null)
                {
                    if (block.Reference.Kind != JournalStorageKind.Public)
                        throw new InvalidDataException("Invalid public evidence page kind.");
                    using var owner = new ConfidentialPlaintextBuffer(pageBytes, memory);
                    if (block.Bytes.Length != pageBytes)
                        throw new InvalidDataException("Invalid public evidence page extent.");
                    block.Bytes.CopyTo(owner.Span);
                    owner.SealReadOnly();
                    Scan(owner.ReadOnlySpan, page);
                }
                else
                {
                    if (block.Reference.Kind != JournalStorageKind.Confidential)
                        throw new InvalidDataException("Invalid confidential evidence page kind.");
                    using var opened = ConfidentialJournalProtection.Open(block.Bytes,
                        Convert.FromHexString(range.Block.Digest), heads.JournalId, access.Domain,
                        page, 1, Width, pageBytes + ConfidentialJournalProtection.LengthBytes, binding, access.Policy,
                        access.Device, access.Authority, access.AuthorizeOpen, memory);
                    Scan(opened.Payload, page);
                }
            }
        }
        finally { busy = false; }
    }


    // Pull one authenticated page at a time while the independently
    // captured root stream pushes its expected records. No resident list
    // of roots, no per-root scan, no digest of private root membership.
    // Validate the entire padded tail and completion page before success.
    internal void VerifyOrderedRoots(JournalHeadCheckpoint pin,
        Action<NativeMediumJournalSession.CheckpointCausalRootVisitor> enumerate,
        MediumCheckpointCausalEvidence.Visitor verify)
    {
        ArgumentNullException.ThrowIfNull(enumerate);
        ArgumentNullException.ThrowIfNull(verify);
        if (busy) throw new InvalidOperationException("Reentrant checkpoint root verification.");
        busy = true;
        try
        {
            var current = OpenComplete(pin);
            using var owner = new ConfidentialPlaintextBuffer(pageBytes, memory);
            ulong page = 0, seen = 0;
            int offset = pageBytes;
            bool emptySeen = false, accepting = true;
            bool Next(out int recordOffset)
            {
                recordOffset = 0;
                for (;;)
                {
                    if (offset == pageBytes)
                    {
                        if (page == current.LastOrdinal) return false;
                        ++page;
                        var range = heads.FindRange(current, page)
                            ?? throw new InvalidDataException("Missing checkpoint root evidence page.");
                        if (range.First != page || range.Last != page)
                            throw new InvalidDataException("Invalid checkpoint root evidence page identity.");
                        var block = heads.ReadBlock(range.Block);
                        if (access is null)
                        {
                            if (block.Reference.Kind != JournalStorageKind.Public || block.Bytes.Length != pageBytes)
                                throw new InvalidDataException("Invalid public root evidence page.");
                            block.Bytes.CopyTo(owner.Span);
                        }
                        else
                        {
                            if (block.Reference.Kind != JournalStorageKind.Confidential)
                                throw new InvalidDataException("Invalid confidential root evidence page.");
                            using var opened = ConfidentialJournalProtection.Open(block.Bytes,
                                Convert.FromHexString(range.Block.Digest), heads.JournalId, access.Domain,
                                page, 1, Width, pageBytes + ConfidentialJournalProtection.LengthBytes, binding, access.Policy,
                                access.Device, access.Authority, access.AuthorizeOpen, memory);
                            if (opened.Payload.Length != pageBytes)
                                throw new InvalidDataException("Invalid protected root evidence page extent.");
                            opened.Payload.CopyTo(owner.Span);
                        }
                        offset = 0;
                    }
                    int at = offset;
                    offset += recordCells * sizeof(ulong);
                    var record = MemoryMarshal.Cast<byte, ulong>(
                        owner.ReadOnlySpan.Slice(at, recordCells * sizeof(ulong)));
                    if (!Validate(record)) { emptySeen = true; continue; }
                    if (emptySeen || page > pages ||
                        (page - 1) * RecordsPerPage + (ulong)(at / (recordCells * sizeof(ulong))) >= slots ||
                        ++seen > slots)
                        throw new InvalidDataException("Unexpected populated checkpoint root evidence slot.");
                    if (access is not null && !access.AuthorizeOrdinal(record[0]))
                        throw new UnauthorizedAccessException("Checkpoint root ordinal denied.");
                    recordOffset = at;
                    return true;
                }
            }
            try
            {
                enumerate(root =>
                {
                    if (!accepting || root.Length != 3 || root[0] == 0 || !Next(out int at))
                        throw new InvalidDataException("Missing checkpoint causal root evidence.");
                    var record = MemoryMarshal.Cast<byte, ulong>(
                        owner.ReadOnlySpan.Slice(at, recordCells * sizeof(ulong)));
                    if (record[0] != root[0] || record[2] != root[2] ||
                        (root[1] != 0 && record[1] != root[1]))
                        throw new InvalidDataException("Checkpoint causal root evidence order or identity differs.");
                    verify(record);
                });
            }
            finally { accepting = false; }
            if (Next(out _))
                throw new InvalidDataException("Surplus checkpoint causal root evidence.");
        }
        finally { busy = false; }
    }

    // Full page scan in V0: no historical payloads or source archive
    // needed. For confidential reads, do not stop at the matched page.
    // No claim of ORAM or constant-time behaviour. All duplicates must
    // agree except role; that role belongs to the originating state root.
    internal bool TryVisit(JournalHeadCheckpoint pin, ulong ordinal,
        MediumCheckpointCausalEvidence.Visitor visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        if (ordinal == 0 || ordinal > sourcePin.LastOrdinal || busy)
            throw new InvalidOperationException("Invalid or reentrant sparse evidence read.");
        if (access is not null && !access.AuthorizeOrdinal(ordinal))
            throw new UnauthorizedAccessException("Checkpoint evidence ordinal denied.");
        busy = true;
        try
        {
            var current = OpenComplete(pin);
            using var selected = new ConfidentialPlaintextBuffer(recordCells * sizeof(ulong), memory);
            selected.Span.Clear();
            bool found = false;
            ulong seen = 0;
            bool emptySeen = false;
            void Scan(ReadOnlySpan<byte> bytes, ulong page)
            {
                if (bytes.Length != pageBytes)
                    throw new InvalidDataException("Invalid sparse evidence page extent.");
                var cells = MemoryMarshal.Cast<byte, ulong>(bytes);
                for (int i = 0; i < cells.Length; i += recordCells)
                {
                    var row = cells.Slice(i, recordCells);
                    if (!Validate(row)) { emptySeen = true; continue; }
                    if (emptySeen || page > pages || (page - 1) * RecordsPerPage + (ulong)(i / recordCells) >= slots || ++seen > slots)
                        throw new InvalidDataException("Unexpected populated sparse evidence slot.");
                    if (row[0] != ordinal) continue;
                    var target = MemoryMarshal.Cast<byte, ulong>(selected.Span);
                    if (!found)
                    {
                        row.CopyTo(target);
                        found = true;
                    }
                    else if (!row[..2].SequenceEqual(target[..2]) || !row[3..].SequenceEqual(target[3..]))
                        throw new InvalidDataException("Conflicting duplicate checkpoint evidence.");
                }
            }
            for (ulong page = 1; page <= current.LastOrdinal; page++)
            {
                var range = heads.FindRange(current, page)
                    ?? throw new InvalidDataException("Missing sparse evidence page.");
                if (range.First != page || range.Last != page)
                    throw new InvalidDataException("Invalid sparse evidence page identity.");
                var block = heads.ReadBlock(range.Block);
                if (access is null)
                {
                    if (block.Reference.Kind != JournalStorageKind.Public)
                        throw new InvalidDataException("Invalid public evidence page kind.");
                    Scan(block.Bytes, page);
                }
                else
                {
                    if (block.Reference.Kind != JournalStorageKind.Confidential)
                        throw new InvalidDataException("Invalid confidential evidence page kind.");
                    using var opened = ConfidentialJournalProtection.Open(block.Bytes,
                        Convert.FromHexString(range.Block.Digest), heads.JournalId, access.Domain,
                        page, 1, Width, pageBytes + ConfidentialJournalProtection.LengthBytes,
                        binding, access.Policy, access.Device, access.Authority, access.AuthorizeOpen, memory);
                    Scan(opened.Payload, page);
                }
            }
            if (!found) return false;
            selected.SealReadOnly();
            visit(MemoryMarshal.Cast<byte, ulong>(selected.ReadOnlySpan));
            return true;
        }
        finally { busy = false; }
    }

    public void Dispose()
    {
        if (busy) throw new InvalidOperationException("Cannot dispose active sparse evidence storage.");
        heads.Dispose();
    }
}
