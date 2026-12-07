using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Trusted host adapter for the native public journal provider ABI.
/// The host must admit the run as public, retain exclusive custody of its
/// suspended continuation and bind the request to its journal and exact
/// predecessor. Never route a secret window through this adapter. A receipt
/// is evidence within that trusted session, not a transferable credential.
/// </summary>
internal static class NativePublicJournalProvider
{
    internal static (JournalHeadCheckpoint Checkpoint, long[] Receipt) Publish(
        FileJournalHeadStore heads, JournalHeadCheckpoint predecessor,
        ReadOnlySpan<byte> segment, ReadOnlySpan<long> request)
    {
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(predecessor);
        if (heads.RowWidth != 39 || request.Length != 12 || request[0] != 1 ||
            (request[3] != 14 && request[3] < 47) || request[3] > 2_097_152 ||
            segment.Length != request[3] * 8)
            throw new InvalidDataException("Invalid native public journal request extent.");

        ulong first = unchecked((ulong)request[1]), last = unchecked((ulong)request[2]);
        var current = heads.OpenCheckpoint(predecessor.Generation, predecessor.Digest);
        bool virtualRequest = request[3] == 14;
        if (first == 0 || last < first || last - first >= (virtualRequest ? 1_000_000UL : 128UL) ||
            current.LastOrdinal == ulong.MaxValue || first != current.LastOrdinal + 1)
            throw new InvalidDataException("Invalid native public journal request range.");

        // Snapshot the classified public input once; hash and persist the
        // same owned bytes, without re-encoding the native segment.
        var block = JournalStorageBlock.FromPublic(segment);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(block.Bytes, digest);
        for (int i = 0; i < 8; i++)
            if (request[4 + i] != BinaryPrimitives.ReadUInt32BigEndian(digest.Slice(i * 4, 4)))
                throw new CryptographicException("Native journal request digest mismatch.");

        ulong count = last - first + 1;
        var reader = new PublicJournalSegment.Reader(block, 39, first, count);
        if (reader.IsVirtual != virtualRequest)
            throw new InvalidDataException("Native journal request encoding mismatch.");
        // Structural validation proves every virtual ordinal/clock in
        // constant space and time; never materialize the region here.
        if (!reader.IsVirtual)
        {
            Span<ulong> row = stackalloc ulong[39];
            for (ulong i = 0; i < count; i++)
                if (!reader.TryRead(first + i, row) || row[4] != first + i || row[3] == 0)
                    throw new InvalidDataException("Invalid native public journal row.");
        }

        // The same predecessor is retained until native acknowledgement.
        // On an uncertain publication, recover exactly its one successor;
        // never append the pending range a second time.
        var successor = heads.ReadNext(current);
        if (successor is null)
            successor = heads.Append(current, first, count, block);
        var range = heads.FindRange(successor, first);
        if (successor.LastOrdinal != last || range is null ||
            range.First != first || range.Last != last ||
            range.Block.Kind != JournalStorageKind.Public ||
            range.Block.Length != block.Reference.Length ||
            !string.Equals(range.Block.Digest, block.Reference.Digest, StringComparison.Ordinal))
            throw new CryptographicException("Published successor differs from native journal request.");
        _ = heads.ReadBlock(range.Block);
        if (heads.ReadNext(successor) is not null)
            throw new InvalidOperationException("Native journal receipt is no longer at the publication frontier.");

        // No receipt until the selected store durability policy succeeds.
        // The caller must pass it only to the same suspended native session.
        long[] receipt = request.ToArray();
        receipt[0] = 2;
        return (successor, receipt);
    }
}
