using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Derived classified-public causal surfaces in a dedicated
/// append-only directory. UCP0 pages are published before authenticated
/// root tables. The event journal remains authoritative. Never attach
/// this directory to the legacy journal retirement walker.</summary>
internal sealed partial class MediumJournalBoundaryArchive : IDisposable
{
    private const int ArchiveWidth = 19, HeaderBytes = 44, PinBytes = 40;
    private readonly FileJournalHeadStore source, heads;
    private readonly JournalHeadCheckpoint sourcePin;
    private readonly IJournalBlockStore pages;
    private readonly SegmentedCausalPageStore? segments;
    private readonly PortableCausalBoundary.PublicPageWriter writer;
    private bool faulted;
    private JournalHeadCheckpoint? verifiedSourceAnchor;
    internal JournalHeadCheckpoint Checkpoint { get; private set; }

    private MediumJournalBoundaryArchive(FileJournalHeadStore source, JournalHeadCheckpoint sourcePin,
        FileJournalHeadStore heads, IJournalBlockStore pages, JournalHeadCheckpoint checkpoint)
    {
        this.source = source; this.sourcePin = sourcePin; this.heads = heads; this.pages = pages;
        Checkpoint = checkpoint;
        segments = pages as SegmentedCausalPageStore;
        writer = new(pages, source.JournalId, compact: true);
        RequireAnchor(checkpoint);
    }

    // Dedicated provider is owned here, not passed in by a caller sharing
    // legacy retirement custody. Directory must be reserved exclusively
    // for this archive by the trusted host.
    internal static MediumJournalBoundaryArchive Open(string directory, JournalStorageAccess access,
        FileJournalHeadStore source, JournalHeadCheckpoint sourcePin, Guid archiveId,
        string sourceGenesisDigest, ReadOnlySpan<byte> masterKey, JournalHeadCheckpoint? minimum = null,
        IJournalDirectoryBarrier? barrier = null, bool segmentedPages = false)
    {
        if (source.RowWidth != PublicMediumJournalBridge.Width || archiveId == Guid.Empty ||
            archiveId == source.JournalId || masterKey.Length != 32)
            throw new ArgumentException("Invalid boundary archive binding.");
        var genesis = source.OpenCheckpoint(0, sourceGenesisDigest);
        var admitted = source.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        Span<byte> binding = stackalloc byte[64];
        Span<byte> key = stackalloc byte[32];
        source.JournalId.TryWriteBytes(binding[..16]);
        archiveId.TryWriteBytes(binding[16..32]);
        Convert.FromHexString(genesis.Digest).CopyTo(binding[32..]);
        var blocks = new FileJournalBlockStore(Path.Combine(directory, "blocks"), access);
        string segmentDirectory = Path.Combine(directory, "segments");
        // Reopening an existing segmented archive must not silently fall
        // back to loose-file writes. Old loose pages remain addressable.
        IJournalBlockStore pages = segmentedPages || Directory.Exists(segmentDirectory)
            ? new SegmentedCausalPageStore(segmentDirectory, blocks, access, barrier) : blocks;
        FileJournalHeadStore? heads = null;
        try
        {
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
            mac.AppendData("UBYTEC-PUBLIC-BOUNDARY-ARCHIVE-V0\0"u8);
            mac.AppendData(binding);
            if (!mac.TryGetHashAndReset(key, out int written) || written != 32)
                throw new CryptographicException("Cannot derive boundary archive key.");
            heads = new(Path.Combine(directory, "heads"), blocks, archiveId, ArchiveWidth, key, barrier);
            var current = minimum is null ? heads.Create() :
                heads.OpenCheckpoint(minimum.Generation, minimum.Digest);
            // Recover only from the independently pinned minimum.
            var result = new MediumJournalBoundaryArchive(source, admitted, heads, pages, current);
            while (heads.ReadNext(result.Checkpoint) is { } next)
            {
                result.RequireAnchor(next);
                result.Checkpoint = next;
            }
            return result;
        }
        catch { heads?.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(binding); }
    }

    private static (ulong Generation, string Digest) DecodeAnchor(ReadOnlySpan<byte> bytes,
        JournalRangeReference range)
    {
        ulong count = range.Last - range.First + 1;
        if (bytes.Length < HeaderBytes)
            throw new InvalidDataException("Invalid boundary root table.");
        if (bytes[..4].SequenceEqual("VBP1"u8)) ValidatePackedRoots(bytes, count);
        else if (!bytes[..4].SequenceEqual("VBP0"u8) ||
            (bytes.Length - HeaderBytes) % PinBytes != 0 ||
            count != (ulong)((bytes.Length - HeaderBytes) / PinBytes))
            throw new InvalidDataException("Invalid boundary root table.");
        return (BinaryPrimitives.ReadUInt64LittleEndian(bytes[4..12]), Convert.ToHexString(bytes[12..44]));
    }

