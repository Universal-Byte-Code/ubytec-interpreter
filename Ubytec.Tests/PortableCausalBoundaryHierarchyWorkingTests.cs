using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryHierarchyWorkingTests
{
    private static PortableSymbolicCausalBoundary Part(Guid session, ulong step, ulong residue,
        UInt128 length, ulong counter) =>
        PortableSymbolicCausalBoundary.Create(session, step, residue, [new(0, length, counter)]);

    [Fact]
    public void HugeIndependentResiduesSealWithoutMaterialization()
    {
        var session = Guid.NewGuid();
        var state = PortableHierarchicalCausalBoundary.Empty(session);
        UInt128 length = (UInt128)1 << 58;
        for (ulong i = 0; i < 64; ++i)
            state = state.Join(Part(session, 64, i, length, i + 1));
        Assert.Equal(7L, state.SealedBlocks);
        for (ulong i = 0; i < 64; ++i)
        {
            Assert.Equal(i + 1, state.Counter(i));
            Assert.Equal(i + 1, state.Counter(ulong.MaxValue - 63 + i));
        }
        var next = state.Tick(ulong.MaxValue).Tick(0);
        Assert.Equal(65UL, next.Counter(ulong.MaxValue));
        Assert.Equal(2UL, next.Counter(0));
        Assert.Equal(64UL, state.Counter(ulong.MaxValue));
        Assert.Equal(1UL, state.Counter(0));
    }

    [Fact]
    public void LiveSurfacePromotesHugeResiduesWithoutExpandingAndMergesSharedForests()
    {
        Guid session = Guid.NewGuid();
        UInt128 length = (UInt128)1 << 58;
        PortableLiveCausalIndex.Surface state = default;
        PortableLiveCausalIndex.Surface Add(PortableLiveCausalIndex.Surface basis, ulong residue, ulong counter) =>
            basis.Join(new(new PortableCompositeCausalBoundary(Part(session, 64, residue, length, counter)), null), session);
        for (ulong i = 0; i < 32; ++i) state = Add(state, i, i + 1);
        Assert.NotNull(state.Hierarchy);
        var left = state;
        var right = state;
        for (ulong i = 32; i < 48; ++i) left = Add(left, i, i + 1);
        for (ulong i = 48; i < 64; ++i) right = Add(right, i, i + 1);
        var joined = left.Join(right, session);
        Assert.NotNull(joined.Hierarchy);
        Assert.True(joined.Hierarchy!.SealedBlocks <= left.Hierarchy!.SealedBlocks + right.Hierarchy!.SealedBlocks + 1);
        for (ulong i = 0; i < 64; ++i)
        {
            Assert.Equal(i + 1, joined.Counter(i));
            Assert.Equal(i + 1, joined.Counter(ulong.MaxValue - 63 + i));
            Assert.Equal(i < 32 ? i + 1 : 0UL, state.Counter(i));
        }
        Assert.Equal(0UL, left.Counter(63));
        Assert.Equal(0UL, right.Counter(32));
        var again = joined.Join(joined, session);
        Assert.Same(joined.Hierarchy, again.Hierarchy);
    }

    [Fact]
    public void FiniteLiveHierarchyUnionsMatchRadixAcrossSharedBranches()
    {
        Guid session = Guid.NewGuid();
        PortableLiveCausalIndex.Surface basis = default;
        var oracle = PortableCausalBoundary.Empty(session);
        for (ulong i = 0; i < 32; ++i)
        {
            var part = Part(session, 128, i, 16, i + 1);
            basis = basis.Join(new(new PortableCompositeCausalBoundary(part), null), session);
            oracle = oracle.Join(part.ToRadix());
        }
        var leftPart = Part(session, 128, 40, 16, 99);
        var rightPart = Part(session, 128, 90, 16, 100);
        var left = basis.Join(new(new PortableCompositeCausalBoundary(leftPart), null), session);
        var right = basis.Join(new(new PortableCompositeCausalBoundary(rightPart), null), session);
        var actual = left.Join(right, session);
        var expected = oracle.Join(leftPart.ToRadix()).Join(rightPart.ToRadix());
        Assert.Equal(CausalRelation.Equal, expected.Compare(actual.ToRadix(session)));
        Assert.Equal(CausalRelation.Equal, expected.Compare(right.Join(left, session).ToRadix(session)));
        Assert.Equal(CausalRelation.Equal, oracle.Compare(basis.ToRadix(session)));
    }

    [Theory]
    [InlineData(31, 0)]
    [InlineData(32, 32)]
    [InlineData(63, 0)]
    [InlineData(64, 64)]
    public void SharedForestSuffixSkipsOnlyIdenticalPersistentRoots(int blocks, int expectedShared)
    {
        Guid session = Guid.NewGuid();
        var basis = PortableHierarchicalCausalBoundary.Empty(session, new PortableCausalTopologyMemo(64));
        var oracle = PortableCausalBoundary.Empty(session);
        const ulong stride = 4096;
        int prefix = (blocks + 1) * 8;
        // Short runs can rebase to singleton runs and fuse up to RunBudget
        // terms. Force independent components while keeping the finite
        // materialization small enough for a full radix oracle.
        UInt128 length = (UInt128)PortableSymbolicCausalBoundary.RunBudget + 1;
        PortableSymbolicCausalBoundary At(int i) => Part(session, stride, (ulong)i, length, (ulong)i + 1);
        for (int i = 0; i < prefix; ++i)
        {
            var part = At(i);
            basis = basis.Join(part);
            oracle = oracle.Join(part.ToRadix());
        }
        Assert.Equal((long)blocks, basis.SealedBlocks);
        var left = basis;
        var right = basis;
        var expected = oracle;
        for (int i = 0; i < 8; ++i)
        {
            var a = At(prefix + i);
            var b = At(prefix + 8 + i);
            left = left.Join(a);
            right = right.Join(b);
            expected = expected.Join(a.ToRadix()).Join(b.ToRadix());
        }
        // Radix overlays must still be merged, even if the whole forest is shared.
        left = left.Tick(ulong.MaxValue);
        right = right.Tick(ulong.MaxValue - 1);
        expected = expected.Tick(ulong.MaxValue).Tick(ulong.MaxValue - 1);
        Assert.Equal((long)blocks + 1, left.SealedBlocks);
        Assert.Equal((long)blocks + 1, right.SealedBlocks);
        var actual = left.JoinHierarchy(right, out long shared);
        var reference = left.JoinHierarchy(right, out _, skipSharedSuffix: false);
        Assert.Equal((long)expectedShared, shared);
        Assert.Equal(reference.SealedBlocks, actual.SealedBlocks);
        Assert.Equal(CausalRelation.Equal, expected.Compare(actual.ToRadix()));
        Assert.Equal(CausalRelation.Equal, expected.Compare(reference.ToRadix()));
        Assert.Equal(CausalRelation.Equal, expected.Compare(right.JoinHierarchy(left).ToRadix()));
        Assert.Equal(CausalRelation.Equal, oracle.Compare(basis.ToRadix()));

        // An entire incoming forest can be a strict suffix of a larger
        // forest. Its active and radix overlays still require an exact join.
        var ancestorOverlay = basis.Tick(ulong.MaxValue - 2);
        var subset = left.JoinHierarchy(ancestorOverlay, out long subsetShared);
        var subsetReference = left.JoinHierarchy(ancestorOverlay, out _, skipSharedSuffix: false);
        Assert.Equal((long)expectedShared, subsetShared);
        Assert.Equal(subsetReference.SealedBlocks, subset.SealedBlocks);
        Assert.Equal(CausalRelation.Equal, left.ToRadix().Tick(ulong.MaxValue - 2).Compare(subset.ToRadix()));
        Assert.Equal(CausalRelation.Equal, subsetReference.ToRadix().Compare(subset.ToRadix()));

        // Subsequent unions may rearrange roots. Rejoin a descendant and
        // independently constructed equal geometry; reference identity,
        // never geometry or counters, is the admission proof.
        var extended = actual.Join(At(prefix + 16));
        var union = extended.JoinHierarchy(left, out _);
        var unionReference = extended.JoinHierarchy(left, out _, skipSharedSuffix: false);
        Assert.Equal(unionReference.SealedBlocks, union.SealedBlocks);
        Assert.Equal(CausalRelation.Equal, extended.ToRadix().Compare(union.ToRadix()));
        var independent = PortableHierarchicalCausalBoundary.Empty(session);
        for (int i = 0; i < prefix; ++i) independent = independent.Join(At(i));
        var independentUnion = basis.JoinHierarchy(independent, out long independentShared);
        Assert.Equal(0L, independentShared);
        Assert.Equal(CausalRelation.Equal, oracle.Compare(independentUnion.ToRadix()));
    }

    [Fact]
    public void SealedTopologyReusesGeometryWithoutSharingValuesOrPlacement()
    {
        Guid session = Guid.NewGuid();
        var memo = new PortableCausalTopologyMemo(64);
        PortableCompositeCausalBoundary Block(ulong anchor, ulong scale, ulong value)
        {
            var part = PortableSymbolicCausalBoundary.Create(session, scale, anchor % scale,
                Enumerable.Range(0, 8).Select(i =>
                {
                    UInt128 start = (UInt128)(anchor / scale) + (ulong)i * 3;
                    return new PortableCausalBoundary.UniformInterval(start, start + 2, value + (ulong)i);
                }).ToArray());
            return new(part);
        }
        var a = Block(0, 1, 10);
        var b = Block(100, 5, 100);
        var first = a.TryBindTopology(memo)!;
        var second = b.TryBindTopology(memo)!;
        Assert.False(first.CacheHit);
        Assert.True(second.CacheHit);
        Assert.Same(first.Plan, second.Plan);
        for (ulong i = 0; i < 30; ++i)
        {
            Assert.Equal(a.Counter(i), first.Counter(i));
            Assert.Equal(b.Counter(100 + i * 5), second.Counter(100 + i * 5));
            Assert.Equal(0UL, second.Counter(101 + i * 5));
        }
        // Eight incompatible single-run residues per sealed block.
        // Unlike multi-run components, these blocks remain within the
        // memo admission extent. Each block has a translated geometry.
        var left = PortableHierarchicalCausalBoundary.Empty(session, memo);
        for (ulong i = 0; i < 64; ++i)
            left = left.Join(Part(session, 64, i, 128, i + 1));
        Assert.Equal(7L, left.SealedBlocks);
        var diagnostic = left.TopologyBindings();
        Assert.Equal(7L, diagnostic.Bound);
        Assert.True(diagnostic.Reused > 0);
        var oracle = left.ToRadix();
        for (ulong i = 0; i < 40000; i += 17)
            Assert.Equal(oracle.Counter(i), left.Counter(i));
        Assert.Equal(10UL, first.Counter(0));
        Assert.Equal(100UL, second.Counter(100));
    }

    [Fact]
    public void ForestCarryAndRandomOperationsMatchRadix()
    {
        var session = Guid.NewGuid();
        var state = PortableHierarchicalCausalBoundary.Empty(session);
        var oracle = PortableCausalBoundary.Empty(session);
        for (ulong i = 0; i < 64; ++i)
        {
            var part = Part(session, 128, i, 16, i + 1);
            state = state.Join(part);
            oracle = oracle.Join(part.ToRadix());
        }
        Assert.Equal(7L, state.SealedBlocks);
        var previous = state;
        var random = new Random(71063);
        for (int i = 0; i < 80; ++i)
        {
            ulong stride = (ulong)random.Next(1, 35);
            var part = Part(session, stride, (ulong)random.Next((int)stride),
                (UInt128)random.Next(1, 70), (ulong)random.Next(1, 100));
            state = state.Join(part);
            oracle = oracle.Join(part.ToRadix());
            ulong lane = (ulong)random.Next(2048);
            state = state.Tick(lane);
            oracle = oracle.Tick(lane);
            Assert.Equal(oracle.Counter(lane), state.Counter(lane));
            Assert.Equal(CausalRelation.Equal, oracle.Compare(state.ToRadix()));
        }
        Assert.Equal(1UL, previous.Counter(0));
    }

    [Fact]
    public void ResidueMaskHandlesFiniteRunsAndWraparoundExactly()
    {
        var session = Guid.NewGuid();
        var rng = new Random(71065);
        for (int i = 0; i < 256; ++i)
        {
            ulong stride = (ulong)rng.Next(1, 150);
            ulong residue = (ulong)rng.Next((int)stride);
            ulong start = (ulong)rng.Next(100);
            ulong length = (ulong)rng.Next(1, 180);
            var part = PortableSymbolicCausalBoundary.Create(session, stride, residue,
                [new(start, (UInt128)start + length, 1)]);
            ulong expected = 0;
            for (ulong j = 0; j < length; ++j)
                expected |= 1UL << (int)(((start + j) * stride + residue) & 63);
            Assert.Equal(expected, new PortableCompositeCausalBoundary(part).ResidueMask64());
        }
        var end = PortableSymbolicCausalBoundary.Create(session, 1, 0,
            [new(ulong.MaxValue, (UInt128)ulong.MaxValue + 1, 1)]);
        Assert.Equal(1UL << 63, new PortableCompositeCausalBoundary(end).ResidueMask64());
    }

    [Fact]
    public void AffineHullUsesFiniteOccupiedPointsRatherThanDeclaredStride()
    {
        var session = Guid.NewGuid();
        var a = PortableSymbolicCausalBoundary.Create(session, 1, 0,
            [new(1, 2, 1), new(258, 259, 1), new(515, 516, 1)]);
        var hull = new PortableCompositeCausalBoundary(a).AffineHull();
        Assert.Equal(1UL, hull.Anchor);
        Assert.Equal(257UL, hull.Modulus);

        var b = PortableSymbolicCausalBoundary.Create(session, ulong.MaxValue, 0,
            [new(0, 2, 1)]);
        Assert.Equal(ulong.MaxValue, new PortableCompositeCausalBoundary(b).AffineHull().Modulus);

        var state = PortableHierarchicalCausalBoundary.Empty(session);
        var parts = new List<PortableSymbolicCausalBoundary>();
        for (ulong i = 0; i < 64; ++i)
        {
            var part = Part(session, 257 * 128, i * 257, 32, i + 1);
            parts.Add(part);
            state = state.Join(part);
        }
        for (ulong i = 0; i < 128; ++i)
        {
            ulong point = 17 * 257 * 128 + i * 257;
            foreach (ulong dimension in new[] { point, point + 1, point - 1 })
            {
                ulong expected = parts.Max(p => p.Counter(dimension));
                Assert.Equal(expected, state.Counter(dimension));
                Assert.Equal(expected, state.CounterWithResidueMaskOnly(dimension));
                Assert.Equal(expected, state.CounterWithoutResiduePruning(dimension));
            }
        }
    }

    [Fact]
    public void PackedDisjunctionPreservesMaximumAndFiniteBounds()
    {
        var session = Guid.NewGuid();
        var a = new PortableCompositeCausalBoundary(Part(session, 5, 1, 200, 11));
        var b = new PortableCompositeCausalBoundary(Part(session, 7, 2, 200, 23));
        var block = a.TryJoin(b)!.Value;
        var rows = block.TryPackRuns();
        Assert.NotNull(rows);
        Assert.Equal(23UL, rows![0].Counter);
        for (ulong i = 0; i < 1600; ++i)
            foreach (ulong known in new ulong[] { 0, 12, 24 })
                Assert.Equal(Math.Max(known, block.Counter(i)),
                    PortableCompositeCausalBoundary.PackedCounter(rows, i, known));

        var highA = PortableSymbolicCausalBoundary.Create(session, 2, 0,
            [new(((UInt128)1 << 63) - 32, (UInt128)1 << 63, 7)]);
        var highB = PortableSymbolicCausalBoundary.Create(session, 2, 1,
            [new(((UInt128)1 << 63) - 32, (UInt128)1 << 63, 9)]);
        var high = new PortableCompositeCausalBoundary(highA)
            .TryJoin(new PortableCompositeCausalBoundary(highB))!.Value;
        var highRows = high.TryPackRuns();
        Assert.NotNull(highRows);
        for (ulong i = 0; i < 16; ++i)
            Assert.Equal(high.Counter(ulong.MaxValue - i),
                PortableCompositeCausalBoundary.PackedCounter(highRows!, ulong.MaxValue - i, 0));
    }

    [Fact]
    public void ResidueOrderedBulkBuildAgreesWithArbitraryInsertionOrder()
    {
        var session = Guid.NewGuid();
        var rng = new Random(71066);
        var parts = Enumerable.Range(0, 128).Select(i =>
        {
            ulong stride = (ulong)rng.Next(32, 256);
            return Part(session, stride, (ulong)rng.Next((int)stride),
                (UInt128)rng.Next(1, 50), (ulong)(i + 1));
        }).ToArray();
        var expected = PortableCausalBoundary.Empty(session);
        foreach (var part in parts) expected = expected.Join(part.ToRadix());
        var ordered = PortableHierarchicalCausalBoundary.BuildResidueOrdered(session, parts);
        var reversed = PortableHierarchicalCausalBoundary.BuildResidueOrdered(session, parts.Reverse());
        Assert.Equal(CausalRelation.Equal, expected.Compare(ordered.ToRadix()));
        Assert.Equal(CausalRelation.Equal, expected.Compare(reversed.ToRadix()));
        for (ulong i = 0; i < 8192; i += 13)
            Assert.Equal(expected.Counter(i), ordered.Counter(i));
        Assert.Throws<InvalidOperationException>(() =>
            PortableHierarchicalCausalBoundary.BuildResidueOrdered(session,
                parts.Append(Part(Guid.NewGuid(), 2, 1, 20, 1))));
    }
}


