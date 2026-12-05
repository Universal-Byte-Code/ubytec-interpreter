using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryPiecewiseTests
{
    [Fact]
    public void IsolatedExceptionAndChangingSlopesPreserveAllRows()
    {
        var session = Guid.NewGuid();
        var roots = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromUniformInterval(session, new(1, (UInt128)(i < 40 ? i + 2 : 42 + (i - 40) * 2), 1))).ToArray();
        roots[20] = roots[20].Tick(1000);
        Assert.Null(MediumJournalBoundaryArchive.FitAffineSurface(roots));
        Assert.Null(MediumJournalBoundaryArchive.FitAffineStrips(roots));
        var table = MediumJournalBoundaryArchive.FitPiecewiseTable(new byte[44], roots);
        Assert.NotNull(table);
        Assert.True(table!.Length < 140);
        for (int i = 0; i < roots.Length; ++i)
        {
            var row = MediumJournalBoundaryArchive.ReadPiecewiseRow(table, 64, (ulong)i);
            Assert.Equal(roots[i].ToVector().Encode(),
                PortableCausalBoundary.FromUniformIntervals(session, row).ToVector().Encode());
            Assert.Equal(roots[i].Counter(1000), MediumJournalBoundaryArchive.StripCounter(row, 1000));
        }
        table[46] = 0; // invalid exclusive row end
        Assert.Throws<InvalidDataException>(() =>
            MediumJournalBoundaryArchive.ReadPiecewiseRow(table, 64, 0));
    }

    [Fact]
    public void EmptyAndNonemptyPiecesUseNoPageDependencies()
    {
        var session = Guid.NewGuid();
        var empty = PortableCausalBoundary.Empty(session);
        var roots = new[] { empty, empty, empty.Tick(1), empty.Tick(1).Tick(2), empty };
        var table = MediumJournalBoundaryArchive.FitPiecewiseTable(new byte[44], roots);
        Assert.NotNull(table);
        for (int i = 0; i < roots.Length; ++i)
            Assert.Equal(CausalRelation.Equal, roots[i].Compare(PortableCausalBoundary.FromUniformIntervals(session,
                MediumJournalBoundaryArchive.ReadPiecewiseRow(table!, (ulong)roots.Length, (ulong)i))));
    }
}
