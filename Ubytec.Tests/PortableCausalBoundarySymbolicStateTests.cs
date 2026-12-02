using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySymbolicStateTests
{
    [Fact]
    public void InlineAndMultiRunTicksNormalizeAcrossBothNeighbors()
    {
        var session = Guid.NewGuid();
        var state = PortableSymbolicCausalBoundary.Create(session, 1, 0,
            [new(0, 3, 2), new(3, 4, 1), new(4, 8, 2)]);
        var merged = state.TryTick(3);
        Assert.NotNull(merged);
        Assert.Single(merged!.Runs.ToArray());
        Assert.Equal(new PortableCausalBoundary.UniformInterval(0, 8, 2), merged.Runs[0]);
        Assert.Equal(1UL, state.Counter(3));
        Assert.Equal(2UL, merged.Counter(3));

        var gaps = PortableSymbolicCausalBoundary.Create(session, 1, 0,
            [new(0, 2, 1), new(3, 5, 1)]);
        var filled = gaps.TryTick(2);
        Assert.NotNull(filled);
        Assert.Equal(new PortableCausalBoundary.UniformInterval(0, 5, 1), filled!.Runs[0]);
        Assert.Equal(1, filled.Runs.Length);
        Assert.Same(filled, filled.TryJoin(gaps));
        var end = (UInt128)1 << 64;
        var high = PortableSymbolicCausalBoundary.Create(session, 1, 0,
            [new(end - 2, end, 1)]);
        Assert.Equal(2UL, high.TryTick(ulong.MaxValue)!.Counter(ulong.MaxValue));
        var overflow = PortableSymbolicCausalBoundary.Create(session, 1, 0,
            [new(0, 1, ulong.MaxValue)]);
        Assert.Throws<OverflowException>(() => overflow.TryTick(0));
    }

    [Fact]
    public void SpecializedTicksAndStackSweepMatchRadixAcrossArbitraryRuns()
    {
        var session = Guid.NewGuid();
        var random = new Random(7104);
        for (int trial = 0; trial < 400; ++trial)
        {
            var radix = PortableCausalBoundary.Empty(session);
            for (int i = 0; i < 32; ++i)
                if (random.Next(3) != 0)
                    for (int n = random.Next(1, 4); n > 0; --n)
                        radix = radix.Tick((ulong)i);
            var runs = radix.TryUniformIntervals(32)!;
            var state = PortableSymbolicCausalBoundary.Create(session, 1, 0, runs);
            for (ulong lane = 0; lane < 34; ++lane)
            {
                var next = state.TryTick(lane);
                var oracle = radix.Tick(lane);
                if (next is not null)
                    Assert.Equal(oracle.ToVector().Encode(), next.ToRadix().ToVector().Encode());
                else
                    Assert.True(oracle.TryUniformIntervals(PortableSymbolicCausalBoundary.RunBudget) is null);
            }
            var other = PortableSymbolicCausalBoundary.Create(session, 1, 0,
                [new(3, 12, 2), new(20, 33, 1)]);
            var joined = state.TryJoin(other);
            var expected = radix.Join(other.ToRadix());
            if (joined is not null)
                Assert.Equal(expected.ToVector().Encode(), joined.ToRadix().ToVector().Encode());
            else
                Assert.Null(expected.TryUniformIntervals(PortableSymbolicCausalBoundary.RunBudget));
        }
    }

    [Fact]
    public void FullDomainJoinsAndTicksDoNotExpandIndividuals()
    {
        var session = Guid.NewGuid();
        var end = (UInt128)1 << 64;
        var full = PortableSymbolicCausalBoundary.Create(session, 1, 0, [new(0, end, 2)]);
        var middle = full.TryTick(17);
        Assert.NotNull(middle);
        Assert.Equal(3, middle!.Runs.Length);
        Assert.Equal(3UL, middle.Counter(17));
        Assert.Equal(2UL, middle.Counter(18));
        Assert.Equal(2UL, middle.Counter(ulong.MaxValue));
        var last = middle.TryTick(ulong.MaxValue);
        Assert.NotNull(last);
        Assert.Equal(3UL, last!.Counter(ulong.MaxValue));
        Assert.Equal(CausalRelation.Equal, last.ToRadix().Compare(
            full.ToRadix().Tick(17).Tick(ulong.MaxValue)));
        Assert.Same(last, last.TryJoin(full));
    }

    [Fact]
    public void SameLatticeJoinStaysSymbolicAndDifferentLatticeRequestsFallback()
    {
        var session = Guid.NewGuid();
        var a = PortableSymbolicCausalBoundary.Create(session, 7, 3, [new(0, 100, 1)]);
        var b = PortableSymbolicCausalBoundary.Create(session, 7, 3, [new(50, 150, 2)]);
        var joined = a.TryJoin(b);
        Assert.NotNull(joined);
        Assert.Equal(2, joined!.Runs.Length);
        Assert.Equal(2UL, joined.Counter(7 * 120 + 3));
        Assert.Equal(0UL, joined.Counter(4));
        Assert.Null(joined.TryTick(4));
        Assert.Null(joined.TryJoin(PortableSymbolicCausalBoundary.Create(session, 1, 0, [new(4, 5, 1)])));
        Assert.Equal(CausalRelation.Equal, joined.ToRadix().Compare(a.ToRadix().Join(b.ToRadix())));
        var sparse = PortableSymbolicCausalBoundary.Create(session, 7, 3, [new(0, 2050, 1)]);
        Assert.Equal(1UL, sparse.ToRadix().Counter(7 * 2049 + 3));
    }

    [Fact]
    public void RandomizedSymbolicStatesAndFallbackMatchRadix()
    {
        var session = Guid.NewGuid();
        var random = new Random(7103);
        for (int trial = 0; trial < 100; ++trial)
        {
            var a = PortableSymbolicCausalBoundary.Empty(session);
            var b = PortableSymbolicCausalBoundary.Empty(session);
            var ar = a.ToRadix(); var br = b.ToRadix();
            for (int i = 0; i < 16; ++i)
            {
                ulong x = (ulong)random.Next(32), y = (ulong)random.Next(32);
                a = a.TryTick(x) ?? throw new InvalidOperationException();
                b = b.TryTick(y) ?? throw new InvalidOperationException();
                ar = ar.Tick(x); br = br.Tick(y);
            }
            Assert.Equal(ar.ToVector().Encode(), a.ToRadix().ToVector().Encode());
            Assert.Equal(br.ToVector().Encode(), b.ToRadix().ToVector().Encode());
            var joined = a.TryJoin(b);
            if (joined is not null)
                Assert.Equal(ar.Join(br).ToVector().Encode(), joined.ToRadix().ToVector().Encode());
        }
        var many = PortableSymbolicCausalBoundary.Create(session, 1, 0,
            Enumerable.Range(0, 16).Select(i => new PortableCausalBoundary.UniformInterval(
                (UInt128)(2 * i), (UInt128)(2 * i + 1), 1)).ToArray());
        Assert.Null(many.TryTick(100));
        Assert.Equal(1UL, many.ToRadix().Tick(100).Counter(100));
    }
}
