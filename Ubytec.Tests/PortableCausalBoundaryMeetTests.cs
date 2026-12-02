using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryMeetTests
{
    [Fact]
    public void MeetIsExactAndObeysLatticeLaws()
    {
        var session = Guid.NewGuid();
        var rng = new Random(921);
        var dimensions = Enumerable.Range(0, 64).Select(i => (ulong)i)
            .Concat(new[] { ulong.MaxValue, 1UL << 63 }).ToArray();
        PortableCausalBoundary RandomRoot()
        {
            var value = PortableCausalBoundary.Empty(session);
            for (int i = 0; i < 80; ++i) value = value.Tick(dimensions[rng.Next(dimensions.Length)]);
            return value;
        }
        for (int i = 0; i < 100; ++i)
        {
            var a = RandomRoot(); var b = RandomRoot(); var c = RandomRoot();
            var common = a.Meet(b);
            foreach (ulong lane in dimensions)
                Assert.Equal(Math.Min(a.Counter(lane), b.Counter(lane)), common.Counter(lane));
            Assert.Equal(CausalRelation.Equal, common.Compare(b.Meet(a)));
            Assert.Same(a, a.Meet(a));
            Assert.Equal(CausalRelation.Equal, a.Compare(a.Meet(a.Join(b))));
            Assert.Equal(CausalRelation.Equal, common.Meet(c).Compare(a.Meet(b.Meet(c))));
        }
    }

    [Fact]
    public void FullU64ExtentAndSyntheticCommonBaseNeedNoExpansion()
    {
        var empty = PortableCausalBoundary.Empty(Guid.NewGuid());
        var huge = empty.ApplyRegionDelta([new(0, 64, ulong.MaxValue - 1)]);
        var a = huge.Tick(0);
        var b = huge.Tick(ulong.MaxValue);
        var common = a.Meet(b);
        Assert.Equal(1L, common.RegionCount);
        Assert.Equal(ulong.MaxValue - 1, common.Counter(0));
        Assert.Equal(ulong.MaxValue - 1, common.Counter(ulong.MaxValue));
        Assert.Equal(CausalRelation.Equal, a.Compare(common.ApplyMetaDelta(a.TryRegionDelta(common)!)));
        Assert.Equal(CausalRelation.Equal, b.Compare(common.ApplyMetaDelta(b.TryRegionDelta(common)!)));
        Assert.Equal(0L, empty.Meet(huge).RegionCount);
        Assert.Throws<InvalidOperationException>(() => huge.Meet(PortableCausalBoundary.Empty(Guid.NewGuid())));
        Assert.Throws<InvalidDataException>(() => common.ApplyMetaDelta([new(0, 0, 0)]));
    }
}
