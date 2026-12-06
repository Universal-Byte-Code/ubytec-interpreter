using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortableSelfHostedCausalHistoryBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public void FiveNativeHistoryProfiles()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_NATIVE_HISTORY_BENCH") != "1")
            return;
        PortableSelfHostedTemporalTests.MeasureNativeHistoryProfiles(output.WriteLine);
        PortableSelfHostedTemporalTests.MeasureNativeAffineScheduler(output.WriteLine);
        PortableSelfHostedTemporalTests.MeasureNativeVirtualPairScheduler(output.WriteLine);
    }
}

public sealed partial class PortableSelfHostedTemporalTests
{
    // Same resident native image, authenticated resolved row ABI, arena extent,
    // input trace and probe order. Timings include the common resident-call ABI,
    // but exclude compilation, setup, oracle construction and output.
    internal static void MeasureNativeHistoryProfiles(Action<string> output)
    {
        const int dimensions = 8, probes = 1024, samples = 3, period = 3;
        string[] patterns = ["local", "ring", "unequal", "irregular", "ring-join"];
        string[] modes = ["eager", "compact", "affine", "periodic", "adaptive"];
        var runtime = NativeRuntime.Value;
        int Entry(string name) => runtime.AuthorityEntries["TemporalTyped" + name];
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Read(nint p, int cell) => unchecked((ulong)Marshal.ReadInt64(p, cell * 8));
        double Elapsed(long start, int count) => Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
        output("native-history,pattern,events,mode,sample,admit_ns,event_with_remote,query_ns,meet_ns,arena_used_cells,directory_used_cells,live_bytes_per_event,owner_reserved_bytes,arena_reserved_bytes,scratch_reserved_bytes");
        foreach (int events in new[] { 1024, 4096 })
        foreach (string pattern in patterns)
        {
            var random = new Random(7301 + events);
            var expected = new ulong[events + 1, dimensions + 1];
            var heads = new int[dimensions + 1];
            var ticks = new int[dimensions + 1];
            var rowData = new long[events * 39];
            int remoteCount = 0;
            for (int i = 1; i <= events; i++)
            {
                int context = pattern switch
                {
                    "local" => 1,
                    "ring" or "ring-join" => (i - 1) % 3 + 1,
                    "unequal" => (i - 1) % 3 == 2 ? 2 : 1,
                    _ => random.Next(1, dimensions + 1)
                };
                int prior = heads[context], remote = pattern == "ring-join" ? i - 1 : 0;
                if (remote != 0) remoteCount++;
                int offset = (i - 1) * 39;
                rowData[offset + 1] = context;
                rowData[offset + 2] = ++ticks[context];
                rowData[offset + 3] = i;
                rowData[offset + 4] = i;
                rowData[offset + 12] = remote;
                rowData[offset + 13] = prior;
                for (int d = 1; d <= dimensions; d++)
                    expected[i, d] = Math.Max(expected[prior, d], expected[remote, d]);
                expected[i, context] = (ulong)ticks[context];
                heads[context] = i;
            }
            var queries = new (int Left, int Right, int Dimension)[probes];
            ulong queryExpected = 0, meetExpected = 0;
            for (int q = 0; q < probes; q++)
            {
                int a = random.Next(1, events + 1), b = random.Next(1, events + 1), d = random.Next(1, dimensions + 1);
                queries[q] = (a, b, d);
                queryExpected += expected[a, d];
                meetExpected += Math.Min(expected[a, d], expected[b, d]);
            }

            // Warm up each mode once, then rotate order on the same runner.
            for (int sample = -1; sample < samples; sample++)
            for (int position = 0; position < modes.Length; position++)
            {
                string mode = modes[(position + sample + 1) % modes.Length];
                bool eager = mode == "eager";
                // The join identity table uses one slot per divergent left leaf,
                // plus traversal and projection scratch. Each admitted event
                // contributes at most one new leaf in these traces.
                // Keep the original local budget; provision remote workloads
                // for a load factor below 1/2, equally for all five modes.
                int scratchCells = remoteCount == 0 ? 512 : checked(2 * events + 80);
                int arenaCells = checked(events * 1024 + 2);
                int ownerCells = mode switch
                {
                    "eager" => 866 + events,
                    "compact" => 866 + 3 * events,
                    "affine" => 867 + 4 * events,
                    "periodic" => 868 + 4 * period * events,
                    _ => 867 + 5 * events
                };
                nint arena = 0, owner = 0, rows = 0, scratch = 0;
                try
                {
                    arena = Marshal.AllocHGlobal(arenaCells * 8);
                    owner = Marshal.AllocHGlobal(ownerCells * 8);
                    rows = Marshal.AllocHGlobal(rowData.Length * 8);
                    scratch = Marshal.AllocHGlobal(scratchCells * 8);
                    Marshal.Copy(rowData, 0, rows, rowData.Length);
                    string prefix = eager ? "MediumCausal" : "MediumCausalCompact";
                    string initName = mode switch
                    {
                        "eager" => "MediumCausalOwnerInit",
                        "compact" => "MediumCausalCompactInit",
                        "affine" => "MediumCausalCompactIntervalInit",
                        "periodic" => "MediumCausalCompactPeriodicInit",
                        _ => "MediumCausalCompactAdaptiveInit"
                    };
                    ulong[] init = [Addr(owner), (ulong)ownerCells, Addr(arena), (ulong)arenaCells, (ulong)events, 3];
                    if (mode == "periodic") init = [.. init, (ulong)period];
                    Assert.Equal(1UL, runtime.Image.Invoke(Entry(initName), init.AsSpan()));

                    int projectEntry = Entry(prefix + "Project"), counterEntry = Entry(prefix + "Counter"), meetEntry = Entry(prefix + "Meet");
                    ulong[] project = [Addr(owner), (ulong)ownerCells, Addr(arena), (ulong)arenaCells, 0, 39, Addr(scratch), (ulong)scratchCells];
                    ulong[] counter = [Addr(owner), (ulong)ownerCells, Addr(arena), (ulong)arenaCells, 0, 0, Addr(scratch), (ulong)scratchCells];
                    ulong[] meet = [Addr(owner), (ulong)ownerCells, Addr(arena), (ulong)arenaCells, 0, 0, 0, Addr(scratch), (ulong)scratchCells];
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < events; i++)
                    {
                        project[4] = Addr(rows + i * 39 * 8);
                        if (runtime.Image.Invoke(projectEntry, project.AsSpan()) == 0)
                            throw new InvalidOperationException(
                                $"Native admission rejected {pattern}/{mode} at ordinal {i + 1}; published={Read(owner, 2)}, arena={Read(arena, 1)}/{arenaCells}, scratch={scratchCells}.");
                    }
                    double admitNs = Elapsed(start, events);
                    Assert.Equal((ulong)events, Read(owner, 2));
                    ulong arenaUsed = runtime.Image.Invoke(Entry("CausalHierarchyUsed"), new ulong[] { Addr(arena), (ulong)arenaCells }.AsSpan());
                    Assert.InRange(arenaUsed, 2UL, (ulong)arenaCells);
                    ulong directoryUsed = mode switch
                    {
                        "eager" => 866UL + (ulong)events,
                        "compact" => 866UL + 3UL * (ulong)events,
                        "affine" => 867UL + 4UL * Read(owner, 866),
                        "periodic" => 868UL + 4UL * period * Read(owner, 866),
                        _ => 867UL + 5UL * Read(owner, 866)
                    };
                    Assert.InRange(directoryUsed, 866UL, (ulong)ownerCells);

                    ulong queryChecksum = 0, meetChecksum = 0;
                    start = Stopwatch.GetTimestamp();
                    foreach (var q in queries)
                    {
                        counter[4] = (ulong)q.Left; counter[5] = (ulong)q.Dimension;
                        queryChecksum += runtime.Image.Invoke(counterEntry, counter.AsSpan());
                    }
                    double queryNs = Elapsed(start, probes);
                    start = Stopwatch.GetTimestamp();
                    foreach (var q in queries)
                    {
                        meet[4] = (ulong)q.Left; meet[5] = (ulong)q.Right; meet[6] = (ulong)q.Dimension;
                        meetChecksum += runtime.Image.Invoke(meetEntry, meet.AsSpan());
                    }
                    double meetNs = Elapsed(start, probes);
                    Assert.Equal(queryExpected, queryChecksum);
                    Assert.Equal(meetExpected, meetChecksum);

                    // Exhaustive per-ordinal oracle and pointwise meet oracle outside timing.
                    // A checksum by itself would not establish historical parity.
                    if (sample == 0)
                    {
                        for (int i = 1; i <= events; i++)
                        for (int d = 1; d <= dimensions; d++)
                        {
                            counter[4] = (ulong)i; counter[5] = (ulong)d;
                            Assert.Equal(expected[i, d], runtime.Image.Invoke(counterEntry, counter.AsSpan()));
                        }
                        foreach (var q in queries)
                        {
                            meet[4] = (ulong)q.Left; meet[5] = (ulong)q.Right; meet[6] = (ulong)q.Dimension;
                            Assert.Equal(Math.Min(expected[q.Left, q.Dimension], expected[q.Right, q.Dimension]), runtime.Image.Invoke(meetEntry, meet.AsSpan()));
                        }
                    }
                    if (sample >= 0)
                        output(FormattableString.Invariant($"native-history,{pattern},{events},{mode},{sample},{admitNs:F1},{remoteCount},{queryNs:F1},{meetNs:F1},{arenaUsed},{directoryUsed},{8.0 * (arenaUsed + directoryUsed) / events:F3},{8L * ownerCells},{8L * arenaCells},{8L * scratchCells}"));

                    // Repeat the exact admission trace with one managed/native
                    // crossing per batch, retaining all per-row validity checks.
                    // This is a measurement of boundary overhead, not a TJIT
                    // regional fast path or a journal acknowledgement.
                    Assert.Equal(1UL, runtime.Image.Invoke(Entry(initName), init.AsSpan()));
                    ulong[] batch = [Addr(owner), (ulong)ownerCells, Addr(arena), (ulong)arenaCells,
                        Addr(rows), (ulong)rowData.Length, (ulong)events, Addr(scratch), (ulong)scratchCells, eager ? 1UL : 0UL];
                    int batchEntry = Entry("MediumCausalProjectBatch");
                    start = Stopwatch.GetTimestamp();
                    ulong admitted = runtime.Image.Invoke(batchEntry, batch.AsSpan());
                    double batchNs = Elapsed(start, events);
                    Assert.Equal((ulong)events, admitted);
                    Assert.Equal((ulong)events, Read(owner, 2));
                    Assert.Equal(arenaUsed, Read(arena, 1));
                    if (mode is "affine" or "periodic" or "adaptive")
                    {
                        ulong rowWidth = mode == "affine" ? 4UL : mode == "periodic" ? 4UL * period : 5UL;
                        ulong header = mode == "periodic" ? 868UL : 867UL;
                        Assert.Equal(directoryUsed, header + rowWidth * Read(owner, 866));
                    }
                    // Verify the batched path independently against the oracle.
                    ulong batchChecksum = 0;
                    foreach (var q in queries)
                    {
                        counter[4] = (ulong)q.Left; counter[5] = (ulong)q.Dimension;
                        batchChecksum += runtime.Image.Invoke(counterEntry, counter.AsSpan());
                    }
                    Assert.Equal(queryExpected, batchChecksum);
                    if (sample == 0)
                    {
                        for (int i = 1; i <= events; i++)
                        for (int d = 1; d <= dimensions; d++)
                        {
                            counter[4] = (ulong)i; counter[5] = (ulong)d;
                            Assert.Equal(expected[i, d], runtime.Image.Invoke(counterEntry, counter.AsSpan()));
                        }
                        // A repeated ordinal is invalid. No new prefix may
                        // be published and no arena allocation may survive.
                        ulong usedBefore = Read(arena, 1);
                        Assert.Equal(0UL, runtime.Image.Invoke(batchEntry, batch.AsSpan()));
                        Assert.Equal((ulong)events, Read(owner, 2));
                        Assert.Equal(usedBefore, Read(arena, 1));
                    }
                    if (sample >= 0)
                        output(FormattableString.Invariant($"native-history-batch,{pattern},{events},{mode},{sample},{batchNs:F1},{admitNs / batchNs:F3}"));

                    // The regional path is an exact compression of
                    // resolved rows, not a synthetic guest-execution rate.
                    // Measure against the same-image scalar batch above.
                    if (mode is "affine" or "periodic" or "adaptive")
                    {
                        Assert.Equal(1UL, runtime.Image.Invoke(Entry(initName), init.AsSpan()));
                        int regionalEntry = Entry("MediumCausalProjectRegional");
                        start = Stopwatch.GetTimestamp();
                        ulong regional = runtime.Image.Invoke(regionalEntry, batch.AsSpan());
                        double regionalNs = Elapsed(start, events);
                        Assert.Equal((ulong)events, regional);
                        Assert.Equal((ulong)events, Read(owner, 2));
                        Assert.Equal(arenaUsed, Read(arena, 1));
                        ulong regionalWidth = mode == "affine" ? 4UL : mode == "periodic" ? 4UL * period : 5UL;
                        ulong regionalHeader = mode == "periodic" ? 868UL : 867UL;
                        Assert.Equal(directoryUsed, regionalHeader + regionalWidth * Read(owner, 866));
                        ulong sum = 0;
                        foreach (var q in queries)
                        {
                            counter[4] = (ulong)q.Left; counter[5] = (ulong)q.Dimension;
                            sum += runtime.Image.Invoke(counterEntry, counter.AsSpan());
                        }
                        Assert.Equal(queryExpected, sum);
                        if (sample == 0)
                        {
                            for (int i = 1; i <= events; i++)
                            for (int d = 1; d <= dimensions; d++)
                            {
                                counter[4] = (ulong)i; counter[5] = (ulong)d;
                                Assert.Equal(expected[i, d], runtime.Image.Invoke(counterEntry, counter.AsSpan()));
                            }
                            foreach (var q in queries)
                            {
                                meet[4] = (ulong)q.Left; meet[5] = (ulong)q.Right; meet[6] = (ulong)q.Dimension;
                                Assert.Equal(Math.Min(expected[q.Left, q.Dimension], expected[q.Right, q.Dimension]),
                                    runtime.Image.Invoke(meetEntry, meet.AsSpan()));
                            }
                        }
                        if (sample >= 0)
                            output(FormattableString.Invariant($"native-history-regional,{pattern},{events},{mode},{sample},{regionalNs:F1},{batchNs / regionalNs:F3}"));
                    }

                    // Measure only publication of an already certified
                    // local extent. Excludes certification, execution and
                    // journal work; not a runtime throughput claim.
                    if (mode == "affine" && pattern == "local")
                    {
                        Assert.Equal(1UL, runtime.Image.Invoke(Entry(initName), init.AsSpan()));
                        project[4] = Addr(rows);
                        Assert.NotEqual(0UL, runtime.Image.Invoke(projectEntry, project.AsSpan()));
                        int publishEntry = Entry("MediumCausalAffinePublishExtent");
                        ulong[] extentArgs = [Addr(owner), (ulong)ownerCells, Addr(arena), (ulong)arenaCells,
                            1, 0, 1, 1, (ulong)(events - 1)];
                        start = Stopwatch.GetTimestamp();
                        ulong published = runtime.Image.Invoke(publishEntry, extentArgs.AsSpan());
                        double publishNs = Elapsed(start, 1);
                        Assert.Equal((ulong)(events - 1), published);
                        Assert.Equal((ulong)events, Read(owner, 2));
                        Assert.Equal(1UL, Read(owner, 866));
                        Assert.Equal(2UL, Read(arena, 1));
                        for (int i = 1; i <= events; i++)
                        {
                            counter[4] = (ulong)i; counter[5] = 1;
                            Assert.Equal((ulong)i, runtime.Image.Invoke(counterEntry, counter.AsSpan()));
                        }
                        if (sample >= 0)
                            output(FormattableString.Invariant($"native-history-certified-publication,{events},{sample},{publishNs:F1},{publishNs / (events - 1):F6}"));
                    }

                    // The coordinator-proved periodic extent benchmark
                    // measures publication only, not instruction execution.
                    if ((mode == "periodic" && pattern == "ring") ||
                        (mode == "adaptive" && pattern is "ring" or "unequal"))
                    {
                        const int seed = 12;
                        Assert.Equal(1UL, runtime.Image.Invoke(Entry(initName), init.AsSpan()));
                        ulong[] initial = (ulong[])batch.Clone();
                        initial[5] = seed * 39; initial[6] = seed;
                        Assert.Equal((ulong)seed, runtime.Image.Invoke(batchEntry, initial.AsSpan()));
                        ulong descriptors = Read(owner, 866);
                        int tail = mode == "adaptive" ? 867 + (int)(descriptors - 1) * 5 :
                            868 + (int)(descriptors - 1) * period * 4;
                        ulong first = Read(owner, tail + 3);
                        if (mode == "adaptive")
                        {
                            ulong meta = Read(owner, tail + 4);
                            Assert.Equal((ulong)period, meta & 31);
                            first -= (meta / 32) & 15;
                        }
                        ulong[] extentArgs = [Addr(owner), (ulong)ownerCells, Addr(arena), (ulong)arenaCells,
                            seed, first, period, (ulong)(events - seed)];
                        int publishEntry = Entry("MediumCausalPeriodicPublishExtent");
                        start = Stopwatch.GetTimestamp();
                        ulong published = runtime.Image.Invoke(publishEntry, extentArgs.AsSpan());
                        double publishNs = Elapsed(start, 1);
                        Assert.Equal((ulong)(events - seed), published);
                        Assert.Equal((ulong)events, Read(owner, 2));
                        Assert.Equal(descriptors, Read(owner, 866));
                        Assert.Equal(2UL, Read(arena, 1));
                        for (int i = 1; i <= events; i++)
                        for (int d = 1; d <= dimensions; d++)
                        {
                            counter[4] = (ulong)i; counter[5] = (ulong)d;
                            Assert.Equal(expected[i, d], runtime.Image.Invoke(counterEntry, counter.AsSpan()));
                        }
                        if (sample >= 0)
                            output(FormattableString.Invariant($"native-history-periodic-publication,{pattern},{events},{mode},{sample},{publishNs:F1},{publishNs / (events - seed):F6}"));
                    }

                    // Isolated adaptive detector: the private action only stages scratch.
                    // Compare a two-cycle hit and a cold miss on the identical five-row
                    // independent ring prefix, not a repeatedly mutated published state.
                    if (mode == "adaptive" && pattern == "ring")
                    {
                        Assert.Equal(1UL, runtime.Image.Invoke(Entry(initName), init.AsSpan()));
                        for (int i = 0; i < 5; i++)
                        {
                            project[4] = Addr(rows + i * 39 * 8);
                            Assert.NotEqual(0UL, runtime.Image.Invoke(projectEntry, project.AsSpan()));
                        }
                        int actionEntry = Entry("MediumCausalCompactAdaptiveAction");
                        foreach (bool hit in new[] { true, false })
                        {
                            ulong[] action = [Addr(owner), 0, hit ? 3UL : 6UL, hit ? 2UL : 1UL, 0, 6, Addr(scratch)];
                            ulong predicted = hit ? 4UL : 0UL;
                            Assert.Equal(predicted, runtime.Image.Invoke(actionEntry, action.AsSpan()));
                            ulong sum = 0;
                            start = Stopwatch.GetTimestamp();
                            for (int i = 0; i < probes; i++) sum += runtime.Image.Invoke(actionEntry, action.AsSpan());
                            double detectNs = Elapsed(start, probes);
                            Assert.Equal(predicted * probes, sum);
                            Assert.Equal(5UL, Read(owner, 2));
                            if (sample >= 0)
                                output(FormattableString.Invariant($"native-history-detector,{events},{sample},{(hit ? "hit" : "miss")},{detectNs:F1}"));
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(rows);
                    Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(arena);
                }
            }
        }
    }
    [Fact]
    public void NativeCausalCatchUpRetainsOnlyAcceptedPrefixAndNeverAcknowledges()
    {
        const int events = 3, extent = 4096, scratchCells = 512;
        var runtime = NativeRuntime.Value;
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
        ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        nint arena = 0, owner = 0, window = 0, scratch = 0, control = 0;
        try
        {
            arena = Marshal.AllocHGlobal(extent * 8);
            owner = Marshal.AllocHGlobal(1024 * 8);
            window = Marshal.AllocHGlobal(events * 39 * 8);
            scratch = Marshal.AllocHGlobal(scratchCells * 8);
            control = Marshal.AllocHGlobal(20 * 8);
            foreach (string init in new[] { "MediumCausalOwnerInit", "MediumCausalCompactInit",
                "MediumCausalCompactIntervalInit", "MediumCausalCompactPeriodicInit", "MediumCausalCompactAdaptiveInit" })
            {
                bool eager = init == "MediumCausalOwnerInit";
                ulong[] args = [Addr(owner), 1024, Addr(arena), extent, 8, 3];
                if (init == "MediumCausalCompactPeriodicInit") args = [.. args, 2UL];
                Assert.Equal(1UL, Invoke(init, args));
                ulong CatchUp() => Invoke("MediumPagedCausalCatchUp", Addr(control), 20,
                    Addr(owner), 1024, Addr(arena), extent, Addr(scratch), scratchCells, eager ? 1UL : 0UL);
                ulong Counter(ulong ordinal, ulong context) => Invoke(eager ? "MediumCausalCounter" :
                    "MediumCausalCompactCounter", Addr(owner), 1024, Addr(arena), extent,
                    ordinal, context, Addr(scratch), scratchCells);
                for (int i = 0; i < 20; i++) Put(control, i, 0);
                Put(control, 0, 4); Put(control, 1, events);
                Put(control, 16, 1); Put(control, 17, Addr(window)); Put(control, 18, events);
                for (int i = 0; i < events * 39; i++) Put(window, i, 0);
                void Row(int index, ulong context, ulong sequence, ulong prior, ulong remote)
                {
                    int i = index * 39;
                    Put(window, i + 1, context); Put(window, i + 2, sequence);
                    Put(window, i + 3, (ulong)index + 1); Put(window, i + 4, (ulong)index + 1);
                    Put(window, i + 12, remote); Put(window, i + 13, prior);
                }
                Row(0, 1, 1, 0, 0);
                Row(1, 2, 1, 0, 1);
                Row(2, 1, 2, 1, 2);
                // Unresolved window and malformed final ordinal cannot publish.
                Assert.Equal(0UL, CatchUp());
                Put(control, 0, 5);
                Put(window, 2 * 39 + 4, 4);
                Assert.Equal(0UL, CatchUp());
                Assert.Equal(0UL, Read(owner, 2));
                Put(window, 2 * 39 + 4, 3);
                // Simulate transient bad dependency evidence in a not-yet
                // projected row. The accepted prefix is immutable on retry.
                Put(window, 39 + 12, 2);
                Assert.Equal(0UL, CatchUp());
                Assert.Equal(1UL, Read(owner, 2));
                ulong used = Read(arena, 1);
                Assert.Equal(0UL, CatchUp());
                Assert.Equal(used, Read(arena, 1));
                Put(window, 39 + 12, 1);
                Assert.Equal(1UL, CatchUp());
                Assert.Equal(3UL, Read(owner, 2));
                Assert.Equal(1UL, Counter(1, 1)); Assert.Equal(0UL, Counter(1, 2));
                Assert.Equal(1UL, Counter(2, 1)); Assert.Equal(1UL, Counter(2, 2));
                Assert.Equal(2UL, Counter(3, 1)); Assert.Equal(1UL, Counter(3, 2));
                used = Read(arena, 1);
                Assert.Equal(1UL, CatchUp());
                Assert.Equal(used, Read(arena, 1));
                Assert.Equal(5UL, Read(control, 0));
                Assert.Equal(3UL, Read(control, 1));
                Assert.Equal(Addr(window), Read(control, 17));
                Assert.Equal(3UL, Read(control, 18));
                Assert.Equal(1UL, Invoke("MediumPagedAcknowledge", Addr(control), 20, events));
                Assert.Equal(0UL, CatchUp());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(control); Marshal.FreeHGlobal(scratch);
            Marshal.FreeHGlobal(window); Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(arena);
        }
    }

    [Fact]
    public void NativeAffineRegionalProjectionPreservesEveryCutAndRejectsBadSuffix()
    {
        const int events = 64, ownerCells = 871, extent = 4096, scratchCells = 512;
        var runtime = NativeRuntime.Value;
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
        ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        nint owner = 0, arena = 0, rows = 0, scratch = 0;
        try
        {
            owner = Marshal.AllocHGlobal(ownerCells * 8);
            arena = Marshal.AllocHGlobal(extent * 8);
            rows = Marshal.AllocHGlobal(events * 39 * 8);
            scratch = Marshal.AllocHGlobal(scratchCells * 8);
            void Init() => Assert.Equal(1UL, Invoke("MediumCausalCompactIntervalInit",
                Addr(owner), ownerCells, Addr(arena), extent, 1, 3));
            ulong Project(int offset, int count) => Invoke("MediumCausalProjectRegional",
                Addr(owner), ownerCells, Addr(arena), extent, Addr(rows + offset * 39 * 8),
                (ulong)(count * 39), (ulong)count, Addr(scratch), scratchCells, 0);
            ulong Counter(int ordinal, ulong context) => Invoke("MediumCausalCompactCounter",
                Addr(owner), ownerCells, Addr(arena), extent, (ulong)ordinal, context, Addr(scratch), scratchCells);
            for (int i = 0; i < events * 39; i++) Put(rows, i, 0);
            for (int i = 0; i < events; i++)
            {
                Put(rows, i * 39 + 1, 1);
                Put(rows, i * 39 + 2, (ulong)i + 1);
                Put(rows, i * 39 + 3, (ulong)i + 1);
                Put(rows, i * 39 + 4, (ulong)i + 1);
                Put(rows, i * 39 + 13, (ulong)i);
            }
            // Even a single descriptor can preserve the entire history;
            // exercise every boundary between scalar and regional paths.
            for (int cut = 1; cut < events; cut++)
            {
                Init();
                Assert.Equal((ulong)cut, Project(0, cut));
                Assert.Equal((ulong)(events - cut), Project(cut, events - cut));
                Assert.Equal(1UL, Read(owner, 866));
                Assert.Equal(2UL, Read(arena, 1));
                for (int i = 1; i <= events; i++)
                {
                    Assert.Equal((ulong)i, Counter(i, 1));
                    Assert.Equal(0UL, Counter(i, 2));
                }
            }
            const int invalid = 19;
            foreach (int field in new[] { 2, 3, 4, 12, 13, 14, 21, 22 })
            {
                Init();
                int cell = invalid * 39 + field;
                ulong original = Read(rows, cell);
                Put(rows, cell, field is 12 or 14 or 21 or 22 ? (ulong)invalid + 1 : 0UL);
                Assert.Equal((ulong)invalid, Project(0, events));
                Assert.Equal((ulong)invalid, Read(owner, 2));
                Assert.Equal(1UL, Read(owner, 866));
                Assert.Equal(2UL, Read(arena, 1));
                Assert.Equal((ulong)invalid, Counter(invalid, 1));
                Assert.Equal(0UL, Project(invalid, events - invalid));
                Put(rows, cell, original);
                Assert.Equal((ulong)(events - invalid), Project(invalid, events - invalid));
                Assert.Equal((ulong)events, Counter(events, 1));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(rows);
            Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner);
        }
    }

    [Fact]
    public void NativePeriodicRegionalProjectionMatchesScalarAtEveryCut()
    {
        const int events = 96, ownerCells = 2048, extent = 8192, scratchCells = 512;
        var runtime = NativeRuntime.Value;
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
        ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        nint owner = 0, arena = 0, rows = 0, scratch = 0;
        try
        {
            owner = Marshal.AllocHGlobal(ownerCells * 8);
            arena = Marshal.AllocHGlobal(extent * 8);
            rows = Marshal.AllocHGlobal(events * 39 * 8);
            scratch = Marshal.AllocHGlobal(scratchCells * 8);
            foreach (bool adaptive in new[] { false, true })
            {
                string init = adaptive ? "MediumCausalCompactAdaptiveInit" : "MediumCausalCompactPeriodicInit";
                void Init()
                {
                    ulong[] args = [Addr(owner), ownerCells, Addr(arena), extent, 96, 3];
                    if (!adaptive) args = [.. args, 3UL];
                    Assert.Equal(1UL, Invoke(init, args));
                }
                ulong Project(string entry, int offset, int count) => Invoke(entry,
                    Addr(owner), ownerCells, Addr(arena), extent, Addr(rows + offset * 39 * 8),
                    (ulong)(count * 39), (ulong)count, Addr(scratch), scratchCells, 0);
                ulong Counter(int ordinal, ulong context) => Invoke("MediumCausalCompactCounter",
                    Addr(owner), ownerCells, Addr(arena), extent, (ulong)ordinal, context, Addr(scratch), scratchCells);
                const string scalar = "MediumCausalProjectBatch", regional = "MediumCausalProjectRegional";
                for (int i = 0; i < events * 39; i++) Put(rows, i, 0);
                var heads = new int[4];
                var ticks = new int[4];
                var expected = new ulong[events, 4];
                for (int i = 0; i < events; i++)
                {
                    // Adaptive learns unequal AAB increments. After two
                    // stable cycles, change phase ordering and learn again.
                    int context = adaptive ? (i < 48 ? (i % 3 == 2 ? 2 : 1) :
                        (i % 3 == 0 ? 2 : 1)) : i % 3 + 1;
                    Put(rows, i * 39 + 1, (ulong)context);
                    Put(rows, i * 39 + 2, (ulong)++ticks[context]);
                    Put(rows, i * 39 + 3, (ulong)i + 1);
                    Put(rows, i * 39 + 4, (ulong)i + 1);
                    Put(rows, i * 39 + 13, (ulong)heads[context]);
                    heads[context] = i + 1;
                    expected[i, context] = (ulong)ticks[context];
                }
                Init();
                Assert.Equal((ulong)events, Project(scalar, 0, events));
                ulong directory = Read(owner, 866), used = Read(arena, 1);
                Assert.True(directory < events);
                for (int cut = 1; cut < events; cut++)
                {
                    Init();
                    Assert.Equal((ulong)cut, Project(regional, 0, cut));
                    Assert.Equal((ulong)(events - cut), Project(regional, cut, events - cut));
                    Assert.Equal(directory, Read(owner, 866));
                    Assert.Equal(used, Read(arena, 1));
                    for (int i = 0; i < events; i++)
                    for (ulong d = 1; d <= 3; d++)
                        Assert.Equal(expected[i, (int)d], Counter(i + 1, d));
                }
                const int invalid = 31;
                foreach (int field in new[] { 2, 3, 4, 12, 13, 14, 21, 22 })
                {
                    int cell = invalid * 39 + field;
                    ulong original = Read(rows, cell);
                    Put(rows, cell, field is 12 or 14 or 21 or 22 ? (ulong)invalid + 1 : 0UL);
                    Init();
                    Assert.Equal((ulong)invalid, Project(regional, 0, events));
                    Assert.Equal((ulong)invalid, Read(owner, 2));
                    Assert.Equal(0UL, Project(regional, invalid, events - invalid));
                    Put(rows, cell, original);
                    Assert.Equal((ulong)(events - invalid), Project(regional, invalid, events - invalid));
                    Assert.Equal(directory, Read(owner, 866));
                    Assert.Equal(used, Read(arena, 1));
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(rows);
            Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner);
        }
    }

    [Fact]
    public void NativeCertifiedAffineExtentRejectsStaleTailAndOverflow()
    {
        const int ownerCells = 1024, extent = 4096, scratchCells = 512;
        var runtime = NativeRuntime.Value;
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
        ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        nint owner = 0, arena = 0, rows = 0, scratch = 0;
        try
        {
            owner = Marshal.AllocHGlobal(ownerCells * 8);
            arena = Marshal.AllocHGlobal(extent * 8);
            rows = Marshal.AllocHGlobal(39 * 8);
            scratch = Marshal.AllocHGlobal(scratchCells * 8);
            foreach (bool adaptive in new[] { false, true })
            {
                string init = adaptive ? "MediumCausalCompactAdaptiveInit" : "MediumCausalCompactIntervalInit";
                Assert.Equal(1UL, Invoke(init, Addr(owner), ownerCells, Addr(arena), extent, 2, 3));
                ulong Publish(ulong ordinal, ulong root, ulong context, ulong tick, ulong count) =>
                    Invoke("MediumCausalAffinePublishExtent", Addr(owner), ownerCells, Addr(arena), extent,
                        ordinal, root, context, tick, count);
                ulong Counter(ulong ordinal, ulong context) => Invoke("MediumCausalCompactCounter",
                    Addr(owner), ownerCells, Addr(arena), extent, ordinal, context, Addr(scratch), scratchCells);
                Assert.Equal(0UL, Publish(0, 0, 1, 0, 1));
                for (int i = 0; i < 39; i++) Put(rows, i, 0);
                Put(rows, 1, 1); Put(rows, 2, 1); Put(rows, 3, 1); Put(rows, 4, 1);
                Assert.Equal(1UL, Invoke("MediumCausalCompactProject", Addr(owner), ownerCells,
                    Addr(arena), extent, Addr(rows), 39, Addr(scratch), scratchCells));
                foreach (var bad in new (ulong Ordinal, ulong Root, ulong Context, ulong Tick, ulong Count)[]
                    { (0, 0, 1, 1, 1), (2, 0, 1, 1, 1), (1, 2, 1, 1, 1),
                      (1, 0, 2, 1, 1), (1, 0, 1, 2, 1), (1, 0, 1, 1, 0),
                      (1, 0, 1, 1, ulong.MaxValue) })
                {
                    Assert.Equal(0UL, Publish(bad.Ordinal, bad.Root, bad.Context, bad.Tick, bad.Count));
                    Assert.Equal(1UL, Read(owner, 2));
                    Assert.Equal(1UL, Read(owner, 866));
                    Assert.Equal(2UL, Read(arena, 1));
                }
                // Synthetic trusted extent, deliberately not a scheduler
                // receipt. Exercise the full ordinal range without rows.
                Assert.Equal(ulong.MaxValue - 1, Publish(1, 0, 1, 1, ulong.MaxValue - 1));
                foreach (ulong ordinal in new[] { 1UL, 2UL, 1_000_000_000UL, ulong.MaxValue - 1, ulong.MaxValue })
                {
                    Assert.Equal(ordinal, Counter(ordinal, 1));
                    Assert.Equal(0UL, Counter(ordinal, 2));
                }
                Assert.Equal(0UL, Publish(1, 0, 1, 1, 1));
                Assert.Equal(0UL, Publish(ulong.MaxValue, 0, 1, ulong.MaxValue, 1));
                Assert.Equal(ulong.MaxValue, Read(owner, 2));
                Assert.Equal(1UL, Read(owner, 866));
                Assert.Equal(2UL, Read(arena, 1));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(rows);
            Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner);
        }
    }

    [Fact]
    public void NativeCertifiedPeriodicExtentProvesPhaseTransitionsWithoutRows()
    {
        const int seed = 12, ownerCells = 2048, extent = 8192, scratchCells = 512;
        var runtime = NativeRuntime.Value;
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
        ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        nint owner = 0, arena = 0, rows = 0, scratch = 0;
        try
        {
            owner = Marshal.AllocHGlobal(ownerCells * 8);
            arena = Marshal.AllocHGlobal(extent * 8);
            rows = Marshal.AllocHGlobal(seed * 39 * 8);
            scratch = Marshal.AllocHGlobal(scratchCells * 8);
            foreach (bool adaptive in new[] { false, true })
            {
                string init = adaptive ? "MediumCausalCompactAdaptiveInit" : "MediumCausalCompactPeriodicInit";
                int Context(int i) => adaptive ? (i % 3 == 2 ? 2 : 1) : i % 3 + 1;
                void Init()
                {
                    ulong[] args = [Addr(owner), ownerCells, Addr(arena), extent, 32, 3];
                    if (!adaptive) args = [.. args, 3UL];
                    Assert.Equal(1UL, Invoke(init, args));
                    Assert.Equal((ulong)seed, Invoke("MediumCausalProjectBatch", Addr(owner), ownerCells,
                        Addr(arena), extent, Addr(rows), seed * 39, seed, Addr(scratch), scratchCells, 0));
                }
                ulong Publish(ulong ordinal, ulong first, ulong period, ulong count) =>
                    Invoke("MediumCausalPeriodicPublishExtent", Addr(owner), ownerCells, Addr(arena), extent,
                        ordinal, first, period, count);
                ulong Counter(ulong ordinal, ulong context) => Invoke("MediumCausalCompactCounter",
                    Addr(owner), ownerCells, Addr(arena), extent, ordinal, context, Addr(scratch), scratchCells);
                var heads = new int[4]; var ticks = new int[4];
                for (int i = 0; i < seed * 39; i++) Put(rows, i, 0);
                for (int i = 0; i < seed; i++)
                {
                    int d = Context(i), at = i * 39;
                    Put(rows, at + 1, (ulong)d); Put(rows, at + 2, (ulong)++ticks[d]);
                    Put(rows, at + 3, (ulong)i + 1); Put(rows, at + 4, (ulong)i + 1);
                    Put(rows, at + 13, (ulong)heads[d]); heads[d] = i + 1;
                }
                Init();
                ulong descriptorCount = Read(owner, 866), used = Read(arena, 1);
                int tail = adaptive ? 867 + (int)(descriptorCount - 1) * 5 : 868 + (int)(descriptorCount - 1) * 12;
                ulong first = Read(owner, tail + 3);
                if (adaptive)
                {
                    ulong meta = Read(owner, tail + 4);
                    Assert.Equal(3UL, meta & 31);
                    first -= (meta / 32) & 15;
                }
                Assert.Equal(2UL, used);
                foreach (var bad in new (ulong Ordinal, ulong First, ulong Period, ulong Count)[]
                    { (seed - 1, first, 3, 1), (seed, first + 1, 3, 1),
                      (seed, first, 2, 1), (seed, first, 3, 0), (seed, first, 3, ulong.MaxValue) })
                {
                    Assert.Equal(0UL, Publish(bad.Ordinal, bad.First, bad.Period, bad.Count));
                    Assert.Equal((ulong)seed, Read(owner, 2));
                }
                for (int count = 1; count <= 36; count++)
                {
                    Init();
                    Assert.Equal((ulong)count, Publish(seed, first, 3, (ulong)count));
                    Assert.Equal((ulong)(seed + count), Read(owner, 2));
                    Assert.Equal(descriptorCount, Read(owner, 866));
                    Assert.Equal(used, Read(arena, 1));
                    Array.Clear(ticks);
                    for (int i = 0; i < seed + count; i++)
                    {
                        int d = Context(i); ticks[d]++;
                        for (int k = 1; k <= 3; k++)
                            Assert.Equal(k == d ? (ulong)ticks[k] : 0UL, Counter((ulong)i + 1, (ulong)k));
                    }
                }
                Init();
                const ulong large = 1_000_000_000;
                Assert.Equal(large, Publish(seed, first, 3, large));
                ulong last = seed + large;
                int context = Context((int)(last - 1));
                ulong expected = adaptive ? (context == 1 ? last / 3 * 2 + last % 3 : last / 3) : (last + 2) / 3;
                Assert.Equal(expected, Counter(last, (ulong)context));
                Assert.Equal(descriptorCount, Read(owner, 866));
                Assert.Equal(used, Read(arena, 1));
                Assert.Equal(0UL, Publish(seed, first, 3, 1));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(rows);
            Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner);
        }
    }

}
