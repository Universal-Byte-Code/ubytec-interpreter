using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryStripTests
{
    [Fact]
    public void MultipleMovingAndAffineRegionsAreExact()
    {
        var session = Guid.NewGuid();
        var roots = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromUniformIntervals(session, [
                new(0, (UInt128)(i + 1), 1),
                new((UInt128)(128 + i), (UInt128)(132 + i), 2),
                new(256, 258, (ulong)(i + 3))
            ])).ToArray();
        Assert.Null(MediumJournalBoundaryArchive.FitAffineSurface(roots));
        var fit = MediumJournalBoundaryArchive.FitAffineStrips(roots);
        Assert.NotNull(fit);
        Assert.Equal(3, fit!.Length);
        var bytes = MediumJournalBoundaryArchive.EncodeStripTable(new byte[44], fit);
        Assert.True(bytes.Length <= 70);
        var decoded = MediumJournalBoundaryArchive.DecodeStripTable(bytes, (ulong)roots.Length);
        for (int i = 0; i < roots.Length; ++i)
        {
            var row = MediumJournalBoundaryArchive.StripRow(decoded, (ulong)i);
            Assert.Equal(roots[i].ToVector().Encode(),
                PortableCausalBoundary.FromUniformIntervals(session, row).ToVector().Encode());
            for (ulong lane = 0; lane < 260; ++lane)
                Assert.Equal(roots[i].Counter(lane), MediumJournalBoundaryArchive.StripCounter(row, lane));
        }
        roots[32] = roots[32].Tick(1000);
        Assert.Null(MediumJournalBoundaryArchive.FitAffineStrips(roots));
    }

    [Fact]
    public void UpperEndpointAndAdversarialCrossingAreChecked()
    {
        var session = Guid.NewGuid();
        UInt128 end = (UInt128)1 << 64;
        var huge = PortableCausalBoundary.FromUniformIntervals(session, [
            new(0, end - 1, 3), new(end - 1, end, 4)
        ]);
        var runs = huge.TryUniformIntervals(2);
        Assert.NotNull(runs);
        Assert.Equal(2, runs!.Length);
        Assert.Equal(4UL, MediumJournalBoundaryArchive.StripCounter(runs, ulong.MaxValue));
        Assert.Equal(3UL, MediumJournalBoundaryArchive.StripCounter(runs, ulong.MaxValue - 1));
        var invalid = MediumJournalBoundaryArchive.EncodeStripTable(new byte[44], [
            new(0, 3, 1, 0, 2, 0), new(5, 6, 2, 0, 0, 0)
        ]);
        Assert.Throws<InvalidDataException>(() => MediumJournalBoundaryArchive.DecodeStripTable(invalid, 3));
        Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.FromUniformIntervals(session,
            [new(0, 2, 1), new(1, 3, 2)]));
    }
}
