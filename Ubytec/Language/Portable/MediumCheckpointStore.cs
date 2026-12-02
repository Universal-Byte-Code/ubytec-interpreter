using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Immutable semantic checkpoint transaction. Sections occupy
/// consecutive physical slots in the admitted layout; the final public
/// manifest marker commits their authenticated root and the exact causal
/// evidence head. No private section digest is made public in secret mode.
/// Only trusted exclusive custody can create a checkpoint. Opening it
/// does not validate semantic restorability or authorize pruning.</summary>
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
    private bool busy;

    internal MediumCheckpointStore(string directory, IJournalBlockStore blocks,
        Guid checkpointId, Guid source, JournalHeadCheckpoint sourcePin,
        JournalHeadCheckpoint vectorPin, MediumCheckpointEvidenceStore evidence,
        JournalHeadCheckpoint evidencePin, MediumCheckpointLayout layout,
        ReadOnlySpan<byte> masterKey, ConfidentialPlaintextMemory memory,
        IJournalDirectoryBarrier barrier, ConfidentialMediumReplayAuthority? access = null,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState = null)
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
        evidence.RequireBinding(source, sourcePin, vectorPin, access is not null, memory);
        evidence.RequireCheckpointAuthority(access);
        if (evidence.PublicSlots != layout.EvidenceSlots)
            throw new InvalidDataException("Causal evidence capacity differs from checkpoint layout.");
        this.source = source; this.sourcePin = sourcePin; this.vectorPin = vectorPin;
        this.evidence = evidence; this.evidencePin = evidencePin; this.layout = layout;
        this.barrier = barrier; this.memory = memory; this.access = access;
        this.authorizeState = authorizeState;
        // Bind only public admission metadata and authenticated pins. The
        // source and vector payloads need not exist to reopen this store.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-MEDIUM-CHECKPOINT-MANIFEST-V0\0"u8);
        Span<byte> id = stackalloc byte[16];
        foreach (Guid value in new[] { source, checkpointId, evidence.JournalId })
        {
            value.TryWriteBytes(id);
            hash.AppendData(id);
        }
        AppendPin(hash, sourcePin);
        AppendPin(hash, vectorPin);
        AppendPin(hash, evidencePin);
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

    // One new checkpoint identity per transaction attempt. If interrupted,
    // a partial head cannot pass OpenComplete. A final rename with an
    // uncertain barrier can be recovered using its exact external pin.
    internal JournalHeadCheckpoint Build(FileJournalHeadStore sourceHeads,
        NativeMediumJournalSession session, IConfidentialKemEncapsulator? sender = null)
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
            sourceHeads.SynchronizeCheckpoint(sourcePin, barrier);
            evidence.SynchronizeComplete(evidencePin, barrier);
            var current = heads.Create();
            int index = 0;
            session.VisitCheckpointSections(sourceHeads, sourcePin, memory, layout, (section, bytes) =>
            {
                if (index >= layout.Count || section != layout[index] ||
                    bytes.Length != checked(section.Cells * sizeof(ulong)))
                    throw new InvalidDataException("Unexpected checkpoint section.");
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
            "MCP0"u8.CopyTo(marker);
            binding.CopyTo(marker, 4);
            Convert.FromHexString(current.Digest).CopyTo(marker, 36);
            return heads.Append(current, (ulong)layout.Count + 1, 1,
                JournalStorageBlock.FromPublic(marker));
        }
        finally { busy = false; }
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
            marker.Bytes.Length != 68 || !marker.Bytes[..4].SequenceEqual("MCP0"u8) ||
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
            // Restore may read the authenticated type DAG first, so
            // dependent sections are checked in a single pass without
            // retaining their plaintext or opening each section twice.
            if (typesFirst && layout[layout.Count - 1].Kind != MediumCheckpointSectionKind.Types)
                throw new InvalidDataException("Missing terminal checkpoint type section.");
            for (int position = 0; position < layout.Count; position++)
            {
                int i = typesFirst ? (position == 0 ? layout.Count - 1 : position - 1) : position;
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

    public void Dispose()
    {
        if (busy) throw new InvalidOperationException("Cannot dispose active checkpoint storage.");
        heads.Dispose();
    }
}
