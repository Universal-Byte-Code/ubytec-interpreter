using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalFrontierTests
{
    [Fact]
    public void IncrementalMaximaMatchIndependentReachabilityForEveryPrefix()
    {
        Guid session = Guid.NewGuid();
        var rng = new Random(631);
        var frontier = new PortableCausalFrontier(session);
        var ids = new List<PortableRuntimeEventId>();
        var edges = new List<int[]>();
        var last = new Dictionary<ulong, int>();
        var sequence = new Dictionary<ulong, ulong>();
        for (int n = 0; n < 512; ++n)
        {
            ulong dimension = (ulong)rng.Next(0, 40);
            var parents = new HashSet<int>();
            if (last.TryGetValue(dimension, out int local)) parents.Add(local);
            if (n > 0 && n % 3 != 0) parents.Add(rng.Next(n));
            if (n > 0 && n % 7 == 0) parents.Add(rng.Next(n));
            var id = new PortableRuntimeEventId(new(session, dimension), sequence.GetValueOrDefault(dimension) + 1);
            frontier.Advance(id, parents.Select(i => ids[i]).ToArray());
            ids.Add(id); edges.Add(parents.ToArray());
            last[dimension] = n; sequence[dimension] = id.Sequence;

            // Independent graph oracle: walk every vertex's complete past.
            var dominated = new HashSet<int>();
            foreach (var incoming in edges)
            {
                var stack = new Stack<int>(incoming);
                while (stack.TryPop(out int i))
                {
                    if (!dominated.Add(i)) continue;
                    foreach (int p in edges[i]) stack.Push(p);
                }
            }
            var expected = ids.Where((_, i) => !dominated.Contains(i))
                .OrderBy(x => x.Context.Ordinal).ThenBy(x => x.Sequence).ToArray();
            Assert.Equal(expected, frontier.Snapshot());
        }
    }

    [Fact]
    public void FreshIdentitiesDoNotGrowTheFrontierOfAChain()
    {
        Guid session = Guid.NewGuid();
        var frontier = new PortableCausalFrontier(session);
        PortableRuntimeEventId previous = default;
        for (ulong i = 1; i <= 10000; ++i)
        {
            var id = new PortableRuntimeEventId(new(session, i), 1);
            frontier.Advance(id, i == 1 ? [] : [previous]);
            Assert.Equal(1, frontier.Count);
            Assert.True(frontier.Contains(id));
            previous = id;
        }
        var independent = new PortableRuntimeEventId(new(session, ulong.MaxValue), 1);
        frontier.Advance(independent, []);
        Assert.Equal(2, frontier.Count);
        var merged = new PortableRuntimeEventId(new(session, ulong.MaxValue), 2);
        frontier.Advance(merged, [independent, previous]);
        Assert.Equal(new[] { merged }, frontier.Snapshot());
    }
}
