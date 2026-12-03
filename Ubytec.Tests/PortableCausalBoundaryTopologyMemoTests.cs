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

    [Fact]
    public void CompiledMeetIsExactAndReusableAcrossAffinePlacements()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] rows = [new(0, 100, 4), new(1, 100, 3), new(2, 98, 6), new(3, 99, 8)];
        var plan = memo.Compile(rows, out var placement, out _);
        var meet = plan.CompileMeet(2, out bool hit);
        Assert.False(hit);
        Assert.Same(meet, plan.CompileMeet(2, out hit));
        Assert.True(hit);
        var shifted = rows.Select(r => new Row(1000 + 7 * r.First, 1000 + 7 * r.Last, 7 * r.Step)).ToArray();
        var shared = memo.Compile(shifted, out var shiftedPlacement, out hit);
        Assert.True(hit);
        Assert.Same(meet, shared.CompileMeet(2, out hit));
        Assert.True(hit);
        for (ulong d = 0; d < 120; ++d)
            foreach (ulong[] values in new ulong[][] { [2, 8, 5, 1], [99, 0, 2, 50], [0, 0, 7, 9] })
            {
                ulong expected = meet.CounterGeneric(placement, values, d);
                Assert.Equal(expected, meet.Counter(placement, values, d));
                Assert.Equal(expected, meet.Counter(shiftedPlacement, values, 1000 + 7 * d));
                Assert.Equal(0UL, meet.Counter(shiftedPlacement, values, 1001 + 7 * d));
            }
        Assert.NotSame(meet, plan.CompileMeet(1, out hit));
        Assert.False(hit);
        Assert.Equal(0UL, plan.CompileMeet(0, out _).Counter(placement, [1, 2, 3, 4], 4));
        ulong[] joined = new ulong[4];
        plan.JoinValues([1, 9, 0, 7], [5, 1, 2, 7], joined);
        Assert.Equal(new ulong[] { 5, 9, 2, 7 }, joined);
        plan.JoinValues(joined, [1, 10, 0, 8], joined);
        Assert.Equal(new ulong[] { 5, 10, 2, 8 }, joined);
    }

    [Fact]
    public void CompiledMeetMatchesRandomFiniteProgressionsAndWidePeriods()
    {
        var memo = new PortableCausalTopologyMemo();
        var rng = new Random(71071);
        for (int trial = 0; trial < 96; ++trial)
        {
            int count = trial % 8 == 0 ? 70 : rng.Next(2, 25);
            var rows = new Row[count];
            var values = new ulong[count];
            for (int i = 0; i < count; ++i)
            {
                ulong start = (ulong)rng.Next(100);
                ulong step = (ulong)rng.Next(1, 90);
                rows[i] = new(start, start + step * (ulong)rng.Next(0, 50), step);
                values[i] = (ulong)rng.Next(0, 100);
            }
            var plan = memo.Compile(rows, out var placement, out _);
            int split = count / 2;
            var meet = plan.CompileMeet(split, out _);
            for (ulong d = 0; d < 4500; d += 11)
                Assert.Equal(meet.CounterGeneric(placement, values, d), meet.Counter(placement, values, d));
        }
        ulong a = ulong.MaxValue - 2, b = ulong.MaxValue - 4;
        var wide = memo.Compile([new(0, a, a), new(0, b, b), new(ulong.MaxValue, ulong.MaxValue, 0)],
            out var p, out _);
        var intersection = wide.CompileMeet(1, out _);
        Assert.Equal(1, intersection.IntersectionCount);
        Assert.Equal(5UL, intersection.Counter(p, [7, 5, 9], 0));
        Assert.Equal(0UL, intersection.Counter(p, [7, 5, 9], a));
        Assert.Equal(0UL, intersection.Counter(p, [7, 5, 9], ulong.MaxValue));
    }
}
