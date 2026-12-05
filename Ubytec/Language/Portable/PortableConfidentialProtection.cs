using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

public enum ConfidentialRecipientRole { Device = 1, Authority = 2 }

/// <summary>Required policy, not a claim made by a provider. No implicit downgrade.</summary>
public enum ConfidentialProtectionProfile { SoftwareDual = 1, TpmDual = 2, AttestedTpmDual = 3 }

/// <summary>Exact raw ML-KEM-768 encapsulation key identity. The trusted host must
/// authenticate the public key and validate its encoding through the KEM provider.</summary>
public sealed class ConfidentialRecipient
{
    public const int PublicKeyBytes = 1184;
    private readonly byte[] publicKey;
    private readonly byte[] keyId;

    public ConfidentialRecipient(ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length != PublicKeyBytes)
            throw new InvalidDataException("Expected an ML-KEM-768 public key.");
        this.publicKey = publicKey.ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-UBCE-MLKEM768-KEY-V0\0"u8);
        hash.AppendData(this.publicKey);
        keyId = hash.GetHashAndReset();
    }

    public byte[] ExportPublicKey() => publicKey.ToArray();
    public byte[] ExportKeyId() => keyId.ToArray();
    public string KeyId => Convert.ToHexString(keyId);
}

/// <summary>Immutable ordered recipient policy and externally established entity
/// context. The policy digest is the context digest actually placed in UBCE.</summary>
public sealed class ConfidentialProtectionContext
{
    private readonly byte[] digest;

    public ConfidentialProtectionContext(ReadOnlySpan<byte> entityContextDigest,
        ConfidentialProtectionProfile profile, ConfidentialRecipient device, ConfidentialRecipient authority)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(authority);
        if (entityContextDigest.Length != 32 || device.KeyId == authority.KeyId ||
            profile is not (ConfidentialProtectionProfile.SoftwareDual or ConfidentialProtectionProfile.TpmDual or ConfidentialProtectionProfile.AttestedTpmDual))
            throw new InvalidDataException("Invalid confidential protection context.");
        Profile = profile;
        Device = device;
        Authority = authority;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-UBCE-POLICY-V0\0"u8);
        hash.AppendData(entityContextDigest);
        Span<byte> profileBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(profileBytes, (uint)profile);
        hash.AppendData(profileBytes);
        hash.AppendData(device.ExportKeyId());
        hash.AppendData(authority.ExportKeyId());
        digest = hash.GetHashAndReset();
    }

    public ConfidentialProtectionProfile Profile { get; }
    public ConfidentialRecipient Device { get; }
    public ConfidentialRecipient Authority { get; }
    public string Digest => Convert.ToHexString(digest);
    public byte[] ExportDigest() => digest.ToArray();
}

/// <summary>Provider returns fresh caller-owned buffers. SharedSecret is erased
/// by the facade on every exit. Ciphertext is public.</summary>
public sealed record ConfidentialEncapsulation(byte[] Ciphertext, byte[] SharedSecret);

/// <summary>Public-key operation only; sender need not hold decapsulation authority.</summary>
public interface IConfidentialKemEncapsulator
{
    ConfidentialEncapsulation Encapsulate(ConfidentialRecipient recipient);
}

/// <summary>Trusted-host authorization input, bound to an exact already pinned envelope.
/// The host must establish key ownership, required hardware/attestation and session rights.
/// A provider's self-description is not evidence.</summary>
public sealed record ConfidentialOpenAuthorization(ConfidentialRecipientRole Role,
    ConfidentialProtectionProfile Profile, ConfidentialRecipient Recipient,
    string ContextDigest, string EnvelopeDigest);

public interface IConfidentialKemDecapsulator
{
    /// <summary>Return a fresh owned 32-byte secret. The caller erases it.
    /// Authorization carries the exact requested role, key and artifact.</summary>
    byte[] Decapsulate(ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext);
}

/// <summary>Provider-oriented UBCE facade. No hardware provider, attestation verifier or
/// publisher trust implementation is supplied here. The low-level envelope is not admission.</summary>
public static class PortableConfidentialProtection
{
    public static byte[] Seal(ReadOnlySpan<byte> payload, ConfidentialProtectionContext context,
        IConfidentialKemEncapsulator encapsulator)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(encapsulator);
        if (payload.Length is < 1 or > PortableConfidentialEnvelope.MaxPayloadBytes)
            throw new InvalidDataException("Invalid confidential payload size.");
        ConfidentialEncapsulation? device = null, authority = null;
        try
        {
            device = encapsulator.Encapsulate(context.Device);
            ValidateEncapsulation(device);
            authority = encapsulator.Encapsulate(context.Authority);
            ValidateEncapsulation(authority);
            return PortableConfidentialEnvelope.Seal(payload, context.ExportDigest(),
                context.Device.ExportKeyId(), context.Authority.ExportKeyId(),
                device!.Ciphertext, authority!.Ciphertext, device.SharedSecret, authority.SharedSecret);
        }
        finally
        {
            if (device?.SharedSecret is { } first) CryptographicOperations.ZeroMemory(first);
            if (authority?.SharedSecret is { } second) CryptographicOperations.ZeroMemory(second);
        }
    }

    /// <summary>Requires an external exact envelope pin and trusted authorization of both
    /// provider operations before either decapsulation. No software fallback is attempted.
    /// The host is responsible for enforcing the selected policy, not this callback facade.</summary>
    public static byte[] Open(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> expectedEnvelopeDigest,
        ConfidentialProtectionContext context, IConfidentialKemDecapsulator device,
        IConfidentialKemDecapsulator authority,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize)
    {
        using var payload = OpenOwned(envelope, expectedEnvelopeDigest, context, device, authority,
            authorize, ConfidentialPlaintextMemory.Managed);
        return payload.DetachManaged();
    }

    internal static ConfidentialPlaintextBuffer OpenOwned(ReadOnlySpan<byte> envelope,
        ReadOnlySpan<byte> expectedEnvelopeDigest, ConfidentialProtectionContext context,
        IConfidentialKemDecapsulator device, IConfidentialKemDecapsulator authority,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize,
        ConfidentialPlaintextMemory memory)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(authorize);
        if (expectedEnvelopeDigest.Length != 32)
            throw new InvalidDataException("Expected independently authenticated envelope digest.");
        byte[] pin = expectedEnvelopeDigest.ToArray();
        string envelopeId = Convert.ToHexString(pin);
        var first = new ConfidentialOpenAuthorization(ConfidentialRecipientRole.Device,
            context.Profile, context.Device, context.Digest, envelopeId);
        var second = new ConfidentialOpenAuthorization(ConfidentialRecipientRole.Authority,
            context.Profile, context.Authority, context.Digest, envelopeId);

        return PortableConfidentialEnvelope.OpenOwned(envelope, pin, context.ExportDigest(),
            context.Device.ExportKeyId(), context.Authority.ExportKeyId(),
            (_, ciphertext) =>
            {
                // The primitive verifies the exact envelope and context before this callback.
                if (!authorize(first, device) || !authorize(second, authority))
                    throw new CryptographicException("Confidential provider authorization denied.");
                return device.Decapsulate(first, ciphertext);
            },
            (_, ciphertext) => authority.Decapsulate(second, ciphertext), memory);
    }

    private static void ValidateEncapsulation(ConfidentialEncapsulation? result)
    {
        if (result?.Ciphertext?.Length != PortableConfidentialEnvelope.EncapsulationBytes ||
            result.SharedSecret?.Length != PortableConfidentialEnvelope.SecretBytes)
            throw new CryptographicException("Invalid KEM provider output.");
    }
}
