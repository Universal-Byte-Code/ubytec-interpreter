using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

/// <summary>Reproducible, synthetic reference-codec workload. No host
/// timing affects the trace. Storage sizes are actual encoded bytes except
/// explicitly labeled scalar/dense/edge baselines. Times and allocation
/// counters are diagnostic measurements, never correctness thresholds.</summary>
public sealed class PortableVectorClockBenchmarkTests(ITestOutputHelper output)
{
    private static readonly Guid Session = new("43de187d-dafb-452d-8fe1-919728ec7a61");

    [Theory]
    [InlineData(32, "local")]
    [InlineData(32, "ring")]
    [InlineData(32, "fan")]
    [InlineData(32, "churn")]
    [InlineData(128, "local")]
    [InlineData(128, "ring")]
    [InlineData(128, "fan")]
    [InlineData(128, "churn")]
    public void ReferenceCodecSmoke(int contexts, string pattern) =>
        Run(contexts, 512, 64, pattern);

    // Explicit opt-in; no expensive default CI benchmark. Resource use
    // depends on the evolving number of live causal dimensions.
    [Fact]
    public void ExtendedReferenceCodecBenchmark()
    {
        string? configured = Environment.GetEnvironmentVariable("UBYTEC_VECTOR_BENCH_EVENTS");
        if (configured is null) return;
        int events = int.Parse(configured, CultureInfo.InvariantCulture);
        int contexts = int.Parse(Environment.GetEnvironmentVariable("UBYTEC_VECTOR_BENCH_CONTEXTS") ?? "128",
            CultureInfo.InvariantCulture);
        int segment = int.Parse(Environment.GetEnvironmentVariable("UBYTEC_VECTOR_BENCH_SEGMENT") ?? "256",
            CultureInfo.InvariantCulture);
        string pattern = Environment.GetEnvironmentVariable("UBYTEC_VECTOR_BENCH_PATTERN") ?? "ring";
        Run(contexts, events, segment, pattern);
    }

    private static int VarBytes(ulong value)
    {
        int count = 1;
        while ((value >>= 7) != 0) count++;
        return count;
    }

