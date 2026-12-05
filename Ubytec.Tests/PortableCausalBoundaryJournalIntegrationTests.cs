using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryJournalIntegrationTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(17, false)]
    [InlineData(128, false)]
    [InlineData(1, true)]
    [InlineData(17, true)]
    [InlineData(128, true)]
    public void ManagedArchiveMatchesSparseOracleAcrossChunkAndRecoveryBoundaries(int recordsPerChunk, bool segmented)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-integration-").FullName;
        try
        {
            var blocks = new CachedJournalBlockStore(
                new FileJournalBlockStore(Path.Combine(directory, "blocks"), JournalStorageAccess.Buffered), 0);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, new byte[32]);
            var genesis = source.Create();
            using var writer = new PublicJournalWriter(source, genesis, directory,
                JournalStorageAccess.Buffered, 256);
            var expected = new List<PortableVectorClock>();
            var last = new Dictionary<ulong, ulong>();
            const ulong count = 96;
            for (ulong ordinal = 1; ordinal <= count; ordinal++)
            {
                ulong dimension = ordinal <= 64 ? ordinal : ordinal - 64;
                ulong local = last.GetValueOrDefault(dimension);
                ulong sequence = local == 0 ? 1 : expected[(int)local - 1].Counter(dimension) + 1;
                ulong message = ordinal == 1 ? 0 : ordinal - 1;
                ulong other = ordinal > 3 ? ordinal - 3 : 0;
                var row = new ulong[39];
                row[1] = dimension; row[2] = sequence; row[3] = ordinal; row[4] = ordinal;
                row[5] = 8; row[13] = local; row[12] = message; row[14] = other;
                writer.Append(row);
                expected.Add(PortableVectorClock.Commit(new(new(source.JournalId, dimension), sequence),
                    new[] { local, message, other }.Where(edge => edge != 0)
                        .Select(edge => expected[(int)edge - 1])));
                last[dimension] = ordinal;
            }
            var sourcePin = writer.Flush();
            using var heads = MediumJournalVectorArchive.OpenBound(Path.Combine(directory, "vectors"),
                blocks, source, Guid.NewGuid(), genesis.Digest, new byte[32]);
            var minimum = heads.Create();
            var archive = new MediumJournalVectorArchive(source, sourcePin, heads, minimum);
            Assert.Equal(48UL, archive.Extend(48, recordsPerChunk, 4096).LastOrdinal);
            archive = MediumJournalVectorArchive.Recover(source, sourcePin, heads, minimum);
            Assert.Equal(count, archive.Extend(count, recordsPerChunk, 4096).LastOrdinal);
            archive = MediumJournalVectorArchive.Recover(source, sourcePin, heads, minimum);
            for (ulong ordinal = 1; ordinal <= count; ordinal++)
            {
                Assert.True(archive.TryRead(ordinal, out var saved));
                Assert.Equal(expected[(int)ordinal - 1].Encode(), saved!.Encode());
            }
            Assert.False(archive.TryRead(count + 1, out _));
            Assert.Equal(0, blocks.ResidentCount);

            string pagedPath = Path.Combine(directory, "paged");
            Guid archiveId = Guid.NewGuid();
            JournalHeadCheckpoint pagedMinimum;
            using (var paged = MediumJournalBoundaryArchive.Open(pagedPath, JournalStorageAccess.Buffered,
                source, sourcePin, archiveId, genesis.Digest, new byte[32], segmentedPages: segmented))
            {
                pagedMinimum = paged.Checkpoint;
                Assert.Equal(48UL, paged.Extend(48, recordsPerChunk, 4096).LastOrdinal);
            }
            using (var paged = MediumJournalBoundaryArchive.Open(pagedPath, JournalStorageAccess.Buffered,
                source, sourcePin, archiveId, genesis.Digest, new byte[32], pagedMinimum))
            {
                Assert.Equal(48UL, paged.Checkpoint.LastOrdinal);
                Assert.Equal(count, paged.Extend(count, recordsPerChunk, 4096).LastOrdinal);
            }
            using (var paged = MediumJournalBoundaryArchive.Open(pagedPath, JournalStorageAccess.Buffered,
                source, sourcePin, archiveId, genesis.Digest, new byte[32], pagedMinimum))
            {
                Assert.Equal(count, paged.Checkpoint.LastOrdinal);
                for (ulong ordinal = 1; ordinal <= count; ordinal++)
                {
                    var oracle = expected[(int)ordinal - 1];
                    Assert.Equal(oracle.Encode(), paged.Read(ordinal).ToVector().Encode());
                    Assert.Equal(oracle.Counter(1), paged.ReadCounter(ordinal, 1));
                    Assert.Equal(oracle.Counter(64), paged.ReadCounter(ordinal, 64));
                    Assert.Equal(0UL, paged.ReadCounter(ordinal, ulong.MaxValue));
                }
                var queries = Enumerable.Range(1, (int)count).Reverse()
                    .SelectMany(ordinal => new ulong[] { 1, 64, ulong.MaxValue }
                        .Select(dimension => new MediumJournalBoundaryArchive.CounterQuery((ulong)ordinal, dimension)))
                    .Concat(Enumerable.Repeat(new MediumJournalBoundaryArchive.CounterQuery(17, 1), 130))
                    .ToArray();
                var values = paged.ReadCounters(queries);
                Assert.Equal(queries.Select(q => expected[(int)q.Ordinal - 1].Counter(q.Dimension)), values);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
