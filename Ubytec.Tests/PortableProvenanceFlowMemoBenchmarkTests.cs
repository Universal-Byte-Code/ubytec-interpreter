using System.Diagnostics;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortableProvenanceFlowMemoBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public void CompareWithinSameProcess()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PROVENANCE_BENCH") != "1") return;
        var functions = PortableDesignationProvenanceTests.FlowMemoChain(64);
        const int repetitions = 4;
        int[] limits = [0, PortableDesignationProvenance.MaxFlowMemoCells];
        void Check(IReadOnlyList<PortableLoanSummary> summaries)
        {
            Assert.Equal(functions.Length, summaries.Count);
            Assert.All(summaries, s =>
            {
                Assert.Equal(PortableLoanAccess.Read, Assert.Single(s.Access));
                Assert.Empty(s.ReturnArguments);
                Assert.Empty(s.DerivedReturns);
            });
        }
        foreach (int limit in limits)
            for (int i = 0; i < 3; i++)
                Check(PortableDesignationProvenance.InferModule(functions, flowMemoCells: limit));

        output.WriteLine($"runtime={Environment.Version},assembly={typeof(PortableDesignationProvenance).Assembly.Location},mvid={typeof(PortableDesignationProvenance).Module.ModuleVersionId}");
        output.WriteLine("flow_memo_cells,sample,functions,repetitions,elapsed_ns,thread_allocated_bytes");
        for (int sample = 0; sample < 7; sample++)
            for (int turn = 0; turn < limits.Length; turn++)
            {
                int limit = limits[(sample + turn) % limits.Length];
                IReadOnlyList<PortableLoanSummary>? last = null;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < repetitions; i++)
                    last = PortableDesignationProvenance.InferModule(functions, flowMemoCells: limit);
                long ticks = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Check(last!);
                output.WriteLine(FormattableString.Invariant(
                    $"flow_memo_{limit},{sample},{functions.Length},{repetitions},{ticks * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }
}
