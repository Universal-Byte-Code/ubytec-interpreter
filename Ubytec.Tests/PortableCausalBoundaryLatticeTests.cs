using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryLatticeTests
{
    [Fact]
    public void SparseArithmeticProgressionBecomesOneDenseAffineRegion()
    {
        var session = Guid.NewGuid();
        var roots = new PortableCausalBoundary[64];
        var current = PortableCausalBoundary.Empty(session);
        for (ulong i = 0; i < 128; ++i) current = current.Tick(7 * i + 3);
        for (int i = 0; i < roots.Length; ++i)
            roots[i] = current = current.Tick(7 * (128UL + (ulong)i) + 3);
        Assert.Null(MediumJournalBoundaryArchive.FitAffineStrips(roots));
        var table = MediumJournalBoundaryArchive.FitLatticeTable(new byte[44], roots);
        Assert.NotNull(table);
        Assert.True(table!.Length < 64);
        for (int i = 0; i < roots.Length; ++i)
        {
            var row = MediumJournalBoundaryArchive.ReadLatticeRow(table, 64, (ulong)i);
            Assert.Equal(7UL, row.Stride);
            Assert.Equal(3UL, row.Residue);
            Assert.Equal(roots[i].ToVector().Encode(), row.Restore(session).ToVector().Encode());
            for (ulong lane = 0; lane < 1400; ++lane)
                Assert.Equal(roots[i].Counter(lane), row.Counter(lane));
        }
        roots[32] = roots[32].Tick(4);
        Assert.Null(MediumJournalBoundaryArchive.FitLatticeTable(new byte[44], roots));
    }

    [Fact]
    public void LatticeAtUnsignedBoundaryAndExpansionPolicyAreExact()
    {
        var session = Guid.NewGuid();
        ulong stride = ulong.MaxValue;
        var roots = Enumerable.Range(0, 8).Select(i =>
            PortableCausalBoundary.Empty(session).ApplyRegionDelta([
                new(0, 0, (ulong)i + 1), new(ulong.MaxValue, 0, (ulong)i + 1)
            ])).ToArray();
        var table = MediumJournalBoundaryArchive.FitLatticeTable(new byte[44], roots);
        Assert.NotNull(table);
        var row = MediumJournalBoundaryArchive.ReadLatticeRow(table!, 8, 7);
        Assert.Equal(stride, row.Stride);
        Assert.Equal(8UL, row.Counter(0));
        Assert.Equal(8UL, row.Counter(ulong.MaxValue));
        Assert.Equal(0UL, row.Counter(1));
        Assert.Equal(CausalRelation.Equal, roots[7].Compare(row.Restore(session)));
        var invalid = MediumJournalBoundaryArchive.EncodeLatticeTable(new byte[44], stride, 0,
            [new(0, 3, 1, 0, 0, 0)]);
        Assert.Throws<InvalidDataException>(() => MediumJournalBoundaryArchive.ReadLatticeRow(invalid, 8, 0));
        var excessive = MediumJournalBoundaryArchive.EncodeLatticeTable(new byte[44], 2, 0,
            [new(0, 2049, 1, 0, 0, 0)]);
        Assert.Throws<InvalidDataException>(() => MediumJournalBoundaryArchive.ReadLatticeRow(excessive, 8, 0));
    }
}
