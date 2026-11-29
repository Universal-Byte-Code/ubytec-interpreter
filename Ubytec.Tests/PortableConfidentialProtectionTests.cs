using System.Security.Cryptography;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableConfidentialProtectionTests
{
    // Test doubles, not a KEM implementation.
    private static byte[] Bytes(int length, byte value) => Enumerable.Repeat(value, length).ToArray();
    private static ConfidentialRecipient Device => new(Bytes(1184, 1));
    private static ConfidentialRecipient Authority => new(Bytes(1184, 2));
    private static ConfidentialProtectionContext Context(ConfidentialProtectionProfile profile = ConfidentialProtectionProfile.TpmDual) =>
        new(Bytes(32, 3), profile, Device, Authority);

    private sealed class TestSender : IConfidentialKemEncapsulator
    {
        internal readonly List<byte[]> Secrets = [];
        internal bool FailSecond;
        public ConfidentialEncapsulation Encapsulate(ConfidentialRecipient recipient)
        {
            if (FailSecond && Secrets.Count == 1) throw new CryptographicException("test failure");
            byte marker = recipient.ExportPublicKey()[0];
            byte[] secret = Bytes(32, (byte)(marker + 10));
            Secrets.Add(secret);
            return new(Bytes(1088, marker), secret);
        }
    }

    private sealed class TestReceiver : IConfidentialKemDecapsulator
    {
        internal readonly List<ConfidentialOpenAuthorization> Requests = [];
        public byte[] Decapsulate(ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext)
        {
            Requests.Add(authorization);
            byte marker = authorization.Recipient.ExportPublicKey()[0];
            if (ciphertext.Span[0] != marker) throw new CryptographicException("wrong recipient");
            return Bytes(32, (byte)(marker + 10));
        }
    }

    [Fact]
    public void RecipientIdentityIsStableAndPolicyBindsRolesAndProfile()
    {
        Assert.Equal(Device.KeyId, Device.KeyId);
        var key = Device;
        key.ExportPublicKey()[0] = 99;
        key.ExportKeyId()[0] ^= 1;
        Assert.Equal(Device.KeyId, key.KeyId);
        Assert.NotEqual(Context().Digest, Context(ConfidentialProtectionProfile.SoftwareDual).Digest);
        Assert.NotEqual(Context().Digest, new ConfidentialProtectionContext(Bytes(32, 3),
            ConfidentialProtectionProfile.TpmDual, Authority, Device).Digest);
        Assert.Throws<InvalidDataException>(() => new ConfidentialProtectionContext(Bytes(32, 3),
            ConfidentialProtectionProfile.TpmDual, Device, Device));
    }

    [Fact]
    public void BothRolesAreAuthorizedBeforeEitherProviderIsUsed()
    {
        var context = Context();
        var sender = new TestSender();
        byte[] image = PortableConfidentialProtection.Seal("content"u8, context, sender);
        Assert.All(sender.Secrets, x => Assert.All(x, b => Assert.Equal((byte)0, b)));
        var device = new TestReceiver();
        var authority = new TestReceiver();
        var authorized = new List<ConfidentialOpenAuthorization>();
        byte[] opened = PortableConfidentialProtection.Open(image, SHA256.HashData(image), context,
            device, authority, (request, provider) =>
            {
                Assert.Empty(device.Requests);
                Assert.Empty(authority.Requests);
                Assert.Same(request.Role == ConfidentialRecipientRole.Device ? device : authority, provider);
                authorized.Add(request);
                return true;
            });
        Assert.Equal("content"u8.ToArray(), opened);
        Assert.Equal(2, authorized.Count);
        Assert.Equal(ConfidentialProtectionProfile.TpmDual, authorized[0].Profile);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(image)), authorized[1].EnvelopeDigest);
        Assert.Equal(authorized[0], Assert.Single(device.Requests));
        Assert.Equal(authorized[1], Assert.Single(authority.Requests));
    }

    [Fact]
    public void DeniedAuthorityOrPolicyDowngradeNeverInvokesProviders()
    {
        var context = Context();
        byte[] image = PortableConfidentialProtection.Seal("content"u8, context, new TestSender());
        var device = new TestReceiver();
        var authority = new TestReceiver();
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialProtection.Open(image,
            SHA256.HashData(image), context, device, authority, (request, _) => request.Role == ConfidentialRecipientRole.Device));
        Assert.Empty(device.Requests);
        Assert.Empty(authority.Requests);
        int gates = 0;
        Assert.Throws<InvalidDataException>(() => PortableConfidentialProtection.Open(image, SHA256.HashData(image),
            Context(ConfidentialProtectionProfile.SoftwareDual), device, authority, (_, _) => { gates++; return true; }));
        Assert.Equal(0, gates);
    }

    [Fact]
    public void FirstContributionIsClearedWhenSecondEncapsulationFails()
    {
        var sender = new TestSender { FailSecond = true };
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialProtection.Seal("content"u8, Context(), sender));
        Assert.All(Assert.Single(sender.Secrets), b => Assert.Equal((byte)0, b));
    }
}
