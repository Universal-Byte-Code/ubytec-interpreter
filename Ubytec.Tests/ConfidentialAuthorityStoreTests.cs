using System.Security.Cryptography;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialAuthorityStoreTests
{
    [Fact]
    public void RestartAndConcurrentWritersPreserveRevocations()
    {
        string root = Path.Combine(Path.GetTempPath(), "ubytec-authority-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] pin = SHA256.HashData("artifact"u8);
            ConfidentialFileAuthorityStore Open() => new(Path.Combine(root, "blobs"), pin,
                new ConfidentialLocalFileAuthorityAnchor(Path.Combine(root, "anchor")));
            var first = Open();
            Assert.Throws<FileNotFoundException>(() => first.ReadCurrent());
            Assert.True(first.ProvisionGenesis());
            Assert.False(Open().ProvisionGenesis());
            byte[] genesis = first.ReadCurrent().ExportDigest();
            Guid a = Guid.NewGuid(), b = Guid.NewGuid();
            bool[] results = new bool[2];
            Parallel.Invoke(
                () => results[0] = first.TryRevoke(genesis, a, ConfidentialRevocationKind.NewActivations),
                () => results[1] = Open().TryRevoke(genesis, b, ConfidentialRevocationKind.NewResidences));
            Assert.Single(results.Where(x => x));
            var restarted = Open();
            var current = restarted.ReadCurrent();
            Assert.Equal(1ul, current.Revision);
            Assert.False(restarted.TryRevoke(genesis, a, ConfidentialRevocationKind.AbortActive));
            Guid loser = results[0] ? b : a;
            var flags = results[0] ? ConfidentialRevocationKind.NewResidences : ConfidentialRevocationKind.NewActivations;
            Assert.True(restarted.TryRevoke(current.ExportDigest(), loser, flags));
            current = Open().ReadCurrent();
            Assert.Equal(2ul, current.Revision);
            Assert.Equal(ConfidentialRevocationKind.NewActivations, current.Get(a));
            Assert.Equal(ConfidentialRevocationKind.NewResidences, current.Get(b));
            Assert.True(restarted.TryRevoke(current.ExportDigest(), b, ConfidentialRevocationKind.NewResidences));
            Assert.Equal(2ul, Open().ReadCurrent().Revision);

            // An anchored but missing or corrupt blob fails closed, never
            // falls back to genesis or a losing concurrent candidate.
            string blob = Path.Combine(root, "blobs", Convert.ToHexString(current.ExportDigest()) + ".ubca");
            byte[] altered = File.ReadAllBytes(blob); altered[^1] ^= 1;
            File.WriteAllBytes(blob, altered);
            Assert.Throws<CryptographicException>(() => Open().ReadCurrent());
            File.Delete(blob);
            Assert.Throws<FileNotFoundException>(() => Open().ReadCurrent());
            Assert.False(Open().ProvisionGenesis());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
