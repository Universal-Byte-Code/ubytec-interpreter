using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Crypto.Tpm;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class TpmQuotePolicyTests
{
    private static byte[] Bytes(int count, byte value) => Enumerable.Repeat(value, count).ToArray();
    private static byte[] Signer => [0, 0x0b, .. Bytes(32, 2)];
    private static byte[] Selection => [0x81, 0, 0];
    private static byte[] PcrDigest => Bytes(32, 3);

    private static void U16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b);
    }
    private static void U32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b);
    }
    private static void B(Stream s, byte[] v) { U16(s, (ushort)v.Length); s.Write(v); }

    private static TpmQuoteEvidence Quote(ECDsa key, byte[] challenge, byte[]? pcr = null)
    {
        using var a = new MemoryStream();
        U32(a, 0xff544347); U16(a, 0x8018); B(a, Signer); B(a, challenge);
        a.Write(new byte[16]); a.WriteByte(1); a.Write(new byte[8]);
        U32(a, 1); U16(a, 0x000b); a.WriteByte(3); a.Write(Selection); B(a, pcr ?? PcrDigest);
        byte[] attest = a.ToArray();
        byte[] raw = key.SignData(attest, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var sig = new MemoryStream();
        U16(sig, 0x0018); U16(sig, 0x000b); B(sig, raw[..32]); B(sig, raw[32..]);
        return new(attest, sig.ToArray());
    }

    [Fact]
    public void ValidSignatureAndPcrQuoteRequiresExactFreshChallenge()
    {
        using var ak = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var policy = new TpmQuotePolicy(ak.ExportSubjectPublicKeyInfo(), Signer, Selection, PcrDigest);
        byte[] challenge = Bytes(32, 4);
        var quote = Quote(ak, challenge);
        policy.Verify(quote.Attestation, quote.Signature, challenge);
        Assert.Throws<CryptographicException>(() => policy.Verify(quote.Attestation, quote.Signature, Bytes(32, 5)));
        var wrongPcr = Quote(ak, challenge, Bytes(32, 6));
        Assert.Throws<CryptographicException>(() => policy.Verify(wrongPcr.Attestation, wrongPcr.Signature, challenge));
        using var wrong = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var forged = Quote(wrong, challenge);
        Assert.Throws<CryptographicException>(() => policy.Verify(forged.Attestation, forged.Signature, challenge));
        Assert.Throws<InvalidDataException>(() => policy.Verify([.. quote.Attestation, 0], quote.Signature, challenge));
        Assert.Throws<InvalidDataException>(() => policy.Verify(quote.Attestation, quote.Signature[..^1], challenge));
    }

    private sealed class Transport(TpmKemEnrollment enrollment, ECDsa ak) : ITpmAttestedKemTransport
    {
        internal int Decapsulations, Disposals;
        internal bool Replay, SwapBinding;
        internal TpmQuoteEvidence? Prior;
        public TpmKemCapabilities DiscoverCapabilities() => new(true, true, true);
        public TpmKemPublicArea ReadPublic() => new(enrollment.Recipient.ExportPublicKey(),
            enrollment.ExportName(), enrollment.ExportQualifiedName(), enrollment.ExportPolicy(), true, true, true, true, true);
        public byte[] DecapsulatePinned(TpmKemEnrollment e, ConfidentialOpenAuthorization a, ReadOnlyMemory<byte> c) =>
            throw new InvalidOperationException("Must use attested session.");
        public ITpmAttestedKemSession BeginAttestedSession(TpmKemEnrollment e, ConfidentialOpenAuthorization a, ReadOnlyMemory<byte> c) =>
            new Session(this);
        private sealed class Session(Transport owner) : ITpmAttestedKemSession
        {
            private bool quoted;
            public byte[] ExportSessionBinding() => Bytes(32, (byte)(quoted && owner.SwapBinding ? 9 : 8));
            public TpmQuoteEvidence Quote(ReadOnlyMemory<byte> challenge)
            {
                quoted = true;
                if (owner.Replay) return owner.Prior!;
                return owner.Prior = TpmQuotePolicyTests.Quote(owner.attestationKey, challenge.ToArray());
            }
            public byte[] DecapsulatePinned(TpmKemEnrollment e, ConfidentialOpenAuthorization a, ReadOnlyMemory<byte> c)
            { owner.Decapsulations++; return Bytes(32, 7); }
            public void Dispose() => owner.Disposals++;
        }
        private readonly ECDsa attestationKey = ak;
    }

    [Fact]
    public void ReplayOrChangedSessionCannotReachDecapsulation()
    {
        using var ak = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enrollment = new TpmKemEnrollment(new ConfidentialRecipient(Bytes(1184, 1)), Signer,
            [0, 0x0b, .. Bytes(32, 5)], Bytes(32, 6));
        var policy = new TpmQuotePolicy(ak.ExportSubjectPublicKeyInfo(), Signer, Selection, PcrDigest);
        var transport = new Transport(enrollment, ak);
        var provider = new TpmAttestedMlKem768Device(transport, enrollment, policy);
        var request = new ConfidentialOpenAuthorization(ConfidentialRecipientRole.Device,
            ConfidentialProtectionProfile.AttestedTpmDual, enrollment.Recipient, new string('A', 64), new string('B', 64));
        Assert.Equal(Bytes(32, 7), provider.Decapsulate(request, Bytes(1088, 1)));
        transport.Replay = true;
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(request, Bytes(1088, 1)));
        transport.Replay = false; transport.SwapBinding = true;
        Assert.Throws<CryptographicException>(() => provider.Decapsulate(request, Bytes(1088, 1)));
        Assert.Equal(1, transport.Decapsulations);
        Assert.Equal(3, transport.Disposals);
    }
}
