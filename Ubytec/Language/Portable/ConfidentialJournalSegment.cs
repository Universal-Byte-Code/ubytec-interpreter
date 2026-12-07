using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Single-owner confidential staging, never file backed. Rotation
/// uses a fixed public row capacity calculated for maximum-width rows, not
/// secret sparsity. Explicit early flush is a host policy decision.
/// The trusted caller owns classification, the public timeline and all
/// source/destination row memory. This type is not a guest capability.</summary>
internal sealed class ConfidentialJournalSegment : IDisposable
{
    private readonly Guid journal, domain;
    private readonly int width, capacity, blockBytes;
    private readonly ulong first;
    private readonly ConfidentialPlaintextMemory memory;
    private readonly ConfidentialProtectionContext policy;
    private ConfidentialPlaintextBuffer? staging;
    private int count, used = JournalSegmentCodec.HeaderCells;
    private bool sealedSegment, disposed;
    private JournalStorageBlock? pending;
    private byte[]? orderPin;

    internal ConfidentialJournalSegment(Guid journal, Guid domain, int width, int capacity,
        ulong first, ConfidentialProtectionContext policy, ConfidentialPlaintextMemory memory)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (journal == Guid.Empty || domain == Guid.Empty || first == 0 ||
            !JournalSegmentCodec.ValidWidth(width) || capacity < 1 ||
            (ulong)(capacity - 1) > ulong.MaxValue - first)
            throw new InvalidDataException("Invalid confidential journal staging identity.");
        // Check before allocating, including the envelope's private length word.
        long cells = JournalSegmentCodec.HeaderCells + (long)capacity * (width + 1) + ((long)capacity + 15) / 16;
        long bytes = cells * 8 + ConfidentialJournalProtection.LengthBytes;
        if (bytes > PortableConfidentialEnvelope.MaxPayloadBytes)
            throw new InvalidDataException("Confidential journal segment extent exceeds envelope.");
        this.journal = journal; this.domain = domain; this.width = width;
        this.first = first; this.capacity = capacity; this.memory = memory; this.policy = policy;
        blockBytes = (int)bytes;
        staging = new ConfidentialPlaintextBuffer(blockBytes - ConfidentialJournalProtection.LengthBytes, memory);
        try { JournalSegmentCodec.Initialize(staging.Span, width, first); }
        catch { staging.Dispose(); throw; }
    }

    internal ulong First => first;
    internal int Count => count;
    internal int BlockBytes => blockBytes;

    internal bool TryAppend(ReadOnlySpan<ulong> privateRow)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedSegment) throw new InvalidOperationException("Confidential journal segment already sealed.");
        if (privateRow.Length != width || (ulong)count > ulong.MaxValue - first ||
            privateRow[4] != first + (ulong)count)
            throw new InvalidDataException("Invalid confidential journal row or ordinal.");
        if (count == capacity) return false;
        if (!JournalSegmentCodec.TryAppend(staging!.Span, width, first, ref count, ref used, privateRow))
            throw new InvalidOperationException("Admitted confidential segment capacity mismatch.");
        return true;
    }

    /// <summary>Seal once for this exact public-order pin. Ciphertext is
    /// retained for retries; successful sealing retires plaintext. A failed
    /// cryptographic operation leaves sealed private bytes available to retry
    /// but no further append is permitted. Never writes staging to disk.</summary>
    internal JournalStorageBlock Seal(ReadOnlySpan<byte> publicOrderDigest,
        IConfidentialKemEncapsulator encapsulator)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (publicOrderDigest.Length != 32 || count == 0)
            throw new InvalidDataException("Invalid confidential segment seal request.");
        if (orderPin is not null && !CryptographicOperations.FixedTimeEquals(orderPin, publicOrderDigest))
            throw new CryptographicException("Confidential segment order pin changed.");
        orderPin ??= publicOrderDigest.ToArray();
        if (pending is not null) return pending;
        JournalSegmentCodec.Seal(staging!.Span, count);
        sealedSegment = true;
        JournalSegmentCodec.Validate(staging.ReadOnlySpan, width, first, (ulong)count);
        pending = JournalStorageBlock.SealSecret(staging.ReadOnlySpan, journal, domain,
            first, (ulong)count, width, blockBytes, orderPin, policy, encapsulator, memory);
        var owner = staging;
        staging = null;
        try { owner.Dispose(); }
        catch { disposed = true; pending = null; throw; }
        return pending;
    }

    /// <summary>Trusted authorized replay. Validate entire decrypted layout
    /// before writing the caller's protected destination. No managed row
    /// copy or public JournalStorageBlock containing plaintext is created.</summary>
    internal static bool TryRead(JournalStorageBlock block, JournalStorageReference expected,
        Guid journal, Guid domain, int width, ulong first, ulong count, int blockBytes,
        ReadOnlySpan<byte> publicOrderDigest, ConfidentialProtectionContext policy,
        IConfidentialKemDecapsulator device, IConfidentialKemDecapsulator authority,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize,
        ConfidentialPlaintextMemory memory, ulong ordinal, Span<ulong> destination)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Kind != JournalStorageKind.Confidential ||
            block.Reference.Kind != expected.Kind || block.Bytes.Length != expected.Length ||
            destination.Length != width)
            throw new InvalidDataException("Invalid confidential journal read request.");
        using var opened = ConfidentialJournalProtection.Open(block.Bytes,
            Convert.FromHexString(expected.Digest), journal, domain, first, count, width, blockBytes,
            publicOrderDigest, policy, device, authority, authorize, memory);
        JournalSegmentCodec.Validate(opened.Payload, width, first, count);
        return JournalSegmentCodec.TryRead(opened.Payload, width, first, checked((int)count), ordinal, destination);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        staging?.Dispose();
        staging = null;
        pending = null;
    }
}