    private void RequireAnchor(JournalHeadCheckpoint checkpoint)
    {
        if (checkpoint.LastOrdinal > sourcePin.LastOrdinal)
            throw new InvalidDataException("Boundary archive exceeds source frontier.");
        if (checkpoint.LastOrdinal == 0) return;
        var range = heads.FindRange(checkpoint, checkpoint.LastOrdinal)
            ?? throw new InvalidDataException("Missing boundary root range.");
        var (generation, digest) = heads.ReadPublic(range.Block, bytes => DecodeAnchor(bytes, range));
        // Most tables share a source anchor. Reuse its previously
        // authenticated ancestry within this immutable source snapshot.
        // Never skip the per-range coverage check.
        if (verifiedSourceAnchor is { } saved && saved.Generation == generation && saved.Digest == digest)
        {
            if (saved.LastOrdinal < range.Last)
                throw new InvalidDataException("Boundary source anchor does not cover range.");
            return;
        }
        var anchor = source.OpenCheckpoint(generation, digest);
        var admittedAnchor = anchor;
        if (anchor.LastOrdinal < range.Last || anchor.Generation > sourcePin.Generation)
            throw new InvalidDataException("Invalid boundary source anchor.");
        while (anchor.Generation < sourcePin.Generation)
            anchor = source.ReadNext(anchor)
                ?? throw new InvalidDataException("Missing boundary source ancestry.");
        if (anchor.Digest != sourcePin.Digest)
            throw new CryptographicException("Boundary source lineage mismatch.");
        verifiedSourceAnchor = admittedAnchor;
    }