    private void Run(int contexts, int events, int segmentRecords, string pattern)
    {
        if (contexts < 2 || events < 1 || segmentRecords < 1 ||
            pattern is not ("local" or "ring" or "fan" or "churn"))
            throw new ArgumentException("Invalid benchmark configuration.");
        var live = new PortableVectorClock?[contexts];
        var lastOrdinal = new ulong[contexts];
        var chunk = new List<PortableVectorClock>(Math.Min(events, segmentRecords));
        PortableVectorClock? previous = null;
        long sparseBytes = 0, adaptiveBytes = 0, segmentBytes = 0, deltaBytes = 0, dagBytes = 0;
        long denseBytes = 0, lamportBytes = checked((long)events * 8);
        long sparseTicks = 0, adaptiveTicks = 0, segmentTicks = 0, decodeTicks = 0, deltaTicks = 0;
        long sparseAllocated = 0, adaptiveAllocated = 0, segmentAllocated = 0, decodeAllocated = 0, deltaAllocated = 0;
        long clockTicks = 0, clockAllocated = 0;
        ulong first = 1;
        int peakComponents = 0, segments = 0;
        int[] modes = new int[3];

        void Flush()
        {
            if (chunk.Count == 0) return;
            long allocated = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
            byte[] bytes = PortableVectorClock.Segment.Encode(Session, first, chunk);
            segmentTicks += Stopwatch.GetTimestamp() - started;
            segmentAllocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
            segmentBytes += bytes.Length;
            byte[] pin = SHA256.HashData(bytes); // external pin cost reported separately
            int seen = 0;
            allocated = GC.GetAllocatedBytesForCurrentThread(); started = Stopwatch.GetTimestamp();
            PortableVectorClock.Segment.Read(bytes, Session, first, (ulong)chunk.Count, pin, (ordinal, decoded) =>
            {
                if (ordinal != first + (ulong)seen ||
                    chunk[seen++].Compare(decoded) != CausalRelation.Equal)
                    throw new InvalidDataException("Benchmark round-trip mismatch.");
            });
            decodeTicks += Stopwatch.GetTimestamp() - started;
            decodeAllocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.Equal(chunk.Count, seen);
            first += (ulong)chunk.Count;
            chunk.Clear();
            segments++;
        }

        for (int n = 0; n < events; n++)
        {
            int slot = n % contexts;
            ulong ordinal = (ulong)n + 1;
            ulong dimension = pattern == "churn" ? (ulong)n + (ulong)contexts : (ulong)slot;
            // Each synthetic event has explicit local and communication
            // predecessors. Churn transfers knowledge to a fresh identity,
            // not a recycled dimension. Fan-in happens at the hub once
            // per sweep; other participants observe that hub publication.
            var parents = new List<int>();
            if (live[slot] is not null) parents.Add(slot);
            void Add(int source)
            {
                if (live[source] is not null && !parents.Contains(source)) parents.Add(source);
            }
            if (pattern is "ring" or "churn") Add((slot + contexts - 1) % contexts);
            if (pattern == "fan")
            {
                if (slot == 0)
                    for (int source = 1; source < contexts; source++) Add(source);
                else Add(0);
            }
            // Simple explicit DAG-only baseline: predecessor count and
            // backward global ordinal distances (no identity, payload,
            // range index, authentication or query traversal cost).
            dagBytes += VarBytes((ulong)parents.Count);
            foreach (int parent in parents) dagBytes += VarBytes(ordinal - lastOrdinal[parent]);
            long allocated = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
            ulong sequence = pattern == "churn" ? 1 : (live[slot]?.Counter(dimension) ?? 0) + 1;
            var clock = PortableVectorClock.Commit(new(new(Session, dimension), sequence),
                parents.Select(parent => live[parent]!));
            clockTicks += Stopwatch.GetTimestamp() - started;
            clockAllocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
            live[slot] = clock;
            lastOrdinal[slot] = ordinal;
            peakComponents = Math.Max(peakComponents, clock.Components.Length);
            // Dense baseline assumes an ideal identity dictionary with
            // one uint64 lane per admitted context (dictionary bytes excluded).
            denseBytes += checked(8L * (pattern == "churn" ? (long)contexts + n + 1 : contexts));

            allocated = GC.GetAllocatedBytesForCurrentThread(); started = Stopwatch.GetTimestamp();
            byte[] sparse = clock.Encode();
            sparseTicks += Stopwatch.GetTimestamp() - started;
            sparseAllocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
            sparseBytes += sparse.Length;

            allocated = GC.GetAllocatedBytesForCurrentThread(); started = Stopwatch.GetTimestamp();
            byte[] adaptive = clock.EncodeAdaptive();
            adaptiveTicks += Stopwatch.GetTimestamp() - started;
            adaptiveAllocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
            adaptiveBytes += adaptive.Length;
            modes[adaptive[20]]++;
            if (adaptive.Length > sparse.Length + 1)
                throw new InvalidDataException("Adaptive selection exceeded sparse candidate.");

            if (previous is null) deltaBytes += adaptive.Length;
            else
            {
                allocated = GC.GetAllocatedBytesForCurrentThread(); started = Stopwatch.GetTimestamp();
                var mode = previous.Compare(clock) is CausalRelation.Before or CausalRelation.Equal
                    ? CausalDeltaMode.Monotonic : CausalDeltaMode.Signed;
                byte[] delta = clock.EncodeDelta(previous, ordinal - 1, ordinal, mode);
                deltaTicks += Stopwatch.GetTimestamp() - started;
                deltaAllocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
                deltaBytes += delta.Length;
            }
            previous = clock;
            chunk.Add(clock);
            if (chunk.Count == segmentRecords) Flush();
        }
        Flush();
        Assert.Equal((ulong)events + 1, first);
        Assert.Equal(events, modes.Sum());

        output.WriteLine("runtime={0}; os={1}; arch={2}; stopwatch_hz={3}",
            RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture, Stopwatch.Frequency);
        output.WriteLine("pattern,contexts,events,segment_records,segments,peak_vector_lanes,sparse_count,bitmap_count,packed_count");
        output.WriteLine(FormattableString.Invariant(
            $"{pattern},{contexts},{events},{segmentRecords},{segments},{peakComponents},{modes[0]},{modes[1]},{modes[2]}"));
        output.WriteLine("codec,total_bytes,bytes_per_event,encode_or_operation_ticks,allocated_bytes");
        void Report(string name, long bytes, long ticks, long allocations) =>
            output.WriteLine(FormattableString.Invariant($"{name},{bytes},{(double)bytes / events:F4},{ticks},{allocations}"));
        Report("dense_u64_estimate", denseBytes, 0, 0);
        Report("lamport_u64_estimate", lamportBytes, 0, 0);
        Report("dag_edge_varint_estimate", dagBytes, 0, 0);
        Report("UVC0", sparseBytes, sparseTicks, sparseAllocated);
        Report("UVC1", adaptiveBytes, adaptiveTicks, adaptiveAllocated);
        Report("UVD0_with_initial_UVC1", deltaBytes, deltaTicks, deltaAllocated);
        Report("UVS0", segmentBytes, segmentTicks, segmentAllocated);
        Report("UVS0_plus_external_digest", segmentBytes + 32L * segments, segmentTicks, segmentAllocated);
        Report("UVS0_verified_decode", segmentBytes, decodeTicks, decodeAllocated);
        Report("vector_commit", 0, clockTicks, clockAllocated);
    }
}
