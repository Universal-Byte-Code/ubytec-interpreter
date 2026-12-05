using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Experimental UBCE v0 encrypted object envelope. Not executable admission,
/// publisher authentication, a KEM implementation, or a TPM provider.</summary>
public static class PortableConfidentialEnvelope
{
    /// <summary>Digest length in bytes.</summary>
    public const int DigestBytes = 32;
    /// <summary>Shared secret length in bytes.</summary>
    public const int SecretBytes = 32;
    /// <summary>ML-KEM-768 encapsulation ciphertext length in bytes.</summary>
    public const int EncapsulationBytes = 1088; // ML-KEM-768
    /// <summary>Maximum accepted protected payload size in bytes.</summary>
    public const int MaxPayloadBytes = 16 * 1024 * 1024;
    /// <summary>Fixed envelope header length in bytes.</summary>
    public const int HeaderBytes = 4 + 4 + 4 + 32 + 32 + 32 + 2 * EncapsulationBytes + 12 + 12 + 4;
    private const int ContextOffset = 12;
    private const int DeviceIdOffset = ContextOffset + DigestBytes;
    private const int AuthorityIdOffset = DeviceIdOffset + DigestBytes;
    private const int DeviceCipherOffset = AuthorityIdOffset + DigestBytes;
    private const int AuthorityCipherOffset = DeviceCipherOffset + EncapsulationBytes;
    private const int WrapNonceOffset = AuthorityCipherOffset + EncapsulationBytes;
    private const int ContentNonceOffset = WrapNonceOffset + 12;
    private const int LengthOffset = ContentNonceOffset + 12;
    private const int TagBytes = 16;
    private const int WrappedKeyBytes = SecretBytes + TagBytes;
    private const uint Suite = 1; // dual ML-KEM-768 / HKDF-SHA256 / AES-256-GCM

