using System.Security.Cryptography;
using Ubytec.Crypto.Software;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class MlKemSoftwareProviderTests
{
    [Fact]
    public void RealDualKemRoundTripAndWrongRecipientRejection()
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        using var wrong = MlKem768SoftwareKey.Generate();
        var context = new ConfidentialProtectionContext(SHA256.HashData("entity"u8),
            ConfidentialProtectionProfile.SoftwareDual, device.Recipient, authority.Recipient);
        Assert.NotEqual(device.Recipient.KeyId, authority.Recipient.KeyId);
        byte[] image = PortableConfidentialProtection.Seal("real ML-KEM payload"u8, context, new MlKem768Encapsulator());
        byte[] pin = SHA256.HashData(image);
        byte[] opened = PortableConfidentialProtection.Open(image, pin, context, device, authority, (_, _) => true);
        Assert.Equal("real ML-KEM payload"u8.ToArray(), opened);
        CryptographicOperations.ZeroMemory(opened);
        Assert.ThrowsAny<CryptographicException>(() =>
            PortableConfidentialProtection.Open(image, pin, context, wrong, authority, (_, _) => true));
        Assert.ThrowsAny<CryptographicException>(() =>
            PortableConfidentialProtection.Open(image, pin, context, device, wrong, (_, _) => true));
    }

    [Theory]
    [InlineData(ConfidentialProtectionProfile.TpmDual)]
    [InlineData(ConfidentialProtectionProfile.AttestedTpmDual)]
    public void RealSoftwareDeviceCannotSatisfyHardwarePolicy(ConfidentialProtectionProfile profile)
    {
        using var device = MlKem768SoftwareKey.Generate();
        using var authority = MlKem768SoftwareKey.Generate();
        var context = new ConfidentialProtectionContext(SHA256.HashData("entity"u8),
            profile, device.Recipient, authority.Recipient);
        byte[] image = PortableConfidentialProtection.Seal("content"u8, context, new MlKem768Encapsulator());
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialProtection.Open(image,
            SHA256.HashData(image), context, device, authority, (_, _) => true));
    }

    [Fact]
    public void DisposedSoftwareKeyCannotDecapsulate()
    {
        using var key = MlKem768SoftwareKey.Generate();
        var encapsulation = new MlKem768Encapsulator().Encapsulate(key.Recipient);
        try
        {
            var request = new ConfidentialOpenAuthorization(ConfidentialRecipientRole.Device,
                ConfidentialProtectionProfile.SoftwareDual, key.Recipient, "", "");
            key.Dispose();
            Assert.Throws<ObjectDisposedException>(() => key.Decapsulate(request, encapsulation.Ciphertext));
        }
        finally { CryptographicOperations.ZeroMemory(encapsulation.SharedSecret); }
    }
}
