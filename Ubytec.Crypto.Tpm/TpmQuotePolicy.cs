using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Portable;

namespace Ubytec.Crypto.Tpm;

/// <summary>Independent enrollment of an ECDSA P-256 attestation key and an
/// expected SHA-256 PCR selection/digest. This does not enroll or certify an AK.</summary>
public sealed class TpmQuotePolicy
{
    private readonly byte[] akSpki, signer, selection, pcrDigest;

    /// <summary>Validate and snapshot an independently enrolled attestation key and PCR policy.</summary>
    public TpmQuotePolicy(ReadOnlySpan<byte> attestationKeySpki, ReadOnlySpan<byte> qualifiedSigner,
        ReadOnlySpan<byte> pcrSelection, ReadOnlySpan<byte> expectedPcrDigest)
    {
        if (qualifiedSigner.Length != 34 || qualifiedSigner[0] != 0 || qualifiedSigner[1] != 0x0b ||
            pcrSelection.Length != 3 || (pcrSelection[0] | pcrSelection[1] | pcrSelection[2]) == 0 ||
            expectedPcrDigest.Length != 32 || attestationKeySpki.Length is < 1 or > 512)
            throw new InvalidDataException("Invalid TPM quote policy.");
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(attestationKeySpki, out int consumed);
        if (consumed != attestationKeySpki.Length ||
            key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
            throw new CryptographicException("TPM quote policy requires a P-256 AK.");
        akSpki = key.ExportSubjectPublicKeyInfo();
        signer = qualifiedSigner.ToArray();
        selection = pcrSelection.ToArray();
        pcrDigest = expectedPcrDigest.ToArray();
    }

    /// <summary>Verify exact TPMS_ATTEST bytes and TPMT_SIGNATURE, with no TPM2B
    /// outer framing. The expected challenge must be fresh and independently supplied.</summary>
    public void Verify(ReadOnlySpan<byte> attest, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> expectedChallenge)
    {
        if (expectedChallenge.Length != 32 || attest.Length is < 1 or > 1024 || signature.Length > 80)
            throw new InvalidDataException("Invalid TPM quote size or challenge.");
        var reader = new Reader(attest);
        if (reader.U32() != 0xff544347 || reader.U16() != 0x8018)
            throw new InvalidDataException("Expected TPM generated quote attestation.");
        if (!reader.Tpm2b().SequenceEqual(signer) ||
            !CryptographicOperations.FixedTimeEquals(reader.Tpm2b(), expectedChallenge))
            throw new CryptographicException("TPM quote signer or challenge mismatch.");
        _ = reader.Take(8 + 4 + 4); // clock, resetCount, restartCount
        if (reader.Take(1)[0] != 1)
            throw new CryptographicException("TPM quote clock is not marked safe.");
        _ = reader.Take(8); // firmwareVersion; no version policy in this profile
        if (reader.U32() != 1 || reader.U16() != 0x000b ||
            reader.Take(1)[0] != 3 || !reader.Take(3).SequenceEqual(selection))
            throw new CryptographicException("TPM quote PCR selection mismatch.");
        if (!CryptographicOperations.FixedTimeEquals(reader.Tpm2b(), pcrDigest))
            throw new CryptographicException("TPM quote PCR digest mismatch.");
        reader.End();

        var sig = new Reader(signature);
        if (sig.U16() != 0x0018 || sig.U16() != 0x000b)
            throw new InvalidDataException("Expected TPM ECDSA SHA-256 signature.");
        ReadOnlySpan<byte> r = sig.Tpm2b(), s = sig.Tpm2b();
        if (r.Length is < 1 or > 32 || s.Length is < 1 or > 32)
            throw new InvalidDataException("Invalid TPM ECDSA scalar length.");
        sig.End();
        Span<byte> p1363 = stackalloc byte[64];
        p1363.Clear();
        r.CopyTo(p1363[(32-r.Length)..32]);
        s.CopyTo(p1363[(64-s.Length)..]);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(akSpki, out _);
        if (!key.VerifyData(attest, p1363, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("TPM quote signature invalid.");
    }

    private ref struct Reader(ReadOnlySpan<byte> remaining)
    {
        private ReadOnlySpan<byte> rest = remaining;
        internal ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > rest.Length) throw new InvalidDataException("Truncated TPM quote.");
            var result = rest[..count];
            rest = rest[count..];
            return result;
        }
        internal ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        internal uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        internal ReadOnlySpan<byte> Tpm2b() => Take(U16());
        internal void End()
        {
            if (!rest.IsEmpty) throw new InvalidDataException("Trailing TPM quote bytes.");
        }
    }
}

/// <summary>Exact TPM quote attestation and signature bytes.</summary>
/// <param name="Attestation">TPMS_ATTEST bytes.</param>
/// <param name="Signature">TPMT_SIGNATURE bytes.</param>
public sealed record TpmQuoteEvidence(byte[] Attestation, byte[] Signature);

/// <summary>Single-use trusted policy-session transport. Binding must be unique,
/// tied to the actual authenticated TPM session and not a guest-provided claim.
/// Quote and decapsulation must be performed on the same enrolled platform;
/// the transport must enforce the measurement policy at command execution too.</summary>
public interface ITpmAttestedKemSession : IDisposable
{
    /// <summary>Export the unique binding of the authenticated policy session.</summary>
    byte[] ExportSessionBinding();
    /// <summary>Obtain quote evidence for the supplied fresh challenge.</summary>
    TpmQuoteEvidence Quote(ReadOnlyMemory<byte> challenge);
    /// <summary>Decapsulate using the same enrolled platform and authorized session.</summary>
    byte[] DecapsulatePinned(TpmKemEnrollment enrollment,
        ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext);
}

/// <summary>Trusted transport supporting attestation-bound KEM sessions.</summary>
public interface ITpmAttestedKemTransport : ITpmKemTransport
{
    /// <summary>Open a single-use session bound to the enrollment, authorization and ciphertext.</summary>
    ITpmAttestedKemSession BeginAttestedSession(TpmKemEnrollment enrollment,
        ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext);
}

/// <summary>Attested profile adapter. Independently provisioned quote policy and
/// trusted transport must establish AK-to-device/key enrollment and live session
/// enforcement. Quote verification alone is not a hardware driver or proof of TEE.</summary>
public sealed class TpmAttestedMlKem768Device : IConfidentialKemDecapsulator
{
    private readonly ITpmAttestedKemTransport transport;
    private readonly TpmKemEnrollment enrollment;
    private readonly TpmQuotePolicy policy;
    private readonly object gate = new();

