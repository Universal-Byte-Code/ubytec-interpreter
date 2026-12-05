using System.Diagnostics;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySymbolicBenchmarkTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("local")]
    [InlineData("churn")]
    [InlineData("fan")]
    [InlineData("ring")]
    public void IsolatedSymbolicOperations(string pattern)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_SYMBOLIC_BENCH") != "1") return;
        const int events = 16384, samples = 7;
        var session = Guid.NewGuid();

        (PortableCausalBoundary Result, int Fallbacks) Radix()
        {
            var state = PortableCausalBoundary.Empty(session);
            var prior = state;
            for (int i = 0; i < events; ++i)
            {
                var next = pattern == "fan" ? state.Join(prior) : state;
                prior = state;
                state = next.Tick(Lane(i));
            }
            return (state, 0);
        }

        (PortableCausalBoundary Result, int Fallbacks) Symbolic()
        {
            var state = PortableSymbolicCausalBoundary.Empty(session);
            var prior = state;
            PortableCausalBoundary? radix = null;
            int fallback = 0;
            for (int i = 0; i < events; ++i)
            {
                if (radix is not null) { radix = radix.Tick(Lane(i)); continue; }
                var joined = pattern == "fan" ? state.TryJoin(prior) : state;
                var next = joined?.TryTick(Lane(i));
                if (next is null)
                {
                    ++fallback;
                    radix = (pattern == "fan" ? state.ToRadix().Join(prior.ToRadix()) :
                        state.ToRadix()).Tick(Lane(i));
                }
                else { prior = state; state = next; }
            }
            return (radix ?? state.ToRadix(), fallback);
        }

        ulong Lane(int i) => pattern switch
        {
            "local" => 1,
            "churn" => (ulong)i + 1,
            "fan" => (ulong)(i / 2 + 1),
            _ => (ulong)(i % 32 + 1)
        };

        // Warm both implementations and alternate measurement order.
        var oracle = Radix().Result;
        Assert.Equal(CausalRelation.Equal, oracle.Compare(Symbolic().Result));
        var radixTimes = new double[samples];
        var symbolicTimes = new double[samples];
        var radixAlloc = new long[samples];
        var symbolicAlloc = new long[samples];
        int fallbacks = 0;
        void Measure(bool symbolic, int sample)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var result = symbolic ? Symbolic() : Radix();
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(CausalRelation.Equal, oracle.Compare(result.Result));
            if (symbolic)
            {
                symbolicTimes[sample] = elapsed;
                symbolicAlloc[sample] = allocated;
                fallbacks = result.Fallbacks;
            }
            else { radixTimes[sample] = elapsed; radixAlloc[sample] = allocated; }
        }
        for (int i = 0; i < samples; ++i)
        {
            Measure((i & 1) != 0, i);
            Measure((i & 1) == 0, i);
        }
        Array.Sort(radixTimes); Array.Sort(symbolicTimes);
        Array.Sort(radixAlloc); Array.Sort(symbolicAlloc);
        output.WriteLine(FormattableString.Invariant(
            $"symbolic-isolated,pattern={pattern},events={events},samples={samples},radix_ms={radixTimes[3]:F3},symbolic_ms={symbolicTimes[3]:F3},radix_alloc={radixAlloc[3]},symbolic_alloc={symbolicAlloc[3]},fallbacks={fallbacks}"));
    }
}
