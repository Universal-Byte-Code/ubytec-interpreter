using System.Security.Cryptography;
using Ubytec.Crypto.Tpm;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class TpmAuthorityAnchorTests
{
    private sealed class Transport(TpmAuthorityEnrollment enrollment) : ITpmAuthorityNvTransport
    {
        private readonly object gate = new();
        internal byte[] Root = enrollment.ExportBaseline();
        internal TpmAuthorityNvPublic Area = new(enrollment.ExportName(), enrollment.ExportPolicy(),
            true, true, true, true, true);
        internal bool FailBefore, FailAfter;
        internal int Extends;
        public ITpmAuthorityNvLease Acquire(TpmAuthorityEnrollment expected)
        {
            Assert.Same(enrollment, expected);
            Monitor.Enter(gate);
            return new Lease(this);
        }
        private sealed class Lease(Transport owner) : ITpmAuthorityNvLease
        {
            public TpmAuthorityNvPublic ReadPublic() => owner.Area;
            public byte[] ReadRootPinned() => owner.Root.ToArray();
            public void ExtendPinned(ReadOnlyMemory<byte> input)
            {
                if (owner.FailBefore) throw new IOException("Before command.");
                owner.Root = SHA256.HashData(owner.Root.Concat(input.ToArray()).ToArray());
                owner.Extends++;
                if (owner.FailAfter) throw new IOException("Lost command response.");
            }
            public void Dispose() => Monitor.Exit(owner.gate);
        }
    }

    [Fact]
    public void StagingAndNvRootSurviveLostResponseAndRejectDiskRollback()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ubytec-tpm-authority-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] pin = SHA256.HashData("artifact"u8);
            var enrollment = new TpmAuthorityEnrollment(pin, [0, 0x0b, .. new byte[32]],
                SHA256.HashData("policy"u8), SHA256.HashData("baseline"u8));
            var transport = new Transport(enrollment);
            ConfidentialFileAuthorityStore Open() => new(Path.Combine(dir, "blobs"), pin,
                new TpmExtendAuthorityAnchor(transport, enrollment,
                    new TpmAuthorityFileRecordStore(Path.Combine(dir, "maps"))));
            var store = Open();
            Assert.Throws<InvalidOperationException>(() => store.ReadCurrent());
            Assert.True(store.ProvisionGenesis());
            Assert.False(Open().ProvisionGenesis());
            byte[] genesis = store.ReadCurrent().ExportDigest(), genesisRoot = transport.Root.ToArray();
            Guid entity = Guid.NewGuid();
            transport.FailBefore = true;
            Assert.Throws<IOException>(() => store.TryRevoke(genesis, entity, ConfidentialRevocationKind.NewActivations));
            Assert.Equal(genesis, Open().ReadCurrent().ExportDigest());
            transport.FailBefore = false;
            transport.FailAfter = true;
            Assert.Throws<IOException>(() => store.TryRevoke(genesis, entity, ConfidentialRevocationKind.NewActivations));
            transport.FailAfter = false;
            var current = Open().ReadCurrent();
            Assert.Equal(1ul, current.Revision);
            Assert.Equal(ConfidentialRevocationKind.NewActivations, current.Get(entity));
            Assert.False(store.TryRevoke(genesis, entity, ConfidentialRevocationKind.AbortActive));
            Assert.True(store.TryRevoke(current.ExportDigest(), entity, ConfidentialRevocationKind.NewActivations));
            Assert.Equal(2, transport.Extends);
            string currentMap = Path.Combine(dir, "maps", Convert.ToHexString(transport.Root) + ".nvmap");
            string oldMap = Path.Combine(dir, "maps", Convert.ToHexString(genesisRoot) + ".nvmap");
            byte[] saved = File.ReadAllBytes(currentMap);
            File.Copy(oldMap, currentMap, overwrite: true);
            Assert.Throws<CryptographicException>(() => Open().ReadCurrent());
            File.WriteAllBytes(currentMap, saved);
            Assert.Equal(current.ExportDigest(), Open().ReadCurrent().ExportDigest());
            transport.Area = transport.Area with { ResetProtected = false };
            Assert.Throws<CryptographicException>(() => Open().ReadCurrent());
            Assert.Equal(2, transport.Extends);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
