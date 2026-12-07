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
    public void AdmittedFrontierMatchesSpanPathAndRejectsInvalidEdgesAtomically()
    {
        Guid session = Guid.NewGuid();
        var reference = new PortableCausalFrontier(session);
        var actual = new PortableCausalFrontier(session);
        var ids = new List<PortableRuntimeEventId>();
        var latest = new Dictionary<ulong, PortableRuntimeEventId>();
        var random = new Random(7154);
        for (int i = 0; i < 2048; ++i)
        {
            ulong lane = (ulong)random.Next(32);
            PortableRuntimeEventId? local = latest.TryGetValue(lane, out var previous) ? previous : null;
            var id = new PortableRuntimeEventId(new(session, lane), (local?.Sequence ?? 0) + 1);
            var incoming = i == 0 || i % 3 == 0 ? [] :
                Enumerable.Range(0, i % 23).Select(_ => ids[random.Next(ids.Count)]).ToArray();
            if (i % 31 == 0)
            {
                var before = actual.Snapshot();
                var invalid = incoming.Append(new PortableRuntimeEventId(new(Guid.NewGuid(), lane), 1)).ToArray();
                Assert.Throws<InvalidDataException>(() => actual.AdvanceAdmitted(id, local, invalid));
                Assert.Equal(before, actual.Snapshot());
            }
            reference.Advance(id, local is { } p ? incoming.Prepend(p).ToArray() : incoming);
            actual.AdvanceAdmitted(id, local, incoming);
            Assert.Equal(reference.Snapshot(), actual.Snapshot());
            latest[lane] = id;
            ids.Add(id);
        }
        var last = latest[0];
        var next = new PortableRuntimeEventId(last.Context, last.Sequence + 1);
        var unchanged = actual.Snapshot();
        Assert.Throws<InvalidDataException>(() => actual.AdvanceAdmitted(next, null, []));
        Assert.Throws<InvalidDataException>(() => actual.AdvanceAdmitted(next, next, []));
        Assert.Equal(unchanged, actual.Snapshot());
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