// Compare identical sealed forests with and without normalized geometry
// plans, rather than infer a speedup from cache-hit counts.
public sealed class PortableLiveHierarchyMemoBenchmarkTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void SharedSuffixJoinComparison()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        var session = Guid.NewGuid();
        foreach (int blocks in new[] { 16, 64, 256 })
        {
            const ulong stride = 8192;
            const int joins = 64;
            UInt128 length = (UInt128)1 << 40;
            int prefix = (blocks + 1) * 8;
            PortableSymbolicCausalBoundary At(int i) =>
                PortableSymbolicCausalBoundary.Create(session, stride, (ulong)i,
                    [new(0, length, (ulong)i + 1)]);
            var basis = PortableHierarchicalCausalBoundary.Empty(session);
            for (int i = 0; i < prefix; ++i) basis = basis.Join(At(i));
            var left = basis;
            var right = basis;
            for (int i = 0; i < 8; ++i)
            {
                left = left.Join(At(prefix + i));
                right = right.Join(At(prefix + 8 + i));
            }
            Assert.Equal((long)blocks + 1, left.SealedBlocks);
            var exact = left.JoinHierarchy(right, out long shared);
            Assert.Equal((long)blocks, shared);
            var reference = left.JoinHierarchy(right, out _, skipSharedSuffix: false);
            Assert.Equal(reference.SealedBlocks, exact.SealedBlocks);
            for (int i = 0; i < prefix + 16; ++i)
            {
                ulong lane = (ulong)i;
                Assert.Equal(lane + 1, exact.Counter(lane));
                Assert.Equal(reference.Counter(lane), exact.Counter(lane));
                Assert.Equal(reference.Counter(((ulong)length - 1) * stride + lane),
                    exact.Counter(((ulong)length - 1) * stride + lane));
            }
            for (int sample = -2; sample < 5; ++sample)
                for (int offset = 0; offset < 2; ++offset)
                {
                    bool prune = ((sample + 2 + offset) & 1) != 0;
                    long total = 0, skipped = 0;
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = System.Diagnostics.Stopwatch.GetTimestamp();
                    for (int j = 0; j < joins; ++j)
                    {
                        var result = left.JoinHierarchy(right, out long common, prune);
                        total += result.SealedBlocks;
                        skipped += common;
                    }
                    double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(exact.SealedBlocks * joins, total);
                    Assert.Equal(prune ? (long)blocks * joins : 0L, skipped);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"live_shared_suffix,{blocks},{prune},{sample},{joins},{skipped},{elapsed:F0},{allocated}"));
                }
        }
    }

    [Fact]
    public void MemoizedSealedLeafComparison()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        var session = Guid.NewGuid();
        var parts = Enumerable.Range(0, 64).Select(i =>
            PortableSymbolicCausalBoundary.Create(session, 64, (ulong)i,
                [new(0, (UInt128)1 << 58, (ulong)i + 1)])).ToArray();
        const int probes = 131072;
        var queries = new ulong[probes];
        ulong x = 71069, expected = 0;
        for (int i = 0; i < probes; ++i)
        {
            x = unchecked(x * 6364136223846793005UL + 1442695040888963407UL);
            queries[i] = x;
            expected += (x & 63) + 1;
        }
        for (int sample = -2; sample < 7; ++sample)
            for (int offset = 0; offset < 2; ++offset)
            {
                bool memoized = ((sample + 2 + offset) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                var memo = memoized ? new PortableCausalTopologyMemo(64) : null;
                var state = PortableHierarchicalCausalBoundary.Empty(session, memo);
                foreach (var part in parts) state = state.Join(part);
                double buildNs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                long buildBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(7L, state.SealedBlocks);
                var diagnostic = state.TopologyBindings();
                Assert.Equal(memoized ? 7L : 0L, diagnostic.Bound);
                if (memoized) Assert.True(diagnostic.Reused > 0);
                ulong checksum = 0;
                bytes = GC.GetAllocatedBytesForCurrentThread();
                start = System.Diagnostics.Stopwatch.GetTimestamp();
                foreach (ulong query in queries) checksum += state.Counter(query);
                double queryNs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                long queryBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(expected, checksum);
                // Verify every residue, including both unsigned endpoints.
                for (ulong residue = 0; residue < 64; ++residue)
                {
                    Assert.Equal(residue + 1, state.Counter(residue));
                    Assert.Equal(residue + 1, state.Counter(ulong.MaxValue - 63 + residue));
                }
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"live_memo,{memoized},{sample},{state.SealedBlocks},{diagnostic.Bound},{diagnostic.Reused},{buildNs:F0},{buildBytes},{probes},{queryNs:F0},{queryBytes}"));
            }
    }
}
