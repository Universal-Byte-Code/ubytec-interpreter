using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryColdReadsTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RepeatedAndDistinctColdEdgesShareAuthenticatedRangeBorrows(bool mapped, bool geometry)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-cold-reads-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var blocks = new FileJournalBlockStore(Path.Combine(directory, "source-blocks"), access);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, new byte[32]);
            var genesis = source.Create();
            using var journal = new PublicJournalWriter(source, genesis, directory, access, 256);
            var expected = new List<PortableVectorClock>();
            for (ulong ordinal = 1; ordinal <= 192; ++ordinal)
            {
                ulong parent = ordinal > 1 ? ordinal - 1 : 0;
                ulong cold = ordinal > 128 ? 1 + (ordinal - 129) % 16 : 0;
                var row = new ulong[39];
                row[1] = ordinal; row[2] = 1; row[3] = ordinal; row[4] = ordinal; row[5] = 8;
                row[12] = parent; row[14] = cold; row[21] = cold;
                journal.Append(row);
                expected.Add(PortableVectorClock.Commit(new(new(source.JournalId, ordinal), 1),
                    new[] { parent, cold }.Where(e => e != 0).Select(e => expected[(int)e - 1])));
            }
            var pin = journal.Flush();
            string path = Path.Combine(directory, "archive");
            Guid id = Guid.NewGuid();
            JournalHeadCheckpoint minimum;
            using (var archive = MediumJournalBoundaryArchive.Open(path, access, source,
                pin, id, genesis.Digest, new byte[32], enableGeometry: geometry))
            {
                minimum = archive.Checkpoint;
                archive.Extend(128, 64, 4096);
            }
            using var reopened = MediumJournalBoundaryArchive.Open(path, access, source,
                pin, id, genesis.Digest, new byte[32], minimum, enableGeometry: geometry);
            Assert.Equal(192UL, reopened.Extend(192, 64, 4096).LastOrdinal);
            // 16 unique remote roots from table 1 and one local-chain
            // predecessor from table 2 after reopening.
            Assert.Equal(17L, reopened.ColdReads.RequestedRoots);
            Assert.Equal(2L, reopened.ColdReads.RangeLookups);
            Assert.Equal(2L, reopened.ColdReads.TableBorrows);
            Assert.Equal(geometry ? 0L : 17L, reopened.ColdReads.RestoredRoots);
            Assert.Equal(geometry ? 128L : 0L, reopened.ColdReads.SymbolicElisions);
            Assert.Equal(geometry ? 1L : 0L, reopened.ColdReads.SymbolicJoins);
            for (ulong ordinal = 129; ordinal <= 192; ++ordinal)
                Assert.Equal(expected[(int)ordinal - 1].Encode(), reopened.Read(ordinal).ToVector().Encode());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
