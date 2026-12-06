using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>One contiguous range and its immutable storage reference.
/// Level zero is a sealed payload; higher levels are public routing nodes.
/// This host index does not classify, decode or authorize payloads.</summary>
internal sealed record JournalRangeReference(ulong First, ulong Last, int Level, JournalStorageReference Block);

/// <summary>Persistent append-only binary range forest. One peak per set
/// bit of the UInt64 leaf count; append merges equal-height adjacent peaks.
/// Only O(log n) new metadata blocks, no old block overwritten. The caller
/// must publish the returned root pin through authenticated custody.
/// Full history starts at ordinal one; pruning is a separate policy.</summary>
internal sealed class PersistentJournalDirectory
{
    private const int IdentityBytes = 24;
    private const int RootHeaderBytes = 36;
    private const int ReferenceBytes = 57;
    private const int NodeBytes = IdentityBytes + 2 * ReferenceBytes;
    private readonly IJournalBlockStore store;
    private readonly Guid journal;
    private readonly int width;

    private sealed record Root(ulong Leaves, JournalRangeReference[] Peaks);

    internal PersistentJournalDirectory(IJournalBlockStore store, Guid journal, int width)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (journal == Guid.Empty || width is not (10 or 12 or 17 or 19 or 39))
            throw new InvalidDataException("Invalid journal directory identity.");
        this.store = store; this.journal = journal; this.width = width;
    }

    internal JournalStorageReference Create() => WriteRoot(new(0, []));

    /// <summary>Persist payload and new routing nodes before returning the
    /// next immutable root. On failure the previous root remains readable;
    /// unreachable objects may remain. Does not publish a mutable head.</summary>
    internal JournalStorageReference Append(JournalStorageReference rootPin,
        ulong first, ulong count, JournalStorageBlock sealedBlock)
    {
        ArgumentNullException.ThrowIfNull(sealedBlock);
        Root root = ValidateAppend(rootPin, first, count);
        store.Put(sealedBlock);
        return AppendStored(root, first, count, sealedBlock.Reference);
    }

    internal JournalStorageReference AppendPublicParts(JournalStorageReference rootPin,
        ulong first, ulong count, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        Root root = ValidateAppend(rootPin, first, count);
        var reference = store.PutPublicParts(prefix, payload);
        if (reference.Kind != JournalStorageKind.Public ||
            reference.Length != (long)prefix.Length + payload.Length)
            throw new InvalidDataException("Borrowed public provider returned an invalid reference.");
        // Check the returned content identity without a concatenated copy.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(prefix);
        hash.AppendData(payload);
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(reference.Digest)))
            throw new CryptographicException("Borrowed public provider returned the wrong content identity.");
        return AppendStored(root, first, count, reference);
    }

    private Root ValidateAppend(JournalStorageReference rootPin, ulong first, ulong count)
    {
        Root root = ReadRoot(rootPin);
        ulong last = root.Peaks.Length == 0 ? 0 : root.Peaks[^1].Last;
        if (last == ulong.MaxValue || first != last + 1 || count == 0 ||
            count - 1 > ulong.MaxValue - first || root.Leaves == ulong.MaxValue)
            throw new InvalidDataException("Invalid journal append range.");
        return root;
    }

    private JournalStorageReference AppendStored(Root root, ulong first, ulong count, JournalStorageReference reference)
    {
        // Trusted producer must verify range and classification.
        var carry = new JournalRangeReference(first, first + (count - 1), 0, reference);
        var peaks = root.Peaks.ToList();
        while (peaks.Count != 0 && peaks[^1].Level == carry.Level)
        {
            var left = peaks[^1];
            peaks.RemoveAt(peaks.Count - 1);
            carry = WriteNode(left, carry);
        }
        peaks.Add(carry);
        return WriteRoot(new(root.Leaves + 1, peaks.ToArray()));
    }

    internal ulong LastOrdinal(JournalStorageReference rootPin)
    {
        var peaks = ReadRoot(rootPin).Peaks;
        return peaks.Length == 0 ? 0 : peaks[^1].Last;
    }

    internal JournalRangeReference? Find(JournalStorageReference rootPin, ulong ordinal)
    {
        if (ordinal == 0) return null;
        var peak = ReadRoot(rootPin).Peaks.FirstOrDefault(p => ordinal >= p.First && ordinal <= p.Last);
        if (peak is null) return null;
        while (peak.Level != 0)
        {
            var (left, right) = ReadNode(peak);
            peak = ordinal <= left.Last ? left : right;
        }
        return peak;
    }

    // Enumerate complete leaves only, in ordinal order. Traversal keeps
    // at most one path of the authenticated forest (64 levels), not a
    // collection proportional to the historical number of segments.
    // The visitor is observational: it must not delete or mutate storage.
    internal void VisitCompleteRanges(JournalStorageReference rootPin, ulong through,
        Action<JournalRangeReference> visit) => VisitCompleteRanges(rootPin, 0, through, visit);

    internal void VisitCompleteRanges(JournalStorageReference rootPin, ulong after, ulong through,
        Action<JournalRangeReference> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        var root = ReadRoot(rootPin);
        ulong last = root.Peaks.Length == 0 ? 0 : root.Peaks[^1].Last;
        if (after > through || through > last)
            throw new ArgumentOutOfRangeException(nameof(through));
        // A previously retired frontier must be a complete leaf boundary.
        // Find reads routing metadata only, never the leaf payload.
        if (after != 0 && Find(rootPin, after)?.Last != after)
            throw new InvalidDataException("Retirement floor splits a segment.");
        foreach (var peak in root.Peaks)
        {
            if (peak.First > through) break;
            Walk(peak);
        }

        void Walk(JournalRangeReference range)
        {
            if (range.Last <= after || range.First > through) return;
            if (range.Level == 0)
            {
                if (range.Last <= through) visit(range);
                return;
            }
            var (left, right) = ReadNode(range);
            Walk(left);
            Walk(right);
        }
    }

    // Visit all directory metadata and live leaves after the trusted
    // retention floor. Earlier leaf identities remain in routing nodes,
    // but their payloads need not exist. Metadata is never retired here.
    internal void VisitLiveReferences(JournalStorageReference rootPin, ulong after,
        Action<JournalStorageReference> metadata, Action<JournalRangeReference> leaf,
        Action<JournalRangeReference>? retiredLeaf = null,
        Func<JournalRangeReference, bool, bool>? alreadyComplete = null,
        Action<JournalRangeReference, bool>? complete = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(leaf);
        if ((alreadyComplete is null) != (complete is null))
            throw new ArgumentException("Incomplete journal traversal memo.");
        var root = ReadRoot(rootPin);
        ulong last = root.Peaks.Length == 0 ? 0 : root.Peaks[^1].Last;
        if (after > last || (after != 0 && Find(rootPin, after)?.Last != after))
            throw new InvalidDataException("Invalid live-reference floor.");
        metadata(rootPin);
        foreach (var peak in root.Peaks) Walk(peak);

        void Walk(JournalRangeReference range)
        {
            bool full = range.First > after;
            bool uniform = full || range.Last <= after;
            if (uniform && alreadyComplete?.Invoke(range, full) == true) return;
            if (range.Level == 0)
            {
                if (range.Last > after) leaf(range);
                else retiredLeaf?.Invoke(range);
            }
            else
            {
                var (left, right) = ReadNode(range);
                metadata(range.Block);
                Walk(left);
                Walk(right);
            }
            // Only completed uniform subtrees can be reused.
            if (uniform) complete?.Invoke(range, full);
        }
    }

    private JournalStorageBlock ReadVerified(JournalStorageReference reference)
    {
        var block = store.Read(reference);
        if (block.Reference.Kind != reference.Kind || block.Bytes.Length != reference.Length ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(block.Bytes),
                Convert.FromHexString(reference.Digest)))
            throw new CryptographicException("Journal directory object identity mismatch.");
        return block;
    }

    private void WriteIdentity(Span<byte> bytes, ReadOnlySpan<byte> magic)
    {
        magic.CopyTo(bytes);
        journal.TryWriteBytes(bytes.Slice(4, 16));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(20, 4), width);
    }

    private void RequireIdentity(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> magic)
    {
        if (bytes.Length < IdentityBytes || !bytes[..4].SequenceEqual(magic) ||
            new Guid(bytes.Slice(4, 16)) != journal ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(20, 4)) != width)
            throw new InvalidDataException("Journal directory identity mismatch.");
    }

    private static void ValidateRange(JournalRangeReference range)
    {
        if (range.First == 0 || range.Last < range.First || range.Level is < 0 or > 63 ||
            range.Last - range.First < (1UL << range.Level) - 1 ||
            (range.Level != 0 && (range.Block.Kind != JournalStorageKind.Public ||
                range.Block.Length != NodeBytes)))
            throw new InvalidDataException("Invalid journal range descriptor.");
    }

    private static void WriteReference(Span<byte> bytes, JournalRangeReference range)
    {
        ValidateRange(range);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, range.First);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], range.Last);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[16..], range.Level);
        bytes[20] = (byte)range.Block.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(bytes[21..], range.Block.Length);
        Convert.FromHexString(range.Block.Digest).CopyTo(bytes[25..]);
    }

    private static JournalRangeReference ReadReference(ReadOnlySpan<byte> bytes)
    {
        var range = new JournalRangeReference(BinaryPrimitives.ReadUInt64LittleEndian(bytes),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]),
            new((JournalStorageKind)bytes[20], BinaryPrimitives.ReadInt32LittleEndian(bytes[21..]),
                Convert.ToHexString(bytes.Slice(25, 32))));
        ValidateRange(range);
        return range;
    }

    private static void ValidateRoot(Root root)
    {
        if (root.Peaks.Length > 64) throw new InvalidDataException("Invalid journal root fanout.");
        int index = 0;
        ulong previous = 0;
        for (int level = 63; level >= 0; level--)
        {
            if ((root.Leaves & (1UL << level)) == 0) continue;
            if (index >= root.Peaks.Length) throw new InvalidDataException("Missing journal root peak.");
            var range = root.Peaks[index++];
            ValidateRange(range);
            if (range.Level != level || previous == ulong.MaxValue || range.First != previous + 1)
                throw new InvalidDataException("Noncanonical journal root ranges.");
            previous = range.Last;
        }
        if (index != root.Peaks.Length)
            throw new InvalidDataException("Extra journal root peak.");
    }

    private JournalStorageReference WriteRoot(Root root)
    {
        ValidateRoot(root);
        byte[] bytes = new byte[RootHeaderBytes + root.Peaks.Length * ReferenceBytes];
        WriteIdentity(bytes, "JRT0"u8);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), root.Leaves);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), root.Peaks.Length);
        for (int i = 0; i < root.Peaks.Length; i++)
            WriteReference(bytes.AsSpan(RootHeaderBytes + i * ReferenceBytes, ReferenceBytes), root.Peaks[i]);
        var block = JournalStorageBlock.FromPublic(bytes);
        store.Put(block);
        return block.Reference;
    }

    private Root ReadRoot(JournalStorageReference pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        if (pin.Kind != JournalStorageKind.Public || pin.Length < RootHeaderBytes ||
            pin.Length > RootHeaderBytes + 64 * ReferenceBytes)
            throw new InvalidDataException("Invalid journal root extent.");
        var block = ReadVerified(pin);
        var bytes = block.Bytes;
        RequireIdentity(bytes, "JRT0"u8);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]);
        if (count is < 0 or > 64 || bytes.Length != RootHeaderBytes + count * ReferenceBytes)
            throw new InvalidDataException("Invalid journal root framing.");
        var peaks = new JournalRangeReference[count];
        for (int i = 0; i < count; i++)
            peaks[i] = ReadReference(bytes.Slice(RootHeaderBytes + i * ReferenceBytes, ReferenceBytes));
        var root = new Root(BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]), peaks);
        ValidateRoot(root);
        return root;
    }

    private JournalRangeReference WriteNode(JournalRangeReference left, JournalRangeReference right)
    {
        ValidatePair(left, right);
        byte[] bytes = new byte[NodeBytes];
        WriteIdentity(bytes, "JND0"u8);
        WriteReference(bytes.AsSpan(IdentityBytes, ReferenceBytes), left);
        WriteReference(bytes.AsSpan(IdentityBytes + ReferenceBytes, ReferenceBytes), right);
        var block = JournalStorageBlock.FromPublic(bytes);
        store.Put(block);
        return new(left.First, right.Last, left.Level + 1, block.Reference);
    }

    private static void ValidatePair(JournalRangeReference left, JournalRangeReference right)
    {
        ValidateRange(left); ValidateRange(right);
        if (left.Level != right.Level || left.Level == 63 ||
            left.Last == ulong.MaxValue || right.First != left.Last + 1)
            throw new InvalidDataException("Invalid journal directory child pair.");
    }

    private (JournalRangeReference Left, JournalRangeReference Right) ReadNode(JournalRangeReference parent)
    {
        ValidateRange(parent);
        if (parent.Level == 0) throw new InvalidDataException("Expected journal directory node.");
        var block = ReadVerified(parent.Block);
        var bytes = block.Bytes;
        RequireIdentity(bytes, "JND0"u8);
        var left = ReadReference(bytes.Slice(IdentityBytes, ReferenceBytes));
        var right = ReadReference(bytes.Slice(IdentityBytes + ReferenceBytes, ReferenceBytes));
        ValidatePair(left, right);
        if (left.Level != parent.Level - 1 || left.First != parent.First || right.Last != parent.Last)
            throw new InvalidDataException("Journal directory parent mismatch.");
        return (left, right);
    }
}
