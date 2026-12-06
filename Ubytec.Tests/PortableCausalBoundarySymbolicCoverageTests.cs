using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySymbolicCoverageTests
{
    [Fact]
    public void FullUnsignedDomainAndSparseGapsAreExact()
    {
        var session = Guid.NewGuid();
        var end = (UInt128)1 << 64;
        var full = PortableCausalBoundary.FromUniformInterval(session, new(0, end, 2));
        Assert.True(full.ProvesCoverage(1, 0, [new(0, end, 2)]));
        Assert.True(full.ProvesCoverage(ulong.MaxValue, 0, [new(0, 2, 2)]));
        Assert.False(full.ProvesCoverage(1, 0, [new(0, end, 3)]));
        var sparse = PortableCausalBoundary.FromLatticeIntervals(session, 7, 3, [new(0, 20, 2)]);
        Assert.True(sparse.ProvesCoverage(7, 3, [new(0, 20, 2)]));
        Assert.False(sparse.ProvesCoverage(1, 0, [new(3, 5, 1)]));
        Assert.False(sparse.ProvesCoverage(7, 3, [new(0, 21, 2)]));
        Assert.False(sparse.ProvesCoverage(7, 4, [new(0, 20, 1)]));
        Assert.False(sparse.ProvesCoverage(7, 3, [new(0, 20, 3)]));
        Assert.True(sparse.ProvesCoverage(1, 0, [PortableCausalBoundary.UniformInterval.Empty]));
        var edge = PortableCausalBoundary.Empty(session).Tick(ulong.MaxValue);
        Assert.True(edge.ProvesCoverage(ulong.MaxValue, 0, [new(1, 2, 1)]));
        Assert.False(edge.ProvesCoverage(ulong.MaxValue, 0, [new(0, 2, 1)]));
    }

    [Fact]
    public void RandomizedProofMatchesIndependentPointwiseOracle()
    {
        var random = new Random(0x53266);
        var session = Guid.NewGuid();
        for (int trial = 0; trial < 400; ++trial)
        {
            var surface = PortableCausalBoundary.Empty(session);
            for (int i = 0; i < 128; ++i)
                if (random.Next(3) != 0)
                    surface = surface.Join(PortableCausalBoundary.FromUniformInterval(session,
                        new((UInt128)i, (UInt128)i + 1, (ulong)random.Next(1, 5))));
            ulong stride = (ulong)random.Next(1, 9);
            ulong residue = (ulong)random.Next((int)stride);
            ulong start = (ulong)random.Next(0, 12);
            ulong end = start + (ulong)random.Next(1, 12);
            ulong counter = (ulong)random.Next(1, 5);
            bool expected = true;
            for (ulong q = start; q < end; ++q)
                expected &= surface.Counter(q * stride + residue) >= counter;
            Assert.Equal(expected, surface.ProvesCoverage(stride, residue, [new(start, end, counter)]));
        }
    }
}
