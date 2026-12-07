using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySymbolicProjectionTests
{
    [Fact]
    public void ReopenedAffineBatchCanReenterSymbolicProjection()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-symbolic-reentry-").FullName;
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
                row[1] = i; row[2] = 1; row[3] = i; row[4] = i; row[5] = 8; row[12] = i - 1;
                journal.Append(row);
            }
            var pin = journal.Flush();
            string path = Path.Combine(directory, "archive");
            Guid id = Guid.NewGuid();
            JournalHeadCheckpoint minimum;
            using (var archive = MediumJournalBoundaryArchive.Open(path, JournalStorageAccess.Buffered,
                source, pin, id, genesis.Digest, new byte[32], enableSymbolicProjection: true))
            {
                minimum = archive.Checkpoint;
                archive.Extend(64, 64, 4096);
            }
            using var reopened = MediumJournalBoundaryArchive.Open(path, JournalStorageAccess.Buffered,
                source, pin, id, genesis.Digest, new byte[32], minimum, enableSymbolicProjection: true);
            Assert.Equal(192UL, reopened.Extend(192, 64, 4096).LastOrdinal);
            Assert.Equal(64L, reopened.SymbolicReentries);
            Assert.Equal(64L, reopened.SymbolicRows);
            Assert.Equal(1L, reopened.SymbolicTables);
            for (ulong i = 65; i <= 192; ++i)
            {
                Assert.Equal(1UL, reopened.ReadCounter(i, 1));
                Assert.Equal(1UL, reopened.ReadCounter(i, i));
                Assert.Equal(0UL, reopened.ReadCounter(i, i + 1));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ConcurrentParentsAndDominatedEdgesRemainSymbolic()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-symbolic-fan-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var blocks = new FileJournalBlockStore(Path.Combine(directory, "source-blocks"), JournalStorageAccess.Buffered);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                session, 39, new byte[32]);
            var genesis = source.Create();
            using var journal = new PublicJournalWriter(source, genesis, directory, JournalStorageAccess.Buffered, 256);
            // Two independent events, a join, and subsequent events
            // with both an immediate and a dominated older parent.
            for (ulong i = 1; i <= 192; ++i)
            {
                var row = new ulong[39];
                row[1] = i; row[2] = 1; row[3] = i; row[4] = i; row[5] = 8;
                if (i >= 3)
                {
                    row[12] = i - 1;
                    row[14] = i - 2;
                }
                journal.Append(row);
            }
            var pin = journal.Flush();
            using var archive = MediumJournalBoundaryArchive.Open(Path.Combine(directory, "archive"),
                JournalStorageAccess.Buffered, source, pin, Guid.NewGuid(), genesis.Digest, new byte[32],
                enableSymbolicProjection: true);
            Assert.Equal(192UL, archive.Extend(192, 64, 4096).LastOrdinal);
            Assert.Equal(192L, archive.SymbolicRows);
            for (ulong i = 1; i <= 192; ++i)
            {
                var queries = Enumerable.Range(1, 192).Select(lane =>
                    new MediumJournalBoundaryArchive.CounterQuery(i, (ulong)lane)).ToArray();
                var values = archive.ReadCounters(queries);
                for (ulong lane = 1; lane <= 192; ++lane)
                    Assert.Equal(i <= 2 ? (lane == i ? 1UL : 0UL) : (lane <= i ? 1UL : 0UL),
                        values[(int)lane - 1]);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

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
