using System.Diagnostics;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortablePublicationShapeBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public void PagedJournalPreservesExactPositionsAcrossGrowthAndReplacement()
    {
        var pages = new PortableJournalPages<object>();
        var expected = new List<object>();
        int count = PortableJournalPages<object>.PageSize * 3 + 1;
        for (int i = 0; i < count; i++)
        {
            var value = new object();
            pages.Add(value);
            expected.Add(value);
            Assert.Equal(i + 1, pages.Count);
            Assert.Same(value, pages[i]);
        }
        foreach (int i in new[] { 0, 3, 4, 255, 256, 511, 512, count - 1 })
            pages[i] = expected[i] = new object();
        for (int i = 0; i < count; i++) Assert.Same(expected[i], pages[i]);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages[count]);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages[count] = new object());
    }

    [Fact]
    public void PagedPublicationRetainsExactIdentityAndProjectionAcrossPageBoundaries()
    {
        const int count = 1025;
        Guid session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        using var ledger = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
        var events = new PortablePublishedEvent[count];
        for (int i = 0; i < count; i++)
            events[i] = ledger.Publish(new PortableTemporalEffect(new(context, (ulong)i + 1),
                PortableTemporalEffectKind.Yield, (ulong)i, 0, Array.Empty<PortableRuntimeEventId>()));
        var order = ledger.ProjectPublicTimeline();
        var repeated = ledger.ProjectPublicTimeline();
        for (int i = 0; i < count; i++)
        {
            Assert.Same(events[i], ledger.ReadCommitted(events[i].Id));
            Assert.Same(events[i], order[i].PublicEvent);
            Assert.Same(order[i], repeated[i]);
        }
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(events[255].Id, events[1024].Id));
        Assert.Throws<InvalidOperationException>(() => ledger.Publish(new PortableTemporalEffect(
            new(context, (ulong)count + 1), PortableTemporalEffectKind.Yield, (ulong)count, 0, [])));
    }

    [Fact]
    public void ComparePagedStorageWithGrowingList()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var row = (new object(), new object());
        output.WriteLine("journal_storage,sample,rows,elapsed_ns,allocated_bytes");
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool paged = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                if (paged)
                {
                    var storage = new PortableJournalPages<(object, object)>();
                    for (int i = 0; i < count; i++) storage.Add(row);
                    if (storage[count - 1] != row) throw new InvalidDataException("Paged row mismatch.");
                    GC.KeepAlive(storage);
                }
                else
                {
                    var storage = new List<(object, object)>();
                    for (int i = 0; i < count; i++) storage.Add(row);
                    if (storage[count - 1] != row) throw new InvalidDataException("List row mismatch.");
                    GC.KeepAlive(storage);
                }
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"journal_storage_{(paged ? "paged" : "list")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void MeasureCompactEffectAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var id = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 2);
        var rows = new PortableTemporalEffect[count];
        var site = new PortableTypedActivationSite(1, 2, 3, "artifact");
        var typed = new PortableTypedEventData(site, new(site, 7, "0A"));
        var shared = new PortableSharedEffectData(1, 2, 3, 4, 5, 6, 7, true,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64);
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool resource = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                    rows[i] = new(id, PortableTemporalEffectKind.TypedInstruction, (ulong)i, 0,
                        Array.Empty<PortableRuntimeEventId>(), Shared: resource ? shared : null, Typed: typed);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(typed, rows[^1].Typed);
                Assert.Equal(resource ? shared : null, rows[^1].Shared);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_effect_{(resource ? "resource" : "common")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void CompactSnapshotOwnsMixedHistoryAfterLedgerRetirement()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        using var ledger = new PortableEventPublication(ctx.Session, 8, PortableEventDomain.Semantic);
        var first = ledger.Publish(new PortableTemporalEffect(new(ctx, 1),
            PortableTemporalEffectKind.Yield, 1, 0, Array.Empty<PortableRuntimeEventId>()));
        var second = ledger.Publish(new PortableTemporalEffect(new(ctx, 2),
            PortableTemporalEffectKind.Yield, 2, 42, Array.Empty<PortableRuntimeEventId>()),
            PortableEventVisibility.Secret);
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        var third = ledger.Publish(new PortableTemporalEffect(new(ctx, 3),
            PortableTemporalEffectKind.Yield, 3, 0, Array.Empty<PortableRuntimeEventId>()));
        using var longer = new PortableSnapshotTrace(ledger.Events);
        ledger.Dispose();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(3, longer.Count);
        Assert.Same(first, snapshot.ReadEvent(0));
        Assert.Same(third, longer.ReadEvent(2));
        var secret = snapshot.ReadEvent(1);
        Assert.NotSame(second, secret);
        Assert.Null(secret.ProjectPublic().PublicEvent);
        Assert.Equal(PortableSnapshotTrace.Format(second), snapshot[1]);
        Assert.Equal(42UL, secret.Effect!.Value);
        Assert.False(PortableSnapshotTrace.ReplayEquals(snapshot, longer));
        snapshot.Dispose();
        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadEvent(0));
        Assert.Equal(PortableSnapshotTrace.Format(second), longer[1]);
    }

    [Fact]
    public void MeasurePublicSnapshotAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var id = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 1);
        var value = new PortablePublishedEvent(1, 1, id, null, null, null, null,
            new(id, PortableTemporalEffectKind.Yield, 1, 0, Array.Empty<PortableRuntimeEventId>()),
            PortableEventDomain.Semantic);
        var rows = Enumerable.Repeat(value, count).ToArray();
        for (int sample = -2; sample < 7; sample++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            using var snapshot = new PortableSnapshotTrace(rows);
            long elapsed = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Assert.Equal(count, snapshot.Count);
            Assert.Same(value, snapshot.ReadEvent(count - 1));
            if (sample >= 0)
                output.WriteLine(FormattableString.Invariant(
                    $"publication_snapshot_public,{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
        }
    }

    [Fact]
    public void MeasureOptionalPredecessorAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var predecessor = new PortableRuntimeEventId(ctx, 1);
        var rows = new PortablePublishedEvent[count];
        void Fill(bool present)
        {
            PortableRuntimeEventId? dependency = present ? predecessor : null;
            for (int i = 0; i < rows.Length; i++)
                rows[i] = new PortablePublishedEvent((ulong)i + 1, 2, id,
                    null, null, null, dependency);
        }

        foreach (bool present in new[] { false, true })
            for (int i = 0; i < 3; i++) Fill(present);
        output.WriteLine($"runtime={Environment.Version},assembly={typeof(PortablePublishedEvent).Assembly.Location},mvid={typeof(PortablePublishedEvent).Module.ModuleVersionId}");
        output.WriteLine("publication_predecessor,sample,events,elapsed_ns,thread_allocated_bytes");
        for (int sample = 0; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool present = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                Fill(present);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(present ? predecessor : (PortableRuntimeEventId?)null, rows[^1].Dependency);
                Assert.Equal(count, (int)rows[^1].CommitSequence);
                output.WriteLine(FormattableString.Invariant(
                    $"publication_predecessor_{(present ? "present" : "absent")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void MeasureCompactObservationAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var predecessor = new PortableRuntimeEventId(ctx, 1);
        var lifecycle = new PortableLifecycleEvent(id, new(ctx, 1), new(ctx.Session, 1), 0, PortableLifecycleKind.Abort);
        var rows = new PortablePublishedEvent[count];
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 3; turn++)
            {
                int mode = (sample + turn + 3) % 3;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                    rows[i] = new((ulong)i + 1, 2, id, mode == 2 ? lifecycle : null,
                        null, null, mode != 0 ? predecessor : null);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(mode != 0 ? predecessor : (PortableRuntimeEventId?)null, rows[^1].Dependency);
                Assert.Equal(mode == 2 ? lifecycle : (PortableLifecycleEvent?)null, rows[^1].Lifecycle);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_observation_{mode},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void MeasureSharedEffectIdentityAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0,
            Array.Empty<PortableRuntimeEventId>());
        var other = new PortableRuntimeEventId(ctx, 3);
        var rows = new PortablePublishedEvent[count];
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 3; turn++)
            {
                int mode = (sample + turn + 3) % 3;
                var identity = mode == 2 ? other : id;
                var payload = mode == 0 ? null : effect;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                    rows[i] = new((ulong)i + 1, 2, identity, null, null, null, null, payload);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(identity, rows[^1].Id);
                Assert.Same(payload, rows[^1].Effect);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_identity_{mode},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void CompareCompactOrderAgainstEagerPublication()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        // Prebuild effects outside measurement, to isolate publication.
        var effects = Enumerable.Range(1, count).Select(i =>
            new PortableTemporalEffect(new(ctx, (ulong)i), PortableTemporalEffectKind.Yield,
                (ulong)i, 0, Array.Empty<PortableRuntimeEventId>())).ToArray();
        void Run(bool eager, bool causal, int sample)
        {
            using var ledger = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
            if (eager) ledger.EnableEagerOrderProjection();
            if (causal) ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            foreach (var effect in effects) ledger.Publish(effect);
            long elapsed = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Assert.Equal(count, ledger.EventCount);
            Assert.Equal(effects[^1].Id, ledger.LastEventId);
            Assert.Equal(eager, ledger.IsOrderMaterialized(count - 1));
            if (causal)
            {
                Assert.Equal(count, ledger.VerifiedCausalCount);
                Assert.Equal(CausalRelation.Before, ledger.CompareCausal(effects[0].Id, effects[^1].Id));
            }
            if (sample >= 0)
                output.WriteLine(FormattableString.Invariant(
                    $"publication_order_{(causal ? "adaptive" : "disabled")}_{(eager ? "eager" : "compact")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
        }
        output.WriteLine($"runtime={Environment.Version},assembly={typeof(PortableEventPublication).Assembly.Location},mvid={typeof(PortableEventPublication).Module.ModuleVersionId}");
        output.WriteLine("publication_order,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (bool causal in new[] { false, true })
            for (int sample = -2; sample < 7; sample++)
                for (int turn = 0; turn < 2; turn++)
                    Run(((sample + turn) & 1) != 0, causal, sample);
    }
}
