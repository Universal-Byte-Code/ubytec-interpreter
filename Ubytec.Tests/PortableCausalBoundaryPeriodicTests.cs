using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryPeriodicTests
{
    [Fact]
    public void CyclicPhaseAndCounterGrowthAreFactoredExactly()
    {
        var session = Guid.NewGuid();
        var roots = Enumerable.Range(0, 96).Select(i =>
        {
            int phase = i % 3, cycle = i / 3;
            return PortableCausalBoundary.FromUniformIntervals(session, [
                new(0, 4, (ulong)(cycle + 1)),
                new((UInt128)(32 + phase * 8), (UInt128)(36 + phase * 8), (ulong)(2 * cycle + phase + 1))
            ]);
        }).ToArray();
        Assert.Null(MediumJournalBoundaryArchive.FitAffineSurface(roots));
        Assert.Null(MediumJournalBoundaryArchive.FitAffineStrips(roots));
        var table = MediumJournalBoundaryArchive.FitPeriodicTable(new byte[44], roots);
        Assert.NotNull(table);
        Assert.Equal(3, (int)table![44]);
        var piece = MediumJournalBoundaryArchive.FitPiecewiseTable(new byte[44], roots);
        Assert.NotNull(piece);
        Assert.True(table.Length < piece!.Length);
        for (int i = 0; i < roots.Length; ++i)
        {
            var row = MediumJournalBoundaryArchive.ReadPeriodicRow(table, 96, (ulong)i);
            Assert.Equal(roots[i].ToVector().Encode(),
                PortableCausalBoundary.FromUniformIntervals(session, row).ToVector().Encode());
            foreach (ulong lane in new[] { 0UL, 4UL, 32UL, 40UL, 48UL, ulong.MaxValue })
                Assert.Equal(roots[i].Counter(lane), MediumJournalBoundaryArchive.StripCounter(row, lane));
        }
        table[44] = 0;
        Assert.Throws<InvalidDataException>(() => MediumJournalBoundaryArchive.ReadPeriodicRow(table, 96, 0));
    }

    [Fact]
    public void PhaseTopologyCanVaryAndIncompleteLastCycleIsExact()
    {
        var session = Guid.NewGuid();
        var roots = Enumerable.Range(0, 65).Select(i =>
        {
            var value = PortableCausalBoundary.Empty(session);
            if (i % 2 == 0) return value;
            return PortableCausalBoundary.FromUniformInterval(session, new(ulong.MaxValue,
                (UInt128)1 << 64, (ulong)(i / 2 + 1)));
        }).ToArray();
        var table = MediumJournalBoundaryArchive.FitPeriodicTable(new byte[44], roots);
        Assert.NotNull(table);
        Assert.Equal(2, (int)table![44]);
        for (int i = 0; i < roots.Length; ++i)
            Assert.Equal(CausalRelation.Equal, roots[i].Compare(PortableCausalBoundary.FromUniformIntervals(session,
                MediumJournalBoundaryArchive.ReadPeriodicRow(table, 65, (ulong)i))));
        roots[32] = roots[32].Tick(17);
        Assert.Null(MediumJournalBoundaryArchive.FitPeriodicTable(new byte[44], roots));
    }
}
