using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Fixed public record/lane capacity; private UVS0 bytes and
/// scratch never leave guarded memory. The trusted caller owns all
/// predecessor leases and admits authorization for the entire range.</summary>
internal static unsafe class ConfidentialVectorSegment
{
    private static ulong Address(void* ptr) => unchecked((ulong)(nuint)ptr);
    internal static int BlockBytes(int lanes, int records)
    {
        _ = ConfidentialVectorBlock.BlockBytes(lanes);
        // Full UVC1 record body: tag + mode + count + at most 20
        // bytes/lane; reserve maximum length-varint and segment header.
        long size = 40L + ConfidentialJournalProtection.LengthBytes +
            (long)records * (22L + 20L * lanes);
        if (records < 1 || size > PortableConfidentialEnvelope.MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(records));
        return (int)size;
    }

    private static byte[] Bind(Guid session, ReadOnlySpan<byte> order)
    {
        if (session == Guid.Empty || order.Length != 32)
            throw new InvalidDataException("Invalid protected segment binding.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-SECRET-VECTOR-SEGMENT-V0\0"u8);
        Span<byte> id = stackalloc byte[16];
        session.TryWriteBytes(id);
        hash.AppendData(id);
        hash.AppendData(order);
        return hash.GetHashAndReset();
    }

