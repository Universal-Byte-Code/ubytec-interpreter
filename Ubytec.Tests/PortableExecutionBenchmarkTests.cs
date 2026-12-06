using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Ubytec.Language.Portable;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

/// <summary>Same recurrence in C# JIT, typed reference and temporal runtime.
/// Phase boundaries are explicit; no unsupported autonomous profile is claimed.
/// Whole-process allocation deltas include parallel worker allocations.</summary>
public sealed class PortableExecutionBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public void ExecutionSmoke() => Run(16, 1, 0);

    [Fact]
    public void ExtendedExecution()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_BENCH") != "1") return;
        foreach (int count in new[] { 128, 2048 })
            Run(count, 7, 2);
    }

    [Fact]
    public void SerialPhaseAllocationProfile()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        const string source = """
            process A = Main
            module (name:"profile",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_uint64
                {
                    t_uint64 i 0;
                    t_uint64 x 123;
                    while @i < 2048UL;
                        x = (@x * 33UL + @i) & 1048575UL;
                        ++i;
                    end;
                    return @x;
                }
            }
            """;
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        int entry = batch.Entries[0];
        const int fuel = 2048 * 48 + 256;
        var warm = PortableTypedTemporal.Run(plan.Functions, [entry], fuel: fuel);
        using var baseline = warm.Snapshot;
        Assert.Null(warm.Results[0].Fault);
        output.WriteLine("phase,sample,calls,elapsed_ns,thread_allocated_bytes,events");
        for (int sample = 0; sample < 3; sample++)
        {
            using var profile = new PortableExecutionPhaseProfile();
            var run = PortableTypedTemporal.Run(plan.Functions, [entry], fuel: fuel);
            using var snapshot = run.Snapshot;
            profile.Dispose();
            Assert.Null(run.Results[0].Fault);
            Assert.Equal(Managed(2048), run.Results[0].Value!.Value.Bits);
            Assert.Equal(warm.Events.Count, run.Events.Count);
            Assert.True(PortableSnapshotTrace.ReplayEquals(baseline.Trace, snapshot.Trace));
            foreach (var row in profile.Rows())
                output.WriteLine(FormattableString.Invariant(
                    $"phase_profile_{row.Name},{sample},{row.Calls},{row.Ticks * (1e9 / Stopwatch.Frequency):F0},{row.Bytes},{run.Events.Count}"));
        }
    }

    [Fact]
    public void LiveCausalBackendComparison()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        const string source = """
            process A = Main
            module (name:"live-causal",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_uint64
                {
                    t_uint64 i 0;
                    t_uint64 x 123;
                    while @i < 2048UL;
                        x = (@x * 33UL + @i) & 1048575UL;
                        ++i;
                    end;
                    return @x;
                }
            }
            """;
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        const int fuel = 2048 * 48 + 256;
        PortableLiveCausalMode[] modes = [PortableLiveCausalMode.Disabled, PortableLiveCausalMode.Sparse,
            PortableLiveCausalMode.Adaptive, PortableLiveCausalMode.Verify];
        foreach (int contexts in new[] { 1, 2 })
        {
            var entries = Enumerable.Repeat(batch.Entries[0], contexts).ToArray();
            var warm = PortableTypedTemporal.Run(plan.Functions, entries, fuel: fuel);
            using var baseline = warm.Snapshot;
            for (int sample = -1; sample < 5; sample++)
                for (int offset = 0; offset < modes.Length; offset++)
                {
                    var mode = modes[(offset + sample + 1) % modes.Length];
                    long allocated = GC.GetTotalAllocatedBytes(precise: true);
                    long start = Stopwatch.GetTimestamp();
                    var run = PortableTypedTemporal.Run(plan.Functions, entries, fuel: fuel, causalMode: mode);
                    using var snapshot = run.Snapshot;
                    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                    long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                    Assert.All(run.Results, result =>
                    {
                        Assert.Null(result.Fault);
                        Assert.Equal(Managed(2048), result.Value!.Value.Bits);
                    });
                    Assert.Equal(warm.Events.Count, run.Events.Count);
                    Assert.True(PortableSnapshotTrace.ReplayEquals(baseline.Trace, snapshot.Trace));
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"live_causal,{contexts},{mode},{sample},{ns:F0},{bytes},{run.Events.Count}"));
                }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Managed(int count)
    {
        ulong x = 123;
        for (ulong i = 0; i < (ulong)count; ++i)
            x = (x * 33 + i) & 1048575;
        return (long)x;
    }

    private void Run(int count, int samples, int warmup)
    {
        string source = $$"""
            process A = Main
            module (name:"execution-bench",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_uint64
                {
                    t_uint64 i 0;
                    t_uint64 x 123;
                    while @i < {{count}}UL;
                        x = (@x * 33UL + @i) & 1048575UL;
                        ++i;
                    end;
                    return @x;
                }
            }
            """;
        int fuel = checked(count * 48 + 256);
        long expected = Managed(count);
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        int entry = batch.Entries[0];
        using var process = Process.GetCurrentProcess();

        long Reference()
        {
            var result = PortableTypedReference.Run(plan.Functions, entry, fuel: fuel);
            if (result.Value?.Bits != expected) throw new InvalidDataException("Reference result mismatch.");
            return 0;
        }

        long Temporal(int contexts, bool parallel)
        {
            var run = PortableTypedTemporal.Run(plan.Functions, Enumerable.Repeat(entry, contexts).ToArray(),
                fuel: fuel, parallel: parallel);
            using var snapshot = run.Snapshot;
            foreach (var result in run.Results)
                if (result.Fault is not null || result.Value?.Bits != expected)
                    throw new InvalidDataException("Temporal result mismatch.", result.Fault);
            return run.Events.Count;
        }

        long BinaryTemporal()
        {
            var run = PortableTypedTemporal.RunProcessModule(batch.Image, fuel: fuel);
            using var snapshot = run.Snapshot;
            foreach (var result in run.Results)
                if (result.Fault is not null || result.Value?.Bits != expected)
                    throw new InvalidDataException("Binary temporal result mismatch.", result.Fault);
            return run.Events.Count;
        }

        long ManagedBatch()
        {
            // Batch the short JIT calls; consume the result every time.
            long checksum = 0;
            for (int i = 0; i < 1000; i++) checksum += Managed(count);
            if (checksum != 1000 * expected) throw new InvalidDataException("JIT result mismatch.");
            return 0;
        }

        (string Name, long Work, Func<long> Action)[] cases =
        [
            ("csharp_jit_batched", 1000L * count, ManagedBatch),
            ("source_to_process_image", 1, () => PortableTypedProcessSource.Compile(source).Image.Length),
            ("decode_and_verify", 1, () => PortableTypedBinary.DecodeModule(batch.Image).Functions.Count),
            ("typed_reference", count, Reference),
            ("temporal_plan_single", count, () => Temporal(1, false)),
            ("temporal_generic_regions", count, () =>
            {
                var run = PortableTypedTemporal.Run(plan.Functions, [entry], fuel: fuel, specializeRegions: false);
                using var snapshot = run.Snapshot;
                if (run.Results[0].Fault is not null || run.Results[0].Value?.Bits != expected)
                    throw new InvalidDataException("Generic region result mismatch.", run.Results[0].Fault);
                return run.Events.Count;
            }),
            ("temporal_no_recurrent_regions", count, () =>
            {
                var run = PortableTypedTemporal.Run(plan.Functions, [entry], fuel: fuel, recurrentRegions: false);
                using var snapshot = run.Snapshot;
                if (run.Results[0].Fault is not null || run.Results[0].Value?.Bits != expected)
                    throw new InvalidDataException("Nonrecurrent region result mismatch.", run.Results[0].Fault);
                return run.Events.Count;
            }),
            ("temporal_plan_two_serial", 2L * count, () => Temporal(2, false)),
            ("temporal_plan_two_parallel", 2L * count, () => Temporal(2, true)),
            ("temporal_binary_single", count, BinaryTemporal)
        ];

        output.WriteLine("iterations={0}; image_bytes={1}; expected={2}; stopwatch_hz={3}",
            count, batch.Image.Length, expected, Stopwatch.Frequency);
        output.WriteLine("phase,sample,work,elapsed_ns,process_cpu_ms,process_allocated_bytes,working_set_bytes,peak_working_set_bytes,gen0,gen1,gen2,phase_result");
        for (int sample = -warmup; sample < samples; ++sample)
        {
            for (int offset = 0; offset < cases.Length; ++offset)
            {
                var item = cases[(offset + sample + warmup) % cases.Length];
                long allocated = GC.GetTotalAllocatedBytes(precise: true);
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                TimeSpan cpu = process.TotalProcessorTime;
                long start = Stopwatch.GetTimestamp();
                long value = item.Action();
                double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                long allocationDelta = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                process.Refresh();
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"{item.Name},{sample},{item.Work},{elapsed:F0},{(process.TotalProcessorTime - cpu).TotalMilliseconds:F3},{allocationDelta},{process.WorkingSet64},{process.PeakWorkingSet64},{GC.CollectionCount(0)-g0},{GC.CollectionCount(1)-g1},{GC.CollectionCount(2)-g2},{value}"));
            }
        }
    }

    [Fact]
    public void SerialPhaseAllocationProfilePipes()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_EXEC_PROFILE") != "1") return;
        const int messages = 256;
        var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: type, LiteralBits: value);
        var sends = new List<PortableTypedInstruction>();
        var receives = new List<PortableTypedInstruction>();
        for (int i = 1; i <= messages; i++)
        {
            sends.Add(Push((ulong)i));
            sends.Add(new(Op.Send, 1));
            receives.Add(new(Op.Receive, 0));
            if (i != messages) receives.Add(new(Op.Stack, Opcode: 0x12));
        }
        sends.Add(Push(0));
        sends.Add(new(Op.Return));
        receives.Add(new(Op.Return));
        PortableTypedFunction[] functions = [new([], 0, type, sends.ToArray()), new([], 0, type, receives.ToArray())];
        var warm = PortableTypedTemporal.Run(functions, [0, 1], fuel: 4096, pipes: [new(0, 1)]);
        using var baseline = warm.Snapshot;
        Assert.All(warm.Results, result => Assert.Null(result.Fault));
        Assert.Equal((long)messages, warm.Results[1].Value!.Value.Bits);
        Assert.Equal(messages, warm.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend));
        Assert.Equal(messages, warm.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive));
        // Compare actual managed execution of cross-context messages, not
        // only synthetic ledger publication. Preserve the existing profile.
        PortableLiveCausalMode[] modes = [PortableLiveCausalMode.Disabled, PortableLiveCausalMode.Sparse,
            PortableLiveCausalMode.Adaptive, PortableLiveCausalMode.Verify];
        for (int sample = -2; sample < 7; ++sample)
            for (int offset = 0; offset < modes.Length; ++offset)
            {
                var mode = modes[(offset + sample + 2) % modes.Length];
                long bytes = GC.GetTotalAllocatedBytes(precise: true);
                long start = Stopwatch.GetTimestamp();
                var measured = PortableTypedTemporal.Run(functions, [0, 1], fuel: 4096,
                    pipes: [new(0, 1)], causalMode: mode);
                double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - bytes;
                using var captured = measured.Snapshot;
                Assert.All(measured.Results, result => Assert.Null(result.Fault));
                Assert.Equal((long)messages, measured.Results[1].Value!.Value.Bits);
                Assert.Equal(warm.Events.Count, measured.Events.Count);
                Assert.Equal(mode == PortableLiveCausalMode.Disabled ? 0 : measured.Events.Count,
                    measured.IndexedCausalEvents);
                Assert.True(PortableSnapshotTrace.ReplayEquals(baseline.Trace, captured.Trace));
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"live_causal_pipes,{mode},{sample},{elapsed:F0},{allocated},{measured.Events.Count},{measured.IndexedCausalEvents}"));
            }
        for (int sample = 0; sample < 3; sample++)
        {
            using var profile = new PortableExecutionPhaseProfile();
            var run = PortableTypedTemporal.Run(functions, [0, 1], fuel: 4096, pipes: [new(0, 1)]);
            using var snapshot = run.Snapshot;
            profile.Dispose();
            Assert.All(run.Results, result => Assert.Null(result.Fault));
            Assert.Equal((long)messages, run.Results[1].Value!.Value.Bits);
            Assert.True(PortableSnapshotTrace.ReplayEquals(baseline.Trace, snapshot.Trace));
            foreach (var row in profile.Rows())
                output.WriteLine(FormattableString.Invariant(
                    $"phase_profile_pipes_{row.Name},{sample},{row.Calls},{row.Ticks * (1e9 / Stopwatch.Frequency):F0},{row.Bytes},{run.Events.Count}"));
        }
    }
}
