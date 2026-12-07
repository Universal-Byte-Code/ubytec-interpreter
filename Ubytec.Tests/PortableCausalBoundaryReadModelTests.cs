using System.Security.Cryptography;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryReadModelTests
{
    [Fact]
    public void DirectEvaluatorMatchesFullRowsAcrossGeometryFamilies()
    {
        var session = Guid.NewGuid();
        var roots = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromUniformInterval(session, new(1, (UInt128)(i + 2), 1))).ToArray();
        void Check(byte[]? table, PortableCausalBoundary[] expected)
        {
            Assert.NotNull(table);
            for (int i = 0; i < expected.Length; ++i)
                for (ulong lane = 0; lane < 100; ++lane)
                    Assert.Equal(expected[i].Counter(lane), MediumJournalBoundaryArchive.EvaluateGeometryCounter(
                        table!, (ulong)expected.Length, (ulong)i, lane));
        }
        Check(MediumJournalBoundaryArchive.EncodeAffineTable(new byte[44],
            MediumJournalBoundaryArchive.FitAffineSurface(roots)!), roots);
        var strips = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromUniformIntervals(session, [
                new(0, 4, (ulong)i + 1), new(16, 20, 2), new(32, 36, 3)
            ])).ToArray();
        Check(MediumJournalBoundaryArchive.EncodeStripTable(new byte[44],
            MediumJournalBoundaryArchive.FitAffineStrips(strips)!), strips);
        var periodic = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromUniformInterval(session, new((UInt128)(i % 3 * 8),
                (UInt128)(i % 3 * 8 + 4), (ulong)(i / 3 + 1)))).ToArray();
        Check(MediumJournalBoundaryArchive.FitPeriodicTable(new byte[44], periodic), periodic);
        var lattice = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromLatticeIntervals(session, 3, 1, [new(0, 20, (ulong)i + 1)])).ToArray();
        Check(MediumJournalBoundaryArchive.FitLatticeTable(new byte[44], lattice), lattice);
        var mixed = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromLatticeIntervals(session, i % 2 == 0 ? 3UL : 5UL,
                i % 2 == 0 ? 1UL : 2UL, [new(0, 20, (ulong)(i / 2 + 1))])).ToArray();
        Check(MediumJournalBoundaryArchive.FitLatticePeriodicTable(new byte[44], mixed), mixed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WarmModelNeverBypassesAuthenticatedStorage(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-read-model-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var blocks = new FileJournalBlockStore(Path.Combine(directory, "source-blocks"), access);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, new byte[32]);
            var genesis = source.Create();
            using var journal = new PublicJournalWriter(source, genesis, directory, access, 256);
            for (ulong i = 1; i <= 64; ++i)
            {
                var row = new ulong[39];
                row[1] = 1; row[2] = i; row[3] = i; row[4] = i; row[5] = 8; row[13] = i - 1;
                journal.Append(row);
            }
            string path = Path.Combine(directory, "archive");
            using var archive = MediumJournalBoundaryArchive.Open(path, access, source,
                journal.Flush(), Guid.NewGuid(), genesis.Digest, new byte[32]);
            archive.Extend(64, 64, 4096);
            Assert.Equal(17UL, archive.ReadCounter(17, 1));
            Assert.Equal(19UL, archive.ReadCounter(19, 1));
            Assert.Equal(19UL, archive.Read(19).Counter(1));
            Assert.Equal(new ulong[] { 19, 17, 0, 19 }, archive.ReadCounters([
                new(19, 1), new(17, 1), new(19, 2), new(19, 1)
            ]));
            Assert.Empty(archive.ReadCounters([]));
            Assert.Throws<ArgumentOutOfRangeException>(() => archive.ReadCounters([new(65, 1)]));
            string table = Directory.GetFiles(Path.Combine(path, "blocks"), "*.block")
                .Single(file => File.ReadAllBytes(file).AsSpan().StartsWith("VBP7"u8));
            byte[] bytes = File.ReadAllBytes(table);
            bytes[^1] ^= 1;
            File.WriteAllBytes(table, bytes);
            Assert.Throws<CryptographicException>(() => archive.ReadCounter(19, 1));
            Assert.Throws<CryptographicException>(() => archive.ReadCounters([new(19, 1), new(17, 1)]));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
