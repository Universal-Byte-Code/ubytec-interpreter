using System.Security.Cryptography;
using Ubytec.Language.Portable;

namespace Ubytec.Crypto.Tpm;

/// <summary>Capabilities established by an independently trusted TPM transport,
/// not by an untrusted guest. Both algorithm/parameter-set and command are required.</summary>
public sealed record TpmKemCapabilities(bool MlKem768, bool Decapsulate, bool ProtectedResponse);

/// <summary>Snapshot of a provisioned TPM key. Attributes must be derived from
/// authenticated TPM public-area data by the transport, not supplied by a guest.</summary>
public sealed record TpmKemPublicArea(
    byte[] PublicKey, byte[] Name, byte[] QualifiedName, byte[] AuthorizationPolicy,
    bool FixedTpm, bool FixedParent, bool SensitiveDataOrigin,
    bool AllowsDecapsulation, bool PolicyOnly);

/// <summary>Independent enrollment pins the recipient and TPM object, its parent
/// hierarchy and authorization policy. These pins must be authenticated out of band.
/// A TPM handle is deliberately not a key identity.</summary>
public sealed class TpmKemEnrollment
{
    private readonly byte[] name, qualifiedName, policy;

    /// <summary>Validate and snapshot the recipient, TPM object identity and authorization policy.</summary>
    public TpmKemEnrollment(ConfidentialRecipient recipient, ReadOnlySpan<byte> name,
        ReadOnlySpan<byte> qualifiedName, ReadOnlySpan<byte> policy)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        if (!ValidSha256Name(name) || !ValidSha256Name(qualifiedName) ||
            policy.Length != 32 || policy.SequenceEqual(new byte[32]))
            throw new InvalidDataException("Expected SHA-256 TPM Name, Qualified Name and nonzero policy digest.");
        Recipient = recipient;
        this.name = name.ToArray();
        this.qualifiedName = qualifiedName.ToArray();
        this.policy = policy.ToArray();
    }

    /// <summary>Enrolled recipient identity.</summary>
    public ConfidentialRecipient Recipient { get; }
    /// <summary>Return a copy of the enrolled TPM Name.</summary>
    public byte[] ExportName() => name.ToArray();
    /// <summary>Return a copy of the enrolled TPM Qualified Name.</summary>
    public byte[] ExportQualifiedName() => qualifiedName.ToArray();
    /// <summary>Return a copy of the authorization policy digest.</summary>
    public byte[] ExportPolicy() => policy.ToArray();

    private static bool ValidSha256Name(ReadOnlySpan<byte> value) =>
        value.Length == 34 && value[0] == 0 && value[1] == 0x0b;

    internal void RequireMatch(TpmKemPublicArea area)
    {
        ArgumentNullException.ThrowIfNull(area);
        if (area.PublicKey is null || area.Name is null || area.QualifiedName is null ||
            area.AuthorizationPolicy is null ||
            !area.PublicKey.AsSpan().SequenceEqual(Recipient.ExportPublicKey()) ||
            !area.Name.AsSpan().SequenceEqual(name) ||
            !area.QualifiedName.AsSpan().SequenceEqual(qualifiedName) ||
            !area.AuthorizationPolicy.AsSpan().SequenceEqual(policy) ||
            !area.FixedTpm || !area.FixedParent || !area.SensitiveDataOrigin ||
            !area.AllowsDecapsulation || !area.PolicyOnly)
            throw new CryptographicException("TPM public area does not satisfy enrolled key policy.");
    }
}

/// <summary>Optional platform-specific TPM transport. Implementations must use an
/// authenticated trusted TPM channel, discover actual capabilities, validate public
/// area and Name encoding, and enforce an authorized policy session. No software
/// simulation or fallback may implement a production hardware profile.</summary>
public interface ITpmKemTransport
{
    /// <summary>Discover capabilities through the trusted hardware transport.</summary>
    TpmKemCapabilities DiscoverCapabilities();
    /// <summary>Read authenticated public-area data for the provisioned key.</summary>
    TpmKemPublicArea ReadPublic();

    /// <summary>Atomically select/check the enrolled object identity and execute
    /// TPM decapsulation within an authorized, response-protected session.
    /// A prior ReadPublic is not sufficient to prevent handle substitution.
    /// The transport verifies command/session authorization and response integrity.
    /// It must reject mismatched identity, policy or session, and return a fresh
    /// owned 32-byte buffer only on success. The caller erases that buffer.</summary>
    byte[] DecapsulatePinned(TpmKemEnrollment enrollment,
        ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext);
}

/// <summary>Device-only TPM adapter. Hardware guarantees depend on the independently
/// trusted transport and enrollment. This does not implement a TPM command driver
/// or attestation verification, and cannot satisfy AttestedTpmDual.</summary>
public sealed class TpmMlKem768Device : IConfidentialKemDecapsulator
{
    private readonly object gate = new();
    private readonly ITpmKemTransport transport;
    private readonly TpmKemEnrollment enrollment;

    /// <summary>Bind an enrolled recipient to a trusted hardware transport and verify capabilities.</summary>
    public TpmMlKem768Device(ITpmKemTransport transport, TpmKemEnrollment enrollment)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(enrollment);
        this.transport = transport;
        this.enrollment = enrollment;
        CheckHardware();
    }

    /// <summary>Recipient pinned by the enrollment.</summary>
    public ConfidentialRecipient Recipient => enrollment.Recipient;

    /// <summary>Decapsulate for the required device role and non-attested TPM profile without software fallback.</summary>
    public byte[] Decapsulate(ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        if (authorization.Role != ConfidentialRecipientRole.Device ||
            authorization.Profile != ConfidentialProtectionProfile.TpmDual ||
            authorization.Recipient.KeyId != Recipient.KeyId ||
            !ValidDigest(authorization.ContextDigest) || !ValidDigest(authorization.EnvelopeDigest) ||
            ciphertext.Length != PortableConfidentialEnvelope.EncapsulationBytes)
            throw new CryptographicException("TPM device cannot satisfy the requested role, profile or recipient.");
        lock (gate)
        {
            CheckHardware();
            byte[]? secret = transport.DecapsulatePinned(enrollment, authorization, ciphertext.ToArray());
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
        if (capabilities is null || !capabilities.MlKem768 || !capabilities.Decapsulate ||
            !capabilities.ProtectedResponse)
            throw new PlatformNotSupportedException("Required TPM ML-KEM-768 command and protected response are unavailable.");
        enrollment.RequireMatch(transport.ReadPublic());
    }

    private static bool ValidDigest(string digest) =>
        digest is { Length: 64 } && digest.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
}
