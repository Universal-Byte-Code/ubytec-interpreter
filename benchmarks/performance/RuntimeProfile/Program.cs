using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Diagnostics.Tracing;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;
using Outcome = Ubytec.Language.Operations.RuntimeExecutionSession.Outcome<Ubytec.Language.Portable.PortableTypedTemporalResult>;

if (args.Length == 2 && args[0] == "allocations")
{
    ReportAllocations(args[1]);
    return;
}
if (args.Length != 2 || args[0] is not ("scalar" or "two-serial" or "two-parallel" or "pipes") ||
    args[1] is not ("measure" or "trace"))
    throw new ArgumentException("Expected <scalar|two-serial|two-parallel|pipes> <measure|trace> or allocations <nettrace>.");

string workload = args[0];
Func<Outcome> execute = workload == "pipes" ? Pipes() : Scalar(workload);
long expected = workload == "pipes" ? 256 : ExpectedScalar();
int expectedContexts = workload == "scalar" ? 1 : 2;
int expectedEvents;
{
    var warm = execute();
    using var baseline = warm.Snapshot;
    Check(warm, expected, expectedContexts);
    expectedEvents = warm.Events.Count;
    var check = execute();
    using var captured = check.Snapshot;
    Check(check, expected, expectedContexts);
    if (!PortableSnapshotTrace.ReplayEquals(baseline.Trace, captured.Trace))
        throw new InvalidDataException("Profile workload replay mismatch.");
}
for (int i = 0; i < 3; i++)
    ExecuteAndDispose(execute, expected, expectedContexts, expectedEvents);

Console.WriteLine($"profile,workload={workload},runtime={Environment.Version},processors={Environment.ProcessorCount},events_per_session={expectedEvents},causal_mode=disabled");
if (args[1] == "trace")
{
    var timer = Stopwatch.StartNew();
    long sessions = 0;
    do
    {
        ExecuteAndDispose(execute, expected, expectedContexts, expectedEvents);
        sessions++;
    } while (timer.Elapsed < TimeSpan.FromSeconds(8));
    Console.WriteLine($"trace_completed,{workload},{sessions},{sessions * expectedEvents}");
}
else
{
    using var process = Process.GetCurrentProcess();
    Console.WriteLine("workload,sample,events,elapsed_ns,cpu_ms,allocated_bytes,gen0,gen1,gen2,working_set_bytes,peak_working_set_bytes");
    for (int i = 0; i < 7; i++)
    {
        long allocated = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        TimeSpan cpu = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        ExecuteAndDispose(execute, expected, expectedContexts, expectedEvents);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        TimeSpan cpuUsed = process.TotalProcessorTime - cpu;
        process.Refresh();
        Console.WriteLine(FormattableString.Invariant(
            $"{workload},{i},{expectedEvents},{elapsed:F0},{cpuUsed.TotalMilliseconds:F3},{bytes},{GC.CollectionCount(0)-g0},{GC.CollectionCount(1)-g1},{GC.CollectionCount(2)-g2},{process.WorkingSet64},{process.PeakWorkingSet64}"));
    }
    // Full collections are deliberately outside the throughput measurements.
    // Approximate managed heap retained by a completed result and snapshot.
    Console.WriteLine("retained_heap,workload,sample,before_bytes,while_result_live_bytes,delta_bytes");
    for (int i = 0; i < 3; i++)
    {
        long before = GC.GetTotalMemory(true);
        long after = MeasureRetained(execute, expected, expectedContexts, expectedEvents);
        Console.WriteLine($"retained_heap,{workload},{i},{before},{after},{after-before}");
    }
}

static Func<Outcome> Scalar(string mode)
{
    const string source = """
        process A = Main
        module (name:"profile",version:"0.1",author:"Ubytec")
        {
            func Main() -> t_uint64
            {
                t_uint64 i 0
                t_uint64 x 123
                while @i < 2048UL
                    x = (@x * 33UL + @i) & 1048575UL
                    ++i
                end
                return @x
            }
        }
        """;
    var batch = PortableTypedProcessSource.Compile(source);
    var plan = PortableTypedBinary.DecodeModule(batch.Image);
    int[] roots = Enumerable.Repeat(batch.Entries[0], mode == "scalar" ? 1 : 2).ToArray();
    return () => PortableTypedTemporal.Run(plan.Functions, roots, fuel: 2048 * 48 + 256,
        parallel: mode == "two-parallel");
}

static Func<Outcome> Pipes()
{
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
    int[] roots = [0, 1];
    PortableTypedPipeGrant[] pipes = [new(0, 1)];
    return () => PortableTypedTemporal.Run(functions, roots, fuel: 4096, pipes: pipes);
}

static long ExpectedScalar()
{
    ulong x = 123;
    for (ulong i = 0; i < 2048; i++) x = (x * 33 + i) & 1048575;
    return (long)x;
}

static void Check(Outcome run, long expected, int contexts)
{
    if (run.Results.Count != contexts)
        throw new InvalidDataException("Profile result count mismatch.");
    for (int i = 0; i < contexts; i++)
    {
        long value = expected == 256 && contexts == 2 && i == 0 ? 0 : expected;
        if (run.Results[i].Fault is not null || run.Results[i].Value?.Bits != value)
            throw new InvalidDataException("Profile result mismatch.", run.Results[i].Fault);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void ExecuteAndDispose(Func<Outcome> execute, long expected, int contexts, int events)
{
    var run = execute();
    using var snapshot = run.Snapshot;
    Check(run, expected, contexts);
    if (run.Events.Count != events) throw new InvalidDataException("Event count changed.");
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long MeasureRetained(Func<Outcome> execute, long expected, int contexts, int events)
{
    var run = execute();
    using var snapshot = run.Snapshot;
    Check(run, expected, contexts);
    if (run.Events.Count != events) throw new InvalidDataException("Event count changed.");
    long bytes = GC.GetTotalMemory(true);
    GC.KeepAlive(run);
    return bytes;
}

static void ReportAllocations(string path)
{
    // AllocationTick is sampled/weighted, not an exact per-type allocation census.
    var types = new Dictionary<string, (long Samples, long Bytes)>(StringComparer.Ordinal);
    using var source = new EventPipeEventSource(path);
    source.Clr.GCAllocationTick += data =>
    {
        string type = string.IsNullOrEmpty(data.TypeName) ? "<unknown>" : data.TypeName;
        var prior = types.GetValueOrDefault(type);
        types[type] = (prior.Samples + 1, prior.Bytes + data.AllocationAmount64);
    };
    source.Process();
    if (types.Count == 0) throw new InvalidDataException("No allocation ticks captured.");
    long total = types.Values.Sum(t => t.Bytes);
    Console.WriteLine($"allocation_tick_estimate_total,{total},types,{types.Count}");
    Console.WriteLine("estimated_bytes,samples,type");
    foreach (var item in types.OrderByDescending(t => t.Value.Bytes).Take(40))
        Console.WriteLine($"{item.Value.Bytes},{item.Value.Samples},{item.Key}");
}
