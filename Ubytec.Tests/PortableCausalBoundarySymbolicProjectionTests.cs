using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySymbolicProjectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HotSymbolicChainPublishesExistingAffineWireWithoutRadix(bool churn)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-symbolic-projection-").FullName;
        try
        {
            var blocks = new FileJournalBlockStore(Path.Combine(directory, "source-blocks"), JournalStorageAccess.Buffered);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, new byte[32]);
            var genesis = source.Create();
            using var journal = new PublicJournalWriter(source, genesis, directory, JournalStorageAccess.Buffered, 256);
            for (ulong i = 1; i <= 192; ++i)
            {
                var row = new ulong[39];
                row[1] = churn ? i : 1; row[2] = churn ? 1UL : i;
                row[3] = i; row[4] = i; row[5] = 8; row[churn ? 12 : 13] = i - 1;
                journal.Append(row);
            }
            var pin = journal.Flush();
            using var archive = MediumJournalBoundaryArchive.Open(Path.Combine(directory, "archive"),
                JournalStorageAccess.Buffered, source, pin, Guid.NewGuid(), genesis.Digest, new byte[32],
                enableSymbolicProjection: true);
            Assert.Equal(192UL, archive.Extend(192, 64, 4096).LastOrdinal);
            Assert.Equal(192L, archive.SymbolicRows);
            Assert.Equal(3L, archive.SymbolicTables);
            for (ulong i = 1; i <= 192; ++i)
            {
                Assert.Equal(churn ? 1UL : i, archive.ReadCounter(i, 1));
                Assert.Equal(churn ? 1UL : 0UL, archive.ReadCounter(i, churn ? i : 2));
                Assert.Equal(0UL, archive.ReadCounter(i, ulong.MaxValue));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
