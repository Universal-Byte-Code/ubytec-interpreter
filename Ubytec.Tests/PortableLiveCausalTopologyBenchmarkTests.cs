using System.Diagnostics;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortableLiveCausalTopologyBenchmarkTests(ITestOutputHelper output)
{
    private sealed record Work(PortableTemporalEffect Effect, int[] Parents);
    private sealed class Graph
    {
        internal readonly Work[] Rows;
        internal readonly (int A, int B)[] Queries;
        internal readonly CausalRelation[] Answers;
        internal readonly PortableRuntimeEventId[] Frontier;
        private readonly int[] marks;
        private readonly List<int> stack = [];
        private int epoch;

        internal Graph(int count, int slots, string pattern)
        {
            Guid session = Guid.NewGuid();
            Rows = new Work[count];
            marks = new int[count];
            int[] latest = Enumerable.Repeat(-1, slots).ToArray();
            ulong[] sequences = new ulong[slots];
            var maximal = new HashSet<int>();
            for (int n = 0; n < count; ++n)
            {
                int slot = n % slots;
                bool fresh = pattern is "churn" or "periodic" or "interleaved";
                ulong dimension = pattern == "periodic" ? checked((ulong)n * 8 + 3) :
                    fresh ? (ulong)n + (ulong)slots : (ulong)slot;
                ulong sequence = fresh ? 1 : ++sequences[slot];
                var parents = new List<int>();
                void Add(int source)
                {
                    if (latest[source] >= 0 && !parents.Contains(latest[source])) parents.Add(latest[source]);
                }
                Add(slot);
                if (pattern is "ring" or "churn" or "periodic") Add((slot + slots - 1) % slots);
                if (pattern == "redundant")
                {
                    // Oldest-to-newest explicit edges. A ring chain makes
                    // the latest committed predecessor dominate them all.
                    // Preserve the full graph, including redundant edges.
                    for (int k = 1; k < slots; ++k) Add((slot + k) % slots);
                }
                if (pattern == "fanout")
                {
                    if (slot == 0) Add(slots - 1);
                    else Add(0);
                }
                if (pattern == "fan")
                {
                    if (slot == 0) for (int i = 1; i < slots; ++i) Add(i);
                    else Add(0);
                }
                // Omit the implicit local edge from the publication input,
                // but retain it in the independently indexed DAG.
                int local = fresh ? -1 : latest[slot];
                var edges = parents.Where(p => p != local).Select(p => Rows[p].Effect.Id).ToArray();
                var id = new PortableRuntimeEventId(new(session, dimension), sequence);
                Rows[n] = new(new(id, PortableTemporalEffectKind.Yield, (ulong)n + 1, 0, edges), parents.ToArray());
                foreach (int p in parents) maximal.Remove(p);
                maximal.Add(n);
                latest[slot] = n;
            }
            var random = new Random(7921);
            Queries = new (int, int)[512];
            for (int i = 0; i < Queries.Length; ++i)
                Queries[i] = i % 16 == 0 ? (count - 1, count - 1) : (random.Next(count), random.Next(count));
            Answers = Queries.Select(q => Relation(q.A, q.B)).ToArray();
            Frontier = maximal.Select(i => Rows[i].Effect.Id).OrderBy(id => id.Context.Ordinal)
                .ThenBy(id => id.Sequence).ToArray();
        }

        private bool Reaches(int from, int to)
        {
            if (from >= to) return false;
            ++epoch;
            stack.Clear();
            stack.Add(to);
            marks[to] = epoch;
            while (stack.Count != 0)
            {
                int current = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                foreach (int p in Rows[current].Parents)
                {
                    if (p == from) return true;
                    if (p < from || marks[p] == epoch) continue;
                    marks[p] = epoch;
                    stack.Add(p);
                }
            }
            return false;
        }

        internal CausalRelation Relation(int a, int b) => a == b ? CausalRelation.Equal :
            a < b ? (Reaches(a, b) ? CausalRelation.Before : CausalRelation.Concurrent) :
            (Reaches(b, a) ? CausalRelation.After : CausalRelation.Concurrent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DominatingSourceReplacesSingleOriginButNotMixedBase(bool reuse)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify, reuse);
        ulong ordinal = 0;
        PortableRuntimeEventId Publish(ulong lane, ulong sequence, params PortableRuntimeEventId[] dependencies)
        {
            var id = new PortableRuntimeEventId(new(session, lane), sequence);
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, ++ordinal, 0, dependencies));
            return id;
        }
        var a1 = Publish(0, 1);
        var b1 = Publish(1, 1);
        var c1 = Publish(2, 1);
        var b2 = Publish(1, 2, a1);
        var a2 = Publish(0, 2);
        var b3 = Publish(1, 3, a2);
        Assert.Equal(reuse ? 1L : 0L, ledger.CausalBaseReplacements);
        // An incomparable predecessor makes the base a genuine union.
        var b4 = Publish(1, 4, c1);
        var a3 = Publish(0, 3);
        var b5 = Publish(1, 5, a3);
        Assert.Equal(reuse ? 1L : 0L, ledger.CausalBaseReplacements);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(c1, b5));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(a3, b5));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(a3, c1));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(a2, b2));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(b1, b5));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(b3, b4));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(a1, b2));
        // Older base versions must not acquire future causal knowledge.
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(c1, b3));
        Assert.Equal(new[] { b5 }, ledger.CausalFrontier());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OriginCounterDistinguishesHistoricalCoveredAndNewerEdges(bool reuse)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify, reuseDominatedBase: reuse);
        ulong ordinal = 0;
        PortableRuntimeEventId Emit(ulong lane, ulong sequence, params PortableRuntimeEventId[] edges)
        {
            var id = new PortableRuntimeEventId(new(session, lane), sequence);
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, ++ordinal, 0, edges));
            return id;
        }
        var a1 = Emit(0, 1);
        var b1 = Emit(1, 1);
        var a2 = Emit(0, 2);
        var b2 = Emit(1, 2, a2);
        int changes = ledger.StoredCausalBases;
        var b3 = Emit(1, 3, a1); // covered older event
        var b4 = Emit(1, 4, a2); // exact origin
        Assert.Equal(changes, ledger.StoredCausalBases);
        var a3 = Emit(0, 3);
        var b5 = Emit(1, 5, a3); // strictly newer origin
        Assert.Equal(changes + 1, ledger.StoredCausalBases);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(a2, b4));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(a3, b4));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(a3, b5));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(a1, b1));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(b3, b5));

        // A fresh affine chain becomes a stored base on its next local
        // event. The local identity must override the older origin counter.
        var c1 = Emit(10, 1);
        var d1 = Emit(12, 1, c1);
        var d2 = Emit(12, 2);
        var c2 = Emit(10, 2);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(d1, d2));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(c2, d2));
        var d3 = Emit(12, 3, c2);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(c2, d3));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(d2, d3));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(c2, d1));
        Assert.Equal(new[] { b5, d3 }, ledger.CausalFrontier());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExactLastCompletionReusesRepeatedFanoutWithoutLosingHistory(bool verify, bool reuse)
    {
        var mode = verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive;
        var graph = new Graph(192, 8, "fanout");
        var session = graph.Rows[0].Effect.Id.Context.Session;
        using var ledger = new PortableEventPublication(session, graph.Rows.Length, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(mode, reuseDominatedBase: true, reuseLastCompletion: reuse);
        foreach (var row in graph.Rows) ledger.Publish(row.Effect);
        if (reuse) Assert.True(ledger.CausalLastCompletionReuses > 0);
        else Assert.Equal(0L, ledger.CausalLastCompletionReuses);
        Assert.Equal(graph.Frontier, ledger.CausalFrontier());
        // All pairs include old source generations and unrelated consumers.
        for (int a = 0; a < graph.Rows.Length; ++a)
            for (int b = 0; b < graph.Rows.Length; ++b)
                Assert.Equal(graph.Relation(a, b), ledger.CompareCausal(graph.Rows[a].Effect.Id, graph.Rows[b].Effect.Id));
    }

    [Theory]
    [InlineData("local")]
    [InlineData("fanout")]
    [InlineData("fan")]
    [InlineData("ring")]
    [InlineData("churn")]
    [InlineData("periodic")]
    [InlineData("interleaved")]
    [InlineData("redundant")]
    public void AdmissionOrderQueriesMatchBothDirectionsAndDag(string pattern)
    {
        var graph = new Graph(96, 8, pattern);
        var session = graph.Rows[0].Effect.Id.Context.Session;
        using var ledger = new PortableEventPublication(session, graph.Rows.Length, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
        foreach (var row in graph.Rows) ledger.Publish(row.Effect);
        for (int a = 0; a < graph.Rows.Length; ++a)
            for (int b = 0; b < graph.Rows.Length; ++b)
            {
                var left = graph.Rows[a].Effect.Id;
                var right = graph.Rows[b].Effect.Id;
                var expected = graph.Relation(a, b);
                Assert.Equal(expected, ledger.CompareCausal(left, right));
                Assert.Equal(expected, ledger.CompareCausal(left, right, useAdmissionOrder: false));
            }
        var unknown = new PortableRuntimeEventId(new(session, ulong.MaxValue), 1);
        Assert.Throws<InvalidDataException>(() => ledger.CompareCausal(unknown, unknown));
        Assert.Throws<InvalidDataException>(() => ledger.CompareCausal(graph.Rows[0].Effect.Id, unknown));
        Assert.Throws<InvalidDataException>(() => ledger.CompareCausal(unknown, graph.Rows[0].Effect.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OccurrenceAdmissionRejectsUnresolvedCyclesButAllowsRecurringContexts(bool verify)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive);
        PortableRuntimeEventId Id(ulong lane, ulong sequence) => new(new(session, lane), sequence);
        var a1 = Id(0, 1);
        var b1 = Id(1, 1);
        var a2 = Id(0, 2);
        var b2 = Id(1, 2);
        PortableTemporalEffect Effect(PortableRuntimeEventId id, ulong ordinal,
            params PortableRuntimeEventId[] predecessors) =>
            new(id, PortableTemporalEffectKind.Yield, ordinal, 0, predecessors);
        // Neither first occurrence of a mutual-dependency cycle is admitted.
        Assert.Throws<InvalidDataException>(() => ledger.Publish(Effect(a1, 1, b1)));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(Effect(b1, 1, a1)));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(Effect(a1, 1, a1)));
        Assert.Equal(0, ledger.VerifiedCausalCount);
        Assert.Empty(ledger.CausalFrontier());
        // Unfold recurrence over distinct occurrences, preserving the
        // repeated A -> B -> A -> B topology at the context level.
        ledger.Publish(Effect(a1, 1));
        ledger.Publish(Effect(b1, 2, a1));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(Effect(a2, 3, b2)));
        Assert.Equal(2, ledger.VerifiedCausalCount);
        Assert.Equal(new[] { b1 }, ledger.CausalFrontier());
        ledger.Publish(Effect(a2, 3, b1));
        ledger.Publish(Effect(b2, 4, a2));
        Assert.Equal(4, ledger.VerifiedCausalCount);
        Assert.Equal(new[] { b2 }, ledger.CausalFrontier());
        var chain = new[] { a1, b1, a2, b2 };
        for (int i = 0; i < chain.Length; ++i)
            for (int j = 0; j < chain.Length; ++j)
            {
                var expected = i == j ? CausalRelation.Equal : i < j ? CausalRelation.Before : CausalRelation.After;
                Assert.Equal(expected, ledger.CompareCausal(chain[i], chain[j]));
                Assert.Equal(expected, ledger.CompareCausal(chain[i], chain[j], useAdmissionOrder: false));
            }
    }

    [Fact]
    public void AdmissionOrderPairedQueries()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        foreach (string pattern in new[] { "local", "fanout", "fan", "ring", "churn", "periodic", "interleaved", "redundant" })
        {
            var graph = new Graph(4096, 128, pattern);
            var session = graph.Rows[0].Effect.Id.Context.Session;
            using var ledger = new PortableEventPublication(session, graph.Rows.Length, PortableEventDomain.Semantic);
            ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
            foreach (var row in graph.Rows) ledger.Publish(row.Effect);
            // Keep publication, graph generation and assertions out of
            // the timed region. Both query paths see the identical ledger.
            var pairs = graph.Queries.Select(q => (A: graph.Rows[q.A].Effect.Id, B: graph.Rows[q.B].Effect.Id)).ToArray();
            var actual = new CausalRelation[pairs.Length];
            const int repetitions = 64;
            for (int sample = -2; sample < 7; ++sample)
                for (int offset = 0; offset < 2; ++offset)
                {
                    bool fast = ((sample + 2 + offset) & 1) != 0;
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int round = 0; round < repetitions; ++round)
                        for (int i = 0; i < pairs.Length; ++i)
                            actual[i] = ledger.CompareCausal(pairs[i].A, pairs[i].B, useAdmissionOrder: fast);
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(graph.Answers, actual);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"live_admission_query,{pattern},{fast},{sample},{pairs.Length * repetitions},{elapsed:F0},{allocated}"));
                }
        }
    }

    [Fact]
    public void LastCompletionPairedFanout()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        foreach (string pattern in new[] { "fanout", "fan", "ring", "redundant", "churn" })
        {
            var graph = new Graph(4096, 128, pattern);
            for (int sample = -2; sample < 7; ++sample)
                for (int offset = 0; offset < 2; ++offset)
                {
                    bool reuse = ((sample + 2 + offset) & 1) != 0;
                    var session = graph.Rows[0].Effect.Id.Context.Session;
                    using var ledger = new PortableEventPublication(session, graph.Rows.Length, PortableEventDomain.Semantic);
                    ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive, reuseDominatedBase: true, reuseLastCompletion: reuse);
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    foreach (var row in graph.Rows) ledger.Publish(row.Effect);
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(graph.Frontier, ledger.CausalFrontier());
                    for (int i = 0; i < graph.Queries.Length; ++i)
                    {
                        var (a, b) = graph.Queries[i];
                        Assert.Equal(graph.Answers[i], ledger.CompareCausal(graph.Rows[a].Effect.Id, graph.Rows[b].Effect.Id));
                    }
                    if (!reuse) Assert.Equal(0L, ledger.CausalLastCompletionReuses);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"live_last_completion,{pattern},{reuse},{sample},{graph.Rows.Length},{ledger.CausalLastCompletionReuses},{elapsed:F0},{allocated}"));
                }
        }
    }

    [Fact]
    public void DominatedBaseReplacementPairedFanout()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        foreach (string pattern in new[] { "fanout", "fan", "ring", "redundant" })
        {
            const int slots = 128;
            var graph = new Graph(4096, slots, pattern);
            for (int sample = -2; sample < 5; ++sample)
                for (int offset = 0; offset < 2; ++offset)
                {
                    bool reuse = ((sample + 2 + offset) & 1) != 0;
                    var session = graph.Rows[0].Effect.Id.Context.Session;
                    using var ledger = new PortableEventPublication(session, graph.Rows.Length, PortableEventDomain.Semantic);
                    ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive, reuse);
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    foreach (var row in graph.Rows) ledger.Publish(row.Effect);
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(graph.Frontier, ledger.CausalFrontier());
                    for (int i = 0; i < graph.Queries.Length; ++i)
                    {
                        var (a, b) = graph.Queries[i];
                        Assert.Equal(graph.Answers[i], ledger.CompareCausal(graph.Rows[a].Effect.Id, graph.Rows[b].Effect.Id));
                    }
                    if (!reuse) Assert.Equal(0L, ledger.CausalBaseReplacements);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"live_base_origin,{pattern},{reuse},{sample},{graph.Rows.Length},{ledger.CausalBaseReplacements},{elapsed:F0},{allocated}"));
                }
        }
    }

    [Theory]
    [InlineData("local")]
    [InlineData("ring")]
    [InlineData("fan")]
    [InlineData("churn")]
    [InlineData("periodic")]
    [InlineData("interleaved")]
    [InlineData("redundant")]
    [InlineData("fanout")]
    public void LiveLedgerTopology(string pattern)
    {
        bool extended = Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") == "1";
        // Small fully verified graph on every run, even without the benchmark flag.
        var small = new Graph(96, 8, pattern);
        Run(small, PortableLiveCausalMode.Verify, pattern, 8, -1);
        if (!extended) return;
        foreach (int slots in new[] { 32, 128 })
        {
            var graph = new Graph(4096, slots, pattern);
            PortableLiveCausalMode[] modes = [PortableLiveCausalMode.Disabled,
                PortableLiveCausalMode.Sparse, PortableLiveCausalMode.Adaptive];
            for (int sample = -1; sample < 5; ++sample)
                for (int offset = 0; offset < modes.Length; ++offset)
                    Run(graph, modes[(sample + 1 + offset) % modes.Length], pattern, slots, sample);
        }
    }

    private void Run(Graph graph, PortableLiveCausalMode mode, string pattern, int slots, int sample)
    {
        var session = graph.Rows[0].Effect.Id.Context.Session;
        using var ledger = new PortableEventPublication(session, graph.Rows.Length, PortableEventDomain.Semantic);
        if (mode != PortableLiveCausalMode.Disabled) ledger.EnableCausalIndex(mode);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        foreach (var row in graph.Rows) ledger.Publish(row.Effect);
        double publishNs = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        long publishBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(graph.Rows.Length, ledger.EventCount);
        var orders = ledger.ProjectPublicTimeline();
        for (int i = 0; i < orders.Count; ++i)
        {
            Assert.Equal(graph.Rows[i].Effect.Id, orders[i].Id);
            Assert.Equal(graph.Rows[i].Effect.Dependencies.ToArray(), orders[i].Dependencies.ToArray());
            ulong expectedTime = 0;
            foreach (int parent in graph.Rows[i].Parents)
                expectedTime = Math.Max(expectedTime, orders[parent].LogicalTime);
            Assert.Equal(expectedTime + 1, orders[i].LogicalTime);
        }
        if (mode != PortableLiveCausalMode.Disabled)
            Assert.Equal(graph.Frontier, ledger.CausalFrontier());
        var actual = new CausalRelation[graph.Queries.Length];
        allocated = GC.GetAllocatedBytesForCurrentThread();
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < actual.Length; ++i)
        {
            var (a, b) = graph.Queries[i];
            actual[i] = mode == PortableLiveCausalMode.Disabled ? graph.Relation(a, b) :
                ledger.CompareCausal(graph.Rows[a].Effect.Id, graph.Rows[b].Effect.Id);
        }
        double queryNs = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        long queryBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(graph.Answers, actual);
        if (sample >= 0)
        {
            output.WriteLine(FormattableString.Invariant(
                $"live_topology,{pattern},{slots},{mode},{sample},{graph.Rows.Length},{publishNs:F0},{publishBytes},{actual.Length},{queryNs:F0},{queryBytes}"));
            var cache = ledger.CausalCompletionCache;
            output.WriteLine(FormattableString.Invariant(
                $"live_completion,{pattern},{slots},{mode},{sample},{cache.Hits},{cache.Misses}"));
        }
    }
}
