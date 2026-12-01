using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Trusted journal protection boundary, not a guest capability or
/// a storage provider. A secret block contains only one admitted protection
/// domain. The public timeline remains independently accessible; its exact
/// authenticated digest is bound to the encrypted block. No plaintext,
/// presence mask, compressed length or private index is persisted here.</summary>
internal static class ConfidentialJournalProtection
{
    // Fixed-size plaintext envelope for one physical block. Actual payload
    // length is encrypted; unused bytes are canonical zero padding.
    internal const int LengthBytes = sizeof(uint);

    private static ConfidentialProtectionContext Bind(Guid journal, Guid protectionDomain,
        ulong first, ulong count, int width, int blockBytes, ReadOnlySpan<byte> publicOrderDigest,
        ConfidentialProtectionContext policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (journal == Guid.Empty || protectionDomain == Guid.Empty || first == 0 || count == 0 ||
            count - 1 > ulong.MaxValue - first || width is not (10 or 12 or 17 or 19 or 39) ||
            blockBytes <= LengthBytes || blockBytes > PortableConfidentialEnvelope.MaxPayloadBytes ||
            publicOrderDigest.Length != 32)
            throw new InvalidDataException("Invalid confidential journal block identity or extent.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-JOURNAL-SECRET-BLOCK-V0\0"u8);
        Span<byte> fields = stackalloc byte[56];
        journal.TryWriteBytes(fields[..16]);
        protectionDomain.TryWriteBytes(fields.Slice(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(fields.Slice(32, 8), first);
        BinaryPrimitives.WriteUInt64LittleEndian(fields.Slice(40, 8), count);
        BinaryPrimitives.WriteInt32LittleEndian(fields.Slice(48, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(fields.Slice(52, 4), blockBytes);
        hash.AppendData(fields);
        hash.AppendData(publicOrderDigest);
        hash.AppendData(policy.ExportDigest());
        return new(hash.GetHashAndReset(), policy.Profile, policy.Device, policy.Authority);
    }

    /// <summary>Seal already compacted private bytes before giving anything
    /// to a file/mapping provider. The caller owns and must erase its input.
    /// No implicit compression or weaker memory-policy fallback.</summary>
    internal static byte[] Seal(ReadOnlySpan<byte> privatePayload, Guid journal, Guid protectionDomain,
        ulong first, ulong count, int width, int blockBytes, ReadOnlySpan<byte> publicOrderDigest,
        ConfidentialProtectionContext policy, IConfidentialKemEncapsulator encapsulator,
        ConfidentialPlaintextMemory memory)
    {
        var context = Bind(journal, protectionDomain, first, count, width, blockBytes, publicOrderDigest, policy);
        if (privatePayload.IsEmpty || privatePayload.Length > blockBytes - LengthBytes)
            throw new InvalidDataException("Secret journal payload does not fit its admitted block.");
        using var staging = new ConfidentialPlaintextBuffer(blockBytes, memory);
        EncodePrivatePayloadV0(privatePayload, staging.Span);
        return PortableConfidentialProtection.Seal(staging.ReadOnlySpan, context, encapsulator);
    }

    // Reserved lossless codec boundary: canonical original bytes enter
    // here BEFORE encryption. V0 deliberately uses the identity codec.
    // A future codec must write only into bounded private scratch with
    // the same admitted memory policy, never a public block or mmap file.
    // Version/codec identity, original length and compressed length must
    // be authenticated inside a new encrypted frame. Do not reinterpret
    // V0 or silently fall back to another codec after an error.
    private static void EncodePrivatePayloadV0(ReadOnlySpan<byte> original, Span<byte> frame)
    {
        frame.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)original.Length);
        original.CopyTo(frame[LengthBytes..]);
    }

    // Inverse reserved boundary: called only after authenticated open
    // and V0 frame validation. A future decoder must reconstruct exact
    // original bytes in owned protected memory before semantic parsing.
    private static ReadOnlySpan<byte> DecodePrivatePayloadV0(ReadOnlySpan<byte> frame, int length) =>
        frame.Slice(LengthBytes, length);

    /// <summary>Trusted authorized read. The exact envelope pin and public
    /// order digest must come from authenticated custody, not the file
    /// being opened. Return an owned, bounded plaintext lease; never a
    /// persistent mapping or an unprotected byte-array export.</summary>
    internal static OpenedBlock Open(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> expectedEnvelopeDigest,
        Guid journal, Guid protectionDomain, ulong first, ulong count, int width, int blockBytes,
        ReadOnlySpan<byte> publicOrderDigest, ConfidentialProtectionContext policy,
        IConfidentialKemDecapsulator device, IConfidentialKemDecapsulator authority,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize,
        ConfidentialPlaintextMemory memory)
    {
        var context = Bind(journal, protectionDomain, first, count, width, blockBytes, publicOrderDigest, policy);
        var staging = PortableConfidentialProtection.OpenOwned(envelope, expectedEnvelopeDigest,
            context, device, authority, authorize, memory);
        try
        {
            var bytes = staging.ReadOnlySpan;
            if (bytes.Length != blockBytes)
                throw new CryptographicException("Secret journal block extent mismatch.");
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (length == 0 || length > (uint)(blockBytes - LengthBytes))
                throw new CryptographicException("Invalid secret journal payload length.");
            foreach (byte value in bytes[(LengthBytes + (int)length)..])
                if (value != 0)
                    throw new CryptographicException("Noncanonical secret journal padding.");
            return new OpenedBlock(staging, (int)length);
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    internal sealed class OpenedBlock(ConfidentialPlaintextBuffer owner, int length) : IDisposable
    {
        internal ReadOnlySpan<byte> Payload => DecodePrivatePayloadV0(owner.ReadOnlySpan, length);
        public void Dispose() => owner.Dispose();
    }
}
