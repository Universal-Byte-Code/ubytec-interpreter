using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryCompositeTests
{
    private static PortableCompositeCausalBoundary Part(Guid session, ulong step, ulong residue,
        UInt128 start, UInt128 end, ulong value) =>
        new(PortableSymbolicCausalBoundary.Create(session, step, residue, [new(start, end, value)]));

    [Fact]
    public void FullUnsignedDomainWithDifferentParityCountersRemainsSymbolic()
    {
        var session = Guid.NewGuid();
        UInt128 half = (UInt128)1 << 63;
        var even = Part(session, 2, 0, 0, half, 3);
        var odd = Part(session, 2, 1, 0, half, 5);
        var joined = even.TryJoin(odd)!.Value;
        Assert.Equal(2, joined.ComponentCount);
        Assert.Equal(3UL, joined.Counter(0));
        Assert.Equal(5UL, joined.Counter(ulong.MaxValue));
        var ticked = joined.TryTick(ulong.MaxValue)!.Value;
        Assert.Equal(6UL, ticked.Counter(ulong.MaxValue));
        Assert.Equal(3UL, ticked.Counter(ulong.MaxValue - 1));
        Assert.Equal(5UL, joined.Counter(ulong.MaxValue));
        var dense = Part(session, 1, 0, 0, half * 2, 7);
        var collapsed = ticked.TryJoin(dense)!.Value;
        Assert.Equal(1, collapsed.ComponentCount);
        Assert.Equal(7UL, collapsed.Counter(ulong.MaxValue));
    }

    [Fact]
    public void OverlappingLatticesUseMaximumAndTickOnce()
    {
        var session = Guid.NewGuid();
        var a = Part(session, 2, 0, 0, 100, 4);
        var b = Part(session, 3, 0, 0, 100, 7);
        var c = a.TryJoin(b)!.Value;
        Assert.Equal(2, c.ComponentCount);
        Assert.Equal(7UL, c.Counter(6));
        Assert.Equal(4UL, c.Counter(2));
        Assert.Equal(7UL, c.Counter(3));
        Assert.Equal(0UL, c.Counter(1));
        var next = c.TryTick(6)!.Value;
        Assert.Equal(8UL, next.Counter(6));
        Assert.Equal(7UL, c.Counter(6));
        Assert.Equal(a.ToRadix().Join(b.ToRadix()).Tick(6).ToVector().Encode(),
            next.ToRadix().ToVector().Encode());
    }

    [Fact]
    public void ComponentBudgetIsFallbackNotTruncation()
    {
        var session = Guid.NewGuid();
        var state = Part(session, 32, 0, 0, 100, 1);
        var oracle = state.ToRadix();
        for (ulong residue = 1; residue < 8; ++residue)
        {
            var part = Part(session, 32, residue, 0, 100, residue + 1);
            state = state.TryJoin(part)!.Value;
            oracle = oracle.Join(part.ToRadix());
        }
        Assert.Equal(PortableCompositeCausalBoundary.ComponentBudget, state.ComponentCount);
        var extra = Part(session, 32, 8, 0, 100, 9);
        Assert.Null(state.TryJoin(extra));
        Assert.Equal(oracle.ToVector().Encode(), state.ToRadix().ToVector().Encode());
        Assert.Equal(9UL, state.ToRadix().Join(extra.ToRadix()).Counter(8));
    }

    [Fact]
    public void RandomizedJoinsAndTicksMatchRadix()
    {
        var session = Guid.NewGuid();
        var random = new Random(7106);
        for (int trial = 0; trial < 80; ++trial)
        {
            var state = PortableCompositeCausalBoundary.Empty(session);
            var expected = state.ToRadix();
            for (int i = 0; i < 12; ++i)
            {
                ulong step = (ulong)random.Next(1, 10);
                var part = Part(session, step, (ulong)random.Next((int)step),
                    0, (UInt128)random.Next(20, 35), (ulong)random.Next(1, 5));
                var joined = state.TryJoin(part);
                if (joined is null) break;
                state = joined.Value;
                expected = expected.Join(part.ToRadix());
                ulong lane = (ulong)random.Next(200);
                var ticked = state.TryTick(lane);
                if (ticked is not null)
                {
                    state = ticked.Value;
                    expected = expected.Tick(lane);
                }
                Assert.Equal(expected.ToVector().Encode(), state.ToRadix().ToVector().Encode());
            }
        }
    }
}
