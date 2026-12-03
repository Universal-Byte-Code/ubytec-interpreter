using System.Diagnostics;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryCollectiveBenchmarkTests(ITestOutputHelper output)
{
    private static PortableSymbolicCausalBoundary Part(Guid session, ulong step, ulong residue,
        UInt128 length, ulong counter) =>
        PortableSymbolicCausalBoundary.Create(session, step, residue, [new(0, length, counter)]);

    [Theory]
    [InlineData("parity")]
    [InlineData("hole")]
    [InlineData("overlap")]
    [InlineData("eight")]
    public void FullDomainProofCost(string pattern)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        var session = Guid.NewGuid();
        UInt128 domain = (UInt128)1 << 64;
        var target = Part(session, 1, 0, domain, 1);
        PortableSymbolicCausalBoundary[] components = pattern switch
        {
            "parity" => [Part(session, 2, 0, domain / 2, 2), Part(session, 2, 1, domain / 2, 3)],
            "hole" => [Part(session, 2, 0, domain / 2, 2), Part(session, 2, 1, domain / 2 - 1, 3)],
            "overlap" => [Part(session, 2, 0, domain / 2, 2), Part(session, 3, 0, (domain + 2) / 3, 3)],
            _ => Enumerable.Range(0, 8).Select(i => Part(session, 8, (ulong)i, domain / 8, (ulong)i + 2)).ToArray()
        };
        var expected = pattern is "parity" or "eight" ? CollectiveCoverageResult.Covered : CollectiveCoverageResult.NotCovered;
        int budget = PortableCollectiveCausalCoverage.ProofBudget;
        Assert.Equal(expected, PortableCollectiveCausalCoverage.Prove(target, components, -1, ref budget));
        int work = PortableCollectiveCausalCoverage.ProofBudget - budget;
        const int repeats = 4096, samples = 7;
        var times = new double[samples];
        var allocations = new long[samples];
        for (int i = 0; i < samples; ++i)
        {
            long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            int covered = 0, unknown = 0;
            for (int j = 0; j < repeats; ++j)
            {
                budget = PortableCollectiveCausalCoverage.ProofBudget;
                var proof = PortableCollectiveCausalCoverage.Prove(target, components, -1, ref budget);
                if (proof == CollectiveCoverageResult.Covered) ++covered;
                if (proof == CollectiveCoverageResult.Unknown) ++unknown;
            }
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000 / repeats;
            allocations[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, unknown);
            Assert.Equal(expected == CollectiveCoverageResult.Covered ? repeats : 0, covered);
        }
        Array.Sort(times); Array.Sort(allocations);
        output.WriteLine(FormattableString.Invariant(
            $"collective-proof,pattern={pattern},domain=2^64,repeats={repeats},samples={samples},us={times[3]:F3},alloc={allocations[3]},work={work},result={expected}"));
    }

    [Theory]
    [InlineData(128)]
    [InlineData(2048)]
    [InlineData(16384)]
    public void IndependentResidueBranchesAndCollectiveRescue(int lanesPerBranch)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        var session = Guid.NewGuid();
        var target = Part(session, 1, 0, (UInt128)lanesPerBranch * 8, 1);
        // Distinct branches share a base, but each independently
        // advances different coordinates. No branch dominates another.
        var branches = Enumerable.Range(0, 8).Select(i =>
            Part(session, 8, (ulong)i, (UInt128)lanesPerBranch, (ulong)i + 2)).ToArray();
        PortableCompositeCausalBoundary Composite()
        {
            var state = new PortableCompositeCausalBoundary(target);
            foreach (var branch in branches)
                state = state.TryJoin(new PortableCompositeCausalBoundary(branch)) ??
                    throw new InvalidOperationException("Expected exact collective rescue.");
            return state;
        }
        // Separate prebuilt radix inputs from cold materialization,
        // so we do not confuse representation conversion with join cost.
        var radixBase = target.ToRadix();
        var radixBranches = branches.Select(x => x.ToRadix()).ToArray();
        PortableCausalBoundary HotRadix()
        {
            var state = radixBase;
            foreach (var branch in radixBranches) state = state.Join(branch);
            return state;
        }
        PortableCausalBoundary ColdRadix()
        {
            var state = radixBase;
            foreach (var branch in branches) state = branch.JoinIntoRadix(state);
            return state;
        }
        var oracle = HotRadix();
        var warm = Composite();
        Assert.Equal(8, warm.ComponentCount);
        Assert.Equal(CausalRelation.Equal, oracle.Compare(warm.ToRadix()));
        Assert.Equal(CausalRelation.Equal, oracle.Compare(ColdRadix()));
        const int samples = 7;
        var times = new double[4, samples];
        var allocated = new long[4, samples];
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < 4; ++offset)
            {
                int mode = (i + offset) % 4;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                PortableCompositeCausalBoundary? state = null;
                PortableCausalBoundary? result = null;
                switch (mode)
                {
                    case 0: state = Composite(); break;
                    case 1: result = Composite().ToRadix(); break;
                    case 2: result = HotRadix(); break;
                    default: result = ColdRadix(); break;
                }
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocated[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(CausalRelation.Equal, oracle.Compare(result ?? state!.Value.ToRadix()));
            }
        string[] names = ["composite", "composite_materialized", "radix_hot", "radix_cold"];
        for (int mode = 0; mode < 4; ++mode)
        {
            int m = mode;
            double ms = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocated[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"collective-join,mode={names[mode]},lanes={lanesPerBranch * 8},branches=8,samples={samples},ms={ms:F3},alloc={bytes}"));
        }
    }

    // These cases deliberately do not share the regular eight-residue geometry.
    // The hybrid path switches permanently to radix for this batch on a failed
    // symbolic join; this measures the real cost of an unsuccessful attempt.
    [Theory]
    [InlineData("fragmented", 8)]
    [InlineData("fragmented", 9)]
    [InlineData("fragmented", 16)]
    [InlineData("coprime", 8)]
    [InlineData("coprime", 16)]
    [InlineData("irregular", 16)]
    public void AdversarialGeometryPareto(string pattern, int count)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        var session = Guid.NewGuid();
        ulong[] primes = [17, 19, 23, 29, 31, 37, 41, 43, 47, 53, 59, 61, 67, 71, 73, 79];
        var random = new Random(0x554243);
        var branches = new PortableSymbolicCausalBoundary[count];
        for (int i = 0; i < count; ++i)
        {
            ulong stride = pattern == "coprime" ? primes[i] : 1;
            ulong residue = pattern == "coprime" ? (ulong)i : 0;
            var runs = new PortableCausalBoundary.UniformInterval[16];
            ulong cursor = pattern == "fragmented" ? (ulong)i * 2048 : 0;
            for (int j = 0; j < runs.Length; ++j)
            {
                ulong length = pattern == "irregular" ? (ulong)random.Next(1, 25) : 32;
                cursor += pattern == "irregular" ? (ulong)random.Next(1, 65) : 32;
                runs[j] = new(cursor, (UInt128)cursor + length, (ulong)(i + 1));
                cursor += length;
            }
            branches[i] = PortableSymbolicCausalBoundary.Create(session, stride, residue, runs);
        }

        var radixBranches = branches.Select(x => x.ToRadix()).ToArray();
        PortableCausalBoundary Radix()
        {
            var state = PortableCausalBoundary.Empty(session);
            foreach (var branch in radixBranches) state = state.Join(branch);
            return state;
        }

        (PortableCompositeCausalBoundary Symbolic, PortableCausalBoundary? Radix, int FallbackAt) Hybrid()
        {
            var symbolic = PortableCompositeCausalBoundary.Empty(session);
            PortableCausalBoundary? radix = null;
            int fallbackAt = 0;
            for (int i = 0; i < branches.Length; ++i)
            {
                if (radix is not null) { radix = radix.Join(radixBranches[i]); continue; }
                if (symbolic.TryJoin(new PortableCompositeCausalBoundary(branches[i])) is { } next)
                    symbolic = next;
                else
                {
                    fallbackAt = i + 1;
                    radix = symbolic.ToRadix().Join(radixBranches[i]);
                }
            }
            return (symbolic, radix, fallbackAt);
        }

        PortableMixedCausalBoundary Mixed(bool prebuilt)
        {
            var state = PortableMixedCausalBoundary.Empty(session);
            for (int i = 0; i < branches.Length; ++i)
            {
                var branch = branches[i];
                if (prebuilt)
                {
                    if (branch.Stride == 1 && branch.Runs.Length >= 8)
                        state = state.JoinRadix(radixBranches[i]);
                    else
                        state = state.TryRetain(branch) ?? state.JoinRadix(radixBranches[i]);
                }
                else state = state.TryJoin(branch) ?? throw new InvalidOperationException("Unexpected bounded spill failure.");
            }
            return state;
        }

        PortableHierarchicalCausalBoundary Hierarchy()
        {
            var state = PortableHierarchicalCausalBoundary.Empty(session);
            for (int i = 0; i < branches.Length; ++i)
                state = branches[i].Stride == 1 && branches[i].Runs.Length >= 8
                    ? state.JoinRadix(radixBranches[i]) : state.Join(branches[i]);
            return state;
        }

        var oracle = Radix();
        Assert.Equal(CausalRelation.Equal, oracle.Compare(Hierarchy().ToRadix()));
        Assert.Equal(CausalRelation.Equal, oracle.Compare(Mixed(true).ToRadix()));
        Assert.Equal(CausalRelation.Equal, oracle.Compare(Mixed(false).ToRadix()));
        var warm = Hybrid();
        Assert.Equal(CausalRelation.Equal, oracle.Compare(warm.Radix ?? warm.Symbolic.ToRadix()));
        // Disjoint 16-run components cannot pairwise fuse within the
        // run budget, nor can they collectively cover one another.
        if (pattern == "fragmented")
            Assert.Equal(count <= 8 ? 0 : 9, warm.FallbackAt);

        const int samples = 7;
        var times = new double[9, samples];
        var allocations = new long[9, samples];
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < 9; ++offset)
            {
                int mode = (i + offset) % 9;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                PortableCausalBoundary? result = null;
                var state = warm;
                if (mode == 2) result = Radix();
                else if (mode >= 7)
                {
                    var hierarchy = Hierarchy();
                    if (mode == 8) result = hierarchy.ToRadix();
                    times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                    Assert.Equal(CausalRelation.Equal, oracle.Compare(result ?? hierarchy.ToRadix()));
                    continue;
                }
                else if (mode >= 3)
                {
                    var mixed = Mixed(mode is 3 or 4);
                    if (mode is 4 or 6) result = mixed.ToRadix();
                    times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                    Assert.Equal(CausalRelation.Equal, oracle.Compare(result ?? mixed.ToRadix()));
                    continue;
                }
                else
                {
                    state = Hybrid();
                    if (mode == 1) result = state.Radix ?? state.Symbolic.ToRadix();
                }
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(CausalRelation.Equal,
                    oracle.Compare(result ?? state.Radix ?? state.Symbolic.ToRadix()));
                if (mode != 2) Assert.Equal(warm.FallbackAt, state.FallbackAt);
            }

        string[] names = ["hybrid", "hybrid_materialized", "radix_hot", "mixed_hot", "mixed_hot_materialized", "mixed_cold", "mixed_cold_materialized", "hierarchy_hot", "hierarchy_materialized"];
        for (int mode = 0; mode < names.Length; ++mode)
        {
            int m = mode;
            double ms = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"adversarial-join,pattern={pattern},branches={count},runs_per_branch=16,mode={names[mode]},fallback_at={warm.FallbackAt},samples={samples},ms={ms:F3},alloc={bytes}"));
        }
    }

    [Theory]
    [InlineData(64, "separated")]
    [InlineData(256, "separated")]
    [InlineData(1024, "separated")]
    [InlineData(256, "aliased")]
    [InlineData(256, "coprime")]
    [InlineData(1024, "coprime")]
    [InlineData(256, "affine257")]
    [InlineData(1024, "affine257")]
    public void HierarchicalResiduePointQueries(int branches, string pattern)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        var session = Guid.NewGuid();
        var state = PortableHierarchicalCausalBoundary.Empty(session);
        var parts = new PortableSymbolicCausalBoundary[branches];
        // Interleaving coordinate envelopes; separated uses only even residues
        // while aliased gives every branch the same residue modulo 64.
        for (int i = 0; i < branches; ++i)
        {
            ulong stride = pattern == "coprime" ? (ulong)(2 * branches + 1 + 2 * i)
                : (ulong)branches * (pattern == "affine257" ? 257UL : 64UL);
            ulong residue = pattern == "aliased" ? (ulong)i * 64
                : pattern == "separated" ? (ulong)i * 2 : pattern == "affine257" ? (ulong)i * 257 : (ulong)i;
            parts[i] = Part(session, stride, residue, 256, (ulong)(i + 1));
            state = state.Join(parts[i]);
        }

        const int probes = 8192, samples = 7;
        var rng = new Random(71064);
        var dimensions = Enumerable.Range(0, probes).Select(i =>
        {
            int branch = rng.Next(branches);
            ulong stride = parts[branch].Stride, residue = parts[branch].Residue;
            ulong point = (ulong)rng.Next(256) * stride + residue;
            return (i & 1) == 0 ? point : point + 1;
        }).ToArray();
        var expected = new ulong[probes];
        for (int i = 0; i < probes; ++i)
        {
            foreach (var part in parts) expected[i] = Math.Max(expected[i], part.Counter(dimensions[i]));
            Assert.Equal(expected[i], state.Counter(dimensions[i]));
            Assert.Equal(expected[i], state.CounterWithoutResiduePruning(dimensions[i]));
            Assert.Equal(expected[i], state.CounterWithResidueMaskOnly(dimensions[i]));
            Assert.Equal(expected[i], state.CounterWithAffineHullOnly(dimensions[i]));
        }

        var times = new double[4, samples];
        var allocations = new long[4, samples];
        var observed = new ulong[probes];
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < 4; ++offset)
            {
                int mode = (i + offset) % 4;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < probes; ++j)
                    observed[j] = mode == 0 ? state.Counter(dimensions[j])
                        : mode == 1 ? state.CounterWithAffineHullOnly(dimensions[j])
                        : mode == 2 ? state.CounterWithResidueMaskOnly(dimensions[j])
                        : state.CounterWithoutResiduePruning(dimensions[j]);
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / probes;
                allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(expected, observed);
            }
        for (int mode = 0; mode < 4; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"hierarchy-query,pattern={pattern},branches={branches},blocks={state.SealedBlocks},mode={(mode == 0 ? "packed_leaf" : mode == 1 ? "affine_hull" : mode == 2 ? "residue64" : "envelope_only")},probes={probes},samples={samples},ns={ns:F1},alloc={bytes}"));
        }
    }

    [Theory]
    [InlineData(256, "dyadic")]
    [InlineData(1024, "dyadic")]
    [InlineData(1024, "aliased")]
    [InlineData(1024, "coprime")]
    [InlineData(1024, "affine257")]
    public void AlgebraicBulkOrderingTradeoff(int branches, string pattern)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        var session = Guid.NewGuid();
        var rng = new Random(71067);
        var parts = Enumerable.Range(0, branches).Select(i =>
        {
            ulong stride = pattern == "coprime" ? (ulong)(2 * branches + 1 + 2 * i)
                : (ulong)branches * (pattern == "affine257" ? 257UL : 64UL);
            ulong residue = pattern == "aliased" ? (ulong)i * 64
                : pattern == "affine257" ? (ulong)i * 257 : (ulong)i;
            return Part(session, stride, residue, 256, (ulong)(i + 1));
        }).ToArray();
        // Shuffle deterministically so the baseline does not accidentally
        // benefit from a favorable producer order.
        for (int i = parts.Length - 1; i > 0; --i)
        {
            int j = rng.Next(i + 1);
            (parts[i], parts[j]) = (parts[j], parts[i]);
        }

        PortableHierarchicalCausalBoundary Build(int mode)
        {
            if (mode == 1) return PortableHierarchicalCausalBoundary.BuildResidueOrdered(session, parts);
            var state = PortableHierarchicalCausalBoundary.Empty(session);
            IEnumerable<PortableSymbolicCausalBoundary> input = mode == 2
                ? parts.OrderBy(p => p.Stride).ThenBy(p => p.Residue) : parts;
            foreach (var part in input) state = state.Join(part);
            return state;
        }

        const int probes = 8192, samples = 7, modes = 4;
        var dimensions = Enumerable.Range(0, probes).Select(i =>
        {
            var part = parts[rng.Next(branches)];
            ulong d = (ulong)rng.Next(256) * part.Stride + part.Residue;
            return (i & 1) == 0 ? d : d + 1;
        }).ToArray();
        var expected = new ulong[probes];
        for (int i = 0; i < probes; ++i)
            foreach (var part in parts)
                expected[i] = Math.Max(expected[i], part.Counter(dimensions[i]));
        var warm = Enumerable.Range(0, modes - 1).Select(Build).ToArray();
        PortableResidueCausalDirectory Directory()
        {
            var directory = PortableResidueCausalDirectory.Empty(session);
            foreach (var part in parts) directory = directory.Join(part);
            return directory;
        }
        var warmDirectory = Directory();
        for (int i = 0; i < probes; ++i) Assert.Equal(expected[i], warmDirectory.Counter(dimensions[i]));
        foreach (var state in warm)
            for (int i = 0; i < probes; ++i)
                Assert.Equal(expected[i], state.Counter(dimensions[i]));

        var buildMs = new double[modes, samples];
        var buildBytes = new long[modes, samples];
        var queryNs = new double[modes, samples];
        var queryBytes = new long[modes, samples];
        var observed = new ulong[probes];
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < modes; ++offset)
            {
                int mode = (i + offset) % modes;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                var state = mode == 3 ? null : Build(mode);
                var directory = mode == 3 ? Directory() : null;
                buildMs[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                buildBytes[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;

                before = GC.GetAllocatedBytesForCurrentThread();
                start = Stopwatch.GetTimestamp();
                for (int j = 0; j < probes; ++j)
                    observed[j] = directory is null ? state!.Counter(dimensions[j]) : directory.Counter(dimensions[j]);
                queryNs[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / probes;
                queryBytes[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(expected, observed);
            }
        string[] names = ["insertion", "low_bits", "stride_residue", "incremental_directory"];
        for (int mode = 0; mode < modes; ++mode)
        {
            int m = mode;
            double ms = Enumerable.Range(0, samples).Select(i => buildMs[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => buildBytes[m, i]).Order().ElementAt(3);
            double ns = Enumerable.Range(0, samples).Select(i => queryNs[m, i]).Order().ElementAt(3);
            long alloc = Enumerable.Range(0, samples).Select(i => queryBytes[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"algebraic-order,pattern={pattern},branches={branches},mode={names[mode]},blocks={(mode == 3 ? -1 : warm[mode].SealedBlocks)},build_ms={ms:F3},build_alloc={bytes},query_ns={ns:F1},query_alloc={alloc},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(8, 100)]
    [InlineData(32, 100)]
    [InlineData(64, 100)]
    [InlineData(32, 90)]
    [InlineData(32, 50)]
    [InlineData(32, 0)]
    public void AffineTopologyMemoTradeoff(int rows, int reusePercent)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int repeats = 2048, samples = 7;
        var inputs = new PortableCausalTopologyMemo.Row[repeats][];
        var values = new ulong[rows];
        var rng = new Random(71070);
        for (int i = 0; i < rows; ++i) values[i] = (ulong)(i + 1);
        for (int j = 0; j < repeats; ++j)
        {
            bool reuse = j % 100 < reusePercent;
            ulong scale = (ulong)(j % 7 + 1), anchor = (ulong)j * 65536;
            var input = new PortableCausalTopologyMemo.Row[rows];
            for (int i = 0; i < rows; ++i)
            {
                ulong first = (ulong)i * 3;
                ulong step = (ulong)(i % 7 + 2);
                ulong length = reuse ? 256UL : (ulong)rng.Next(1, 512);
                input[i] = new(anchor + first * scale, anchor + (first + step * length) * scale, step * scale);
            }
            inputs[j] = input;
        }

        var times = new double[2, samples];
        var allocations = new long[2, samples];
        var hits = new int[samples];
        ulong checksum = 0;
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < 2; ++offset)
            {
                int mode = (i + offset) % 2;
                var memo = new PortableCausalTopologyMemo();
                ulong sum = 0;
                int found = 0;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < repeats; ++j)
                {
                    var plan = memo.Compile(inputs[j], out var placement, out bool hit, mode == 0);
                    if (hit) ++found;
                    sum += plan.Counter(placement, values, inputs[j][j % rows].First);
                }
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / repeats;
                allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                if (mode == 0) hits[i] = found;
                if (i == 0 && offset == 0) checksum = sum;
                else Assert.Equal(checksum, sum);
            }
        for (int mode = 0; mode < 2; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"topology-memo,rows={rows},reuse={reusePercent},mode={(mode == 0 ? "memo" : "uncached")},repeats={repeats},hits={(mode == 0 ? hits[3] : 0)},ns={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(8, "disjoint")]
    [InlineData(32, "disjoint")]
    [InlineData(32, "overlap")]
    [InlineData(64, "overlap")]
    public void TopologicalMeetCompilationTradeoff(int rows, string pattern)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        var memo = new PortableCausalTopologyMemo();
        var input = new PortableCausalTopologyMemo.Row[rows];
        var values = new ulong[rows];
        int split = rows / 2;
        for (int i = 0; i < rows; ++i)
        {
            ulong first = pattern == "disjoint" ? (ulong)i : (ulong)(i % split);
            ulong step = pattern == "disjoint" ? (ulong)rows : (ulong)(i % 7 + 2);
            input[i] = new(first, first + step * 256, step);
            values[i] = (ulong)(i + 1);
        }
        var plan = memo.Compile(input, out var placement, out _);
        long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        var compiled = plan.CompileMeet(split, out _);
        double buildUs = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000;
        long buildAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Same(compiled, plan.CompileMeet(split, out bool hit));
        Assert.True(hit);

        const int probes = 8192, samples = 7;
        var rng = new Random(71072);
        var dimensions = Enumerable.Range(0, probes).Select(i => (ulong)rng.Next(0, rows * 256)).ToArray();
        var expected = dimensions.Select(d => compiled.CounterGeneric(placement, values, d)).ToArray();
        var observed = new ulong[probes];
        var times = new double[3, samples];
        var allocations = new long[3, samples];
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < 3; ++offset)
            {
                int mode = (i + offset) % 3;
                before = GC.GetAllocatedBytesForCurrentThread();
                start = Stopwatch.GetTimestamp();
                for (int j = 0; j < probes; ++j)
                    observed[j] = mode == 0 ? compiled.Counter(placement, values, dimensions[j])
                        : mode == 1 ? compiled.CounterIndexed(placement, values, dimensions[j])
                        : compiled.CounterGeneric(placement, values, dimensions[j]);
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / probes;
                allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(expected, observed);
            }
        for (int mode = 0; mode < 3; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"topology-meet,pattern={pattern},rows={rows},pairs={compiled.IntersectionCount},mode={(mode == 0 ? "compiled" : mode == 1 ? "indexed" : "generic")},build_us={buildUs:F1},build_alloc={buildAlloc},query_ns={ns:F1},query_alloc={bytes},probes={probes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(32, "disjoint", 32)]
    [InlineData(32, "disjoint", 8192)]
    [InlineData(32, "overlap", 32)]
    [InlineData(32, "overlap", 8192)]
    [InlineData(64, "overlap", 8192)]
    public void AdaptiveMeetLifecycleTradeoff(int rows, string pattern, int probes)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        var memo = new PortableCausalTopologyMemo();
        var input = new PortableCausalTopologyMemo.Row[rows];
        var values = new ulong[rows];
        int split = rows / 2;
        for (int i = 0; i < rows; ++i)
        {
            ulong first = pattern == "disjoint" ? (ulong)i : (ulong)(i % split);
            ulong step = pattern == "disjoint" ? (ulong)rows : (ulong)(i % 7 + 2);
            input[i] = new(first, first + step * 256, step);
            values[i] = (ulong)(i + 1);
        }
        var plan = memo.Compile(input, out var placement, out _);
        var oracle = plan.CompileMeet(split, out _);
        var rng = new Random(71073);
        var dimensions = Enumerable.Range(0, probes).Select(i => (ulong)rng.Next(0, rows * 256)).ToArray();
        var expected = dimensions.Select(d => oracle.CounterGeneric(placement, values, d)).ToArray();
        var observed = new ulong[probes];
        const int samples = 7, modes = 4;
        var times = new double[modes, samples];
        var allocations = new long[modes, samples];
        bool promoted = false, provenEmpty = false;
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < modes; ++offset)
            {
                int mode = (i + offset) % modes;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                var adaptive = mode == 0 ? plan.CreateAdaptiveMeet(split) : null;
                var eager = mode == 1 ? plan.CompileMeet(split, out _, useCache: false) : null;
                for (int j = 0; j < probes; ++j)
                    observed[j] = adaptive is not null ? adaptive.Counter(placement, values, dimensions[j])
                        : eager is not null ? eager.Counter(placement, values, dimensions[j])
                        : mode == 2 ? oracle.CounterGeneric(placement, values, dimensions[j])
                        : oracle.CounterIndexed(placement, values, dimensions[j]);
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / probes;
                allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                if (adaptive is not null) { promoted = adaptive.IsSpecialized; provenEmpty = adaptive.IsProvenEmpty; }
                Assert.Equal(expected, observed);
            }
        string[] names = ["adaptive", "eager", "generic", "indexed"];
        for (int mode = 0; mode < modes; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"adaptive-meet,pattern={pattern},rows={rows},mode={names[mode]},probes={probes},promoted={promoted},proven_empty={provenEmpty},ns={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData("disjoint")]
    [InlineData("sparse")]
    [InlineData("dense")]
    public void SharedMeetPreparationTradeoff(string pattern)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int rows = 32, split = 16, instances = 512, probes = 8, samples = 7;
        var input = new PortableCausalTopologyMemo.Row[rows];
        var values = new ulong[rows];
        for (int i = 0; i < rows; ++i)
        {
            ulong first = pattern == "dense" ? 0UL : pattern == "sparse" && i == split ? 0UL : (ulong)i;
            ulong stride = pattern == "dense" ? 1UL : 32UL;
            input[i] = new(first, first + stride * 256, stride);
            values[i] = (ulong)(i + 1);
        }
        var memo = new PortableCausalTopologyMemo();
        var oracle = memo.Compile(input, out var placement, out _).CompileMeet(split, out _);
        var dimensions = Enumerable.Range(0, instances * probes).Select(i => (ulong)i).ToArray();
        var expected = dimensions.Select(d => oracle.CounterGeneric(placement, values, d)).ToArray();
        var observed = new ulong[dimensions.Length];
        var times = new double[2, samples];
        var allocations = new long[2, samples];
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < 2; ++offset)
            {
                int mode = (i + offset) % 2;
                var fresh = new PortableCausalTopologyMemo();
                var plan = fresh.Compile(input, out var p, out _);
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < instances; ++j)
                {
                    var handle = plan.CreateAdaptiveMeet(split, 4, reusePreparation: mode == 0);
                    for (int k = 0; k < probes; ++k)
                    {
                        int index = j * probes + k;
                        observed[index] = handle.Counter(p, values, dimensions[index]);
                    }
                }
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / instances;
                allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(expected, observed);
            }
        for (int mode = 0; mode < 2; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"shared-meet,pattern={pattern},rows={rows},mode={(mode == 0 ? "shared" : "private")},instances={instances},probes_per_instance={probes},ns_per_instance={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(32, false)]
    [InlineData(64, false)]
    [InlineData(32, true)]
    public void CanonicalTopologyPermutationTradeoff(int rows, bool shuffled)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int instances = 2048, samples = 7;
        int split = rows / 2;
        var rng = new Random(71075);
        var inputs = new PortableCausalTopologyMemo.Row[instances][];
        var counters = new ulong[instances][];
        var dimensions = new ulong[instances];
        var expected = new ulong[instances];
        for (int j = 0; j < instances; ++j)
        {
            ulong anchor = (ulong)j * 65536, scale = (ulong)(j % 7 + 1);
            var input = new PortableCausalTopologyMemo.Row[rows];
            var values = new ulong[rows];
            for (int i = 0; i < rows; ++i)
            {
                ulong first = (ulong)i * 3, step = (ulong)(i % 7 + 2);
                input[i] = new(anchor + first * scale, anchor + (first + step * 256) * scale, step * scale);
                values[i] = (ulong)rng.Next(1, 1000);
            }
            if (shuffled)
                for (int i = rows - 1; i > 0; --i)
                {
                    if (i == split) continue;
                    int k = rng.Next(i >= split ? split : 0, i + 1);
                    (input[i], input[k]) = (input[k], input[i]);
                    (values[i], values[k]) = (values[k], values[i]);
                }
            ulong d = anchor + (ulong)(j % 512) * scale;
            ulong left = 0, right = 0;
            for (int i = 0; i < rows; ++i)
            {
                var row = input[i];
                if (d < row.First || d > row.Last || (d - row.First) % row.Step != 0) continue;
                if (i < split) left = Math.Max(left, values[i]);
                else right = Math.Max(right, values[i]);
            }
            inputs[j] = input; counters[j] = values; dimensions[j] = d;
            expected[j] = Math.Min(left, right);
        }

        var times = new double[2, samples];
        var allocations = new long[2, samples];
        var hits = new int[2, samples];
        var actual = new ulong[instances];
        int[] map = new int[rows];
        ulong[] bound = new ulong[rows];
        for (int i = 0; i < samples; ++i)
            for (int offset = 0; offset < 2; ++offset)
            {
                int mode = (i + offset) % 2, found = 0;
                var memo = new PortableCausalTopologyMemo();
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < instances; ++j)
                {
                    PortableCausalTopologyMemo.Placement placement;
                    bool hit;
                    var plan = mode == 0 ? memo.CompileCanonical(inputs[j], split, map, out placement, out hit)
                        : memo.Compile(inputs[j], out placement, out hit);
                    if (hit) ++found;
                    if (mode == 0) PortableCausalTopologyMemo.BindCanonicalValues(counters[j], map, bound);
                    actual[j] = plan.PrepareMeet(split).Generic.CounterIndexed(placement,
                        mode == 0 ? bound : counters[j], dimensions[j]);
                }
                times[mode, i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / instances;
                allocations[mode, i] = GC.GetAllocatedBytesForCurrentThread() - before;
                hits[mode, i] = found;
                Assert.Equal(expected, actual);
            }
        for (int mode = 0; mode < 2; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"canonical-topology,rows={rows},shuffled={shuffled},mode={(mode == 0 ? "canonical" : "ordered")},instances={instances},hits={hits[m,3]},ns_per_instance={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(32, 0)]
    [InlineData(32, 1)]
    [InlineData(128, 1)]
    [InlineData(128, 4)]
    public void FragmentedTopologyReuseTradeoff(int rows, int changedFragments)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int instances = 512, probes = 8, samples = 7, fragmentSize = 8;
        int split = rows / 2;
        var rng = new Random(71077);
        var inputs = new PortableCausalTopologyMemo.Row[instances][];
        var counters = new ulong[instances][];
        var dimensions = new ulong[instances * probes];
        var expected = new ulong[dimensions.Length];
        for (int j = 0; j < instances; ++j)
        {
            var input = new PortableCausalTopologyMemo.Row[rows];
            var values = new ulong[rows];
            ulong anchor = (ulong)j * 65536, scale = (ulong)(j % 7 + 1);
            for (int i = 0; i < rows; ++i)
            {
                int fragment = i / fragmentSize, slot = i % fragmentSize;
                ulong first = (ulong)(fragment * 11 + slot * 3);
                ulong step = (ulong)(slot + 2);
                ulong length = fragment < changedFragments ? (ulong)rng.Next(50, 200) : 128UL;
                input[i] = new(anchor + first * scale, anchor + (first + step * length) * scale, step * scale);
                values[i] = (ulong)rng.Next(0, 1000);
            }
            inputs[j] = input; counters[j] = values;
            for (int k = 0; k < probes; ++k)
            {
                int index = j * probes + k;
                ulong d = anchor + (ulong)rng.Next(0, 512) * scale;
                dimensions[index] = d;
                ulong left = 0, right = 0;
                for (int i = 0; i < rows; ++i)
                {
                    var row = input[i];
                    if (d < row.First || d > row.Last || (d - row.First) % row.Step != 0) continue;
                    if (i < split) left = Math.Max(left, values[i]);
                    else right = Math.Max(right, values[i]);
                }
                expected[index] = Math.Min(left, right);
            }
        }
        var times = new double[4, samples];
        var allocations = new long[4, samples];
        var hits = new int[4, samples];
        var observed = new ulong[dimensions.Length];
        var map = new int[rows];
        var bound = new ulong[rows];
        for (int sample = 0; sample < samples; ++sample)
            for (int offset = 0; offset < 4; ++offset)
            {
                int mode = (sample + offset) % 4, found = 0;
                var memo = new PortableCausalTopologyMemo();
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < instances; ++j)
                {
                    if (mode == 0)
                    {
                        var plan = memo.Compile(inputs[j], out var p, out bool hit);
                        if (hit) ++found;
                        var meet = plan.PrepareMeet(split).Generic;
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = meet.CounterIndexed(p, counters[j], dimensions[j * probes + k]);
                    }
                    else if (mode == 3)
                    {
                        var dag = memo.CompileDagMeet(inputs[j], split, map, fragmentSize);
                        found += dag.ReusedNodes;
                        PortableCausalTopologyMemo.BindCanonicalValues(counters[j], map, bound);
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = dag.Counter(bound, dimensions[j * probes + k]);
                    }
                    else
                    {
                        var fragmented = memo.CompileFragmentedMeet(inputs[j], split, map, fragmentSize, useCache: mode == 1);
                        found += fragmented.ReusedFragments;
                        PortableCausalTopologyMemo.BindCanonicalValues(counters[j], map, bound);
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = fragmented.Counter(bound, dimensions[j * probes + k]);
                    }
                }
                times[mode, sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / instances;
                allocations[mode, sample] = GC.GetAllocatedBytesForCurrentThread() - before;
                hits[mode, sample] = found;
                Assert.Equal(expected, observed);
            }
        string[] names = ["whole", "fragments", "fragments_uncached", "dag"];
        for (int mode = 0; mode < 4; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => allocations[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"fragment-topology,rows={rows},changed={changedFragments},mode={names[mode]},instances={instances},hits={hits[m,3]},ns_per_instance={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(32)]
    [InlineData(128)]
    [InlineData(1024)]
    public void IncrementalDagUpdateTradeoff(int rows)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int updates = 512, probes = 8, samples = 7;
        int split = rows / 2;
        var rng = new Random(71080);
        var initial = Enumerable.Range(0, rows).Select(i =>
            new PortableCausalTopologyMemo.Row((ulong)i * 3, (ulong)i * 3 + 256, 2)).ToArray();
        var values = Enumerable.Range(0, rows).Select(i => (ulong)rng.Next(1, 1000)).ToArray();
        var slots = Enumerable.Range(0, updates).Select(i => rng.Next(rows)).ToArray();
        var replacements = slots.Select(i =>
        {
            ulong first = (ulong)rng.Next(0, rows * 3), stride = (ulong)rng.Next(1, 16);
            return new PortableCausalTopologyMemo.Row(first, first + stride * (ulong)rng.Next(1, 128), stride);
        }).ToArray();
        var dimensions = Enumerable.Range(0, updates * probes).Select(i => (ulong)rng.Next(rows * 3 + 256)).ToArray();
        var expected = new ulong[dimensions.Length];
        var source = (PortableCausalTopologyMemo.Row[])initial.Clone();
        for (int j = 0; j < updates; ++j)
        {
            source[slots[j]] = replacements[j];
            for (int k = 0; k < probes; ++k)
            {
                ulong d = dimensions[j * probes + k], left = 0, right = 0;
                for (int n = 0; n < rows; ++n)
                {
                    var row = source[n];
                    if (d < row.First || d > row.Last || (d - row.First) % row.Step != 0) continue;
                    if (n < split) left = Math.Max(left, values[n]);
                    else right = Math.Max(right, values[n]);
                }
                expected[j * probes + k] = Math.Min(left, right);
            }
        }
        var times = new double[4, samples];
        var alloc = new long[4, samples];
        var nodes = new long[4, samples];
        var observed = new ulong[dimensions.Length];
        var map = new int[rows];
        var bound = new ulong[rows];
        for (int sample = 0; sample < samples; ++sample)
            for (int offset = 0; offset < 4; ++offset)
            {
                int mode = (sample + offset) % 4;
                var memo = new PortableCausalTopologyMemo();
                initial.CopyTo(source, 0);
                var state = memo.CompileDagMeet(source, split, map);
                var persistent = mode == 2 ? memo.CompileBoundDagMeet(source, split, values) : null;
                var mutable = mode == 3 ? memo.CompileMutableDagMeet(source, split, values) : null;
                long visited = 0;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < updates; ++j)
                {
                    source[slots[j]] = replacements[j];
                    if (mode == 3)
                    {
                        mutable!.ReplaceRow(slots[j], replacements[j]);
                        visited += mutable.LastGeometryNodes;
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = mutable.Counter(dimensions[j * probes + k]);
                        continue;
                    }
                    if (mode == 2)
                    {
                        persistent = memo.UpdateBoundDag(persistent!, slots[j], replacements[j]);
                        visited += persistent.GeometryNodes;
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = persistent.Counter(dimensions[j * probes + k]);
                        continue;
                    }
                    state = mode == 0 ? memo.UpdateDagRow(state, slots[j], replacements[j], map)
                        : memo.CompileDagMeet(source, split, map);
                    visited += state.VisitedNodes;
                    PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
                    for (int k = 0; k < probes; ++k)
                        observed[j * probes + k] = state.Counter(bound, dimensions[j * probes + k]);
                }
                times[mode, sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / updates;
                alloc[mode, sample] = GC.GetAllocatedBytesForCurrentThread() - before;
                nodes[mode, sample] = visited;
                Assert.Equal(expected, observed);
            }
        for (int mode = 0; mode < 4; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => alloc[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"dag-update,rows={rows},mode={(mode == 0 ? "incremental" : mode == 1 ? "rebuild" : mode == 2 ? "persistent_binding" : "mutable_binding")},updates={updates},nodes={nodes[m,3]},ns_per_update={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(128, 8)]
    [InlineData(1024, 8)]
    [InlineData(1024, 16)]
    [InlineData(1024, 32)]
    public void BoundDagCounterOnlyTradeoff(int rows, int fragmentSize)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int updates = 512, probes = 8, samples = 7;
        int split = rows / 2;
        var rng = new Random(71083);
        var input = Enumerable.Range(0, rows).Select(i =>
            new PortableCausalTopologyMemo.Row((ulong)i * 3, (ulong)i * 3 + 256, 2)).ToArray();
        var initial = Enumerable.Range(0, rows).Select(i => (ulong)rng.Next(1000)).ToArray();
        var slots = Enumerable.Range(0, updates).Select(i => rng.Next(rows)).ToArray();
        var replacements = slots.Select(i => (ulong)rng.Next(1000)).ToArray();
        var dimensions = Enumerable.Range(0, updates * probes).Select(i => (ulong)rng.Next(rows * 3 + 256)).ToArray();
        var expected = new ulong[dimensions.Length];
        var values = (ulong[])initial.Clone();
        var oracleMemo = new PortableCausalTopologyMemo();
        var oracle = oracleMemo.Compile(input, out var p, out _).PrepareMeet(split).Generic;
        for (int j = 0; j < updates; ++j)
        {
            values[slots[j]] = replacements[j];
            for (int k = 0; k < probes; ++k)
                expected[j * probes + k] = oracle.CounterGeneric(p, values, dimensions[j * probes + k]);
        }
        var times = new double[3, samples];
        var alloc = new long[3, samples];
        var observed = new ulong[dimensions.Length];
        for (int sample = 0; sample < samples; ++sample)
            for (int offset = 0; offset < 3; ++offset)
            {
                int mode = (sample + offset) % 3;
                initial.CopyTo(values, 0);
                var memo = new PortableCausalTopologyMemo();
                var state = memo.CompileBoundDagMeet(input, split, values, fragmentSize);
                int[] map = new int[rows];
                ulong[] bound = new ulong[rows];
                var external = memo.CompileDagMeet(input, split, map, fragmentSize);
                PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
                var mutable = mode == 2 ? memo.CompileMutableDagMeet(input, split, values, fragmentSize) : null;
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < updates; ++j)
                {
                    if (mode == 0)
                    {
                        state = memo.UpdateBoundDag(state, slots[j], value: replacements[j]);
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = state.Counter(dimensions[j * probes + k]);
                    }
                    else if (mode == 2)
                    {
                        mutable!.SetCounter(slots[j], replacements[j]);
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = mutable.Counter(dimensions[j * probes + k]);
                    }
                    else
                    {
                        values[slots[j]] = replacements[j];
                        PortableCausalTopologyMemo.BindCanonicalValues(values, map, bound);
                        for (int k = 0; k < probes; ++k)
                            observed[j * probes + k] = external.Counter(bound, dimensions[j * probes + k]);
                    }
                }
                times[mode, sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / updates;
                alloc[mode, sample] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(expected, observed);
            }
        for (int mode = 0; mode < 3; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => alloc[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"bound-counter-update,rows={rows},fragment={fragmentSize},mode={(mode == 0 ? "persistent" : mode == 1 ? "external_rebind" : "mutable")},updates={updates},ns_per_update={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(128, 16, false)]
    [InlineData(1024, 16, false)]
    [InlineData(1024, 128, false)]
    [InlineData(1024, 4096, false)]
    [InlineData(1024, 16, true)]
    [InlineData(1024, 128, true)]
    [InlineData(1024, 4096, true)]
    public void MutableCoordinateCacheTradeoff(int rows, int distinct, bool overlap)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int updates = 512, probes = 8, samples = 7;
        int split = rows / 2;
        var rng = new Random(71085);
        var input = Enumerable.Range(0, rows).Select(i =>
        {
            ulong first = (ulong)(overlap ? i % split : i) * 3;
            return new PortableCausalTopologyMemo.Row(first, first + (overlap ? 512UL : 256UL), overlap ? 64UL : 2UL);
        }).ToArray();
        var initial = Enumerable.Range(0, rows).Select(i => (ulong)rng.Next(1000)).ToArray();
        var slots = Enumerable.Range(0, updates).Select(i => rng.Next(rows)).ToArray();
        var replacements = slots.Select(i => (ulong)rng.Next(1000)).ToArray();
        var domain = Enumerable.Range(0, distinct).Select(i => (ulong)rng.Next(overlap ? split * 3 + 512 : rows * 3 + 256)).ToArray();
        var dimensions = Enumerable.Range(0, updates * probes).Select(i => domain[i % distinct]).ToArray();
        var expected = new ulong[dimensions.Length];
        var values = (ulong[])initial.Clone();
        var oracleMemo = new PortableCausalTopologyMemo();
        var oracle = oracleMemo.Compile(input, out var p, out _).PrepareMeet(split).Generic;
        for (int j = 0; j < updates; ++j)
        {
            values[slots[j]] = replacements[j];
            for (int k = 0; k < probes; ++k)
                expected[j * probes + k] = oracle.CounterGeneric(p, values, dimensions[j * probes + k]);
        }
        var times = new double[8, samples];
        var alloc = new long[8, samples];
        var hits = new long[8, samples];
        var observed = new ulong[dimensions.Length];
        for (int sample = 0; sample < samples; ++sample)
            for (int offset = 0; offset < 8; ++offset)
            {
                int mode = (sample + offset) % 8;
                var memo = new PortableCausalTopologyMemo();
                var state = memo.CompileMutableDagMeet(input, split, initial);
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int j = 0; j < updates; ++j)
                {
                    state.SetCounter(slots[j], replacements[j]);
                    for (int k = 0; k < probes; ++k)
                    {
                        int n = j * probes + k;
                        observed[n] = mode == 0 ? state.CounterCached(dimensions[n]) : mode == 1 ? state.Counter(dimensions[n]) : mode == 2 ? state.CounterWithoutMeetPruning(dimensions[n]) : mode == 3 ? state.CounterAdaptive(dimensions[n]) : mode == 4 ? state.CounterWithoutResiduePruning(dimensions[n]) : mode == 5 ? state.CounterDispatched(dimensions[n]) : mode == 6 ? state.CounterSelected(dimensions[n]) : state.CounterHybrid(dimensions[n]);
                    }
                }
                times[mode, sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / updates;
                alloc[mode, sample] = GC.GetAllocatedBytesForCurrentThread() - before;
                hits[mode, sample] = mode == 7 ? state.AdaptiveHits : mode == 6 ? state.StrategyChanges : mode == 5 ? state.DispatchEntries : mode == 3 ? state.AdaptiveHits : state.ProbeHits;
                Assert.Equal(expected, observed);
            }
        for (int mode = 0; mode < 8; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => alloc[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"coordinate-cache,rows={rows},distinct={distinct},overlap={overlap},mode={(mode == 0 ? "cached" : mode == 1 ? "dag" : mode == 2 ? "dag_unpruned" : mode == 3 ? "adaptive" : mode == 4 ? "dag_no_residues" : mode == 5 ? "residue_dispatch" : mode == 6 ? "selected" : "hybrid")},updates={updates},hits={hits[m,3]},ns_per_update={ns:F1},alloc={bytes},samples={samples}"));
        }
    }

    [Theory]
    [InlineData(256, false)]
    [InlineData(1024, false)]
    [InlineData(1024, true)]
    public void IncrementalResidueDispatchTradeoff(int rows, bool recurrent)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_COLLECTIVE_BENCH") != "1") return;
        const int updates = 256, probes = 8, samples = 7;
        int split = rows / 2;
        var rng = new Random(71088);
        var initial = Enumerable.Range(0, rows).Select(i =>
        {
            ulong first = (ulong)(i % split) * 3;
            return new PortableCausalTopologyMemo.Row(first, first + 512, 64);
        }).ToArray();
        var values = Enumerable.Range(0, rows).Select(i => (ulong)rng.Next(1000)).ToArray();
        var slots = Enumerable.Range(0, updates).Select(i => rng.Next(rows)).ToArray();
        var replacements = slots.Select(i =>
        {
            ulong first = (ulong)rng.Next(split * 3);
            return new PortableCausalTopologyMemo.Row(first, first + 512, 64);
        }).ToArray();
        var domain = Enumerable.Range(0, 16).Select(i => (ulong)rng.Next(split * 3 + 512)).ToArray();
        var dimensions = Enumerable.Range(0, updates * probes).Select(i => recurrent ? domain[i % domain.Length] : (ulong)rng.Next(split * 3 + 512)).ToArray();
        var expected = new ulong[dimensions.Length];
        var source = (PortableCausalTopologyMemo.Row[])initial.Clone();
        for (int n = 0; n < updates; ++n)
        {
            source[slots[n]] = replacements[n];
            for (int k = 0; k < probes; ++k)
            {
                ulong dim = dimensions[n * probes + k], left = 0, right = 0;
                for (int j = 0; j < rows; ++j)
                {
                    var row = source[j];
                    if (dim < row.First || dim > row.Last || (dim - row.First) % row.Step != 0) continue;
                    if (j < split) left = Math.Max(left, values[j]);
                    else right = Math.Max(right, values[j]);
                }
                expected[n * probes + k] = Math.Min(left, right);
            }
        }
        var times = new double[7, samples];
        var alloc = new long[7, samples];
        var retained = new long[7, samples];
        var certified = new long[7, samples];
        var observed = new ulong[dimensions.Length];
        for (int sample = 0; sample < samples; ++sample)
            for (int offset = 0; offset < 7; ++offset)
            {
                int mode = (sample + offset) % 7;
                var memo = new PortableCausalTopologyMemo();
                var state = memo.CompileMutableDagMeet(initial, split, values);
                if (mode is 1 or 2) _ = state.CounterDispatched(64);
                long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                for (int n = 0; n < updates; ++n)
                {
                    state.ReplaceRow(slots[n], replacements[n], retainDispatch: mode >= 2);
                    for (int k = 0; k < probes; ++k)
                    {
                        int index = n * probes + k;
                        observed[index] = mode == 0 ? state.Counter(dimensions[index]) : mode == 3 ? state.CounterSelected(dimensions[index]) : mode == 4 ? state.CounterHybrid(dimensions[index]) : mode == 5 ? state.CounterLocalHybrid(dimensions[index]) : mode == 6 ? state.CounterStableHybrid(dimensions[index]) : state.CounterDispatched(dimensions[index]);
                    }
                }
                times[mode, sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000000 / updates;
                alloc[mode, sample] = GC.GetAllocatedBytesForCurrentThread() - before;
                retained[mode, sample] = state.RetainedProbeHits;
                certified[mode, sample] = state.ResidueCertifiedHits;
                Assert.Equal(expected, observed);
            }
        for (int mode = 0; mode < 7; ++mode)
        {
            int m = mode;
            double ns = Enumerable.Range(0, samples).Select(i => times[m, i]).Order().ElementAt(3);
            long bytes = Enumerable.Range(0, samples).Select(i => alloc[m, i]).Order().ElementAt(3);
            output.WriteLine(FormattableString.Invariant(
                $"dispatch-update,rows={rows},recurrent={recurrent},mode={(mode == 0 ? "dag" : mode == 1 ? "rebuild" : mode == 2 ? "repair" : mode == 3 ? "selected" : mode == 4 ? "hybrid" : mode == 5 ? "local_hybrid" : "stable_hybrid")},updates={updates},retained={retained[m,3]},certified={certified[m,3]},ns_per_update={ns:F1},alloc={bytes},samples={samples}"));
        }
    }
}
