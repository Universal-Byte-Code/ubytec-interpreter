using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Ubytec.Language.Portable;

namespace Ubytec.Crypto.Software;

/// <summary>Optional reference ML-KEM-768 public-key adapter. No private-key custody.</summary>
public sealed class MlKem768Encapsulator : IConfidentialKemEncapsulator
{
    /// <summary>Encapsulate using the specified recipient's public key in software.</summary>
    public ConfidentialEncapsulation Encapsulate(ConfidentialRecipient recipient)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        var key = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, recipient.ExportPublicKey());
        var kem = KemUtilities.GetEncapsulator("ML-KEM-768");
        kem.Init(key);
        byte[] ciphertext = new byte[kem.EncapsulationLength];
        byte[] secret = new byte[kem.SecretLength];
        try
        {
            kem.Encapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);
            return new(ciphertext, secret);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(secret);
            throw;
        }
    }
}

/// <summary>Ephemeral managed reference key. Cannot satisfy a hardware policy.
/// Managed/library private-key memory is not guaranteed to be erased on disposal.</summary>
public sealed class MlKem768SoftwareKey : IConfidentialKemDecapsulator, IDisposable
{
    private readonly object gate = new();
    private MLKemPrivateKeyParameters? key;
    /// <summary>Recipient identity associated with this software key.</summary>
    public ConfidentialRecipient Recipient { get; }

    private MlKem768SoftwareKey(MLKemPrivateKeyParameters key)
    {
        this.key = key;
        Recipient = new(key.GetPublicKeyEncoded());
    }

    /// <summary>Generate a software ML-KEM-768 key pair.</summary>
    public static MlKem768SoftwareKey Generate()
    {
        byte[] seed = RandomNumberGenerator.GetBytes(64);
        try
        {
            return new(MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, seed));
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Decapsulate under the authorized software recipient policy.</summary>
    public byte[] Decapsulate(ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        // An authority recipient may be software in a TPM profile, but the
        // device role may never substitute software for required hardware.
        if (authorization.Role is not (ConfidentialRecipientRole.Device or ConfidentialRecipientRole.Authority) ||
            authorization.Profile is not (ConfidentialProtectionProfile.SoftwareDual or
                ConfidentialProtectionProfile.TpmDual or ConfidentialProtectionProfile.AttestedTpmDual) ||
            (authorization.Role == ConfidentialRecipientRole.Device &&
                authorization.Profile != ConfidentialProtectionProfile.SoftwareDual) ||
            authorization.Recipient.KeyId != Recipient.KeyId ||
            ciphertext.Length != PortableConfidentialEnvelope.EncapsulationBytes)
            throw new CryptographicException("Software key cannot satisfy the requested role, profile or recipient.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(key is null, this);
            var kem = KemUtilities.GetDecapsulator("ML-KEM-768");
            kem.Init(key!);
            byte[] input = ciphertext.ToArray();
            byte[] secret = new byte[kem.SecretLength];
            try
            {
                kem.Decapsulate(input, 0, input.Length, secret, 0, secret.Length);
                return secret;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(secret);
                throw;
            }
        }
    }

    /// <summary>Dispose the owned software key material.</summary>
    public void Dispose()
    {
        lock (gate) key = null;
    }
}