    internal static JournalStorageBlock Seal(NativeMediumJournalSession.InvokeEntry invoke,
        Guid session, Guid archive, Guid domain, ulong first,
        IReadOnlyList<ConfidentialVectorLanes> values, int lanes, int records,
        ReadOnlySpan<byte> sourceOrder, ConfidentialProtectionContext policy,
        IConfidentialKemEncapsulator encapsulator, ConfidentialPlaintextMemory memory)
    {
        if (session == archive || values.Count == 0 || values.Count > records ||
            first == 0 || (ulong)(values.Count - 1) > ulong.MaxValue - first ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidDataException("Invalid confidential segment admission.");
        int blockBytes = BlockBytes(lanes, records);
        using var staging = new ConfidentialPlaintextBuffer(blockBytes - ConfidentialJournalProtection.LengthBytes, memory);
        using var work = new ConfidentialPlaintextBuffer(ConfidentialVectorBlock.BlockBytes(lanes), memory);
        Span<byte> identity = stackalloc byte[16];
        session.TryWriteBytes(identity);
        int used;
        fixed (byte* id = identity)
        fixed (byte* bytes = staging.Span)
        fixed (byte* scratch = work.Span)
        {
            ulong length = (ulong)staging.Span.Length;
            ulong offset = invoke("TemporalTypedVectorSegmentHeaderWrite",
                [Address(id), first, (ulong)values.Count, Address(bytes), length]);
            if (offset < 22 || offset > 40 || offset > length)
                throw new InvalidDataException("Protected segment header failed.");
            ConfidentialVectorLanes? previous = null;
            foreach (var value in values)
            {
                if (value.Session != session || value.Capacity != lanes || value.Memory != memory)
                    throw new InvalidDataException("Mixed protected segment policy.");
                fixed (ulong* prior = previous is null ? ReadOnlySpan<ulong>.Empty : previous.Cells)
                fixed (ulong* current = value.Cells)
                {
                    ulong written = invoke("TemporalTypedVectorSegmentRecordWrite",
                        [Address(prior), previous is null ? 0 : (ulong)lanes * 2, (ulong)(previous?.Count ?? 0),
                         Address(current), (ulong)lanes * 2, (ulong)value.Count, Address(id),
                         Address(bytes + checked((int)offset)), length - offset, Address(scratch), (ulong)work.Span.Length]);
                    if (written == 0 || written > length - offset)
                        throw new InvalidDataException("Protected segment record failed.");
                    offset += written;
                }
                previous = value;
            }
            used = checked((int)offset);
        }
        staging.SealReadOnly();
        return JournalStorageBlock.SealSecret(staging.ReadOnlySpan[..used], archive, domain,
            first, (ulong)values.Count, MediumJournalVectorArchive.ArchiveWidth, blockBytes,
            Bind(session, sourceOrder), policy, encapsulator, memory);
    }

    internal static ConfidentialVectorLanes Open(NativeMediumJournalSession.InvokeEntry invoke,
        JournalStorageBlock block, JournalStorageReference expected, Guid session, Guid archive,
        Guid domain, ulong first, ulong count, ulong requested, int lanes, int records,
        ReadOnlySpan<byte> sourceOrder, ConfidentialMediumReplayAuthority access)
    {
        if (first == 0 || count == 0 || count > (ulong)records || count - 1 > ulong.MaxValue - first ||
            requested < first || requested - first >= count || domain != access.Domain ||
            session == archive || expected.Kind != JournalStorageKind.Confidential ||
            block.Reference.Kind != expected.Kind || block.Bytes.Length != expected.Length ||
            access.Memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidDataException("Invalid protected segment read.");
        // A differential record can expose the whole segment to the
        // trusted decoder. Check every ordinal before any decapsulation.
        for (ulong i = 0; i < count; i++)
            if (!access.AuthorizeOrdinal(first + i))
                throw new UnauthorizedAccessException("Protected segment range is not authorized.");
        int blockBytes = BlockBytes(lanes, records);
        var memory = access.Memory;
        using var opened = ConfidentialJournalProtection.Open(block.Bytes,
            Convert.FromHexString(expected.Digest), archive, domain, first, count,
            MediumJournalVectorArchive.ArchiveWidth, blockBytes, Bind(session, sourceOrder),
            access.Policy, access.Device, access.Authority, access.AuthorizeOpen, memory);
        using var a = new ConfidentialPlaintextBuffer(checked(lanes * 16), memory);
        using var b = new ConfidentialPlaintextBuffer(checked(lanes * 16), memory);
        using var work = new ConfidentialPlaintextBuffer(ConfidentialVectorBlock.BlockBytes(lanes), memory);
        var result = new ConfidentialVectorLanes(session, lanes, memory);
        try
        {
            Span<byte> identity = stackalloc byte[16];
            session.TryWriteBytes(identity);
            int found = 0;
            fixed (byte* id = identity)
            fixed (byte* bytes = opened.Payload)
            fixed (byte* scratch = work.Span)
            fixed (byte* firstBuffer = a.Span)
            fixed (byte* secondBuffer = b.Span)
            {
                ulong length = (ulong)opened.Payload.Length;
                ulong offset = invoke("TemporalTypedVectorSegmentHeaderRead", [Address(bytes), length, Address(id), first, count]);
                if (offset < 22 || offset > length)
                    throw new InvalidDataException("Invalid protected segment header.");
                byte* prior = firstBuffer;
                byte* candidate = secondBuffer;
                ulong priorCount = 0;
                for (ulong i = 0; i < count; i++)
                {
                    ulong end = invoke("TemporalTypedVectorSegmentRecordEnd", [Address(bytes), length, offset, i, count]);
                    if (end <= offset || end > length)
                        throw new InvalidDataException("Invalid protected segment boundary.");
                    ulong decoded = invoke("TemporalTypedVectorSegmentRecordRead",
                        [Address(bytes), length, offset, i, count, Address(id),
                         i == 0 ? 0 : Address(prior), i == 0 ? 0 : (ulong)lanes * 2, priorCount,
                         Address(candidate), (ulong)lanes * 2, Address(scratch), (ulong)work.Span.Length]);
                    if (decoded <= 1 || decoded - 1 > (ulong)lanes)
                        throw new InvalidDataException("Invalid protected segment record.");
                    priorCount = decoded - 1;
                    if (first + i == requested)
                    {
                        found = checked((int)priorCount);
                        new ReadOnlySpan<ulong>(candidate, found * 2).CopyTo(result.WritableCells);
                    }
                    byte* swap = prior;
                    prior = candidate;
                    candidate = swap;
                    offset = end;
                }
                if (offset != length || found == 0)
                    throw new InvalidDataException("Incomplete protected segment.");
            }
            result.Seal(found);
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
