using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Fixed public capacity, guarded private sparse lanes. Only the
/// trusted host may borrow cells; no PortableVectorClock/array export.
/// The lane count and contents are confidential host metadata, not
/// admitted public fields. The owner is single-threaded, non-reentrant.
/// </summary>
internal sealed class ConfidentialVectorLanes : IDisposable
{
    private readonly ConfidentialPlaintextBuffer owner;
    private bool sealedLanes, disposed;
    private int count;
    internal Guid Session { get; }
    internal int Capacity { get; }
    internal ConfidentialPlaintextMemory Memory { get; }

    internal ConfidentialVectorLanes(Guid session, int capacity, ConfidentialPlaintextMemory memory)
    {
        if (session == Guid.Empty || memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentException("Protected vector requires guarded custody.");
        _ = ConfidentialVectorBlock.BlockBytes(capacity);
        Session = session; Capacity = capacity; Memory = memory;
        owner = new ConfidentialPlaintextBuffer(checked(capacity * 16), memory);
    }

    internal Span<ulong> WritableCells
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (sealedLanes) throw new InvalidOperationException("Protected vector is sealed.");
            return MemoryMarshal.Cast<byte, ulong>(owner.Span);
        }
    }

    internal void Seal(int laneCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedLanes || laneCount < 1 || laneCount > Capacity)
            throw new InvalidDataException("Invalid protected vector extent.");
        var cells = WritableCells;
        for (int i = 0; i < laneCount; i++)
            if (cells[i * 2 + 1] == 0 || (i != 0 && cells[i * 2] <= cells[(i - 1) * 2]))
                throw new InvalidDataException("Invalid protected vector lanes.");
        cells[(laneCount * 2)..].Clear();
        owner.SealReadOnly();
        count = laneCount;
        sealedLanes = true;
    }

    internal int Count
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!sealedLanes) throw new InvalidOperationException("Protected vector is unsealed.");
            return count;
        }
    }

    internal ReadOnlySpan<ulong> Cells
    {
        get
        {
            _ = Count;
            return MemoryMarshal.Cast<byte, ulong>(owner.ReadOnlySpan);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        count = 0;
        owner.Dispose();
    }
}

/// <summary>One encrypted vector per admitted public ordinal. Physical
/// size is determined solely by the public topology capacity, not its
/// lane count, codec choice, or compression ratio. No public plaintext
/// digest, codec tag or vector-length metadata. This is a protection
/// primitive, not yet a persistent archive coordinator.
/// </summary>
internal static unsafe class ConfidentialVectorBlock
{
    private const int Width = MediumJournalVectorArchive.ArchiveWidth;
    private static ulong Address(void* ptr) => unchecked((ulong)(nuint)ptr);

    internal static int BlockBytes(int publicCapacity)
    {
        // UVC1's sparse fallback: 21-byte header, at most 10-byte
        // lane count, at most 20 bytes per lane; the adaptive selection
        // cannot be larger. Include encrypted actual-length field.
        long size = 31L + 20L * publicCapacity + ConfidentialJournalProtection.LengthBytes;
        if (publicCapacity < 1 || size > PortableConfidentialEnvelope.MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(publicCapacity));
        return (int)size;
    }

    private static byte[] BindOrder(Guid sourceSession, ReadOnlySpan<byte> admittedSourceOrderDigest)
    {
        if (sourceSession == Guid.Empty || admittedSourceOrderDigest.Length != 32)
            throw new InvalidDataException("Invalid confidential vector source binding.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-SECRET-VECTOR-SOURCE-V0\0"u8);
        Span<byte> id = stackalloc byte[16];
        sourceSession.TryWriteBytes(id);
        hash.AppendData(id);
        hash.AppendData(admittedSourceOrderDigest);
        return hash.GetHashAndReset();
    }

    internal static JournalStorageBlock Seal(NativeMediumJournalSession.InvokeEntry invoke,
        ConfidentialVectorLanes vector, Guid archive, Guid domain, ulong ordinal,
        ReadOnlySpan<byte> admittedSourceOrderDigest, ConfidentialProtectionContext policy,
        IConfidentialKemEncapsulator encapsulator)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        ArgumentNullException.ThrowIfNull(vector);
        if (archive == Guid.Empty || archive == vector.Session || domain == Guid.Empty || ordinal == 0)
            throw new InvalidDataException("Invalid confidential vector identity.");
        int blockBytes = BlockBytes(vector.Capacity);
        byte[] order = BindOrder(vector.Session, admittedSourceOrderDigest);
        using var encoded = new ConfidentialPlaintextBuffer(blockBytes - ConfidentialJournalProtection.LengthBytes, vector.Memory);
        Span<byte> session = stackalloc byte[16];
        vector.Session.TryWriteBytes(session);
        int length;
        fixed (ulong* lanes = vector.Cells)
        fixed (byte* id = session)
        fixed (byte* dest = encoded.Span)
        {
            ulong written = invoke("TemporalTypedVectorAdaptiveEncode",
                [Address(lanes), (ulong)vector.Capacity * 2, (ulong)vector.Count,
                 Address(id), Address(dest), (ulong)encoded.Span.Length]);
            if (written == 0 || written > (ulong)encoded.Span.Length)
                throw new InvalidDataException("Protected vector encoding failed.");
            length = checked((int)written);
        }
        encoded.SealReadOnly();
        // Width 19 separates vector blocks from existing event envelopes.
        // The existing dual-recipient facade encrypts length and padding.
        return JournalStorageBlock.SealSecret(encoded.ReadOnlySpan[..length], archive,
            domain, ordinal, 1, Width, blockBytes, order, policy, encapsulator, vector.Memory);
    }

    internal static ConfidentialVectorLanes Open(NativeMediumJournalSession.InvokeEntry invoke,
        JournalStorageBlock block, JournalStorageReference expected, Guid sourceSession,
        Guid archive, Guid domain, ulong ordinal, int publicCapacity,
        ReadOnlySpan<byte> admittedSourceOrderDigest, ConfidentialProtectionContext policy,
        IConfidentialKemDecapsulator device, IConfidentialKemDecapsulator authority,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize,
        ConfidentialPlaintextMemory memory)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(expected);
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked) ||
            archive == Guid.Empty || archive == sourceSession || domain == Guid.Empty || ordinal == 0 ||
            expected.Kind != JournalStorageKind.Confidential || block.Reference.Kind != expected.Kind ||
            block.Bytes.Length != expected.Length)
            throw new InvalidDataException("Invalid protected vector open request.");
        int blockBytes = BlockBytes(publicCapacity);
        byte[] order = BindOrder(sourceSession, admittedSourceOrderDigest);
        using var opened = ConfidentialJournalProtection.Open(block.Bytes,
            Convert.FromHexString(expected.Digest), archive, domain, ordinal, 1, Width,
            blockBytes, order, policy, device, authority, authorize, memory);
        var result = new ConfidentialVectorLanes(sourceSession, publicCapacity, memory);
        try
        {
            Span<byte> session = stackalloc byte[16];
            sourceSession.TryWriteBytes(session);
            ulong decoded;
            fixed (byte* bytes = opened.Payload)
            fixed (byte* id = session)
            fixed (ulong* output = result.WritableCells)
                decoded = invoke("TemporalTypedVectorAdaptiveDecode",
                    [Address(bytes), (ulong)opened.Payload.Length, Address(id),
                     Address(output), (ulong)publicCapacity * 2]);
            if (decoded <= 1 || decoded - 1 > (ulong)publicCapacity)
                throw new InvalidDataException("Protected vector decoding failed.");
            result.Seal(checked((int)(decoded - 1)));
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
