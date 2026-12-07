using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

/// <summary>Streaming synthetic physical-reference workload. No historical
/// events or blocks are materialized on disk. Measurements include reference
/// generation, and never impose machine-dependent timing thresholds.</summary>
public sealed class JournalRetirementFilterBenchmarkTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullPopulationSmoke(bool mapped) => Run(20_000, 40_000, 4096, mapped);

    [Fact]
    public void ExtendedFullPopulation()
    {
        string? configured = Environment.GetEnvironmentVariable("UBYTEC_BLOOM_BENCH_COUNT");
        if (configured is null) return;
        int count = int.Parse(configured, CultureInfo.InvariantCulture);
        int probes = int.Parse(Environment.GetEnvironmentVariable("UBYTEC_BLOOM_BENCH_PROBES") ?? "1000000", CultureInfo.InvariantCulture);
        int budget = int.Parse(Environment.GetEnvironmentVariable("UBYTEC_BLOOM_BENCH_BUDGET") ?? "1048576", CultureInfo.InvariantCulture);
        string mode = Environment.GetEnvironmentVariable("UBYTEC_BLOOM_BENCH_MODE") ?? "mapped";
        if (mode is not ("mapped" or "buffered")) throw new ArgumentException("Unknown benchmark mode.");
        Run(count, probes, budget, mode == "mapped");
    }

    private static JournalStorageReference At(long ordinal)
    {
        Span<byte> data = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(data, ordinal);
        return JournalStorageBlock.FromPublic(data).Reference;
    }

    private void Run(int count, int probes, int budget, bool mapped)
    {
        if (count < 1 || probes < 1) throw new ArgumentOutOfRangeException(nameof(count));
        string path = Path.Combine(Path.GetTempPath(), "ubytec-bloom-benchmark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var process = Process.GetCurrentProcess();
            using var filter = new JournalRetirementCandidateFilter(count, path,
                new(0.001, budget, mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered));
            output.WriteLine("runtime={0}; os={1}; architecture={2}", RuntimeInformation.FrameworkDescription,
                RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture);
            output.WriteLine("requested_mapped={0}; actual_mapped={1}; file_backed={2}; count={3}; probes={4}; budget={5}; filter_bytes={6}; hashes={7}",
                mapped, filter.IsMapped, filter.IsFileBacked, count, probes, budget, filter.BitCount / 8, filter.HashCount);
            Assert.True(filter.BitCount > 0);
            if (!mapped) Assert.False(filter.IsMapped);
            output.WriteLine("phase,records,seconds,thread_allocated_bytes,buffered_page_reads,buffered_page_writes,process_working_set_bytes,process_lifetime_peak_working_set_bytes");
            void Measure(string name, long records, Action action)
            {
                ulong reads = filter.PageReads, writes = filter.PageWrites;
                long allocated = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
                action();
                double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                long delta = GC.GetAllocatedBytesForCurrentThread() - allocated;
                process.Refresh();
                output.WriteLine(FormattableString.Invariant(
                    $"{name},{records},{seconds:F6},{delta},{filter.PageReads - reads},{filter.PageWrites - writes},{process.WorkingSet64},{process.PeakWorkingSet64}"));
            }

            Measure("build_and_seal", count, () =>
            {
                filter.AddAll(Enumerable.Range(0, count).Select(i => At(i)), path);
                filter.Seal();
            });

            // Verify every inserted reference, not a sample. Page-sorted
            // bounded batches mirror the live inventory's lookup order.
            const int batchSize = 4096;
            var keys = new ulong[batchSize];
            var references = new JournalStorageReference[batchSize];
            long Scan(long first, long length, bool sorted)
            {
                long matches = 0;
                for (long offset = 0; offset < length;)
                {
                    int n = (int)Math.Min(batchSize, length - offset);
                    for (int i = 0; i < n; ++i)
                    {
                        references[i] = At(first + offset + i);
                        if (sorted) keys[i] = filter.GetPageOrdinal(references[i]);
                    }
                    if (sorted) Array.Sort(keys, references, 0, n);
                    for (int i = 0; i < n; ++i)
                        if (filter.MayContain(references[i])) ++matches;
                    Array.Clear(references, 0, n);
                    offset += n;
                }
                return matches;
            }

            long found = 0, direct = 0, sorted = 0;
            Measure("all_inserted_batched", count, () => found = Scan(0, count, true));
            Assert.Equal((long)count, found);
            Measure("absent_direct", probes, () => direct = Scan(count, probes, false));
            Measure("absent_batched", probes, () => sorted = Scan(count, probes, true));
            Assert.Equal(direct, sorted);
            output.WriteLine(FormattableString.Invariant(
                $"false_negatives={count - found}; false_positives={direct}; observed_rate={(double)direct / probes:F8}; estimated_rate={filter.EstimatedFalsePositiveRate(count):F8}; partition_passes={filter.PartitionPasses}; partition_records={filter.PartitionRecords}"));
            // Statistical regression guard for this deterministic SHA-256
            // population, not an adversarial or universal rate guarantee.
            Assert.InRange(direct, 0L, (long)Math.Ceiling(probes * 0.003));
        }
        finally { Directory.Delete(path, recursive: true); }
    }
}
