using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySymbolicJoinTests
{
    [Fact]
    public void FullDomainAndUnsignedLatticeEndpointsAreExact()
    {
        var session = Guid.NewGuid();
        var end = (UInt128)1 << 64;
        var empty = PortableCausalBoundary.Empty(session);
        var full = empty.JoinSymbolic(1, 0, [new(0, end, 2)]);
        Assert.Equal(1L, full.RegionCount);
        Assert.Equal(2UL, full.Counter(ulong.MaxValue));
        Assert.Same(full, full.JoinSymbolic(ulong.MaxValue, 0, [new(0, 2, 1)]));
        var updated = full.JoinSymbolic(ulong.MaxValue, 0, [new(0, 2, 3)]);
        Assert.Equal(3UL, updated.Counter(0));
        Assert.Equal(3UL, updated.Counter(ulong.MaxValue));
        Assert.Equal(2UL, updated.Counter(1));
        Assert.Equal(2UL, updated.Counter(ulong.MaxValue - 1));
        Assert.Equal(CausalRelation.Equal, updated.Compare(full.Join(
            PortableCausalBoundary.FromLatticeIntervals(session, ulong.MaxValue, 0, [new(0, 2, 3)]))));
        Assert.Throws<InvalidDataException>(() => empty.JoinSymbolic(2, 0, [new(0, 2049, 1)]));
    }

    [Fact]
    public void RandomizedSymbolicJoinMatchesOrdinaryJoin()
    {
        var random = new Random(1984);
        var session = Guid.NewGuid();
        for (int trial = 0; trial < 400; ++trial)
        {
            var surface = PortableCausalBoundary.Empty(session);
            for (int j = 0; j < 80; ++j)
                surface = surface.Tick((ulong)random.Next(256));
            ulong stride = (ulong)random.Next(1, 10);
            ulong residue = (ulong)random.Next((int)stride);
            PortableCausalBoundary.UniformInterval[] rows = [
                new(0, (UInt128)random.Next(1, 9), (ulong)random.Next(1, 5)),
                new(10, (UInt128)random.Next(11, 25), (ulong)random.Next(1, 5))
            ];
            var materialized = stride == 1 ? PortableCausalBoundary.FromUniformIntervals(session, rows)
                : PortableCausalBoundary.FromLatticeIntervals(session, stride, residue, rows);
            var expected = surface.Join(materialized);
            var actual = surface.JoinSymbolic(stride, residue, rows);
            Assert.Equal(expected.ToVector().Encode(), actual.ToVector().Encode());
            Assert.Same(actual, actual.JoinSymbolic(stride, residue, rows));
        }
    }

    [Fact]
    public void JointCoverageCanElideARegionThatNeitherParentCoversAlone()
    {
        var session = Guid.NewGuid();
        var a = PortableCausalBoundary.FromUniformInterval(session, new(1, 40, 2));
        var b = PortableCausalBoundary.FromUniformInterval(session, new(40, 80, 2));
        PortableCausalBoundary.UniformInterval[] run = [new(1, 80, 1)];
        Assert.False(a.ProvesCoverage(1, 0, run));
        Assert.False(b.ProvesCoverage(1, 0, run));
        var joined = a.Join(b);
        Assert.True(joined.ProvesCoverage(1, 0, run));
        Assert.Same(joined, joined.JoinSymbolic(1, 0, run));
    }
}