    /// <summary>Both independently supplied KEM contributions must be present.
    /// The context digest pins a canonical clear entity interface, identity and policy,
    /// defined by the caller. This primitive neither verifies those bytes nor creates KEM secrets.
    /// The caller owns the supplied secrets and must erase them after use.</summary>
    public static byte[] Seal(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> contextDigest,
        ReadOnlySpan<byte> deviceKeyId, ReadOnlySpan<byte> authorityKeyId,
        ReadOnlySpan<byte> deviceEncapsulation, ReadOnlySpan<byte> authorityEncapsulation,
        ReadOnlySpan<byte> deviceSecret, ReadOnlySpan<byte> authoritySecret)
    {
        ValidateIdentity(contextDigest, deviceKeyId, authorityKeyId);
        ValidateSecrets(deviceSecret, authoritySecret);
        if (payload.Length is < 1 or > MaxPayloadBytes ||
            deviceEncapsulation.Length != EncapsulationBytes ||
            authorityEncapsulation.Length != EncapsulationBytes ||
            deviceEncapsulation.SequenceEqual(authorityEncapsulation))
            throw new InvalidDataException("Invalid confidential envelope input.");

        // Every UBCE producer (protected functions, data, directory,
        // code objects, journals) crosses this private codec boundary.
        // V0 borrows the exact original bytes and does not change length.
        payload = PortableArtifactCompression.EncodeProtectedV0(payload);

        byte[] envelope = new byte[checked(HeaderBytes + WrappedKeyBytes + payload.Length + TagBytes)];
        Span<byte> header = envelope.AsSpan(0, HeaderBytes);
        "UBCE"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], Suite);
        contextDigest.CopyTo(header[ContextOffset..]);
        deviceKeyId.CopyTo(header[DeviceIdOffset..]);
        authorityKeyId.CopyTo(header[AuthorityIdOffset..]);
        deviceEncapsulation.CopyTo(header[DeviceCipherOffset..]);
        authorityEncapsulation.CopyTo(header[AuthorityCipherOffset..]);
        RandomNumberGenerator.Fill(header.Slice(WrapNonceOffset, 12));
        RandomNumberGenerator.Fill(header.Slice(ContentNonceOffset, 12));
        BinaryPrimitives.WriteUInt32LittleEndian(header[LengthOffset..], (uint)payload.Length);

        Span<byte> key = stackalloc byte[SecretBytes];
        Span<byte> wrap = stackalloc byte[SecretBytes];
        try
        {
            RandomNumberGenerator.Fill(key);
            DeriveWrapKey(header, deviceSecret, authoritySecret, wrap);
            using var wrapper = new AesGcm(wrap, TagBytes);
            wrapper.Encrypt(header.Slice(WrapNonceOffset, 12), key,
                envelope.AsSpan(HeaderBytes, SecretBytes), envelope.AsSpan(HeaderBytes + SecretBytes, TagBytes), header);
            using var cipher = new AesGcm(key, TagBytes);
            cipher.Encrypt(header.Slice(ContentNonceOffset, 12), payload,
                envelope.AsSpan(HeaderBytes + WrappedKeyBytes, payload.Length), envelope.AsSpan(envelope.Length - TagBytes), header);
            return envelope;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(wrap);
        }
    }

    /// <summary>Open an independently authenticated exact artifact. Each callback receives the
    /// expected recipient key ID and encapsulation and returns a new owned 32-byte shared secret.
    /// The envelope clears returned buffers. A callback is not evidence of hardware or key policy.
    /// The returned plaintext remains caller-owned and must be erased after protected processing.</summary>
    public static byte[] Open(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> expectedEnvelopeDigest,
        ReadOnlySpan<byte> expectedContextDigest, ReadOnlySpan<byte> expectedDeviceKeyId,
        ReadOnlySpan<byte> expectedAuthorityKeyId,
        Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, byte[]> decapsulateDevice,
        Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, byte[]> decapsulateAuthority)
    {
        using var payload = OpenOwned(envelope, expectedEnvelopeDigest, expectedContextDigest,
            expectedDeviceKeyId, expectedAuthorityKeyId, decapsulateDevice, decapsulateAuthority,
            ConfidentialPlaintextMemory.Managed);
        return payload.DetachManaged();
    }

    internal static ConfidentialPlaintextBuffer OpenOwned(ReadOnlySpan<byte> envelope,
        ReadOnlySpan<byte> expectedEnvelopeDigest, ReadOnlySpan<byte> expectedContextDigest,
        ReadOnlySpan<byte> expectedDeviceKeyId, ReadOnlySpan<byte> expectedAuthorityKeyId,
        Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, byte[]> decapsulateDevice,
        Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, byte[]> decapsulateAuthority,
        ConfidentialPlaintextMemory memory)
    {
        ArgumentNullException.ThrowIfNull(decapsulateDevice);
        ArgumentNullException.ThrowIfNull(decapsulateAuthority);
        ValidateIdentity(expectedContextDigest, expectedDeviceKeyId, expectedAuthorityKeyId);
        if (expectedEnvelopeDigest.Length != DigestBytes ||
            envelope.Length < HeaderBytes + WrappedKeyBytes + 1 + TagBytes ||
            envelope.Length > HeaderBytes + WrappedKeyBytes + MaxPayloadBytes + TagBytes)
            throw new InvalidDataException("Invalid confidential envelope size or digest.");

        byte[] image = envelope.ToArray();
        ReadOnlySpan<byte> header = image.AsSpan(0, HeaderBytes);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(image), expectedEnvelopeDigest))
            throw new CryptographicException("Confidential envelope identity mismatch.");
        if (!header[..4].SequenceEqual("UBCE"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != Suite)
            throw new InvalidDataException("Unsupported confidential envelope version or suite.");
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header[LengthOffset..]);
        if (length is 0 or > MaxPayloadBytes ||
            image.Length != HeaderBytes + WrappedKeyBytes + (long)length + TagBytes ||
            !header.Slice(ContextOffset, DigestBytes).SequenceEqual(expectedContextDigest) ||
            !header.Slice(DeviceIdOffset, DigestBytes).SequenceEqual(expectedDeviceKeyId) ||
            !header.Slice(AuthorityIdOffset, DigestBytes).SequenceEqual(expectedAuthorityKeyId) ||
            header.Slice(DeviceCipherOffset, EncapsulationBytes).SequenceEqual(header.Slice(AuthorityCipherOffset, EncapsulationBytes)))
            throw new InvalidDataException("Invalid confidential envelope context or framing.");

        Span<byte> key = stackalloc byte[SecretBytes];
        Span<byte> wrap = stackalloc byte[SecretBytes];
        byte[]? device = null, authority = null;
        ConfidentialPlaintextBuffer? plaintext = null;
        try
        {
            // Establish the requested memory policy before requesting any key.
            plaintext = new ConfidentialPlaintextBuffer((int)length, memory);
            // Copy callback arguments so a provider cannot mutate the pinned transcript.
            device = decapsulateDevice(image.AsSpan(DeviceIdOffset, DigestBytes).ToArray(),
                image.AsSpan(DeviceCipherOffset, EncapsulationBytes).ToArray());
            if (device is null || device.Length != SecretBytes)
                throw new CryptographicException("Invalid device contribution.");
            authority = decapsulateAuthority(image.AsSpan(AuthorityIdOffset, DigestBytes).ToArray(),
                image.AsSpan(AuthorityCipherOffset, EncapsulationBytes).ToArray());
            if (authority is null || authority.Length != SecretBytes)
                throw new CryptographicException("Invalid authority contribution.");
            ValidateSecrets(device, authority);
            DeriveWrapKey(header, device, authority, wrap);
            using var wrapper = new AesGcm(wrap, TagBytes);
            wrapper.Decrypt(header.Slice(WrapNonceOffset, 12), image.AsSpan(HeaderBytes, SecretBytes),
                image.AsSpan(HeaderBytes + SecretBytes, TagBytes), key, header);
            using var cipher = new AesGcm(key, TagBytes);
            cipher.Decrypt(header.Slice(ContentNonceOffset, 12),
                image.AsSpan(HeaderBytes + WrappedKeyBytes, (int)length),
                image.AsSpan(image.Length - TagBytes), plaintext.Span, header);
            ConfidentialPlaintextBuffer result = PortableArtifactCompression.DecodeProtectedV0(plaintext);
            plaintext = null;
            return result;
        }
        finally
        {
            if (device is not null) CryptographicOperations.ZeroMemory(device);
            if (authority is not null) CryptographicOperations.ZeroMemory(authority);
            plaintext?.Dispose();
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(wrap);
        }
    }

    private static void ValidateIdentity(ReadOnlySpan<byte> context, ReadOnlySpan<byte> deviceId, ReadOnlySpan<byte> authorityId)
    {
        if (context.Length != DigestBytes || deviceId.Length != DigestBytes || authorityId.Length != DigestBytes ||
            deviceId.SequenceEqual(authorityId))
            throw new InvalidDataException("Expected distinct recipient identities and a context digest.");
    }

    private static void ValidateSecrets(ReadOnlySpan<byte> device, ReadOnlySpan<byte> authority)
    {
        if (device.Length != SecretBytes || authority.Length != SecretBytes ||
            CryptographicOperations.FixedTimeEquals(device, authority))
            throw new CryptographicException("Expected two distinct KEM contributions.");
    }

    private static void DeriveWrapKey(ReadOnlySpan<byte> header, ReadOnlySpan<byte> device,
        ReadOnlySpan<byte> authority, Span<byte> output)
    {
        Span<byte> ikm = stackalloc byte[2 * SecretBytes];
        try
        {
            device.CopyTo(ikm);
            authority.CopyTo(ikm[SecretBytes..]);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, output,
                SHA256.HashData(header), "UBYTEC-UBCE-DUAL-WRAP-V0"u8);
        }
        finally { CryptographicOperations.ZeroMemory(ikm); }
    }
}
