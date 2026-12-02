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
}
