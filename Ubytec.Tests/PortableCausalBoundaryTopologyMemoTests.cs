using Ubytec.Language.Portable;
using Xunit;
using Row = Ubytec.Language.Portable.PortableCausalTopologyMemo.Row;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryTopologyMemoTests
{
    [Fact]
    public void SharedSequenceDagDeduplicatesFragmentsWithoutAliasingWholeShapes()
    {
        var memo = new PortableSequenceTopologyMemo<int>(rootCapacity: 1, fragmentCapacity: 1);
        var block = Enumerable.Range(0, 16).ToArray();
        var repeated = block.Concat(block).ToArray();
        var root = memo.Record(repeated);
        Assert.Same(root.Left, root.Right);
        Assert.True(memo.FragmentHits > 0);
        Assert.True(memo.Contains(repeated));
        Assert.Same(root, memo.Record(repeated));

        var changed = repeated.ToArray();
        changed[31] = 100;
        Assert.False(memo.Contains(changed));
        var other = memo.Record(changed);
        Assert.NotSame(root, other);
        Assert.True(other.Matches(changed));
        Assert.False(other.Matches(repeated));
        Assert.False(memo.Contains(repeated));
        Assert.True(root.Matches(repeated)); // old root owns evicted fragments
        Assert.False(root.Matches(changed));
    }

    [Fact]
    public void SharedSequenceDagMatchesExactOrderedSequencesAtEveryFragmentBoundary()
    {
        var memo = new PortableSequenceTopologyMemo<int>();
        var random = new Random(217);
        foreach (int length in new[] { 1, 15, 16, 17, 31, 32, 33, 65, 97, 255, 256 })
        {
            var input = Enumerable.Range(0, length).Select(_ => random.Next(4)).ToArray();
            var root = memo.Record(input);
            Assert.Equal(length, root.Count);
            Assert.True(root.Matches(input));
            Assert.True(memo.Contains(input));
            for (int i = 0; i < length; i++)
            {
                var altered = input.ToArray();
                altered[i] += 4;
                Assert.False(root.Matches(altered));
                Assert.False(memo.Contains(altered));
            }
        }
        Assert.Throws<ArgumentException>(() => memo.Record(Array.Empty<int>()));
    }

    [Fact]
    public void SharedAffineMathSeparatesExactPlacementFromModularResiduals()
    {
        Assert.Equal(0UL, PortableAffineMath.Gcd(0, 0));
        Assert.Equal(6UL, PortableAffineMath.Gcd(18, 30));
        Assert.Equal(ulong.MaxValue, PortableAffineMath.Distance(0, ulong.MaxValue));
        Assert.True(PortableAffineMath.IsFiniteProgression(ulong.MaxValue, ulong.MaxValue, 0));
        Assert.True(PortableAffineMath.IsFiniteProgression(0, ulong.MaxValue, 1));
        Assert.False(PortableAffineMath.IsFiniteProgression(1, 0, 1));
        Assert.False(PortableAffineMath.IsFiniteProgression(0, 7, 2));
        Assert.False(PortableAffineMath.IsFiniteProgression(0, 7, 0));

        var p = new PortableCausalTopologyMemo.Placement(ulong.MaxValue - 12, 3);
        Assert.True(p.TryNormalize(ulong.MaxValue, out var index));
        Assert.Equal(4UL, index);
        Assert.Equal(ulong.MaxValue, p.Expand(index));
        Assert.False(p.TryNormalize(ulong.MaxValue - 1, out _));
        Assert.False(p.TryNormalize(0, out _));
        Assert.False(PortableAffineMath.TryNormalize(0, 0, 0, out _));
        Assert.Throws<OverflowException>(() => p.Expand(5));

        ulong residual = PortableAffineMath.ResidualModular(0, ulong.MaxValue);
        Assert.Equal(1UL, residual);
        Assert.Equal(0UL, PortableAffineMath.AdvanceModular(ulong.MaxValue, residual, 1));
        Assert.Throws<OverflowException>(() => PortableAffineMath.AdvanceChecked(ulong.MaxValue, residual, 1));
        Assert.Equal(ulong.MaxValue - 2, PortableAffineMath.AdvanceModular(3, unchecked(0UL - 2), 3));
    }

    [Fact]
    public void SharedAffinePhaseReconstructsWideIndicesAndOperationalIntervals()
    {
        foreach (int period in new[] { 1, 2, 4, 8, 31, 32, 256 })
            foreach (ulong index in new[] { 0UL, 1UL, 31UL, 32UL, 99UL, ulong.MaxValue })
            {
                ulong quotient = PortableAffineMath.SplitPeriod(index, period, out int phase);
                Assert.InRange(phase, 0, period - 1);
                Assert.Equal(index, checked(quotient * (ulong)period + (ulong)phase));
            }
        var region = new PortableTypedRegionPlan.Region(10, 13);
        Assert.False(region.Contains(9));
        Assert.True(region.Contains(10));
        Assert.True(region.Continues(10, 11));
        Assert.False(region.Continues(12, 13));
        Assert.False(region.Contains(13));
    }

    [Fact]
    public void SharedTopologyMemoTableKeepsExactCollisionPolicyWithIndependentDomains()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PortableTopologyMemoTable<string>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PortableTopologyMemoTable<string>(3));
        var table = new PortableTopologyMemoTable<string>(1);
        var other = new PortableTopologyMemoTable<string>(1);
        Assert.Equal(1, table.Capacity);
        Assert.Null(table.Probe(ulong.MaxValue, out int slot));
        var a = new string('A', 5);
        var b = new string('B', 5);
        table.Publish(slot, a);
        var candidate = table.Probe(0, out int collision);
        Assert.Same(a, candidate); // candidate is NOT evidence of equality
        Assert.NotEqual(b, candidate);
        table.Publish(collision, b);
        Assert.Same(b, table.Probe(ulong.MaxValue, out _));
        Assert.Null(other.Probe(0, out _));
        Assert.Equal("AAAAA", a); // eviction cannot invalidate a live entry
    }

    [Fact]
    public void LazyTopologyMemoDirectoryIsPublishedOnlyOnceAcrossWorkers()
    {
        PortableTopologyMemoTable<string>? directory = null;
        var observed = new PortableTopologyMemoTable<string>[32];
        Parallel.For(0, observed.Length, i =>
            observed[i] = PortableTopologyMemoTable<string>.Ensure(ref directory, 8));
        Assert.NotNull(directory);
        Assert.All(observed, x => Assert.Same(directory, x));
        directory!.Publish(7, "immutable");
        Assert.Same(directory, PortableTopologyMemoTable<string>.Ensure(ref directory, 8));
        Assert.NotNull(directory);
        Assert.Equal("immutable", directory.Probe(ulong.MaxValue, out _));
    }

    [Fact]
    public void AffineInstancesSharePlanButNotValuesOrCoordinates()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] a = [new(0, 20, 2), new(3, 21, 3), new(22, 22, 0)];
        Row[] b = [new(100, 160, 6), new(109, 163, 9), new(166, 166, 42)];
        var plan = memo.Compile(a, out var first, out bool miss);
        var shared = memo.Compile(b, out var second, out bool hit);
        Assert.False(miss);
        Assert.True(hit);
        Assert.Same(plan, shared);
        Assert.Equal(0UL, first.Anchor);
        Assert.Equal(100UL, second.Anchor);
        Assert.Equal(3UL, second.Scale);
        for (ulong i = 0; i < 30; ++i)
        {
            Assert.Equal(plan.Counter(first, [2, 5, 7], i),
                shared.Counter(second, [2, 5, 7], 100 + 3 * i));
            Assert.Equal(0UL, shared.Counter(second, [3, 9, 12], 101 + 3 * i));
        }
        Assert.Equal(5UL, plan.Counter(first, [2, 5, 7], 6));
        Assert.Equal(9UL, shared.Counter(second, [3, 9, 12], 118));
    }

    [Fact]
    public void ReplacementCannotConfuseShapesOrInvalidateExistingPlans()
    {
        var memo = new PortableCausalTopologyMemo(1);
        var a = memo.Compile([new(0, 10, 2), new(1, 13, 3)], out var pa, out _);
        var b = memo.Compile([new(0, 10, 2), new(1, 16, 3)], out var pb, out bool hit);
        Assert.False(hit);
        Assert.NotSame(a, b);
        Assert.Equal(0UL, a.Counter(pa, [1, 2], 16));
        Assert.Equal(2UL, b.Counter(pb, [1, 2], 16));
        Assert.NotSame(a, memo.Compile([new(0, 10, 2), new(1, 13, 3)], out _, out hit));
        Assert.False(hit);
    }

    [Fact]
    public void FiniteProgressionsMatchIndependentOracleIncludingWideDomain()
    {
        var memo = new PortableCausalTopologyMemo();
        var rng = new Random(71069);
        foreach (int count in new[] { 0, 1, 8, 64, 65, 129 })
        {
            var rows = new Row[count];
            var values = new ulong[count];
            for (int i = 0; i < count; ++i)
            {
                ulong start = (ulong)rng.Next(100);
                ulong step = (ulong)rng.Next(1, 80);
                rows[i] = new(start, start + step * (ulong)rng.Next(0, 90), step);
                values[i] = (ulong)rng.Next(0, 100);
            }
            var plan = memo.Compile(rows, out var placement, out _);
            for (ulong d = 0; d < 8000; d += 7)
            {
                ulong expected = 0;
                for (int i = 0; i < rows.Length; ++i)
                    if (d >= rows[i].First && d <= rows[i].Last &&
                        (d - rows[i].First) % rows[i].Step == 0)
                        expected = Math.Max(expected, values[i]);
                Assert.Equal(expected, plan.Counter(placement, values, d));
            }
        }
        var wide = memo.Compile([new(0, ulong.MaxValue, 1), new(ulong.MaxValue, ulong.MaxValue, 0)],
            out var p, out _);
        Assert.Equal(9UL, wide.Counter(p, [2, 9], ulong.MaxValue));
        Assert.Equal(2UL, wide.Counter(p, [2, 9], ulong.MaxValue - 1));
        Assert.Throws<ArgumentException>(() => memo.Compile([new(1, 4, 2)], out _, out _));
    }

    [Fact]
    public void CompiledMeetIsExactAndReusableAcrossAffinePlacements()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] rows = [new(0, 100, 4), new(1, 100, 3), new(2, 98, 6), new(3, 99, 8)];
        var plan = memo.Compile(rows, out var placement, out _);
        var meet = plan.CompileMeet(2, out bool hit);
        Assert.False(hit);
        Assert.Same(meet, plan.CompileMeet(2, out hit));
        Assert.True(hit);
        var shifted = rows.Select(r => new Row(1000 + 7 * r.First, 1000 + 7 * r.Last, 7 * r.Step)).ToArray();
        var shared = memo.Compile(shifted, out var shiftedPlacement, out hit);
        Assert.True(hit);
        Assert.Same(meet, shared.CompileMeet(2, out hit));
        Assert.True(hit);
        for (ulong d = 0; d < 120; ++d)
            foreach (ulong[] values in new ulong[][] { [2, 8, 5, 1], [99, 0, 2, 50], [0, 0, 7, 9] })
            {
                ulong expected = meet.CounterGeneric(placement, values, d);
                Assert.Equal(expected, meet.Counter(placement, values, d));
                Assert.Equal(expected, meet.Counter(shiftedPlacement, values, 1000 + 7 * d));
                Assert.Equal(0UL, meet.Counter(shiftedPlacement, values, 1001 + 7 * d));
            }
        Assert.NotSame(meet, plan.CompileMeet(1, out hit));
        Assert.False(hit);
        Assert.Equal(0UL, plan.CompileMeet(0, out _).Counter(placement, [1, 2, 3, 4], 4));
        ulong[] joined = new ulong[4];
        plan.JoinValues([1, 9, 0, 7], [5, 1, 2, 7], joined);
        Assert.Equal(new ulong[] { 5, 9, 2, 7 }, joined);
        plan.JoinValues(joined, [1, 10, 0, 8], joined);
        Assert.Equal(new ulong[] { 5, 10, 2, 8 }, joined);
    }

    [Fact]
    public void CompiledMeetMatchesRandomFiniteProgressionsAndWidePeriods()
    {
        var memo = new PortableCausalTopologyMemo();
        var rng = new Random(71071);
        for (int trial = 0; trial < 96; ++trial)
        {
            int count = trial % 8 == 0 ? 70 : rng.Next(2, 25);
            var rows = new Row[count];
            var values = new ulong[count];
            for (int i = 0; i < count; ++i)
            {
                ulong start = (ulong)rng.Next(100);
                ulong step = (ulong)rng.Next(1, 90);
                rows[i] = new(start, start + step * (ulong)rng.Next(0, 50), step);
                values[i] = (ulong)rng.Next(0, 100);
            }
            var plan = memo.Compile(rows, out var placement, out _);
            int split = count / 2;
            var meet = plan.CompileMeet(split, out _);
            for (ulong d = 0; d < 4500; d += 11)
            {
                ulong expected = meet.CounterGeneric(placement, values, d);
                Assert.Equal(expected, meet.Counter(placement, values, d));
                Assert.Equal(expected, meet.CounterIndexed(placement, values, d));
            }
        }
        ulong a = ulong.MaxValue - 2, b = ulong.MaxValue - 4;
        var wide = memo.Compile([new(0, a, a), new(0, b, b), new(ulong.MaxValue, ulong.MaxValue, 0)],
            out var p, out _);
        var intersection = wide.CompileMeet(1, out _);
        Assert.Equal(1, intersection.IntersectionCount);
        Assert.Equal(5UL, intersection.Counter(p, [7, 5, 9], 0));
        Assert.Equal(0UL, intersection.Counter(p, [7, 5, 9], a));
        Assert.Equal(0UL, intersection.Counter(p, [7, 5, 9], ulong.MaxValue));
    }

    [Fact]
    public void AdaptivePromotionIsLocalExactAndRejectsDensePlans()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] disjoint = [new(0, 100, 4), new(1, 101, 4), new(2, 102, 4), new(3, 103, 4)];
        var plan = memo.Compile(disjoint, out var p, out _);
        var adaptive = plan.CreateAdaptiveMeet(2, 4);
        var independent = plan.CreateAdaptiveMeet(2, 4);
        ulong[] values = [2, 3, 4, 5];
        for (ulong i = 0; i < 3; ++i) Assert.Equal(0UL, adaptive.Counter(p, values, i));
        Assert.False(adaptive.PromotionAttempted);
        Assert.Equal(0UL, adaptive.Counter(p, values, 3));
        Assert.True(adaptive.IsProvenEmpty);
        Assert.False(adaptive.IsSpecialized);
        Assert.False(adaptive.PromotionAttempted);
        Assert.True(independent.IsProvenEmpty);
        Assert.False(independent.PromotionAttempted);

        Row[] dense = Enumerable.Range(0, 8).Select(i => new Row(0, 100, 1)).ToArray();
        var densePlan = memo.Compile(dense, out p, out _);
        var rejected = densePlan.CreateAdaptiveMeet(4, 1);
        Assert.Equal(4UL, rejected.Counter(p, [1, 2, 3, 4, 5, 6, 7, 8], 50));
        Assert.True(rejected.PromotionAttempted);
        Assert.False(rejected.IsSpecialized);
        Assert.Equal(0UL, rejected.Counter(p, [8, 7, 6, 5, 4, 3, 2, 1], 101));
        Assert.Throws<ArgumentException>(() => rejected.Counter(p, [1], 0));
    }

    [Fact]
    public void AdaptiveConcurrentQueriesAgreeWithGenericOracle()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] rows = [new(0, 400, 4), new(1, 401, 4), new(0, 400, 8), new(3, 403, 4)];
        var plan = memo.Compile(rows, out var p, out _);
        var adaptive = plan.CreateAdaptiveMeet(2, 16);
        var generic = plan.CompileMeet(2, out _);
        Parallel.For(0, 4096, i =>
        {
            ulong d = (ulong)(i % 512);
            ulong[] values = [(ulong)i, 5, 7, 9];
            Assert.Equal(generic.CounterGeneric(p, values, d), adaptive.Counter(p, values, d));
        });
        Assert.True(adaptive.IsSpecialized);
    }

    [Fact]
    public void FactorizedMeetHandlesAllSplitBoundariesAndMaximumCounters()
    {
        var memo = new PortableCausalTopologyMemo();
        foreach (int count in new[] { 0, 1, 63, 64, 65 })
        {
            var rows = Enumerable.Range(0, count).Select(i => new Row((ulong)i, (ulong)i + 128, 2)).ToArray();
            var values = Enumerable.Range(0, count).Select(i => i % 3 == 0 ? ulong.MaxValue : (ulong)i).ToArray();
            var plan = memo.Compile(rows, out var p, out _);
            foreach (int split in new[] { 0, count / 2, count })
            {
                var meet = plan.CompileMeet(split, out _);
                for (ulong d = 0; d < 256; ++d)
                    Assert.Equal(meet.CounterGeneric(p, values, d), meet.CounterIndexed(p, values, d));
            }
        }
        var separated = memo.Compile([new(0, 128, 2), new(1, 129, 2)], out var placement, out _);
        var empty = separated.CompileMeet(1, out _);
        Assert.Equal(0, empty.IntersectionCount);
        Assert.Equal(0UL, empty.CounterIndexed(placement, [ulong.MaxValue, ulong.MaxValue], 128));
    }

    [Fact]
    public void EmptyMeetProofsAvoidPromotionEvenOutsideFixedResidueMask()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[][] shapes =
        [
            [new(0, 2570, 257), new(1, 2571, 257)],
            [new(0, 64, 1), new(65, 130, 1)],
            [new(0, 1024, 2), new(1, 1025, 2)]
        ];
        foreach (var shape in shapes)
        {
            var plan = memo.Compile(shape, out var p, out _);
            var adaptive = plan.CreateAdaptiveMeet(1, 1);
            var eager = plan.CompileMeet(1, out _);
            Assert.True(adaptive.IsProvenEmpty);
            Assert.True(eager.IsProvenEmpty);
            for (ulong d = 0; d < 3000; d += 11)
                Assert.Equal(eager.CounterGeneric(p, [ulong.MaxValue, 7], d), adaptive.Counter(p, [ulong.MaxValue, 7], d));
            Assert.False(adaptive.PromotionAttempted);
            Assert.False(adaptive.IsSpecialized);
        }
        // Hulls overlap and congruences agree; a true singleton intersection
        // must not be excluded by any early proof.
        var overlap = memo.Compile([new(0, 514, 257), new(514, 1028, 257)], out var q, out _);
        var live = overlap.CreateAdaptiveMeet(1, 1);
        Assert.False(live.IsProvenEmpty);
        Assert.Equal(5UL, live.Counter(q, [5, 7], 514));
    }

    [Fact]
    public void PreparedProofAndSpecializationAreSharedButProfilesRemainLocal()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] rows = [new(0, 400, 4), new(1, 401, 4), new(0, 400, 8), new(3, 403, 4)];
        var plan = memo.Compile(rows, out var p, out _);
        var prep = plan.PrepareMeet(2);
        Assert.Same(prep, plan.PrepareMeet(2));
        var first = plan.CreateAdaptiveMeet(2, 1);
        var second = plan.CreateAdaptiveMeet(2, 8);
        Assert.Equal(5UL, first.Counter(p, [5, 2, 7, 9], 16));
        Assert.True(first.IsSpecialized);
        Assert.False(second.PromotionAttempted);
        var compiled = prep.GetSparse();
        Assert.Equal(1, compiled.IntersectionCount);
        Parallel.For(0, 128, _ => Assert.Same(compiled, prep.GetSparse()));
        for (int i = 0; i < 8; ++i)
            Assert.Equal(3UL, second.Counter(p, [9, 2, 3, 7], 16));
        Assert.True(second.IsSpecialized);
        Assert.NotSame(prep, plan.PrepareMeet(1));
        Assert.Equal(5UL, first.Counter(p, [5, 2, 7, 9], 16));

        var dense = memo.Compile(Enumerable.Repeat(new Row(0, 100, 1), 8).ToArray(), out p, out _);
        var rejected = dense.PrepareMeet(4);
        var result = rejected.GetSparse();
        Assert.Equal(-1, result.IntersectionCount);
        Assert.Same(result, rejected.GetSparse());
        Assert.NotSame(rejected, dense.PrepareMeet(4, reuse: false));
    }

    [Fact]
    public void CanonicalPermutationsPreserveOperandMembershipAndIndependentCounters()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] original = [new(0, 100, 4), new(1, 100, 3), new(2, 98, 6), new(3, 99, 8)];
        Row[] reordered = [original[1], original[0], original[3], original[2]];
        int[] firstMap = new int[4], secondMap = new int[4];
        var first = memo.CompileCanonical(original, 2, firstMap, out var p, out bool hit);
        Assert.False(hit);
        var second = memo.CompileCanonical(reordered, 2, secondMap, out var q, out hit);
        Assert.True(hit);
        Assert.Same(first, second);
        ulong[] a = [5, 11, 19, 23], b = [11, 5, 23, 19];
        ulong[] canonicalA = new ulong[4], canonicalB = new ulong[4];
        PortableCausalTopologyMemo.BindCanonicalValues(a, firstMap, canonicalA);
        PortableCausalTopologyMemo.BindCanonicalValues(b, secondMap, canonicalB);
        Assert.Equal(canonicalA, canonicalB);
        var oracle = memo.Compile(original, out var reference, out _).CompileMeet(2, out _);
        var meet = first.CompileMeet(2, out _);
        for (ulong d = 0; d < 128; ++d)
        {
            ulong expected = oracle.CounterGeneric(reference, a, d);
            Assert.Equal(expected, meet.Counter(p, canonicalA, d));
            Assert.Equal(expected, meet.Counter(q, canonicalB, d));
        }
        Assert.Throws<ArgumentException>(() =>
            PortableCausalTopologyMemo.BindCanonicalValues(a, firstMap, a));

        Row[] cross = [original[0], original[2], original[1], original[3]];
        Assert.NotSame(first, memo.CompileCanonical(cross, 2, secondMap, out _, out _));
    }

    [Fact]
    public void CanonicalBindingHandlesDuplicatesWidePlansAndAffineCopies()
    {
        var memo = new PortableCausalTopologyMemo();
        var rng = new Random(71074);
        foreach (int count in new[] { 0, 1, 8, 64, 65, 129 })
        {
            int split = count / 2;
            var input = Enumerable.Range(0, count).Select(i =>
            {
                ulong first = (ulong)(i % 7), step = (ulong)(i % 5 + 1);
                return new Row(first, first + step * 25, step);
            }).ToArray();
            ulong[] values = Enumerable.Range(0, count).Select(i => (ulong)rng.Next(0, 1000)).ToArray();
            int[] map = new int[count];
            ulong[] bound = new ulong[count];
            var plan = memo.CompileCanonical(input, split, map, out var p, out _);
            PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
            Assert.Equal(Enumerable.Range(0, count).ToArray(), map.Order().ToArray());
            var oracle = memo.Compile(input, out var q, out _).CompileMeet(split, out _);
            var compiled = plan.CompileMeet(split, out _);
            var transformed = input.Select(r => new Row(100 + r.First * 7, 100 + r.Last * 7, r.Step * 7)).ToArray();
            Array.Reverse(transformed, 0, split);
            Array.Reverse(transformed, split, count - split);
            ulong[] permutedValues = (ulong[])values.Clone();
            Array.Reverse(permutedValues, 0, split);
            Array.Reverse(permutedValues, split, count - split);
            var shared = memo.CompileCanonical(transformed, split, map, out var placed, out _);
            ulong[] transformedBound = new ulong[count];
            PortableCausalTopologyMemo.BindCanonicalValues(permutedValues, map, transformedBound);
            var transformedMeet = shared.CompileMeet(split, out _);
            if (count <= 64) Assert.Same(plan, shared);
            for (ulong d = 0; d < 200; ++d)
            {
                ulong expected = oracle.CounterGeneric(q, values, d);
                Assert.Equal(expected, compiled.CounterIndexed(p, bound, d));
                Assert.Equal(expected, transformedMeet.CounterIndexed(placed, transformedBound, 100 + d * 7));
            }
        }
    }

    [Fact]
    public void FragmentsShareGeometryAcrossDifferentSurroundingTopologies()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] a = [new(0, 100, 4), new(1, 100, 3), new(2, 98, 6), new(3, 99, 8)];
        Row[] b = [new(1000, 1700, 28), new(1007, 1700, 21), new(1200, 1240, 5), new(1201, 1241, 2)];
        int[] ma = new int[4], mb = new int[4];
        var first = memo.CompileFragmentedMeet(a, 2, ma, 2);
        var second = memo.CompileFragmentedMeet(b, 2, mb, 2);
        Assert.Same(first.FragmentPlan(0), second.FragmentPlan(0));
        Assert.NotSame(first.FragmentPlan(1), second.FragmentPlan(1));
        ulong[] values = [5, 11, 19, 23], va = new ulong[4], vb = new ulong[4];
        PortableCausalTopologyMemo.BindCanonicalValues(values, ma, va);
        PortableCausalTopologyMemo.BindCanonicalValues(values, mb, vb);
        var oa = memo.Compile(a, out var pa, out _).CompileMeet(2, out _);
        var ob = memo.Compile(b, out var pb, out _).CompileMeet(2, out _);
        for (ulong d = 0; d < 1800; ++d)
        {
            Assert.Equal(oa.CounterGeneric(pa, values, d), first.Counter(va, d));
            Assert.Equal(ob.CounterGeneric(pb, values, d), second.Counter(vb, d));
        }
    }

    [Fact]
    public void FragmentedMeetAgreesWithGenericAcrossUnevenSplitsAndWideDomain()
    {
        var memo = new PortableCausalTopologyMemo(16);
        var rng = new Random(71076);
        foreach (int count in new[] { 0, 1, 17, 64, 65, 129 })
        {
            var rows = new Row[count];
            var values = new ulong[count];
            for (int i = 0; i < count; ++i)
            {
                ulong first = (ulong)rng.Next(100), step = (ulong)rng.Next(1, 200);
                rows[i] = new(first, first + step * (ulong)rng.Next(0, 50), step);
                values[i] = i % 9 == 0 ? ulong.MaxValue : (ulong)rng.Next(0, 1000);
            }
            int[] map = new int[count];
            ulong[] bound = new ulong[count];
            var reference = memo.Compile(rows, out var p, out _);
            foreach (int split in new[] { 0, count / 3, count })
            {
                var oracle = reference.CompileMeet(split, out _);
                var fragmented = memo.CompileFragmentedMeet(rows, split, map, 8);
                PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
                for (ulong d = 0; d < 10000; d += 23)
                    Assert.Equal(oracle.CounterGeneric(p, values, d), fragmented.Counter(bound, d));
            }
        }
        int[] wideMap = new int[2];
        var wide = memo.CompileFragmentedMeet([new(0, ulong.MaxValue, 1), new(ulong.MaxValue, ulong.MaxValue, 0)],
            1, wideMap, 1);
        Assert.Equal(7UL, wide.Counter([7, 9], ulong.MaxValue));
        Assert.Equal(0UL, wide.Counter([7, 9], ulong.MaxValue - 1));
    }

    [Fact]
    public void DagInternsAffineCompositionsAndRetainsUnchangedSubtrees()
    {
        var memo = new PortableCausalTopologyMemo(4096);
        Row[] rows = [new(0, 100, 4), new(1, 100, 3), new(12, 112, 4), new(13, 112, 3),
            new(2, 98, 6), new(3, 99, 8), new(14, 110, 6), new(15, 111, 8)];
        int[] map = new int[8];
        var first = memo.CompileDagMeet(rows, 4, map, 2);
        var shifted = rows.Select(r => new Row(1000 + 7 * r.First, 1000 + 7 * r.Last, 7 * r.Step)).ToArray();
        var second = memo.CompileDagMeet(shifted, 4, map, 2);
        Assert.Same(first.LeftRoot, second.LeftRoot);
        Assert.Same(first.RightRoot, second.RightRoot);
        Assert.Equal(second.VisitedNodes, second.ReusedNodes);
        shifted[0] = shifted[0] with { Last = shifted[0].Last + 28 };
        var third = memo.CompileDagMeet(shifted, 4, map, 2);
        Assert.NotSame(second.LeftRoot, third.LeftRoot);
        Assert.Same(second.LeftRoot!.Right.Node, third.LeftRoot!.Right.Node);
        Assert.Same(second.RightRoot, third.RightRoot);
        ulong[] values = [5, 11, 19, 23, 7, 9, 13, 17], bound = new ulong[8];
        PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
        var oracle = memo.Compile(shifted, out var p, out _).CompileMeet(4, out _);
        for (ulong d = 900; d < 1900; ++d)
            Assert.Equal(oracle.CounterGeneric(p, values, d), third.Counter(bound, d));
    }

    [Fact]
    public void DagMatchesGenericWithEvictionSingletonsAndExtremeCoordinates()
    {
        var memo = new PortableCausalTopologyMemo(1);
        var rng = new Random(71078);
        foreach (int count in new[] { 0, 1, 17, 64, 65, 129 })
        {
            var rows = new Row[count];
            var values = new ulong[count];
            for (int i = 0; i < count; ++i)
            {
                ulong first = (ulong)rng.Next(100), step = (ulong)rng.Next(1, 200);
                rows[i] = new(first, first + step * (ulong)rng.Next(0, 30), step);
                values[i] = i % 9 == 0 ? ulong.MaxValue : (ulong)rng.Next(1000);
            }
            int[] map = new int[count];
            ulong[] bound = new ulong[count];
            var reference = memo.Compile(rows, out var p, out _);
            foreach (int split in new[] { 0, count / 3, count })
            {
                var oracle = reference.CompileMeet(split, out _);
                var dag = memo.CompileDagMeet(rows, split, map, 4);
                PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
                for (ulong d = 0; d < 6000; d += 13)
                    Assert.Equal(oracle.CounterGeneric(p, values, d), dag.Counter(bound, d));
            }
        }
        int[] wideMap = new int[4];
        var wide = memo.CompileDagMeet([new(0, ulong.MaxValue, 1), new(ulong.MaxValue, ulong.MaxValue, 0),
            new(0, 0, 0), new(ulong.MaxValue, ulong.MaxValue, 0)], 2, wideMap, 1);
        Assert.Equal(7UL, wide.Counter([7, 9, 7, 7], 0));
        Assert.Equal(7UL, wide.Counter([7, 9, 7, 7], ulong.MaxValue));
        Assert.Equal(0UL, wide.Counter([7, 9, 7, 7], ulong.MaxValue - 1));
    }

    [Fact]
    public void IncrementalDagUpdatesPreserveOldSnapshotsAndOnlyVisitChangedPath()
    {
        var memo = new PortableCausalTopologyMemo(16);
        const int count = 128, split = 64;
        var rng = new Random(71079);
        var rows = Enumerable.Range(0, count).Select(i => new Row((ulong)i, (ulong)i + 128, 2)).ToArray();
        var values = Enumerable.Range(0, count).Select(i => (ulong)i + 1).ToArray();
        int[] map = new int[count];
        ulong[] bound = new ulong[count];
        var state = memo.CompileDagMeet(rows, split, map, 8);
        for (int iteration = 0; iteration < 128; ++iteration)
        {
            int slot = rng.Next(count);
            var old = state;
            var oldMap = (int[])map.Clone();
            var oldValues = new ulong[count];
            PortableCausalTopologyMemo.BindCanonicalValues(values, oldMap, oldValues);
            ulong before = old.Counter(oldValues, 90);
            ulong start = (ulong)rng.Next(0, 200);
            ulong stride = (ulong)rng.Next(1, 25);
            var replacement = new Row(start, start + stride * (ulong)rng.Next(0, 25), stride);
            rows[slot] = replacement;
            state = memo.UpdateDagRow(state, slot, replacement, map);
            Assert.Equal(4, state.VisitedNodes);
            if (slot < split) Assert.Same(old.RightRoot, state.RightRoot);
            else Assert.Same(old.LeftRoot, state.LeftRoot);
            Assert.Equal(before, old.Counter(oldValues, 90));
            var oracle = memo.Compile(rows, out var p, out _).CompileMeet(split, out _);
            PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
            for (ulong d = 0; d < 800; d += 7)
                Assert.Equal(oracle.CounterGeneric(p, values, d), state.Counter(bound, d));
            int[] rebuiltMap = new int[count];
            var rebuilt = memo.CompileDagMeet(rows, split, rebuiltMap, 8);
            Assert.Equal(rebuiltMap, map);
            Assert.Equal(30, rebuilt.VisitedNodes);
        }
    }

    [Fact]
    public void IncrementalDagHandlesSingletonScaleChangesAndUnsignedExtremes()
    {
        var memo = new PortableCausalTopologyMemo(1);
        int[] map = new int[4];
        var state = memo.CompileDagMeet([new(0, 0, 0), new(10, 10, 0),
            new(0, ulong.MaxValue, 1), new(0, 0, 0)], 2, map, 1);
        state = memo.UpdateDagRow(state, 1, new Row(ulong.MaxValue, ulong.MaxValue, 0), map);
        Assert.Equal(7UL, state.Counter([2, 9, 7, 1], ulong.MaxValue));
        Assert.Equal(0UL, state.Counter([2, 9, 7, 1], 10));
        state = memo.UpdateDagRow(state, 0, new Row(ulong.MaxValue - 2, ulong.MaxValue, 2), map);
        Assert.Equal(2UL, state.Counter([2, 9, 7, 1], ulong.MaxValue - 2));
        Assert.Equal(7UL, state.Counter([2, 9, 7, 1], ulong.MaxValue));
        var savedMap = (int[])map.Clone();
        Assert.Throws<ArgumentException>(() => memo.UpdateDagRow(state, 0, new Row(0, 3, 2), map));
        Assert.Equal(savedMap, map);
    }

    [Fact]
    public void PersistentBindingsUpdateOnlyOnePathAndKeepCounterSnapshots()
    {
        var memo = new PortableCausalTopologyMemo(16);
        const int count = 128, split = 64;
        var rng = new Random(71081);
        var rows = Enumerable.Range(0, count).Select(i => new Row((ulong)i, (ulong)i + 128, 2)).ToArray();
        var values = Enumerable.Range(0, count).Select(i => (ulong)i + 1).ToArray();
        var state = memo.CompileBoundDagMeet(rows, split, values);
        for (int iteration = 0; iteration < 128; ++iteration)
        {
            int slot = rng.Next(count);
            var old = state;
            ulong before = old.Counter(90);
            ulong nextValue = iteration % 9 == 0 ? ulong.MaxValue : (ulong)rng.Next(1000);
            Row? replacement = null;
            if (iteration % 2 == 0)
            {
                ulong start = (ulong)rng.Next(200), stride = (ulong)rng.Next(1, 25);
                replacement = new Row(start, start + stride * (ulong)rng.Next(0, 25), stride);
                rows[slot] = replacement.Value;
            }
            values[slot] = nextValue;
            state = memo.UpdateBoundDag(state, slot, replacement, nextValue);
            Assert.Equal(4, state.BindingNodes);
            Assert.Equal(replacement.HasValue ? 4 : 0, state.GeometryNodes);
            if (slot < split)
            {
                Assert.Same(old.Right, state.Right);
                if (!replacement.HasValue) Assert.Same(old.Left!.Binding.Node, state.Left!.Binding.Node);
            }
            else
            {
                Assert.Same(old.Left, state.Left);
                if (!replacement.HasValue) Assert.Same(old.Right!.Binding.Node, state.Right!.Binding.Node);
            }
            Assert.Equal(before, old.Counter(90));
            var oracle = memo.Compile(rows, out var p, out _).CompileMeet(split, out _);
            for (ulong d = 0; d < 800; d += 7)
                Assert.Equal(oracle.CounterGeneric(p, values, d), state.Counter(d));
        }
    }

    [Fact]
    public void PersistentBindingsDoNotShareValuesAndHandleEmptyAndExtremeDomains()
    {
        var memo = new PortableCausalTopologyMemo(1);
        Row[] rows = [new(0, ulong.MaxValue, 1), new(ulong.MaxValue, ulong.MaxValue, 0)];
        ulong[] values = [5, 9];
        var first = memo.CompileBoundDagMeet(rows, 1, values);
        values[0] = 3;
        var second = memo.CompileBoundDagMeet(rows, 1, values);
        Assert.Equal(5UL, first.Counter(ulong.MaxValue));
        Assert.Equal(3UL, second.Counter(ulong.MaxValue));
        var third = memo.UpdateBoundDag(first, 1, value: 0);
        Assert.Equal(0UL, third.Counter(ulong.MaxValue));
        Assert.Equal(5UL, first.Counter(ulong.MaxValue));
        var fourth = memo.UpdateBoundDag(first, 1, new Row(0, 0, 0), ulong.MaxValue);
        Assert.Equal(5UL, fourth.Counter(0));
        Assert.Equal(0UL, fourth.Counter(ulong.MaxValue));
        Assert.Equal(0UL, memo.CompileBoundDagMeet(rows, 0, values).Counter(0));
        Assert.Throws<ArgumentException>(() => memo.UpdateBoundDag(first, 0, new Row(0, 3, 2)));
        Assert.Equal(5UL, first.Counter(ulong.MaxValue));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(64)]
    public void CompactBindingsRemainExactAcrossPackedAndWideLeafSizes(int fragmentSize)
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int count = 128, split = 64;
        var rng = new Random(71082);
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(count - i), step = (ulong)(i % 5 + 1);
            return new Row(first, first + step * 128, step);
        }).ToArray();
        var values = Enumerable.Range(0, count).Select(i => (ulong)i + 1).ToArray();
        var state = memo.CompileBoundDagMeet(rows, split, values, fragmentSize);
        for (int n = 0; n < 32; ++n)
        {
            int slot = rng.Next(count);
            ulong first = (ulong)rng.Next(200), step = (ulong)rng.Next(1, 16);
            Row? replacement = n % 2 == 0 ? new Row(first, first + step * 32, step) : null;
            if (replacement is { } row) rows[slot] = row;
            values[slot] = n % 7 == 0 ? ulong.MaxValue : (ulong)rng.Next(100);
            state = memo.UpdateBoundDag(state, slot, replacement, values[slot]);
            var oracle = memo.Compile(rows, out var p, out _).CompileMeet(split, out _);
            for (ulong d = 0; d < 600; d += 11)
                Assert.Equal(oracle.CounterGeneric(p, values, d), state.Counter(d));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(64)]
    public void MutableBindingsRepairOnlyChangedLeafAndKeepInputSlotIdentity(int fragmentSize)
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int count = 129, split = 63;
        var rng = new Random(71084);
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(count - i), step = (ulong)(i % 7 + 1);
            return new Row(first, first + step * 128, step);
        }).ToArray();
        var values = Enumerable.Range(0, count).Select(i => (ulong)i + 1).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values, fragmentSize);
        var independent = memo.CompileMutableDagMeet(rows, split, values, fragmentSize);
        ulong before = independent.Counter(129);
        for (int n = 0; n < 128; ++n)
        {
            int slot = rng.Next(count);
            ulong value = n % 7 == 0 ? ulong.MaxValue : (ulong)rng.Next(100);
            if (n % 2 == 0)
            {
                ulong first = (ulong)rng.Next(200), step = (ulong)rng.Next(1, 16);
                rows[slot] = new Row(first, first + step * (ulong)rng.Next(32), step);
                state.ReplaceRow(slot, rows[slot], value);
                Assert.InRange(state.LastReboundSlots, 1, fragmentSize);
            }
            else
            {
                state.SetCounter(slot, value);
                Assert.Equal(0, state.LastGeometryNodes);
                Assert.Equal(1, state.LastReboundSlots);
            }
            values[slot] = value;
            for (int k = 0; k < count; ++k) Assert.Equal(values[k], state.ValueAt(k));
            var oracle = memo.Compile(rows, out var p, out _).CompileMeet(split, out _);
            for (ulong d = 0; d < 600; d += 11)
                Assert.Equal(oracle.CounterGeneric(p, values, d), state.Counter(d));
        }
        Assert.Equal(before, independent.Counter(129));
        var preserved = Enumerable.Range(0, count).Select(state.ValueAt).ToArray();
        Assert.Throws<ArgumentException>(() => state.ReplaceRow(0, new Row(0, 3, 2), 77));
        Assert.Equal(preserved, Enumerable.Range(0, count).Select(state.ValueAt).ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(65)]
    public void QueryLimitAppliesToBothIndexedAndUnindexedPlans(int count)
    {
        var memo = new PortableCausalTopologyMemo();
        var rows = Enumerable.Repeat(new Row(0, 100, 1), count).ToArray();
        var values = Enumerable.Repeat(ulong.MaxValue, count).ToArray();
        var plan = memo.Compile(rows, out var p, out _);
        Assert.Equal(5UL, plan.Counter(p, values, 0, 5));
        Assert.Equal(0UL, plan.Counter(p, values, 0, 0));
        Assert.Equal(0UL, plan.Counter(p, values, 101, 5));
        Assert.Equal(ulong.MaxValue, plan.Counter(p, values, 0));
    }

    [Fact]
    public void CoordinateCachePreservesExactnessAcrossWritesGeometryChangesAndDenseFallback()
    {
        var memo = new PortableCausalTopologyMemo();
        Row[] rows = Enumerable.Repeat(new Row(0, 100, 1), 128).ToArray();
        ulong[] values = Enumerable.Range(1, 128).Select(i => (ulong)i).ToArray();
        var state = memo.CompileMutableDagMeet(rows, 64, values);
        Assert.Equal(64UL, state.CounterCached(50)); // exceeds sparse budget
        Assert.Equal(64UL, state.CounterCached(50));
        Assert.Equal(1L, state.ProbeHits);
        state.SetCounter(0, ulong.MaxValue);
        Assert.Equal(128UL, state.CounterCached(50));
        Assert.Equal(2L, state.ProbeHits);
        Assert.Equal(0UL, state.CounterCached(101));

        var sparse = memo.CompileMutableDagMeet([new(0, 100, 4), new(1, 101, 4),
            new(0, 100, 4), new(1, 101, 4)], 2, [5, 7, 9, 11], 2);
        Assert.Equal(5UL, sparse.CounterCached(4));
        sparse.SetCounter(0, 20);
        Assert.Equal(9UL, sparse.CounterCached(4));
        Assert.Equal(1L, sparse.ProbeHits);
        sparse.ReplaceRow(2, new Row(2, 102, 4));
        Assert.Equal(0UL, sparse.CounterCached(4));
        Assert.Equal(2L, sparse.ProbeMisses);
        for (ulong d = 0; d < 256; ++d)
            Assert.Equal(sparse.Counter(d), sparse.CounterCached(d));
        Assert.Equal(0UL, memo.CompileMutableDagMeet([], 0, []).CounterCached(ulong.MaxValue));
    }

    [Fact]
    public void DagRootProofsRemainExactAcrossDisjointCongruentAndSingletonSupports()
    {
        var memo = new PortableCausalTopologyMemo(16);
        Row[][] shapes =
        [
            [new(0, 100, 2), new(1, 101, 2)],
            [new(0, 100, 1), new(101, 200, 1)],
            [new(0, 100, 2), new(100, 200, 2)],
            [new(0, ulong.MaxValue, 1), new(ulong.MaxValue, ulong.MaxValue, 0)],
            [new(17, 17, 0), new(17, 17, 0)],
            [new(17, 17, 0), new(18, 18, 0)]
        ];
        for (int i = 0; i < shapes.Length; ++i)
        {
            int[] map = new int[2];
            var dag = memo.CompileDagMeet(shapes[i], 1, map, 1);
            var bound = memo.CompileBoundDagMeet(shapes[i], 1, [5, 9], 1);
            var mutable = memo.CompileMutableDagMeet(shapes[i], 1, [5, 9], 1);
            Assert.Equal(i is 0 or 1 or 5, dag.IsProvenEmpty);
            Assert.Equal(dag.IsProvenEmpty, bound.IsProvenEmpty);
            foreach (ulong dimension in Enumerable.Range(0, 210).Select(d => (ulong)d).Append(ulong.MaxValue))
            {
                ulong expected = dag.CounterUnpruned([5, 9], dimension);
                Assert.Equal(expected, dag.Counter([5, 9], dimension));
                Assert.Equal(expected, bound.Counter(dimension));
                Assert.Equal(expected, mutable.CounterCached(dimension));
            }
        }
        var state = memo.CompileMutableDagMeet(shapes[0], 1, [5, 9], 1);
        Assert.Equal(0UL, state.Counter(4));
        state.ReplaceRow(1, new Row(0, 100, 2));
        Assert.Equal(5UL, state.Counter(4));
    }

    [Fact]
    public void AdaptiveCoordinateCacheAdmitsOnSecondTouchAndInvalidatesGeometry()
    {
        var memo = new PortableCausalTopologyMemo();
        var state = memo.CompileMutableDagMeet([new(0, 100, 4), new(1, 101, 4),
            new(0, 100, 4), new(1, 101, 4)], 2, [5, 7, 9, 11], 2);
        Assert.Equal(0UL, state.CounterAdaptive(200));
        Assert.Equal(0L, state.AdaptiveAdmissions);
        Assert.Equal(5UL, state.CounterAdaptive(4));
        Assert.Equal(0L, state.AdaptiveAdmissions);
        Assert.Equal(5UL, state.CounterAdaptive(4));
        Assert.Equal(1L, state.AdaptiveAdmissions);
        state.SetCounter(0, 20);
        Assert.Equal(9UL, state.CounterAdaptive(4));
        Assert.Equal(1L, state.AdaptiveHits);
        state.ReplaceRow(2, new Row(2, 102, 4));
        Assert.Equal(0UL, state.CounterAdaptive(4));
        Assert.Equal(1L, state.AdaptiveHits);
        Assert.Equal(0UL, state.CounterAdaptive(4));
        Assert.Equal(2L, state.AdaptiveAdmissions);
        for (int pass = 0; pass < 3; ++pass)
            for (ulong d = 0; d < 256; ++d)
                Assert.Equal(state.Counter(d), state.CounterAdaptive(d));

        var dense = memo.CompileMutableDagMeet(Enumerable.Repeat(new Row(0, 100, 1), 128).ToArray(),
            64, Enumerable.Range(1, 128).Select(i => (ulong)i).ToArray());
        for (int i = 0; i < 3; ++i) Assert.Equal(64UL, dense.CounterAdaptive(50));
        dense.SetCounter(0, ulong.MaxValue);
        Assert.Equal(128UL, dense.CounterAdaptive(50));
    }

    [Fact]
    public void DagResidueSupportIsExactUnderAffineCompositionAndUpdates()
    {
        var memo = new PortableCausalTopologyMemo(32);
        var rng = new Random(71086);
        const int count = 129, split = 63;
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)rng.Next(0, 128), step = (ulong)rng.Next(1, 150);
            return new Row(first, first + step * (ulong)rng.Next(0, 12), step);
        }).ToArray();
        ulong[] values = Enumerable.Range(0, count).Select(i => (ulong)i + 1).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values, 8);
        for (int pass = 0; pass < 24; ++pass)
        {
            int slot = rng.Next(count);
            ulong first = (ulong)rng.Next(128), step = (ulong)rng.Next(1, 150);
            rows[slot] = new Row(first, first + step * (ulong)rng.Next(0, 12), step);
            state.ReplaceRow(slot, rows[slot]);
            for (ulong d = 0; d < 1800; d += 7)
            {
                ulong left = 0, right = 0;
                for (int n = 0; n < count; ++n)
                {
                    Row r = rows[n];
                    if (d < r.First || d > r.Last || (r.Step != 0 && (d - r.First) % r.Step != 0)) continue;
                    if (n < split) left = Math.Max(left, values[n]);
                    else right = Math.Max(right, values[n]);
                }
                ulong expected = Math.Min(left, right);
                Assert.Equal(expected, state.Counter(d));
                Assert.Equal(expected, state.CounterWithoutResiduePruning(d));
                Assert.Equal(expected, state.CounterAdaptive(d));
            }
        }
        int[] map = new int[4];
        var wide = memo.CompileDagMeet([new(0, ulong.MaxValue - 1, 2), new(1, ulong.MaxValue, 2),
            new(ulong.MaxValue, ulong.MaxValue, 0), new(0, 0, 0)], 2, map, 1);
        Assert.Equal(7UL, wide.Counter([5, 9, 7, 7], ulong.MaxValue));
        Assert.Equal(5UL, wide.Counter([5, 9, 7, 7], 0));
        Assert.Equal(0UL, wide.Counter([5, 9, 7, 7], 1));
    }

    [Fact]
    public void ResidueDispatchPreservesValuesAndRepairsGeometryIncludingWideCoordinates()
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int split = 128, count = 256;
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(i % split) * 3;
            return new Row(first, first + 512, 64);
        }).ToArray();
        var values = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values);
        for (ulong d = 0; d < 900; ++d)
            Assert.Equal(state.Counter(d), state.CounterDispatched(d));
        Assert.True(state.DispatchEntries > 0);
        int entries = state.DispatchEntries;
        state.SetCounter(0, ulong.MaxValue);
        Assert.Equal(state.Counter(64), state.CounterDispatched(64));
        Assert.Equal(entries, state.DispatchEntries);
        state.ReplaceRow(0, new Row(ulong.MaxValue - 128, ulong.MaxValue, 64));
        Assert.True(state.DispatchEntries > 0);
        for (ulong d = 0; d < 900; ++d)
            Assert.Equal(state.Counter(d), state.CounterDispatched(d));

        var wide = memo.CompileMutableDagMeet([new(0, ulong.MaxValue - 63, 64),
            new(ulong.MaxValue, ulong.MaxValue, 0), new(0, ulong.MaxValue - 63, 64),
            new(ulong.MaxValue, ulong.MaxValue, 0)], 2, [5, 9, 7, 3], 1);
        Assert.Equal(5UL, wide.CounterDispatched(0));
        Assert.Equal(3UL, wide.CounterDispatched(ulong.MaxValue));
        Assert.Equal(0UL, wide.CounterDispatched(ulong.MaxValue - 1));

        var dense = memo.CompileMutableDagMeet(Enumerable.Repeat(new Row(0, 100, 1), 128).ToArray(),
            64, Enumerable.Range(1, 128).Select(i => (ulong)i).ToArray());
        Assert.Equal(64UL, dense.CounterDispatched(50));
        Assert.Equal(0, dense.DispatchEntries);
        dense.SetCounter(0, ulong.MaxValue);
        Assert.Equal(128UL, dense.CounterDispatched(50));
    }

    [Fact]
    public void IncrementalResidueDispatchMatchesRebuildAfterRepeatedMembershipChanges()
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int count = 256, split = 128;
        var rng = new Random(71087);
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(i % split) * 3;
            return new Row(first, first + 512, 64);
        }).ToArray();
        var values = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values);
        var rebuilt = memo.CompileMutableDagMeet(rows, split, values);
        Assert.Equal(state.Counter(64), state.CounterDispatched(64));
        for (int n = 0; n < 128; ++n)
        {
            int slot = rng.Next(count);
            ulong first = (ulong)rng.Next(512);
            Row replacement = new(first, first + 512, 64);
            ulong value = (ulong)rng.Next(1000);
            state.ReplaceRow(slot, replacement, value);
            rebuilt.ReplaceRow(slot, replacement, value, retainDispatch: false);
            Assert.True(state.DispatchEntries > 0);
            for (ulong dim = 0; dim < 1024; dim += 11)
            {
                ulong expected = state.Counter(dim);
                Assert.Equal(expected, state.CounterDispatched(dim));
                Assert.Equal(expected, rebuilt.CounterDispatched(dim));
            }
        }
        // A sufficiently dense replacement set exceeds admission, not
        // the represented state. Continue querying through the exact DAG.
        for (int n = 0; n < count; ++n)
            state.ReplaceRow(n, new Row(0, 100, 1));
        Assert.Equal(state.Counter(50), state.CounterDispatched(50));
        Assert.Equal(0, state.DispatchEntries);
    }

    [Fact]
    public void StrategySelectorAdaptsToPhaseChangesAndPreservesExactResults()
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int count = 256, split = 128;
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(i % split) * 3;
            return new Row(first, first + 512, 64);
        }).ToArray();
        var values = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values);
        for (int i = 0; i < 128; ++i)
        {
            state.SetCounter(i, (ulong)i + 100);
            Assert.Equal(state.Counter(64), state.CounterSelected(64));
        }
        Assert.Equal(PortableCausalTopologyMemo.MutableDagMeet.QueryStrategy.Adaptive, state.SelectedStrategy);
        for (ulong d = 0; d < 256; ++d)
            Assert.Equal(state.Counter(d), state.CounterSelected(d));
        Assert.Equal(PortableCausalTopologyMemo.MutableDagMeet.QueryStrategy.Dispatched, state.SelectedStrategy);
        for (int i = 0; i < 128; ++i)
        {
            ulong first = (ulong)i + 5;
            state.ReplaceRow(i, new Row(first, first + 512, 64), ulong.MaxValue);
            Assert.Equal(state.Counter(64), state.CounterSelected(64));
            Assert.Equal(state.Counter(first), state.CounterSelected(first));
        }
        for (int i = 0; i < 256; ++i)
            Assert.Equal(state.Counter(64), state.CounterSelected(64));
        Assert.Equal(PortableCausalTopologyMemo.MutableDagMeet.QueryStrategy.Adaptive, state.SelectedStrategy);
        Assert.True(state.StrategyChanges >= 3);

        var dense = memo.CompileMutableDagMeet(Enumerable.Repeat(new Row(0, 1000, 1), count).ToArray(),
            split, values);
        for (ulong d = 0; d < 256; ++d)
            Assert.Equal(dense.Counter(d), dense.CounterSelected(d));
        Assert.Equal(PortableCausalTopologyMemo.MutableDagMeet.QueryStrategy.Direct, dense.SelectedStrategy);
        Assert.Equal(0, dense.DispatchEntries);
        Assert.Equal(0UL, memo.CompileMutableDagMeet([], 0, []).CounterSelected(ulong.MaxValue));
    }

    [Fact]
    public void HybridQueriesStayExactWithSparseDenseAndEditedDispatch()
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int count = 256, split = 128;
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(i % split) * 3;
            return new Row(first, first + 512, 64);
        }).ToArray();
        var values = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values);
        for (int pass = 0; pass < 3; ++pass)
            for (ulong d = 0; d < 256; d += 7)
                Assert.Equal(state.Counter(d), state.CounterHybrid(d));
        Assert.True(state.DispatchEntries > 0);
        Assert.True(state.AdaptiveHits > 0);
        var rng = new Random(71089);
        for (int n = 0; n < 128; ++n)
        {
            int slot = rng.Next(count);
            ulong first = (ulong)rng.Next(512);
            state.ReplaceRow(slot, new Row(first, first + 512, 64));
            state.SetCounter(rng.Next(count), ulong.MaxValue);
            for (ulong d = 0; d < 1024; d += 13)
            {
                ulong expected = state.Counter(d);
                Assert.Equal(expected, state.CounterHybrid(d));
                Assert.Equal(expected, state.CounterHybrid(d));
            }
        }
        var dense = memo.CompileMutableDagMeet(Enumerable.Repeat(new Row(0, 100, 1), count).ToArray(), split, values);
        for (int n = 0; n < 3; ++n) Assert.Equal(128UL, dense.CounterHybrid(50));
        Assert.Equal(0, dense.DispatchEntries);
        dense.SetCounter(0, ulong.MaxValue);
        Assert.Equal(256UL, dense.CounterHybrid(50));
        Assert.Equal(0UL, memo.CompileMutableDagMeet([], 0, []).CounterHybrid(0));
    }

    [Fact]
    public void LocalHybridKeepsUnchangedMembershipAcrossCanonicalReorderingAndHistoryExpiry()
    {
        var memo = new PortableCausalTopologyMemo(32);
        var state = memo.CompileMutableDagMeet([new(0, 100, 4), new(1, 101, 4),
            new(0, 100, 4), new(1, 101, 4)], 2, [5, 7, 9, 11], 2);
        Assert.Equal(5UL, state.CounterLocalHybrid(4));
        Assert.Equal(5UL, state.CounterLocalHybrid(4));
        state.ReplaceRow(1, new Row(0, 0, 0)); // canonical permutation changes, membership at 4 does not
        Assert.Equal(5UL, state.CounterLocalHybrid(4));
        Assert.Equal(1L, state.RetainedProbeHits);
        state.SetCounter(0, 20);
        Assert.Equal(9UL, state.CounterLocalHybrid(4));
        state.ReplaceRow(1, new Row(4, 4, 0), ulong.MaxValue);
        Assert.Equal(9UL, state.CounterLocalHybrid(4));
        state.SetCounter(0, 1);
        Assert.Equal(9UL, state.CounterLocalHybrid(4));
        for (int i = 0; i < 40; ++i)
            state.ReplaceRow(1, new Row((ulong)i + 100, (ulong)i + 100, 0));
        Assert.Equal(1UL, state.CounterLocalHybrid(4));
        Assert.Equal(1UL, state.CounterLocalHybrid(4));

        const int count = 256, split = 128;
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(i % split) * 3;
            return new Row(first, first + 512, 64);
        }).ToArray();
        var values = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var wide = memo.CompileMutableDagMeet(rows, split, values);
        var rng = new Random(71090);
        for (int n = 0; n < 128; ++n)
        {
            int slot = rng.Next(count);
            ulong first = (ulong)rng.Next(512);
            wide.ReplaceRow(slot, new Row(first, first + 512, 64));
            wide.SetCounter(rng.Next(count), (ulong)rng.Next(1000));
            for (ulong dim = 0; dim < 512; dim += 17)
            {
                Assert.Equal(wide.Counter(dim), wide.CounterLocalHybrid(dim));
                Assert.Equal(wide.Counter(dim), wide.CounterLocalHybrid(dim));
            }
        }
        Assert.True(wide.RetainedProbeHits > 0);
    }

    [Fact]
    public void ResidueCertificatesSurviveHistoryExpiryAndRejectRelevantEdits()
    {
        var memo = new PortableCausalTopologyMemo(32);
        var state = memo.CompileMutableDagMeet([new(0, 256, 64), new(1, 1, 0),
            new(0, 256, 64), new(1, 1, 0)], 2, [5, 100, 9, 100], 2);
        Assert.Equal(5UL, state.CounterLocalHybrid(64));
        Assert.Equal(5UL, state.CounterLocalHybrid(64));
        long admissions = state.AdaptiveAdmissions;
        for (int i = 0; i < 80; ++i)
        {
            ulong first = (ulong)i * 64 + 1;
            state.ReplaceRow(1, new Row(first, first, 0));
        }
        Assert.Equal(5UL, state.CounterLocalHybrid(64));
        Assert.Equal(admissions, state.AdaptiveAdmissions);
        Assert.Equal(1L, state.ResidueCertifiedHits);
        // Same residue, different coordinate: use the exact short history.
        state.ReplaceRow(1, new Row(128, 128, 0));
        Assert.Equal(5UL, state.CounterLocalHybrid(64));
        Assert.Equal(admissions, state.AdaptiveAdmissions);
        // A newly relevant slot must invalidate the old candidate set.
        state.ReplaceRow(1, new Row(64, 64, 0));
        Assert.Equal(9UL, state.CounterLocalHybrid(64));
        Assert.True(state.AdaptiveAdmissions > admissions);
        // Relevant history expires; a stale plan is never used.
        for (int i = 0; i < 80; ++i)
        {
            ulong first = (ulong)(i + 2) * 64;
            state.ReplaceRow(1, new Row(first, first, 0));
        }
        Assert.Equal(5UL, state.CounterLocalHybrid(64));
        Assert.Equal(state.Counter(64), state.CounterLocalHybrid(64));
    }

    [Fact]
    public void LocalProbeIdentitiesStaySynchronizedAcrossAllMutationAndQueryModes()
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int count = 129, split = 63;
        var rng = new Random(71091);
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(i % 63) * 3;
            return new Row(first, first + 512, 64);
        }).ToArray();
        ulong[] values = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values);
        for (int pass = 0; pass < 128; ++pass)
        {
            int slot = rng.Next(count);
            ulong value = pass % 7 == 0 ? ulong.MaxValue : (ulong)rng.Next(1000);
            if (pass % 3 == 0)
            {
                ulong first = (ulong)rng.Next(512);
                rows[slot] = new Row(first, first + 512, 64);
                state.ReplaceRow(slot, rows[slot], value);
            }
            else if (pass % 3 == 1) state.SetCounter(slot, value);
            else
            {
                ulong first = (ulong)rng.Next(512);
                rows[slot] = new Row(first, first + 512, 64);
                state.ReplaceRow(slot, rows[slot]);
                value = values[slot];
            }
            values[slot] = value;
            for (ulong d = 0; d < 768; d += 11)
            {
                ulong l = 0, r = 0;
                for (int i = 0; i < count; ++i)
                {
                    Row row = rows[i];
                    if (d < row.First || d > row.Last || (d - row.First) % row.Step != 0) continue;
                    if (i < split) l = Math.Max(l, values[i]);
                    else r = Math.Max(r, values[i]);
                }
                ulong expected = Math.Min(l, r);
                Assert.Equal(expected, state.CounterLocalHybrid(d));
                Assert.Equal(expected, state.CounterSelected(d));
                Assert.Equal(expected, state.CounterHybrid(d));
                Assert.Equal(expected, state.Counter(d));
            }
        }
        Assert.Throws<ArgumentException>(() => state.ReplaceRow(0, new Row(0, 3, 2), 77));
        Assert.Equal(values[0], state.ValueAt(0));
        Assert.Equal(state.Counter(64), state.CounterSelected(64));
    }

    [Fact]
    public void StrategySelectorChoosesLocalHybridForRecurrentGeometryEdits()
    {
        var memo = new PortableCausalTopologyMemo(32);
        const int count = 256, split = 128;
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            ulong first = (ulong)(i % split) * 3;
            return new Row(first, first + 512, 64);
        }).ToArray();
        var values = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
        var state = memo.CompileMutableDagMeet(rows, split, values);
        for (int n = 0; n < 128; ++n)
        {
            ulong first = (ulong)n * 64 + 1;
            state.ReplaceRow(1, new Row(first, first + 512, 64));
            for (int q = 0; q < 8; ++q)
            {
                ulong dimension = (ulong)(q % 4) * 64 + 64;
                Assert.Equal(state.Counter(dimension), state.CounterSelected(dimension));
            }
        }
        Assert.Equal(PortableCausalTopologyMemo.MutableDagMeet.QueryStrategy.LocalHybrid, state.SelectedStrategy);
        Assert.True(state.ResidueCertifiedHits > 0);
        // Stable phase does not pay for localized validation on every probe.
        for (int n = 0; n < 256; ++n)
            Assert.Equal(state.Counter(64), state.CounterSelected(64));
        Assert.Equal(PortableCausalTopologyMemo.MutableDagMeet.QueryStrategy.Adaptive, state.SelectedStrategy);
    }
}
