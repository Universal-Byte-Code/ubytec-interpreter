using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryRootDeltaTests
{
    [Fact]
    public void StructuralDeltaPreservesUniformRegionsAndHistoricalRoots()
    {
        var session = Guid.NewGuid();
        var basis = PortableCausalBoundary.Empty(session);
        for (ulong i = 0; i < 4096; ++i) basis = basis.Tick(i);
        var target = basis.Tick(123).Tick(ulong.MaxValue);
        var patches = target.TryRegionDelta(basis)!;
        Assert.Equal(2, patches.Length);
        var wire = PortableCausalBoundary.EncodeRegionDelta(patches);
        var decoded = PortableCausalBoundary.DecodeRegionDelta(wire);
        Assert.Equal(target.ToVector().Encode(), basis.ApplyRegionDelta(decoded).ToVector().Encode());
        Assert.Equal(1UL, basis.Counter(123));
        Assert.True(PortableCausalBoundary.TryPatchedCounter(decoded, 123, out ulong counter));
        Assert.Equal(2UL, counter);
        Assert.False(PortableCausalBoundary.TryPatchedCounter(decoded, 124, out _));
        var cleared = PortableCausalBoundary.Empty(session);
        Assert.Equal(CausalRelation.Equal, cleared.Compare(target.ApplyRegionDelta(cleared.TryRegionDelta(target)!)));
    }

    [Fact]
    public void ConcurrentRootsAndSignedChangesMatchExactVectorOracle()
    {
        var session = Guid.NewGuid();
        var rng = new Random(743);
        var basis = PortableCausalBoundary.Empty(session);
        for (int i = 0; i < 500; ++i)
        {
            var target = i % 7 == 0 ? PortableCausalBoundary.Empty(session) : basis;
            for (int j = 0; j < 3; ++j) target = target.Tick((ulong)rng.Next(0, 64));
            if (target.TryRegionDelta(basis, 128) is { } patches)
            {
                var decoded = PortableCausalBoundary.DecodeRegionDelta(PortableCausalBoundary.EncodeRegionDelta(patches));
                Assert.Equal(target.ToVector().Encode(), basis.ApplyRegionDelta(decoded).ToVector().Encode());
                for (ulong lane = 0; lane < 64; ++lane)
                    Assert.Equal(target.Counter(lane), PortableCausalBoundary.TryPatchedCounter(decoded, lane, out ulong value)
                        ? value : basis.Counter(lane));
            }
            basis = target;
        }
        Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.EncodeRegionDelta(
            [new(0, 2, 1), new(1, 0, 0)]));
        Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.DecodeRegionDelta([1, 65, 0]));
        Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.DecodeRegionDelta([0, 0]));
    }

    [Fact]
    public void AdaptiveAnchorsNeverDependOnAnotherDelta()
    {
        var session = Guid.NewGuid();
        var roots = new PortableCausalBoundary[100];
        var current = PortableCausalBoundary.Empty(session);
        for (int i = 0; i < roots.Length; ++i)
            roots[i] = current = current.Tick(1);
        var plan = MediumJournalBoundaryArchive.PlanRootDeltas(roots);
        Assert.Null(plan[0]);
        Assert.NotNull(plan[32]);
        Assert.Null(plan[33]);
        Assert.True(plan.Count(p => p is null) < roots.Length / 8);
        for (int i = 0; i < roots.Length; ++i)
        {
            if (plan[i] is not { } delta) continue;
            Assert.InRange(delta.Distance, 1, 32);
            Assert.Null(plan[i - delta.Distance]);
            Assert.Equal(roots[i].ToVector().Encode(), roots[i - delta.Distance]
                .ApplyRegionDelta(PortableCausalBoundary.DecodeRegionDelta(delta.Payload)).ToVector().Encode());
        }
        // A radically different root must not be forced into a delta.
        var unrelated = PortableCausalBoundary.Empty(session);
        for (ulong i = 0; i < 128; ++i) unrelated = unrelated.Tick(i * 2 + 128);
        var mixed = MediumJournalBoundaryArchive.PlanRootDeltas([roots[0], unrelated, roots[1]]);
        Assert.Null(mixed[1]);
        Assert.NotNull(mixed[2]);
        Assert.Equal(2, mixed[2]!.Distance);
    }

    [Fact]
    public void EntireU64ExtentCanBeOverwrittenWithoutMaterialization()
    {
        var basis = PortableCausalBoundary.Empty(Guid.NewGuid()).Tick(ulong.MaxValue);
        var target = basis.ApplyRegionDelta([new(0, 64, ulong.MaxValue)]);
        Assert.Equal(1L, target.RegionCount);
        Assert.Equal(ulong.MaxValue, target.Counter(0));
        Assert.Equal(ulong.MaxValue, target.Counter(ulong.MaxValue));
        var changes = target.TryRegionDelta(basis)!;
        Assert.Single(changes);
        Assert.Equal(CausalRelation.Equal, target.Compare(basis.ApplyRegionDelta(changes)));
    }
}
