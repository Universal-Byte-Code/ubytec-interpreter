using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryMaximaTests
{
    [Fact]
    public void ReductionRetainsConcurrentMaximaAndExactUnion()
    {
        var session = Guid.NewGuid();
        var a = new PortableRuntimeEventId(new(session, 1), 1);
        var b = new PortableRuntimeEventId(new(session, 2), 1);
        var c = new PortableRuntimeEventId(new(session, 1), 2);
        var d = new PortableRuntimeEventId(new(session, 3), 1);
        var sa = PortableCausalBoundary.Commit(a, []);
        var sb = PortableCausalBoundary.Commit(b, []);
        var sc = PortableCausalBoundary.Commit(c, [sa]);
        CausalBoundaryPredecessor[] parents = [new(sa, a), new(sb, b), new(sc, c), new(sc), new(sa)];
        var expected = PortableCausalBoundary.Commit(d, parents.Select(x => x.Boundary));
        var scratch = parents.ToArray();
        int n = PortableCausalBoundary.ReduceMaxima(session, scratch);
        Assert.Equal(2, n);
        Assert.Contains(scratch[..n], x => x.Boundary.Compare(sb) == CausalRelation.Equal);
        Assert.Contains(scratch[..n], x => x.Boundary.Compare(sc) == CausalRelation.Equal);
        Assert.Equal(CausalRelation.Equal, expected.Compare(PortableCausalBoundary.CommitMaxima(d, parents)));
        Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.ReduceMaxima(session,
            new CausalBoundaryPredecessor[] { new(sa, c) }));
    }

    [Fact]
    public void RandomizedAdmittedDagMatchesIndependentSparseOracleWithColdRoots()
    {
        var session = Guid.NewGuid();
        var rng = new Random(715);
        var events = new List<(PortableRuntimeEventId Id, PortableCausalBoundary Boundary, PortableVectorClock Sparse)>();
        var latest = new Dictionary<ulong, int>();
        for (int i = 0; i < 500; ++i)
        {
            ulong dimension = i % 4 == 0 ? (ulong)i + 128 : (ulong)rng.Next(1, 16);
            var indices = new List<int>();
            ulong sequence = 1;
            if (latest.TryGetValue(dimension, out int local))
            {
                indices.Add(local);
                sequence = events[local].Id.Sequence + 1;
            }
            if (i > 0) for (int j = 0; j < 4; ++j) indices.Add(rng.Next(i));
            var id = new PortableRuntimeEventId(new(session, dimension), sequence);
            var parents = indices.Select((index, j) => new CausalBoundaryPredecessor(
                events[index].Boundary, j % 3 == 0 ? null : events[index].Id)).ToArray();
            var expected = PortableVectorClock.Commit(id, indices.Select(index => events[index].Sparse));
            var actual = PortableCausalBoundary.CommitMaxima(id, parents);
            Assert.Equal(expected.Encode(), actual.ToVector().Encode());
            latest[dimension] = i;
            events.Add((id, actual, expected));
        }
    }
}
