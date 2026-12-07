using System.Security.Cryptography;
using Ubytec.Crypto.Tpm;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class TpmKemProviderTests
{
    private static byte[] Bytes(int length, byte value) => Enumerable.Repeat(value, length).ToArray();
    private static byte[] Name(byte value) => [0, 0x0b, .. Bytes(32, value)];
    private static TpmKemEnrollment Enrollment() => new(new ConfidentialRecipient(Bytes(1184, 1)),
        Name(2), Name(3), Bytes(32, 4));
    private static ConfidentialOpenAuthorization Request(TpmKemEnrollment enrollment,
        ConfidentialProtectionProfile profile = ConfidentialProtectionProfile.TpmDual,
        ConfidentialRecipientRole role = ConfidentialRecipientRole.Device) =>
        new(role, profile, enrollment.Recipient, new string('A', 64), new string('B', 64));

    // Transport test double: these claims do not demonstrate hardware.
    private sealed class Transport(TpmKemEnrollment enrollment) : ITpmKemTransport
    {
        internal TpmKemCapabilities Capabilities = new(true, true, true);
        internal TpmKemPublicArea Area = new(enrollment.Recipient.ExportPublicKey(),
            enrollment.ExportName(), enrollment.ExportQualifiedName(), enrollment.ExportPolicy(),
            true, true, true, true, true);
        internal int Calls;
        internal bool RejectPinned;
        internal byte[] Response = Bytes(32, 5);
        public TpmKemCapabilities DiscoverCapabilities() => Capabilities;
        public TpmKemPublicArea ReadPublic() => Area;
        public byte[] DecapsulatePinned(TpmKemEnrollment expected,
            ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext)
        {
            Calls++;
            Assert.Same(enrollment, expected);
            Assert.Equal(enrollment.Recipient.KeyId, authorization.Recipient.KeyId);
            Assert.Equal(new string('B', 64), authorization.EnvelopeDigest);
            Assert.Equal(1088, ciphertext.Length);
            if (RejectPinned) throw new CryptographicException("TPM session/object mismatch");
            return Response;
        }
    }

    [Fact]
    public void EnrollmentCopiesPinsAndRequiresExactKeyAndPolicy()
    {
        var enrollment = Enrollment();
        enrollment.ExportName()[3] ^= 1;
        var transport = new Transport(enrollment);
        var provider = new TpmMlKem768Device(transport, enrollment);
        Assert.Equal(transport.Response, provider.Decapsulate(Request(enrollment), Bytes(1088, 8)));
        transport.Area = transport.Area with { QualifiedName = Name(9) };
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(Request(enrollment), Bytes(1088, 8)));
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public void UnsupportedCapabilitiesAndMigratableKeysFailClosed()
    {
        var enrollment = Enrollment();
        var transport = new Transport(enrollment) { Capabilities = new(false, true, true) };
        Assert.Throws<PlatformNotSupportedException>(() => new TpmMlKem768Device(transport, enrollment));
        transport.Capabilities = new(true, true, false);
        Assert.Throws<PlatformNotSupportedException>(() => new TpmMlKem768Device(transport, enrollment));
        transport.Capabilities = new(true, true, true);
        transport.Area = transport.Area with { FixedTpm = false };
        Assert.Throws<CryptographicException>(() => new TpmMlKem768Device(transport, enrollment));
        transport.Area = transport.Area with { FixedTpm = true, PolicyOnly = false };
        Assert.Throws<CryptographicException>(() => new TpmMlKem768Device(transport, enrollment));
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public void NoAttestationClaimOrRoleDowngrade()
    {
        var enrollment = Enrollment();
        var transport = new Transport(enrollment);
        var provider = new TpmMlKem768Device(transport, enrollment);
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(
            Request(enrollment, ConfidentialProtectionProfile.AttestedTpmDual), Bytes(1088, 8)));
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(
            Request(enrollment, ConfidentialProtectionProfile.SoftwareDual), Bytes(1088, 8)));
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(
            Request(enrollment, role: ConfidentialRecipientRole.Authority), Bytes(1088, 8)));
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public void TransportFailurePropagatesAndInvalidSecretIsCleared()
    {
        var enrollment = Enrollment();
        var transport = new Transport(enrollment) { RejectPinned = true };
        var provider = new TpmMlKem768Device(transport, enrollment);
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(Request(enrollment), Bytes(1088, 8)));
        transport.RejectPinned = false;
        transport.Response = Bytes(31, 7);
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(Request(enrollment), Bytes(1088, 8)));
        Assert.All(transport.Response, b => Assert.Equal((byte)0, b));
        Assert.Equal(2, transport.Calls);
    }
}
