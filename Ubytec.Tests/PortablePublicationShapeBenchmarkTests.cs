using System.Diagnostics;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortablePublicationShapeBenchmarkTests(ITestOutputHelper output)
{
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
}
