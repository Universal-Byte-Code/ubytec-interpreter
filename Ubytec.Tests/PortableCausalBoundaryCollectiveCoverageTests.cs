using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryCollectiveCoverageTests
{
    [Fact]
    public void FiniteCrtHandlesUnsignedEndpointsAndLargeLcm()
    {
        ulong max = ulong.MaxValue;
        var a = new PortableFiniteProgression(0, max - 58, max - 58);
        var b = new PortableFiniteProgression(0, max - 82, max - 82);
        Assert.Equal(new PortableFiniteProgression(0, 0, 1), a.Intersect(b)!.Value);
        Assert.Equal((UInt128)1 << 64, new PortableFiniteProgression(0, max, 1).Count);
        Assert.Null(new PortableFiniteProgression(0, max - 1, 2)
            .Intersect(new PortableFiniteProgression(1, max, 2)));
        Assert.Equal(new PortableFiniteProgression(8, 20, 12),
            new PortableFiniteProgression(0, 20, 4)
            .Intersect(new PortableFiniteProgression(2, 20, 6))!.Value);
        Assert.Null(new PortableFiniteProgression(1, 1, 1)
            .Intersect(new PortableFiniteProgression(0, 10, 2)));
        Assert.Equal(new PortableFiniteProgression(max, max, 1),
            new PortableFiniteProgression(max - 2, max, 2)
            .Intersect(new PortableFiniteProgression(max, max, 1))!.Value);
    }

    [Fact]
    public void RandomizedCrtMatchesEnumeration()
    {
        var random = new Random(7107);
        for (int i = 0; i < 10000; ++i)
        {
            ulong origin = i % 2 == 0 ? 0 : ulong.MaxValue - 4096;
            ulong s = (ulong)random.Next(1, 64), t = (ulong)random.Next(1, 64);
            ulong x = origin + (ulong)random.Next(64), y = origin + (ulong)random.Next(64);
            var a = new PortableFiniteProgression(x, x + s * (ulong)random.Next(20), s);
            var b = new PortableFiniteProgression(y, y + t * (ulong)random.Next(20), t);
            static IEnumerable<ulong> Points(PortableFiniteProgression p)
            {
                for (ulong v = p.First;; v += p.Step)
                {
                    yield return v;
                    if (v == p.Last) break;
                }
            }
            var expected = Points(a).Intersect(Points(b)).Order().ToArray();
            var hit = a.Intersect(b);
            Assert.Equal(expected, hit is { } p ? Points(p).ToArray() : []);
            Assert.Equal(hit, b.Intersect(a));
        }
    }

    private static PortableSymbolicCausalBoundary Part(Guid session, ulong step, ulong residue,
        UInt128 length, ulong counter) =>
        PortableSymbolicCausalBoundary.Create(session, step, residue, [new(0, length, counter)]);

    [Fact]
    public void CollectiveProofCoversWholeDomainWithoutExpansionAndDetectsOneHole()
    {
        var session = Guid.NewGuid();
        UInt128 half = (UInt128)1 << 63;
        var all = Part(session, 1, 0, half * 2, 2);
        var even = Part(session, 2, 0, half, 3);
        var odd = Part(session, 2, 1, half, 4);
        int budget = 32;
        Assert.Equal(CollectiveCoverageResult.Covered,
            PortableCollectiveCausalCoverage.Prove(all, [even, odd], -1, ref budget));
        budget = 32;
        Assert.Equal(CollectiveCoverageResult.NotCovered,
            PortableCollectiveCausalCoverage.Prove(all, [even, Part(session, 2, 1, half - 1, 4)], -1, ref budget));
        budget = 32;
        Assert.Equal(CollectiveCoverageResult.NotCovered,
            PortableCollectiveCausalCoverage.Prove(all, [even, Part(session, 2, 1, half, 1)], -1, ref budget));
        budget = 0;
        Assert.Equal(CollectiveCoverageResult.Unknown,
            PortableCollectiveCausalCoverage.Prove(all, [even, odd], -1, ref budget));
    }

    [Fact]
    public void CollectiveReductionRescuesOverflowWithoutDeletingHistory()
    {
        var session = Guid.NewGuid();
        var target = Part(session, 1, 0, 800, 1);
        var state = new PortableCompositeCausalBoundary(target);
        // Unequal counters prevent pair fusion; each residue contributes
        // a distinct subset and none alone dominates the dense base.
        for (ulong r = 0; r < 8; ++r)
            state = state.TryJoin(new PortableCompositeCausalBoundary(
                Part(session, 8, r, 100, r + 2)))!.Value;
        Assert.Equal(8, state.ComponentCount);
        for (ulong d = 0; d < 800; ++d)
            Assert.Equal(d % 8 + 2, state.Counter(d));
        Assert.Equal(0UL, state.Counter(800));
    }

    [Fact]
    public void RandomizedCollectiveProofMatchesPointwiseOracle()
    {
        var session = Guid.NewGuid();
        var random = new Random(7108);
        for (int trial = 0; trial < 2000; ++trial)
        {
            PortableSymbolicCausalBoundary Make()
            {
                ulong s = (ulong)random.Next(1, 9);
                return PortableSymbolicCausalBoundary.Create(session, s, (ulong)random.Next((int)s),
                    [new(0, (UInt128)random.Next(1, 8), (ulong)random.Next(1, 4)),
                     new(9, (UInt128)random.Next(10, 20), (ulong)random.Next(1, 4))]);
            }
            var target = Make();
            var others = Enumerable.Range(0, random.Next(1, 9)).Select(_ => Make()).ToArray();
            bool truth = Enumerable.Range(0, 200).All(d =>
                target.Counter((ulong)d) <= others.Max(x => x.Counter((ulong)d)));
            int budget = 4096;
            var result = PortableCollectiveCausalCoverage.Prove(target, others, -1, ref budget);
            if (result != CollectiveCoverageResult.Unknown)
                Assert.Equal(truth, result == CollectiveCoverageResult.Covered);
        }
    }
}
