using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryGeometryTests
{
    [Fact]
    public void TriangularHistoryIsOneExactAffineSurface()
    {
        var session = Guid.NewGuid();
        var roots = new PortableCausalBoundary[512];
        var current = PortableCausalBoundary.Empty(session);
        for (int i = 0; i < roots.Length; ++i) roots[i] = current = current.Tick((ulong)i + 1);
        Assert.True(roots[1].TryUniformInterval(out var two));
        Assert.Equal((UInt128)1, two.Start);
        Assert.Equal((UInt128)3, two.End);
        var fit = MediumJournalBoundaryArchive.FitAffineSurface(roots);
        Assert.NotNull(fit);
        var table = MediumJournalBoundaryArchive.EncodeAffineTable(new byte[44], fit!);
        Assert.Equal(50, table.Length);
        var decoded = MediumJournalBoundaryArchive.DecodeAffineTable(table, (ulong)roots.Length);
        for (int i = 0; i < roots.Length; ++i)
        {
            var row = decoded.Row((ulong)i);
            Assert.Equal(roots[i].ToVector().Encode(),
                PortableCausalBoundary.FromUniformInterval(session, row).ToVector().Encode());
            Assert.Equal(1UL, MediumJournalBoundaryArchive.GeometricCounter(row, (ulong)i + 1));
            Assert.Equal(0UL, MediumJournalBoundaryArchive.GeometricCounter(row, (ulong)i + 2));
        }
        roots[200] = roots[200].Tick(1);
        Assert.Null(MediumJournalBoundaryArchive.FitAffineSurface(roots));
    }

    [Fact]
    public void EntireU64DomainAndDescendingCountersRemainExact()
    {
        var session = Guid.NewGuid();
        UInt128 end = (UInt128)1 << 64;
        var roots = Enumerable.Range(0, 16).Select(i =>
            PortableCausalBoundary.FromUniformInterval(session, new(0, end, ulong.MaxValue - (ulong)i))).ToArray();
        var fit = MediumJournalBoundaryArchive.FitAffineSurface(roots);
        Assert.NotNull(fit);
        var table = MediumJournalBoundaryArchive.EncodeAffineTable(new byte[44], fit!);
        var restored = MediumJournalBoundaryArchive.DecodeAffineTable(table, 16);
        Assert.Equal(ulong.MaxValue - 15, restored.Row(15).Counter);
        Assert.Equal(1L, PortableCausalBoundary.FromUniformInterval(session, restored.Row(15)).RegionCount);
        Assert.Equal(ulong.MaxValue - 15, MediumJournalBoundaryArchive.GeometricCounter(restored.Row(15), ulong.MaxValue));
        var overflowing = MediumJournalBoundaryArchive.EncodeAffineTable(new byte[44],
            new MediumJournalBoundaryArchive.AffineSurface(0, 1, ulong.MaxValue, 0, 0, 1));
        Assert.Throws<InvalidDataException>(() => MediumJournalBoundaryArchive.DecodeAffineTable(overflowing, 2));
    }

    [Fact]
    public void DisjointNonuniformAndNonaffineRowsAreNotAdmitted()
    {
        var session = Guid.NewGuid();
        var a = PortableCausalBoundary.Empty(session).Tick(0).Tick(2);
        Assert.False(a.TryUniformInterval(out _));
        var b = a.Tick(1).Tick(1);
        Assert.False(b.TryUniformInterval(out _));
        var roots = new[] { PortableCausalBoundary.Empty(session).Tick(1),
            PortableCausalBoundary.Empty(session).Tick(2), PortableCausalBoundary.Empty(session).Tick(4) };
        Assert.Null(MediumJournalBoundaryArchive.FitAffineSurface(roots));
        Assert.Throws<InvalidDataException>(() =>
            PortableCausalBoundary.FromUniformInterval(session, new(1, 1, 0)));
    }
}
