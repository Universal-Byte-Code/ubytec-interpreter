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

    // The provider transfers one newly derived lease at a time. Its
    // pending resolver is a synchronous trusted borrow, never persisted.
    // Reconstruct older dependencies from the guarded encoded prefix
    // rather than retaining one guarded allocation per event.
    internal static JournalStorageBlock SealStreaming(NativeMediumJournalSession.InvokeEntry invoke,
        Guid session, Guid archive, Guid domain, ulong first, int count,
        Func<ulong, Func<ulong, ConfidentialVectorLanes>, ConfidentialVectorLanes> derive,
        int lanes, int records, ReadOnlySpan<byte> sourceOrder,
        ConfidentialProtectionContext policy, IConfidentialKemEncapsulator encapsulator,
        ConfidentialPlaintextMemory memory)
    {
        ArgumentNullException.ThrowIfNull(derive);
        if (session == archive || count <= 0 || count > records ||
            first == 0 || (ulong)(count - 1) > ulong.MaxValue - first ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidDataException("Invalid confidential segment admission.");
        int blockBytes = BlockBytes(lanes, records);
        using var staging = new ConfidentialPlaintextBuffer(blockBytes - ConfidentialJournalProtection.LengthBytes, memory);
        using var work = new ConfidentialPlaintextBuffer(ConfidentialVectorBlock.BlockBytes(lanes), memory);
        using var previous = new ConfidentialPlaintextBuffer(checked(lanes * 16), memory);
        Span<byte> identity = stackalloc byte[16];
        session.TryWriteBytes(identity);
        ulong offset, header;
        int writtenCount = 0, priorCount = 0;
        bool resolving = false;
        fixed (byte* id = identity)
        fixed (byte* bytes = staging.Span)
            header = offset = invoke("TemporalTypedVectorSegmentHeaderWrite",
                [Address(id), first, (ulong)count, Address(bytes), (ulong)staging.Span.Length]);
        if (offset < 22 || offset > 40 || offset > (ulong)staging.Span.Length)
            throw new InvalidDataException("Protected segment header failed.");

        ConfidentialVectorLanes ReadPending(ulong ordinal)
        {
            if (!resolving || ordinal < first || ordinal - first >= (ulong)writtenCount)
                throw new InvalidDataException("Protected dependency is not in the written prefix.");
            ulong index = ordinal - first;
            if (index != (ulong)writtenCount - 1)
                // The owned staging header declares the final count. Only
                // the already-written records form the admitted prefix;
                // use their exact count and extent, not the future header.
                return DecodeRecords(invoke, staging.ReadOnlySpan[..checked((int)offset)],
                    header, session, (ulong)writtenCount, index, lanes, memory, validateTail: false);
            var result = new ConfidentialVectorLanes(session, lanes, memory);
            try
            {
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(previous.ReadOnlySpan)
                    .CopyTo(result.WritableCells);
                result.Seal(priorCount);
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        for (int i = 0; i < count; i++)
        {
            ConfidentialVectorLanes value;
            resolving = true;
            try { value = derive(first + (ulong)i, ReadPending); }
            finally { resolving = false; }
            using (value)
            {
                if (value.Session != session || value.Capacity != lanes || value.Memory != memory)
                    throw new InvalidDataException("Mixed protected segment policy.");
                fixed (byte* id = identity)
                fixed (byte* bytes = staging.Span)
                fixed (byte* scratch = work.Span)
                fixed (byte* prior = previous.ReadOnlySpan)
                fixed (ulong* current = value.Cells)
                {
                    ulong length = (ulong)staging.Span.Length;
                    ulong written = invoke("TemporalTypedVectorSegmentRecordWrite",
                        [i == 0 ? 0 : Address(prior), i == 0 ? 0 : (ulong)lanes * 2, (ulong)priorCount,
                         Address(current), (ulong)lanes * 2, (ulong)value.Count, Address(id),
                         Address(bytes + checked((int)offset)), length - offset, Address(scratch), (ulong)work.Span.Length]);
                    if (written == 0 || written > length - offset)
                        throw new InvalidDataException("Protected segment record failed.");
                    offset += written;
                }
                value.Cells.CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(previous.Span));
                priorCount = value.Count;
                writtenCount++;
            }
        }
        staging.SealReadOnly();
        return JournalStorageBlock.SealSecret(staging.ReadOnlySpan[..checked((int)offset)], archive, domain,
            first, (ulong)count, MediumJournalVectorArchive.ArchiveWidth, blockBytes,
            Bind(session, sourceOrder), policy, encapsulator, memory);
    }

    internal static ConfidentialVectorLanes Open(NativeMediumJournalSession.InvokeEntry invoke,
        JournalStorageBlock block, JournalStorageReference expected, Guid session, Guid archive,
        Guid domain, ulong first, ulong count, ulong requested, int lanes, int records,
        ReadOnlySpan<byte> sourceOrder, ConfidentialMediumReplayAuthority access) =>
        OpenMany(invoke, block, expected, session, archive, domain, first, count,
            stackalloc ulong[] { requested }, lanes, records, sourceOrder, access)[0];

    // One authenticated open and canonical scan for distinct requested
    // ordinals of the same range. The five-slot causal ABI bounds the
    // number of returned leases, not the length of journal history.
    internal static ConfidentialVectorLanes[] OpenMany(NativeMediumJournalSession.InvokeEntry invoke,
        JournalStorageBlock block, JournalStorageReference expected, Guid session, Guid archive,
        Guid domain, ulong first, ulong count, ReadOnlySpan<ulong> requested, int lanes, int records,
        ReadOnlySpan<byte> sourceOrder, ConfidentialMediumReplayAuthority access)
    {
        if (first == 0 || count == 0 || count > (ulong)records || count - 1 > ulong.MaxValue - first ||
            requested.Length is < 1 or > 5 || domain != access.Domain ||
            session == archive || expected.Kind != JournalStorageKind.Confidential ||
            block.Reference.Kind != expected.Kind || block.Bytes.Length != expected.Length ||
            access.Memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidDataException("Invalid protected segment read.");
        Span<ulong> indices = stackalloc ulong[requested.Length];
        for (int i = 0; i < requested.Length; i++)
        {
            if (requested[i] < first || requested[i] - first >= count)
                throw new InvalidDataException("Requested vector is outside its protected segment.");
            indices[i] = requested[i] - first;
            if (indices[..i].Contains(indices[i]))
                throw new InvalidDataException("Duplicate protected vector request.");
        }
        // A differential record can expose the whole segment to the
        // trusted decoder. Check every ordinal before any decapsulation.
        for (ulong i = 0; i < count; i++)
            if (!access.AuthorizeOrdinal(first + i))
                throw new UnauthorizedAccessException("Protected segment range is not authorized.");
        int blockBytes = BlockBytes(lanes, records);
        var memory = access.Memory;
        ConfidentialVectorLanes[]? result = null;
        try
        {
            using (var opened = ConfidentialJournalProtection.Open(block.Bytes,
                Convert.FromHexString(expected.Digest), archive, domain, first, count,
                MediumJournalVectorArchive.ArchiveWidth, blockBytes, Bind(session, sourceOrder),
                access.Policy, access.Device, access.Authority, access.AuthorizeOpen, memory))
            {
                Span<byte> identity = stackalloc byte[16];
                session.TryWriteBytes(identity);
                ulong offset;
                fixed (byte* id = identity)
                fixed (byte* bytes = opened.Payload)
                    offset = invoke("TemporalTypedVectorSegmentHeaderRead",
                        [Address(bytes), (ulong)opened.Payload.Length, Address(id), first, count]);
                if (offset < 22 || offset > (ulong)opened.Payload.Length)
                    throw new InvalidDataException("Invalid protected segment header.");
                result = DecodeMany(invoke, opened.Payload, offset, session, count, indices, lanes, memory);
            }
            return result!;
        }
        catch (Exception failure)
        {
            RetireAfterFailure(result, failure);
            throw;
        }
    }

    private static void RetireAfterFailure(ConfidentialVectorLanes[]? values, Exception failure)
    {
        if (values is null) return;
        List<Exception>? failures = null;
        foreach (var value in values)
        {
            try { value?.Dispose(); }
            catch (Exception ex) { (failures ??= new() { failure }).Add(ex); }
        }
        if (failures is not null) throw new AggregateException("Protected vector retirement failed.", failures);
    }

    private static ConfidentialVectorLanes DecodeRecords(NativeMediumJournalSession.InvokeEntry invoke,
        ReadOnlySpan<byte> payload, ulong offset, Guid session, ulong count, ulong requestedIndex,
        int lanes, ConfidentialPlaintextMemory memory, bool validateTail = true) =>
        DecodeMany(invoke, payload, offset, session, count, stackalloc ulong[] { requestedIndex },
            lanes, memory, validateTail)[0];

    private static ConfidentialVectorLanes[] DecodeMany(NativeMediumJournalSession.InvokeEntry invoke,
        ReadOnlySpan<byte> payload, ulong offset, Guid session, ulong count, ReadOnlySpan<ulong> requested,
        int lanes, ConfidentialPlaintextMemory memory, bool validateTail = true)
    {
        // Only the private writer may bypass the already-validated suffix.
        // Authenticated persisted input always receives full canonical validation.
        if (count == 0 || requested.Length is < 1 or > 5 || offset < 22 || offset > (ulong)payload.Length)
            throw new InvalidDataException("Invalid protected record extent.");
        ulong lastRequested = 0;
        for (int i = 0; i < requested.Length; i++)
        {
            if (requested[i] >= count || requested[..i].Contains(requested[i]))
                throw new InvalidDataException("Invalid protected record request.");
            lastRequested = Math.Max(lastRequested, requested[i]);
        }
        var result = new ConfidentialVectorLanes[requested.Length];
        try
        {
            using var a = new ConfidentialPlaintextBuffer(checked(lanes * 16), memory);
            using var b = new ConfidentialPlaintextBuffer(checked(lanes * 16), memory);
            using var work = new ConfidentialPlaintextBuffer(ConfidentialVectorBlock.BlockBytes(lanes), memory);
            Span<byte> identity = stackalloc byte[16];
            session.TryWriteBytes(identity);
            int found = 0;
            fixed (byte* id = identity)
            fixed (byte* bytes = payload)
            fixed (byte* scratch = work.Span)
            fixed (byte* firstBuffer = a.Span)
            fixed (byte* secondBuffer = b.Span)
            {
                ulong length = (ulong)payload.Length;
                byte* prior = firstBuffer;
                byte* candidate = secondBuffer;
                ulong priorCount = 0;
                ulong limit = validateTail ? count : lastRequested + 1;
                for (ulong i = 0; i < limit; i++)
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
                    for (int j = 0; j < requested.Length; j++)
                    {
                        if (i != requested[j]) continue;
                        var value = new ConfidentialVectorLanes(session, lanes, memory);
                        result[j] = value;
                        int laneCount = checked((int)priorCount);
                        new ReadOnlySpan<ulong>(candidate, laneCount * 2).CopyTo(value.WritableCells);
                        value.Seal(laneCount);
                        found++;
                    }
                    byte* swap = prior;
                    prior = candidate;
                    candidate = swap;
                    offset = end;
                }
                if ((limit == count && offset != length) || found != requested.Length)
                    throw new InvalidDataException("Incomplete protected segment.");
            }
            return result;
        }
        catch (Exception failure)
        {
            RetireAfterFailure(result, failure);
            throw;
        }
    }
}
