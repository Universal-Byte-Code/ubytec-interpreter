using Ubytec.Language.Portable;
using Xunit;
using Row = Ubytec.Language.Portable.PortableCausalTopologyMemo.Row;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryTopologyMemoTests
{
    [Fact]
    public void AffineInstancesSharePlanButNotValuesOrCoordinates()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] a = [new(0, 20, 2), new(3, 21, 3), new(22, 22, 0)];
        Row[] b = [new(100, 160, 6), new(109, 163, 9), new(166, 166, 42)];
        var plan = memo.Compile(a, out var first, out bool miss);
        var shared = memo.Compile(b, out var second, out bool hit);
        Assert.False(miss);
        Assert.True(hit);
        Assert.Same(plan, shared);
        Assert.Equal(0UL, first.Anchor);
        Assert.Equal(100UL, second.Anchor);
        Assert.Equal(3UL, second.Scale);
        for (ulong i = 0; i < 30; ++i)
        {
            Assert.Equal(plan.Counter(first, [2, 5, 7], i),
                shared.Counter(second, [2, 5, 7], 100 + 3 * i));
            Assert.Equal(0UL, shared.Counter(second, [3, 9, 12], 101 + 3 * i));
        }
        Assert.Equal(5UL, plan.Counter(first, [2, 5, 7], 6));
        Assert.Equal(9UL, shared.Counter(second, [3, 9, 12], 118));
    }

    [Fact]
    public void ReplacementCannotConfuseShapesOrInvalidateExistingPlans()
    {
        var memo = new PortableCausalTopologyMemo(1);
        var a = memo.Compile([new(0, 10, 2), new(1, 13, 3)], out var pa, out _);
        var b = memo.Compile([new(0, 10, 2), new(1, 16, 3)], out var pb, out bool hit);
        Assert.False(hit);
        Assert.NotSame(a, b);
        Assert.Equal(0UL, a.Counter(pa, [1, 2], 16));
        Assert.Equal(2UL, b.Counter(pb, [1, 2], 16));
        Assert.NotSame(a, memo.Compile([new(0, 10, 2), new(1, 13, 3)], out _, out hit));
        Assert.False(hit);
    }

    [Fact]
    public void FiniteProgressionsMatchIndependentOracleIncludingWideDomain()
    {
        var memo = new PortableCausalTopologyMemo();
        var rng = new Random(71069);
        foreach (int count in new[] { 0, 1, 8, 64, 65, 129 })
        {
            var rows = new Row[count];
            var values = new ulong[count];
            for (int i = 0; i < count; ++i)
            {
                ulong start = (ulong)rng.Next(100);
                ulong step = (ulong)rng.Next(1, 80);
                rows[i] = new(start, start + step * (ulong)rng.Next(0, 90), step);
                values[i] = (ulong)rng.Next(0, 100);
            }
            var plan = memo.Compile(rows, out var placement, out _);
            for (ulong d = 0; d < 8000; d += 7)
            {
                ulong expected = 0;
                for (int i = 0; i < rows.Length; ++i)
                    if (d >= rows[i].First && d <= rows[i].Last &&
                        (d - rows[i].First) % rows[i].Step == 0)
                        expected = Math.Max(expected, values[i]);
                Assert.Equal(expected, plan.Counter(placement, values, d));
            }
        }
        var wide = memo.Compile([new(0, ulong.MaxValue, 1), new(ulong.MaxValue, ulong.MaxValue, 0)],
            out var p, out _);
        Assert.Equal(9UL, wide.Counter(p, [2, 9], ulong.MaxValue));
        Assert.Equal(2UL, wide.Counter(p, [2, 9], ulong.MaxValue - 1));
        Assert.Throws<ArgumentException>(() => memo.Compile([new(1, 4, 2)], out _, out _));
    }
}
