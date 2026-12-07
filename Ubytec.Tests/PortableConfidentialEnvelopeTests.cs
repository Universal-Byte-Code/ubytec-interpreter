using System.Security.Cryptography;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableConfidentialEnvelopeTests
{
    // Synthetic KEM contributions exercise only the symmetric envelope, not ML-KEM or TPM.
    private static byte[] Bytes(int length, byte value) => Enumerable.Repeat(value, length).ToArray();
    private static byte[] Context => Bytes(32, 1);
    private static byte[] DeviceId => Bytes(32, 2);
    private static byte[] AuthorityId => Bytes(32, 3);
    private static byte[] DeviceCipher => Bytes(1088, 4);
    private static byte[] AuthorityCipher => Bytes(1088, 5);
    private static byte[] Device => Bytes(32, 6);
    private static byte[] Authority => Bytes(32, 7);

    private static byte[] Seal() => PortableConfidentialEnvelope.Seal("protected UBCO payload"u8,
        Context, DeviceId, AuthorityId, DeviceCipher, AuthorityCipher, Device, Authority);

    private static byte[] Open(byte[] image, byte[]? device = null, byte[]? authority = null) =>
        PortableConfidentialEnvelope.Open(image, SHA256.HashData(image), Context, DeviceId, AuthorityId,
            (_, _) => device ?? Device, (_, _) => authority ?? Authority);

    [Fact]
    public void ProtectedCodecPreservesOriginalPayloadWithoutChangingV0Framing()
    {
        byte[] original = [0, 0, 255, 17, 0, 0, 0];
        byte[] image = PortableConfidentialEnvelope.Seal(original, Context, DeviceId,
            AuthorityId, DeviceCipher, AuthorityCipher, Device, Authority);
        Assert.Equal(PortableConfidentialEnvelope.HeaderBytes + 64 + original.Length, image.Length);
        Assert.Equal(original, Open(image));
        // Outer distribution sees only the sealed envelope, never its original.
        byte[] transported = PortableArtifactCompression.DecodeDistribution(
            PortableArtifactCompression.EncodeDistribution(image));
        Assert.Same(image, transported);
        Assert.Equal(original, Open(transported));
    }

    [Fact]
    public void RoundTripRequiresBothContributionsAndClearsProviderBuffers()
    {
        byte[] image = Seal(), device = Device, authority = Authority;
        Assert.Equal("protected UBCO payload"u8.ToArray(), Open(image, device, authority));
        Assert.All(device, b => Assert.Equal((byte)0, b));
        Assert.All(authority, b => Assert.Equal((byte)0, b));
        Assert.NotEqual(image, Seal());
        Assert.ThrowsAny<CryptographicException>(() => Open(image, Bytes(32, 9)));
        Assert.ThrowsAny<CryptographicException>(() => Open(image, authority: Bytes(32, 9)));
        Assert.ThrowsAny<CryptographicException>(() => Open(image, Authority, Device));
    }

    [Fact]
    public void GuardedDestinationAuthenticatesAndErasesProviderContributions()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        byte[] image = Seal(), device = Device, authority = Authority;
        using var payload = PortableConfidentialEnvelope.OpenOwned(image, SHA256.HashData(image),
            Context, DeviceId, AuthorityId, (_, _) => device, (_, _) => authority,
            ConfidentialPlaintextMemory.Guarded);
        Assert.True(payload.Span.SequenceEqual("protected UBCO payload"u8));
        Assert.All(device, b => Assert.Equal((byte)0, b));
        Assert.All(authority, b => Assert.Equal((byte)0, b));
        Assert.Throws<InvalidOperationException>(() => payload.DetachManaged());
        payload.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = payload.Span.Length; });
        byte[] altered = image.ToArray(); altered[^1] ^= 1;
        device = Device; authority = Authority;
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialEnvelope.OpenOwned(
            altered, SHA256.HashData(altered), Context, DeviceId, AuthorityId,
            (_, _) => device, (_, _) => authority, ConfidentialPlaintextMemory.Guarded));
        Assert.All(device, b => Assert.Equal((byte)0, b));
        Assert.All(authority, b => Assert.Equal((byte)0, b));
        int calls = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => PortableConfidentialEnvelope.OpenOwned(
            image, SHA256.HashData(image), Context, DeviceId, AuthorityId,
            (_, _) => { calls++; return Device; }, (_, _) => Authority, (ConfidentialPlaintextMemory)99));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void PinnedIdentityIsCheckedBeforeProviderUse()
    {
        byte[] image = Seal(), digest = SHA256.HashData(image);
        image[^1] ^= 1;
        int calls = 0;
        byte[] Provider(ReadOnlyMemory<byte> _, ReadOnlyMemory<byte> __) { calls++; return Device; }
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialEnvelope.Open(image, digest,
            Context, DeviceId, AuthorityId, Provider, Provider));
        Assert.Equal(0, calls);
        Assert.Throws<InvalidDataException>(() => PortableConfidentialEnvelope.Open(image, SHA256.HashData(image),
            Bytes(32, 8), DeviceId, AuthorityId, Provider, Provider));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void AuthenticatedHeaderWrapAndPayloadRejectTamperingEvenWithNewPin()
    {
        byte[] image = Seal();
        foreach (int offset in new[] { 108, PortableConfidentialEnvelope.HeaderBytes - 5,
            PortableConfidentialEnvelope.HeaderBytes, PortableConfidentialEnvelope.HeaderBytes + 48, image.Length - 1 })
        {
            byte[] changed = image.ToArray();
            changed[offset] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => Open(changed));
        }
        Assert.Throws<InvalidDataException>(() => Open(image[..^1]));
        Assert.Throws<InvalidDataException>(() => Open([.. image, 0]));
    }

    [Fact]
    public void RejectsSameRecipientOrSameContribution()
    {
        Assert.Throws<InvalidDataException>(() => PortableConfidentialEnvelope.Seal([1], Context,
            DeviceId, DeviceId, DeviceCipher, AuthorityCipher, Device, Authority));
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialEnvelope.Seal([1], Context,
            DeviceId, AuthorityId, DeviceCipher, AuthorityCipher, Device, Device));
    }
}
