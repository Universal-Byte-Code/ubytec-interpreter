using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryMixedTests
{
    private static PortableSymbolicCausalBoundary Part(Guid session, ulong step, ulong residue,
        UInt128 length, ulong counter) =>
        PortableSymbolicCausalBoundary.Create(session, step, residue, [new(0, length, counter)]);

    [Fact]
    public void NinthComponentSpillsWithoutExpandingRetainedLattices()
    {
        var session = Guid.NewGuid();
        var mixed = PortableMixedCausalBoundary.Empty(session);
        var oracle = PortableCausalBoundary.Empty(session);
        for (ulong i = 0; i < 12; ++i)
        {
            var part = Part(session, 32, i, 128, i + 1);
            mixed = mixed.TryJoin(part)!.Value;
            oracle = oracle.Join(part.ToRadix());
        }
        Assert.Equal(8, mixed.SymbolicComponents);
        Assert.True(mixed.RadixRegions > 0);
        Assert.Equal(CausalRelation.Equal, oracle.Compare(mixed.ToRadix()));
        var previous = mixed;
        foreach (ulong lane in new ulong[] { 0, 8, 39, 43, ulong.MaxValue })
        {
            mixed = mixed.Tick(lane);
            oracle = oracle.Tick(lane);
            Assert.Equal(oracle.Counter(lane), mixed.Counter(lane));
        }
        Assert.Equal(1UL, previous.Counter(0));
        Assert.Equal(CausalRelation.Equal, oracle.Compare(mixed.ToRadix()));
    }

    [Fact]
    public void HugeRetainedLatticesNeedNotMaterializeToSpillOrTick()
    {
        var session = Guid.NewGuid();
        var mixed = PortableMixedCausalBoundary.Empty(session);
        UInt128 length = (UInt128)1 << 60;
        for (ulong i = 0; i < 8; ++i)
            mixed = mixed.TryJoin(Part(session, 16, i, length, i + 1))!.Value;
        Assert.Null(mixed.TryJoin(Part(session, 16, 8, length, 9)));
        mixed = mixed.TryJoin(Part(session, 16, 8, 4, 9))!.Value;
        Assert.Equal(8, mixed.SymbolicComponents);
        Assert.Equal(9UL, mixed.Counter(8));
        Assert.Equal(8UL, mixed.Counter(ulong.MaxValue - 8));
        var ticked = mixed.Tick(ulong.MaxValue - 8);
        Assert.Equal(9UL, ticked.Counter(ulong.MaxValue - 8));
        Assert.Equal(8UL, mixed.Counter(ulong.MaxValue - 8));
    }

    [Fact]
    public void RandomMixedOperationsAgreeWithRadix()
    {
        var session = Guid.NewGuid();
        var rng = new Random(71062);
        var mixed = PortableMixedCausalBoundary.Empty(session);
        var expected = PortableCausalBoundary.Empty(session);
        for (int i = 0; i < 100; ++i)
        {
            ulong stride = (ulong)rng.Next(1, 25);
            var part = Part(session, stride, (ulong)rng.Next((int)stride),
                (UInt128)rng.Next(1, 120), (ulong)rng.Next(1, 50));
            mixed = mixed.TryJoin(part)!.Value;
            expected = expected.Join(part.ToRadix());
            ulong lane = (ulong)rng.Next(1000);
            mixed = mixed.Tick(lane);
            expected = expected.Tick(lane);
            Assert.Equal(expected.Counter(lane), mixed.Counter(lane));
            Assert.Equal(CausalRelation.Equal, expected.Compare(mixed.ToRadix()));
        }
    }
}