    private PortableCausalBoundary.PublicPagePin ReadPin(ulong ordinal)
    {
        var range = heads.FindRange(Checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing committed boundary root.");
        return heads.ReadPublic(range.Block, bytes =>
        {
            _ = DecodeAnchor(bytes, range);
            if (bytes[..4].SequenceEqual("VBP1"u8))
                return ReadPackedRoot(bytes, ordinal - range.First);
            var record = bytes.Slice(checked(HeaderBytes + (int)(ordinal - range.First) * PinBytes), PinBytes);
            int length = BinaryPrimitives.ReadInt32LittleEndian(record);
            int slot = BinaryPrimitives.ReadInt32LittleEndian(record[4..]);
            return new PortableCausalBoundary.PublicPagePin(new JournalStorageReference(
                JournalStorageKind.Public, length, Convert.ToHexString(record[8..])), slot);
        });
    }

    internal PortableCausalBoundary Read(ulong ordinal)
    {
        if (ordinal == 0 || ordinal > Checkpoint.LastOrdinal)
            throw new ArgumentOutOfRangeException(nameof(ordinal));
        return PortableCausalBoundary.RestoreClassifiedPublicPages(pages, source.JournalId, ReadPin(ordinal));
    }

    internal ulong ReadCounter(ulong ordinal, ulong dimension)
    {
        if (ordinal == 0 || ordinal > Checkpoint.LastOrdinal)
            throw new ArgumentOutOfRangeException(nameof(ordinal));
        return PortableCausalBoundary.ReadClassifiedPublicPageCounter(pages, source.JournalId,
            ReadPin(ordinal), dimension);
    }

    // Batch size is a working-set policy, not a history/event quota.
    // Keep only the current and preceding batch of roots, permitting
    // structural sharing across adjacent ranges. Cold parents use pages.
    internal JournalHeadCheckpoint Extend(ulong through, int recordsPerChunk, int byteBudget)
    {
        if (faulted) throw new InvalidOperationException("Reopen faulted boundary archive.");
        if (through < Checkpoint.LastOrdinal || through > sourcePin.LastOrdinal ||
            recordsPerChunk < 1 || byteBudget < HeaderBytes + PinBytes ||
            byteBudget > JournalStorageReference.MaximumBytes)
            throw new ArgumentException("Invalid boundary extension.");
        if (heads.ReadNext(Checkpoint) is not null)
            throw new InvalidOperationException("Reopen latest boundary head.");
        int batch = Math.Min(recordsPerChunk, (byteBudget - HeaderBytes) / PinBytes);
        var previous = new Dictionary<ulong, CausalBoundaryPredecessor>();
        var incoming = new CausalBoundaryPredecessor[NativeMediumVectorProjector.EdgeFields.Length];
        JournalRangeReference? sourceRange = null;
        PublicJournalSegment.Reader? sourceReader = null;
        Span<ulong> row = stackalloc ulong[PublicMediumJournalBridge.Width];
        try
        {
            while (Checkpoint.LastOrdinal < through)
            {
                ulong first = Checkpoint.LastOrdinal + 1;
                int count = (int)Math.Min((ulong)batch, through - Checkpoint.LastOrdinal);
                var pending = new PortableCausalBoundary[count];
                var identities = new PortableRuntimeEventId[count];
                for (int i = 0; i < count; ++i)
                {
                    ulong ordinal = first + (ulong)i;
                    if (sourceRange is null || ordinal > sourceRange.Last)
                    {
                        sourceRange = source.FindRange(sourcePin, ordinal)
                            ?? throw new InvalidDataException("Missing source boundary range.");
                        var block = source.ReadBlock(sourceRange.Block);
                        if (block.Reference.Kind != JournalStorageKind.Public ||
                            ConfidentialJournalRange.IsDescriptor(block))
                            throw new InvalidOperationException("Confidential causality requires protected custody.");
                        sourceReader = new PublicJournalSegment.Reader(block, row.Length, sourceRange.First,
                            sourceRange.Last - sourceRange.First + 1);
                    }
                    if (!sourceReader!.TryRead(ordinal, row) || row[4] != ordinal ||
                        row[1] == 0 || row[2] == 0 || row[3] == 0 ||
                        (row[2] == 1 ? row[13] != 0 : row[13] == 0))
                        throw new InvalidDataException("Invalid source boundary event.");
                    int parentCount = 0;
                    foreach (int field in NativeMediumVectorProjector.EdgeFields)
                    {
                        ulong edge = row[field];
                        if (edge == 0) continue;
                        if (edge >= ordinal) throw new InvalidDataException("Future boundary dependency.");
                        CausalBoundaryPredecessor parent;
                        if (edge >= first)
                        {
                            int index = checked((int)(edge - first));
                            parent = new(pending[index], identities[index]);
                        }
                        else if (previous.TryGetValue(edge, out var saved)) parent = saved;
                        else parent = new(writer.RestoreClassifiedPublic(ReadPin(edge)));
                        if (field == 13 && parent.Boundary.Counter(row[1]) != row[2] - 1)
                            throw new InvalidDataException("Inconsistent local boundary predecessor.");
                        incoming[parentCount++] = parent;
                    }
                    // Every original edge has been resolved and validated.
                    // Only the union operation uses its maximal antichain.
                    var id = new PortableRuntimeEventId(new(source.JournalId, row[1]), row[2]);
                    identities[i] = id;
                    pending[i] = PortableCausalBoundary.CommitMaxima(id, incoming.AsSpan(0, parentCount));
                    incoming.AsSpan(0, parentCount).Clear();
                }
                var pins = writer.StoreClassifiedPublicBatch(pending);
                // No root becomes durable before all of its page locators.
                segments?.Flush();
                var table = new byte[checked(HeaderBytes + count * PinBytes)];
                "VBP0"u8.CopyTo(table);
                BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(4), sourcePin.Generation);
                Convert.FromHexString(sourcePin.Digest).CopyTo(table.AsSpan(12));
                for (int i = 0; i < count; ++i)
                {
                    var record = table.AsSpan(HeaderBytes + i * PinBytes, PinBytes);
                    BinaryPrimitives.WriteInt32LittleEndian(record, pins[i].Page.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(record[4..], pins[i].Slot);
                    Convert.FromHexString(pins[i].Page.Digest).CopyTo(record[8..]);
                }
                byte[] packed = EncodePackedRoots(table.AsSpan(0, HeaderBytes), pins);
                // The loose provider is synchronized by the head store.
                // Segments use their own barrier before head publication.
                Checkpoint = heads.Append(Checkpoint, first, (ulong)count,
                    JournalStorageBlock.FromPublic(packed.Length < table.Length ? packed : table));
                previous.Clear();
                for (int i = 0; i < count; ++i) previous.Add(first + (ulong)i, new(pending[i], identities[i]));
            }
            return Checkpoint;
        }
        catch { faulted = true; throw; }
    }

    public void Dispose() => heads.Dispose();
}
