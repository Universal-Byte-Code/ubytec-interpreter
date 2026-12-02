using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySymbolicTransformTests
{
    [Fact]
    public void HugeComplementaryLatticesBecomeOneDenseInterval()
    {
        var session = Guid.NewGuid();
        UInt128 half = (UInt128)1 << 63;
        var even = PortableSymbolicCausalBoundary.Create(session, 2, 0, [new(0, half, 5)]);
        var odd = PortableSymbolicCausalBoundary.Create(session, 2, 1, [new(0, half, 5)]);
        var joined = even.TryJoin(odd);
        Assert.NotNull(joined);
        Assert.Equal(1UL, joined!.Stride);
        Assert.Equal(1, joined.Runs.Length);
        Assert.Equal(half * 2, joined.Runs[0].End);
        Assert.Equal(5UL, joined.Counter(ulong.MaxValue));
        Assert.Same(joined, joined.TryJoin(even));
        Assert.Same(joined, odd.TryJoin(joined));
    }

    [Fact]
    public void InclusionHandlesSingletonsCountersAndGaps()
    {
        var session = Guid.NewGuid();
        var dense = PortableSymbolicCausalBoundary.Create(session, 2, 0,
            [new(0, 8, 3), new(9, 20, 2)]);
        var subset = PortableSymbolicCausalBoundary.Create(session, 4, 0,
            [new(0, 4, 3), new(5, 10, 2)]);
        Assert.Same(dense, dense.TryJoin(subset));
        var higher = PortableSymbolicCausalBoundary.Create(session, 4, 0, [new(0, 4, 4)]);
        var updated = dense.TryJoin(higher);
        Assert.NotNull(updated);
        Assert.Equal(dense.ToRadix().Join(higher.ToRadix()).ToVector().Encode(),
            updated!.ToRadix().ToVector().Encode());
        var singleton = PortableSymbolicCausalBoundary.Create(session, 1, 0, [new(6, 7, 2)]);
        Assert.Same(dense, dense.TryJoin(singleton));
        var ticked = subset.TryTick(2);
        Assert.NotNull(ticked);
        Assert.Equal(2UL, ticked!.Stride);
        Assert.Equal(subset.ToRadix().Tick(2).ToVector().Encode(), ticked.ToRadix().ToVector().Encode());
    }

    [Fact]
    public void RandomizedDifferentCoordinatesNeverChangeThePointwiseUnion()
    {
        var session = Guid.NewGuid();
        var random = new Random(7105);
        for (int i = 0; i < 1000; ++i)
        {
            ulong a = (ulong)random.Next(1, 12), b = (ulong)random.Next(1, 12);
            var left = PortableSymbolicCausalBoundary.Create(session, a, (ulong)random.Next((int)a),
                [new(0, (UInt128)random.Next(1, 12), (ulong)random.Next(1, 4))]);
            var right = PortableSymbolicCausalBoundary.Create(session, b, (ulong)random.Next((int)b),
                [new(0, (UInt128)random.Next(1, 12), (ulong)random.Next(1, 4))]);
            var joined = left.TryJoin(right);
            if (joined is not null)
                Assert.Equal(left.ToRadix().Join(right.ToRadix()).ToVector().Encode(),
                    joined.ToRadix().ToVector().Encode());
            var reverse = right.TryJoin(left);
            if (reverse is not null)
                Assert.Equal(left.ToRadix().Join(right.ToRadix()).ToVector().Encode(),
                    reverse.ToRadix().ToVector().Encode());
        }
    }
}
