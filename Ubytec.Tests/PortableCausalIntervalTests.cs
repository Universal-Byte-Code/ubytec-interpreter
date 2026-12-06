using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalIntervalTests
{
    [Fact]
    public void AdaptiveIntervalMatchesIndependentSparseOracleAcrossHistoricalAndExternalEdges()
    {
        Guid session = Guid.NewGuid();
        var adaptive = new PortableLiveCausalIndex(session, PortableLiveCausalMode.Adaptive);
        var sparse = new PortableLiveCausalIndex(session, PortableLiveCausalMode.Verify);
        var committed = new Dictionary<PortableRuntimeEventId, PortableAdmittedOrder>();
        var heads = new Dictionary<ulong, PortableAdmittedOrder>();
        var ordered = new List<PortableAdmittedOrder>();
        PortableAdmittedOrder Resolve(PortableRuntimeEventId id) => committed[id];

        PortableAdmittedOrder Make(ulong lane, ulong sequence, ulong commit, PortableRuntimeEventId[] edges)
        {
            var id = new PortableRuntimeEventId(new(session, lane), sequence);
            return PortableAdmittedOrder.FromPublic(new PortablePublishedEvent(commit, commit, id,
                null, null, null, null, new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                    commit, 0, edges), PortableEventDomain.Semantic));
        }
        void Retain(PortableAdmittedOrder order)
        {
            committed.Add(order.Id, order);
            heads[order.Id.Context.Ordinal] = order;
            ordered.Add(order);
        }
        PortableRuntimeEventId Scalar(ulong lane, params PortableRuntimeEventId[] edges)
        {
            heads.TryGetValue(lane, out var previous);
            var order = Make(lane, previous.IsPresent ? previous.Id.Sequence + 1 : 1,
                (ulong)ordered.Count + 1, edges);
            var latest = edges.Length == 0 ? default : edges.Select(Resolve).MaxBy(x => x.CommitSequence);
            adaptive.Append(adaptive.Prepare(order, previous, latest, Resolve), order, previous);
            sparse.Append(sparse.Prepare(order, previous, latest, Resolve), order, previous);
            Retain(order);
            return order.Id;
        }
        void Interval(ulong lane, int count)
        {
            var previous = heads[lane];
            ulong firstCommit = (ulong)ordered.Count + 1;
            var first = new PortableRuntimeEventId(previous.Id.Context, previous.Id.Sequence + 1);
            Assert.True(adaptive.TryPrepareLocalInterval(first, firstCommit, previous.Id,
                previous.CommitSequence, count));
            Assert.False(sparse.TryPrepareLocalInterval(first, firstCommit, previous.Id,
                previous.CommitSequence, count));
            int bases = adaptive.StoredBases;
            adaptive.AppendLocalInterval(first, firstCommit, previous.Id, previous.CommitSequence, count);
            for (int i = 0; i < count; ++i)
            {
                var old = heads[lane];
                var order = Make(lane, first.Sequence + (ulong)i, firstCommit + (ulong)i, []);
                sparse.Append(sparse.Prepare(order, old, default, Resolve), order, old);
                Retain(order);
            }
            Assert.Equal(bases, adaptive.StoredBases);
            Assert.Equal(sparse.Count, adaptive.Count);
            Assert.Equal(sparse.Frontier(), adaptive.Frontier());
        }

        var a1 = Scalar(1);
        var b1 = Scalar(2, a1); // fresh affine predecessor
        var b2 = Scalar(2); // normalize the affine base
        var c1 = Scalar(3, b2); // b2 is no longer maximal
        Interval(2, 96);
        var interior = ordered[17].Id;
        Scalar(3, interior);
        var a2 = Scalar(1, c1);
        Interval(1, 33);
        Scalar(2, a2);
        Interval(2, 256);
        Scalar(4, ordered[40].Id, ordered[^1].Id);
        Assert.Equal(385L, adaptive.LocalAdvanceHits);
        Assert.Equal(sparse.Count, adaptive.Count);
        Assert.Equal(sparse.Frontier(), adaptive.Frontier());
        foreach (var left in ordered)
            foreach (var right in ordered)
                Assert.Equal(sparse.CompareWellFoundedCommitted(left, right),
                    adaptive.CompareWellFoundedCommitted(left, right));
    }

    [Fact]
    public void IntervalAdmissionRejectsInvalidExtentBeforeMutatingCausalState()
    {
        Guid session = Guid.NewGuid();
        var index = new PortableLiveCausalIndex(session, PortableLiveCausalMode.Adaptive);
        var ctx = new PortableRuntimeContextId(session, 1);
        PortableAdmittedOrder previous = default;
        for (ulong i = 1; i <= 2; i++)
        {
            var id = new PortableRuntimeEventId(ctx, i);
            var order = PortableAdmittedOrder.FromPublic(new PortablePublishedEvent(i, i, id,
                null, null, null, null, new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                    i, 0, []), PortableEventDomain.Semantic));
            index.Append(index.Prepare(order, previous, default, _ => throw new InvalidOperationException()), order, previous);
            previous = order;
        }
        var first = new PortableRuntimeEventId(ctx, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => index.AppendLocalInterval(first, 3, previous.Id, 2, 0));
        Assert.Throws<InvalidDataException>(() => index.AppendLocalInterval(first, 4, previous.Id, 2, 1));
        Assert.Throws<InvalidDataException>(() => index.AppendLocalInterval(first, 3, new(ctx, 1), 2, 1));
        Assert.Throws<OverflowException>(() => index.AppendLocalInterval(first, 3, previous.Id, 2, int.MaxValue));
        Assert.Equal(2, index.Count);
        Assert.Equal(0L, index.LocalAdvanceHits);
        Assert.Equal(new[] { previous.Id }, index.Frontier());
        index.AppendLocalInterval(first, 3, previous.Id, 2, 1_000_000);
        Assert.Equal(1_000_002, index.Count);
        Assert.Equal(1_000_000L, index.LocalAdvanceHits);
        Assert.Equal(new[] { new PortableRuntimeEventId(ctx, 1_000_002) }, index.Frontier());
    }
}
