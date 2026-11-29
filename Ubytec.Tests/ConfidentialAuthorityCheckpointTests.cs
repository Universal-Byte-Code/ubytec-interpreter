using System.Security.Cryptography;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialAuthorityCheckpointTests
{
    [Fact]
    public void CheckpointRoundTripRejectsRollbackAndCannotRestoreAuthority()
    {
        byte[] pin = SHA256.HashData("artifact"u8);
        var genesis = ConfidentialAuthorityCheckpoint.Create(pin);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var first = genesis.Revoke(a, ConfidentialRevocationKind.NewResidences);
        var next = first.Revoke(b, ConfidentialRevocationKind.NewActivations)
            .Revoke(a, ConfidentialRevocationKind.AbortActive);
        Assert.Equal(3ul, next.Revision);
        Assert.Same(next, next.Revoke(a, ConfidentialRevocationKind.NewResidences));
        var restored = ConfidentialAuthorityCheckpoint.Import(next.ExportCanonical(), pin, next.ExportDigest());
        Assert.Equal(ConfidentialRevocationKind.NewResidences | ConfidentialRevocationKind.AbortActive, restored.Get(a));
        Assert.Equal(ConfidentialRevocationKind.NewActivations, restored.Get(b));
        Assert.Throws<CryptographicException>(() => ConfidentialAuthorityCheckpoint.Import(
            first.ExportCanonical(), pin, next.ExportDigest()));
        byte[] altered = next.ExportCanonical(); altered[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => ConfidentialAuthorityCheckpoint.Import(altered, pin, next.ExportDigest()));
        Assert.Throws<InvalidDataException>(() => ConfidentialAuthorityCheckpoint.Import(
            next.ExportCanonical(), new byte[32], next.ExportDigest()));
        Assert.Throws<ArgumentException>(() => next.Revoke(a, ConfidentialRevocationKind.None));
    }
}
