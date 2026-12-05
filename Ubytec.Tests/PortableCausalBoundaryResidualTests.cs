using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryResidualTests
{
    [Fact]
    public void IsolatedAdditionsAndErasuresDoNotSplitTheAffineSurface()
    {
        var session = Guid.NewGuid();
        var roots = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.FromUniformInterval(session, new(1, (UInt128)(i + 2), 1))).ToArray();
        roots[0] = roots[0].Tick(1000);
        roots[20] = roots[20].ApplyRegionDelta([new(5, 0, 0)]);
        roots[40] = roots[40].Tick(ulong.MaxValue);
        Assert.Null(MediumJournalBoundaryArchive.FitAffineSurface(roots));
        var piecewise = MediumJournalBoundaryArchive.FitPiecewiseTable(new byte[44], roots);
        var residual = MediumJournalBoundaryArchive.FitResidualTable(new byte[44], roots);
        Assert.NotNull(piecewise);
        Assert.NotNull(residual);
        Assert.True(residual!.Length < piecewise!.Length);
        for (int i = 0; i < roots.Length; ++i)
        {
            Assert.Equal(roots[i].ToVector().Encode(),
                MediumJournalBoundaryArchive.RestoreResidualRoot(session, residual, 64, (ulong)i).ToVector().Encode());
            foreach (ulong lane in new[] { 0UL, 1UL, 5UL, (ulong)i + 1, 1000UL, ulong.MaxValue })
                Assert.Equal(roots[i].Counter(lane),
                    MediumJournalBoundaryArchive.ReadResidualCounter(residual, 64, (ulong)i, lane));
        }
        residual[44] = 255;
        Assert.Throws<InvalidDataException>(() =>
            MediumJournalBoundaryArchive.ReadResidualCounter(residual, 64, 0, 1));
    }

    [Fact]
    public void IrregularRowsFallBackWithoutLosingHistory()
    {
        var session = Guid.NewGuid();
        var roots = Enumerable.Range(0, 64).Select(i =>
            PortableCausalBoundary.Empty(session).Tick((ulong)(i * i + 1))).ToArray();
        Assert.Null(MediumJournalBoundaryArchive.FitResidualTable(new byte[44], roots));
    }
}
