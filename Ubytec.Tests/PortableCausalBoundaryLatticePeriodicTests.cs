using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryLatticePeriodicTests
{
    [Fact]
    public void IndependentPhaseTransformsRecoverSparseAndDenseHistories()
    {
        var session = Guid.NewGuid();
        var roots = new PortableCausalBoundary[95];
        for (int i = 0; i < roots.Length; ++i)
        {
            int phase = i % 3, cycle = i / 3;
            if (phase == 2)
                roots[i] = PortableCausalBoundary.FromUniformInterval(session,
                    new(0, (UInt128)(64 + cycle), (ulong)cycle + 1));
            else
                roots[i] = PortableCausalBoundary.FromLatticeIntervals(session,
                    phase == 0 ? 7UL : 11UL, phase == 0 ? 3UL : 5UL,
                    [new(0, (UInt128)(64 + cycle), (ulong)cycle + 1)]);
        }
        Assert.Null(MediumJournalBoundaryArchive.FitLatticeTable(new byte[44], roots));
        Assert.Null(MediumJournalBoundaryArchive.FitPeriodicTable(new byte[44], roots));
        var table = MediumJournalBoundaryArchive.FitLatticePeriodicTable(new byte[44], roots);
        Assert.NotNull(table);
        Assert.Equal(3, (int)table![44]);
        Assert.True(table.Length < 90);
        for (int i = 0; i < roots.Length; ++i)
        {
            var row = MediumJournalBoundaryArchive.ReadLatticePeriodicRow(table, 95, (ulong)i);
            Assert.Equal(roots[i].ToVector().Encode(), row.Restore(session).ToVector().Encode());
            for (ulong lane = 0; lane < 1200; ++lane)
                Assert.Equal(roots[i].Counter(lane), row.Counter(lane));
        }
        roots[31] = roots[31].Tick(2);
        Assert.Null(MediumJournalBoundaryArchive.FitLatticePeriodicTable(new byte[44], roots));
        table[44] = 0;
        Assert.Throws<InvalidDataException>(() =>
            MediumJournalBoundaryArchive.ReadLatticePeriodicRow(table, 95, 0));
    }

    [Fact]
    public void DecoderRejectsOutOfRangeTransformEvenInUnselectedPhase()
    {
        var table = MediumJournalBoundaryArchive.EncodeLatticePeriodicTable(new byte[44], [
            new(1, 0, [new(0, 1, 1, 0, 0, 0)]),
            new(ulong.MaxValue, 0, [new(0, 3, 1, 0, 0, 0)])
        ]);
        Assert.Throws<InvalidDataException>(() =>
            MediumJournalBoundaryArchive.ReadLatticePeriodicRow(table, 8, 0));
    }
}