    /// <summary>Bind the attested transport, enrolled key and independent quote policy.</summary>
    public TpmAttestedMlKem768Device(ITpmAttestedKemTransport transport,
        TpmKemEnrollment enrollment, TpmQuotePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(enrollment);
        ArgumentNullException.ThrowIfNull(policy);
        this.transport = transport;
        this.enrollment = enrollment;
        this.policy = policy;
        CheckHardware();
    }

    /// <summary>Require the attested profile and verify fresh session-bound evidence before returning a secret.</summary>
    public byte[] Decapsulate(ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (authorization.Role != ConfidentialRecipientRole.Device ||
            authorization.Profile != ConfidentialProtectionProfile.AttestedTpmDual ||
            authorization.Recipient.KeyId != enrollment.Recipient.KeyId ||
            ciphertext.Length != PortableConfidentialEnvelope.EncapsulationBytes)
            throw new CryptographicException("Invalid attested TPM request.");
        byte[] context = ParseDigest(authorization.ContextDigest), artifact = ParseDigest(authorization.EnvelopeDigest);
        byte[] input = ciphertext.ToArray();
        lock (gate)
        {
            CheckHardware();
            using var session = transport.BeginAttestedSession(enrollment, authorization, input.ToArray());
            byte[] binding = session.ExportSessionBinding().ToArray();
            if (binding.Length != 32 || binding.All(b => b == 0))
                throw new CryptographicException("Invalid TPM session binding.");
            byte[] nonce = RandomNumberGenerator.GetBytes(32);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("UBYTEC-UBCE-TPM-QUOTE-V0\0"u8);
            hash.AppendData(nonce);
            hash.AppendData(binding);
            hash.AppendData(context);
            hash.AppendData(artifact);
            hash.AppendData(enrollment.Recipient.ExportKeyId());
            hash.AppendData(enrollment.ExportName());
            hash.AppendData(enrollment.ExportQualifiedName());
            hash.AppendData(enrollment.ExportPolicy());
            hash.AppendData(SHA256.HashData(input));
            byte[] challenge = hash.GetHashAndReset();
            var evidence = session.Quote(challenge.ToArray());
            policy.Verify(evidence.Attestation.ToArray(), evidence.Signature.ToArray(), challenge);
            if (!CryptographicOperations.FixedTimeEquals(binding, session.ExportSessionBinding()))
                throw new CryptographicException("TPM session binding changed after quote.");
            byte[]? secret = session.DecapsulatePinned(enrollment, authorization, input.ToArray());
            if (secret is null || secret.Length != PortableConfidentialEnvelope.SecretBytes)
            {
                if (secret is not null) CryptographicOperations.ZeroMemory(secret);
                throw new CryptographicException("Invalid TPM shared secret response.");
            }
            return secret;
        }
    }

    private void CheckHardware()
    {
        var capabilities = transport.DiscoverCapabilities();
        if (capabilities is null || !capabilities.MlKem768 || !capabilities.Decapsulate || !capabilities.ProtectedResponse)
            throw new PlatformNotSupportedException("Required TPM KEM capabilities unavailable.");
        enrollment.RequireMatch(transport.ReadPublic());
    }

    private static byte[] ParseDigest(string digest)
    {
        if (digest is not { Length: 64 } || !digest.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            throw new CryptographicException("Invalid attestation request digest.");
        return Convert.FromHexString(digest);
    }
}
