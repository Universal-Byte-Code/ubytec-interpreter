using System.Diagnostics;
using System.Globalization;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryTests(ITestOutputHelper output)
{
    [Fact]
    public void BoundaryCompatibilityProjectionPreservesCanonicalWireAndPriorVersions()
    {
        var session = Guid.NewGuid();
        var original = PortableVectorClock.Empty(session);
        Assert.Empty(PortableCausalBoundary.FromVector(original).ToVector().Components.ToArray());
        for (ulong i = 0; i < 128; i++) original = original.Tick(i);
        original = original.Tick(ulong.MaxValue).Tick(ulong.MaxValue).Tick(1UL << 63);
        var boundary = PortableCausalBoundary.FromVector(original);
        Assert.Equal(original.Encode(), boundary.ToVector().Encode());
        Assert.Equal(original.EncodeAdaptive(), boundary.ToVector().EncodeAdaptive());
        var next = boundary.Tick(64).Tick(ulong.MaxValue - 1);
        var expected = original.Tick(64).Tick(ulong.MaxValue - 1);
        Assert.Equal(expected.Encode(), next.ToVector().Encode());
        Assert.Equal(expected.EncodeDelta(original, 1, 2, CausalDeltaMode.Monotonic),
            next.ToVector().EncodeDelta(boundary.ToVector(), 1, 2, CausalDeltaMode.Monotonic));
        Assert.Equal(original.Encode(), boundary.ToVector().Encode());
        Assert.Equal(original.Encode(), PortableCausalBoundary.FromVector(
            PortableVectorClock.Decode(original.Encode(), session)).ToVector().Encode());
    }

    [Fact]
    public void FullUnsignedDomainAndUniformPocketsRemainExact()
    {
        var session = Guid.NewGuid();
        var zero = PortableCausalBoundary.Empty(session);
        var full = zero;
        for (ulong i = 0; i < 4096; ++i) full = full.Tick(i);
        Assert.Equal(1L, full.RegionCount);
        var changed = full.Tick(2048).Tick(ulong.MaxValue);
        Assert.Equal(1UL, full.Counter(2048));
        Assert.Equal(2UL, changed.Counter(2048));
        Assert.Equal(1UL, changed.Counter(ulong.MaxValue));
        Assert.Equal(0UL, changed.Counter(4096));
        Assert.Equal(0UL, full.Counter(ulong.MaxValue));
        Assert.Equal(CausalRelation.Before, full.Compare(changed));
        Assert.Equal(CausalRelation.Equal, changed.Compare(full.Join(changed)));
        Assert.True(changed.Covers(new(new(session, 2048), 2)));
        Assert.False(full.Covers(new(new(session, 2048), 2)));
        Assert.Throws<InvalidOperationException>(() => full.Join(PortableCausalBoundary.Empty(Guid.NewGuid())));
        Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.Commit(new(new(session, 0), 2), []));
    }

    [Fact]
    public void AdaptiveOriginHandlesSeparatedAndNestedUnsignedRegions()
    {
        var session = Guid.NewGuid();
        var zero = PortableCausalBoundary.Empty(session);
        var low = zero.Tick(0);
        var high = zero.Tick(ulong.MaxValue);
        Assert.Equal(1L, high.RegionCount);
        Assert.Equal(CausalRelation.Concurrent, low.Compare(high));
        var both = low.Join(high);
        Assert.Equal(3L, both.RegionCount);
        Assert.Equal(3L, low.Tick(ulong.MaxValue).RegionCount);
        Assert.Equal(1UL, both.Counter(0));
        Assert.Equal(1UL, both.Counter(ulong.MaxValue));
        Assert.Equal(0UL, both.Counter(1));
        Assert.Equal(0UL, both.Counter(ulong.MaxValue - 1));
        Assert.Equal(CausalRelation.Before, high.Compare(both));
        Assert.Equal(CausalRelation.Equal, both.Compare(high.Join(low)));
        var adjacent = high.Tick(ulong.MaxValue - 1);
        Assert.Equal(1L, adjacent.RegionCount);
        Assert.Equal(CausalRelation.Before, high.Compare(adjacent));
        Assert.Equal(CausalRelation.Concurrent, low.Compare(adjacent));
        Assert.Equal(CausalRelation.Before, both.Compare(both.Join(adjacent)));
        Assert.Equal(0UL, high.Counter(ulong.MaxValue - 1));
    }

    [Fact]
    public void CompressedRadixJoinMatchesSparseAcrossArbitraryRegions()
    {
        var session = Guid.NewGuid();
        var rng = new Random(9001);
        ulong[] dimensions = [.. Enumerable.Range(0, 32).Select(x => (ulong)x),
            .. Enumerable.Range(0, 32).Select(x => ulong.MaxValue - (ulong)x),
            1UL << 32, 1UL << 63, (1UL << 63) + 17];
        var versions = new List<(PortableCausalBoundary Boundary, PortableVectorClock Sparse)>
        {
            (PortableCausalBoundary.Empty(session), PortableVectorClock.Empty(session))
        };
        for (int n = 0; n < 800; n++)
        {
            var a = versions[rng.Next(versions.Count)];
            var b = versions[rng.Next(versions.Count)];
            Assert.Equal(a.Sparse.Compare(b.Sparse), a.Boundary.Compare(b.Boundary));
            ulong dimension = dimensions[rng.Next(dimensions.Length)];
            var actual = a.Boundary.Join(b.Boundary).Tick(dimension);
            var expected = a.Sparse.Join(b.Sparse).Tick(dimension);
            foreach (ulong lane in dimensions) Assert.Equal(expected.Counter(lane), actual.Counter(lane));
            Assert.Equal(expected.Counter(777), actual.Counter(777));
            Assert.Equal(expected.Compare(a.Sparse), actual.Compare(a.Boundary));
            Assert.Equal(expected.Compare(b.Sparse), actual.Compare(b.Boundary));
            Assert.Equal(expected.Encode(), actual.ToVector().Encode());
            Assert.Equal(expected.Encode(), PortableCausalBoundary.FromVector(expected).ToVector().Encode());
            versions.Add((actual, expected));
        }
    }

    [Fact]
    public void NestedRegionComparisonAllocatesNothingAfterWarmup()
    {
        var session = Guid.NewGuid();
        var a = PortableCausalBoundary.Empty(session).Tick(ulong.MaxValue);
        var b = a.Tick(0).Tick(ulong.MaxValue - 1);
        for (int i = 0; i < 128; ++i) _ = a.Compare(b);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var relation = CausalRelation.Equal;
        for (int i = 0; i < 1024; ++i) relation = a.Compare(b);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(CausalRelation.Before, relation);
        Assert.Equal(0L, allocated);
        Assert.Equal(CausalRelation.After, b.Compare(a));
    }

    [Fact]
    public void ExactCausalMaximaRecoverHistoryAndMatchSparseOracle()
    {
        var session = Guid.NewGuid();
        var rng = new Random(491);
        var events = new List<(PortableRuntimeEventId Id, PortableCausalBoundary Boundary, PortableVectorClock Sparse)>();
        var last = new Dictionary<ulong, int>();
        var sequences = new Dictionary<ulong, ulong>();
        for (int n = 0; n < 220; n++)
        {
            ulong dimension = n % 5 == 0 ? ulong.MaxValue - (ulong)n : (ulong)rng.Next(0, 40);
            var parents = new HashSet<int>();
            if (last.TryGetValue(dimension, out int local)) parents.Add(local);
            if (n > 0) { parents.Add(rng.Next(n)); if (n % 3 == 0) parents.Add(rng.Next(n)); }
            ulong sequence = sequences.GetValueOrDefault(dimension) + 1;
            var id = new PortableRuntimeEventId(new(session, dimension), sequence);
            var b = PortableCausalBoundary.Commit(id, parents.Select(i => events[i].Boundary));
            var s = PortableVectorClock.Commit(id, parents.Select(i => events[i].Sparse));
            events.Add((id, b, s)); last[dimension] = n; sequences[dimension] = sequence;
            foreach (var prior in events)
            {
                Assert.Equal(s.Counter(prior.Id.Context.Ordinal), b.Counter(prior.Id.Context.Ordinal));
                Assert.Equal(s.Compare(prior.Sparse), b.Compare(prior.Boundary));
                Assert.Equal(s.Counter(prior.Id.Context.Ordinal) >= prior.Id.Sequence, b.Covers(prior.Id));
            }
        }
        // Pareto maxima of a selected finite set in the causal partial order.
        var selected = events.Where((_, i) => i % 4 == 0).ToArray();
        var maxima = selected.Where(x => !selected.Any(y => x.Id != y.Id && y.Boundary.Covers(x.Id))).ToArray();
        Assert.NotEmpty(maxima);
        var all = selected.Aggregate(PortableCausalBoundary.Empty(session), (a, x) => a.Join(x.Boundary));
        var frontier = maxima.Aggregate(PortableCausalBoundary.Empty(session), (a, x) => a.Join(x.Boundary));
        Assert.Equal(CausalRelation.Equal, all.Compare(frontier));
        foreach (var x in maxima)
            foreach (var y in maxima)
                if (x.Id != y.Id) Assert.False(y.Boundary.Covers(x.Id));
    }

    [Theory]
    [InlineData("local")]
    [InlineData("ring")]
    [InlineData("fan")]
    [InlineData("churn")]
    public void BoundaryBenchmark(string pattern)
    {
        int count = int.Parse(Environment.GetEnvironmentVariable("UBYTEC_BOUNDARY_BENCH_EVENTS") ?? "512",
            CultureInfo.InvariantCulture);
        const int contexts = 32;
        var session = Guid.NewGuid();
        var sparse = new PortableVectorClock?[contexts];
        var boundary = new PortableCausalBoundary?[contexts];
        long sparseBytes = 0, boundaryBytes = 0, sparseTicks = 0, boundaryTicks = 0;
        long peakRegions = 0;
        int peakLanes = 0;
        for (int n = 0; n < count; ++n)
        {
            int slot = n % contexts;
            ulong dimension = pattern == "churn" ? (ulong)n + contexts : (ulong)slot;
            var parents = new List<int>();
            void Add(int source) { if (sparse[source] is not null && !parents.Contains(source)) parents.Add(source); }
            Add(slot);
            if (pattern is "ring" or "churn") Add((slot + contexts - 1) % contexts);
            if (pattern == "fan")
            {
                if (slot == 0) { for (int i = 1; i < contexts; ++i) Add(i); }
                else Add(0);
            }
            ulong sequence = pattern == "churn" ? 1 : (sparse[slot]?.Counter(dimension) ?? 0) + 1;
            var id = new PortableRuntimeEventId(new(session, dimension), sequence);
            long allocated = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
            var s = PortableVectorClock.Commit(id, parents.Select(i => sparse[i]!));
            sparseTicks += Stopwatch.GetTimestamp() - started;
            sparseBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
            allocated = GC.GetAllocatedBytesForCurrentThread(); started = Stopwatch.GetTimestamp();
            var b = PortableCausalBoundary.Commit(id, parents.Select(i => boundary[i]!));
            boundaryTicks += Stopwatch.GetTimestamp() - started;
            boundaryBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
            sparse[slot] = s; boundary[slot] = b;
            peakLanes = Math.Max(peakLanes, s.Components.Length);
            peakRegions = Math.Max(peakRegions, b.RegionCount);
            Assert.Equal(sequence, b.Counter(dimension));
            foreach (var lane in s.Components) Assert.Equal(lane.Counter, b.Counter(lane.Dimension));
            Assert.Equal(0UL, b.Counter(ulong.MaxValue));
        }
        output.WriteLine(FormattableString.Invariant(
            $"pattern={pattern}; events={count}; sparse_ms={1000.0 * sparseTicks / Stopwatch.Frequency:F3}; boundary_ms={1000.0 * boundaryTicks / Stopwatch.Frequency:F3}; sparse_alloc={sparseBytes}; boundary_alloc={boundaryBytes}; peak_lanes={peakLanes}; peak_regions={peakRegions}"));
    }
}
