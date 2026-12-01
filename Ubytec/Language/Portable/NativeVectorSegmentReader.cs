namespace Ubytec.Language.Portable;

/// <summary>Trusted public UVS0 reader. The caller already authenticated
/// the complete immutable borrowed block. No result is returned until
/// every record and the final boundary have been validated by Ubytec.
/// Working arrays hold two sparse vectors and full-record scratch only.
/// </summary>
internal static unsafe class NativeVectorSegmentReader
{
    private static ulong Address(void* ptr) => unchecked((ulong)(nuint)ptr);

    internal static PortableVectorClock Read(NativeMediumJournalSession.InvokeEntry invoke,
        ReadOnlySpan<byte> payload, Guid session, ulong first, ulong count, ulong requested)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (session == Guid.Empty || first == 0 || count == 0 || count - 1 > ulong.MaxValue - first ||
            requested < first || requested - first >= count)
            throw new InvalidDataException("Invalid native vector segment range.");
        Span<byte> identity = stackalloc byte[16];
        session.TryWriteBytes(identity);
        ulong[] previous = [], candidate = [];
        byte[] work = [];
        ulong previousCount = 0;
        PortableVectorClock? result = null;
        fixed (byte* bytes = payload)
        fixed (byte* id = identity)
        {
            ulong address = Address(bytes), length = (ulong)payload.Length;
            ulong offset = invoke("TemporalTypedVectorSegmentHeaderRead", [address, length, Address(id), first, count]);
            if (offset < 22 || offset > length)
                throw new InvalidDataException("Invalid native vector segment header.");
            Span<ulong> args = stackalloc ulong[13];
            for (ulong i = 0; i < count; i++)
            {
                ulong end = invoke("TemporalTypedVectorSegmentRecordEnd", [address, length, offset, i, count]);
                ulong prefix = invoke("TemporalTypedVectorVarReadSize", [address, length, offset]);
                if (end <= offset || end > length || prefix == 0 || prefix >= end - offset)
                    throw new InvalidDataException("Invalid native vector record extent.");
                ulong body = end - offset - prefix;
                byte tag = payload[checked((int)(offset + prefix))];
                if (tag > 2 || (i == 0 && tag != 0))
                    throw new InvalidDataException("Invalid native vector record tag.");
                if (tag == 0)
                {
                    int needed = checked((int)body + 19);
                    if (work.Length < needed) work = new byte[needed];
                }
                fixed (ulong* prior = previous)
                fixed (byte* scratch = work)
                {
                    args[0] = address; args[1] = length; args[2] = offset;
                    args[3] = i; args[4] = count; args[5] = Address(id);
                    args[6] = i == 0 ? 0 : Address(prior);
                    args[7] = i == 0 ? 0 : (ulong)previous.Length;
                    args[8] = previousCount;
                    args[9] = 0; args[10] = 0;
                    args[11] = Address(scratch); args[12] = (ulong)work.Length;
                    ulong needed = invoke("TemporalTypedVectorSegmentRecordRead", args);
                    // Each full packed bit may represent at most one lane;
                    // a delta adds no more than one lane per encoded change.
                    // Bound even a bad native sizing response by the bytes.
                    if (needed == 0 || needed - 1 > previousCount + body * 8)
                        throw new InvalidDataException("Invalid native vector sizing.");
                    int cells = Math.Max(1, checked((int)(needed - 1) * 2));
                    if (candidate.Length < cells) candidate = new ulong[cells];
                    fixed (ulong* output = candidate)
                    {
                        args[9] = Address(output); args[10] = (ulong)candidate.Length;
                        if (invoke("TemporalTypedVectorSegmentRecordRead", args) != needed)
                            throw new InvalidDataException("Invalid canonical native vector record.");
                    }
                    previousCount = needed - 1;
                }
                if (first + i == requested)
                    result = PortableVectorClock.FromNativePublicCells(session, candidate.AsSpan(0, checked((int)previousCount * 2)));
                (previous, candidate) = (candidate, previous);
                offset = end;
            }
            if (offset != length || result is null)
                throw new InvalidDataException("Incomplete native vector segment.");
        }
        return result;
    }
}
