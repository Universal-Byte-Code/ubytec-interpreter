using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalStampTests
{
    [Fact]
    public void TwoLaneQueriesMatchIndependentDagReachability()
    {
        var session = Guid.NewGuid();
        var rng = new Random(2071);
        var stamps = new List<PortableCausalStamp>();
        var ancestors = new List<HashSet<int>>();
        var last = new Dictionary<ulong, int>();
        var sequences = new Dictionary<ulong, ulong>();
        for (int n = 0; n < 320; ++n)
        {
            ulong dimension = n % 7 == 0 ? ulong.MaxValue - (ulong)n : (ulong)rng.Next(0, 64);
            var parents = new HashSet<int>();
            if (last.TryGetValue(dimension, out int local)) parents.Add(local);
            if (n > 0 && n % 3 != 0) parents.Add(rng.Next(n));
            if (n > 0 && n % 5 == 0) parents.Add(rng.Next(n));
            var id = new PortableRuntimeEventId(new(session, dimension), sequences.GetValueOrDefault(dimension) + 1);
            var stamp = PortableCausalStamp.Commit(id, parents.Select(i => stamps[i]));
            var past = new HashSet<int>(parents);
            foreach (int parent in parents) past.UnionWith(ancestors[parent]);
            for (int i = 0; i < n; ++i)
            {
                var expected = past.Contains(i) ? CausalRelation.After : CausalRelation.Concurrent;
                Assert.Equal(expected, stamp.Compare(stamps[i]));
                Assert.Equal(expected, stamp.Boundary.Compare(stamps[i].Boundary));
                Assert.Equal(past.Contains(i) ? CausalRelation.Before : CausalRelation.Concurrent, stamps[i].Compare(stamp));
            }
            Assert.Equal(CausalRelation.Equal, stamp.Compare(stamp));
            stamps.Add(stamp); ancestors.Add(past); last[dimension] = n; sequences[dimension] = id.Sequence;
        }
    }
}
