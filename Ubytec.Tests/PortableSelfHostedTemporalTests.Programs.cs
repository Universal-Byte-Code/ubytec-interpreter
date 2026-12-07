using System.Diagnostics;
using System.Runtime.InteropServices;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    // Finite terminating application: input generation, mutable locals,
    // a data-dependent Euclidean loop, calls and a final checksum.
    // No hand-provided closed form or fuel-exhaustion result.
    [Fact]
    public void FiniteGcdProgramComparison() => FiniteProgramComparison(paged: false);

    [Fact]
    public void FiniteManagedProgramComparison() => FiniteProgramComparison(paged: false, managedOnly: true);

    [Fact]
    public void FinitePagedProgramComparison() => FiniteProgramComparison(paged: true);

    private static void FiniteProgramComparison(bool paged, bool managedOnly = false)
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PROGRAM_BENCH") != "1") return;
        Console.WriteLine("finite-program,backend,pairs,sample,prepare_ns,execute_ns,events,managed_allocated_bytes,native_reserved_bytes,checksum");
        Console.WriteLine("program-suite,backend,workload,size,sample,prepare_ns,execute_ns,events,managed_allocated_bytes,native_reserved_bytes,checksum");
        if (paged)
            Console.WriteLine("program-paged-history,workload,size,sample,ordinary_rows,virtual_rows,virtual_windows,history_payload_bytes,causal_index_used_bytes,memo_hits,power_hits");
        foreach ((string workload, int pairs) in new (string, int)[]
            { ("gcd-program", 128), ("gcd-program", 512), ("packed-sort", 16), ("packed-sort", 64),
              ("matrix-generated", 4), ("matrix-generated", 8), ("mandelbrot-fixed", 8), ("mandelbrot-fixed", 16) })
        {
            string source = workload == "gcd-program" ? $$"""
                process Root = Main
                module (name:"finite-gcd",version:"0.1",author:"Ubytec")
                {
                    func Main() -> t_uint64
                    {
                        t_uint64 i 0;
                        t_uint64 checksum 123;
                        while @i < {{pairs}}UL;
                            checksum = (@checksum * 33UL + Gcd(123UL + (@i * 17UL) % 997UL, 101UL + (@i * 29UL) % 991UL)) & 1048575UL;
                            ++i;
                        end;
                        return @checksum;
                    }
                    func Gcd(t_uint64 left,t_uint64 right) -> t_uint64
                    {
                        t_uint64 a 0;
                        t_uint64 b 0;
                        t_uint64 remainder 0;
                        a = @left;
                        b = @right;
                        while @b != 0UL;
                            remainder = @a % @b;
                            a = @b;
                            b = @remainder;
                        end;
                        return @a;
                    }
                }
                """ : GeneralProgramSource(workload, pairs);
            var batch = PortableTypedProcessSource.Compile(source);
            var original = PortableTypedBinary.DecodeModule(batch.Image);
            // The common-medium scheduler requires an admitted medium.
            // No program instruction can access this unused resource.
            var medium = new PortableTypedProcessMedium("M", [new("Unused", 0)], []);
            // ProcessSource resolves process_Root via a synthetic export
            // and retains that export in the managed module. The native
            // closed-batch wire contract requires zero imports/exports:
            // root selection comes exclusively from the admitted topology.
            Assert.Empty(original.Imports ?? []);
            var processExport = Assert.Single(original.Exports ?? []);
            Assert.Equal("process_Root", processExport.Symbol);
            Assert.Equal(batch.Entries[0], processExport.Function);
            Assert.Equal(processExport.Function, Assert.Single(original.Topology!.Processes).Function);
            var plan = original with
            {
                Exports = [],
                Topology = original.Topology! with { Media = [medium] }
            };
            byte[] bytes = PortableTypedBinary.EncodePayload(plan);
            byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
            ulong expected = GeneralProgramOracle(workload, pairs);
            int fuel = workload switch
            {
                "packed-sort" => pairs * 4096 + 1024,
                "matrix-generated" => 4096 + 128 * pairs * pairs * pairs,
                "mandelbrot-fixed" => 4096 + 2048 * pairs * pairs,
                _ => pairs * 512 + 1024
            };
            int eventCapacity = fuel + 128;
            int entry = batch.Entries[0];
            if (managedOnly)
            {
                for (int sample = -2; sample < 7; sample++)
                {
                    long before = GC.GetTotalAllocatedBytes(precise: true);
                    long start = Stopwatch.GetTimestamp();
                    var managed = PortableTypedTemporal.Run(plan.Functions, [entry], fuel: fuel,
                        maxDepth: 2, maxStack: 64, causalMode: PortableLiveCausalMode.Adaptive,
                        regionalScalarPublication: true, regionalCertificates: true,
                        regionalAffine: true, regionalAffineCycles: true, regionalAffinePairs: true);
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                    long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                    using var snapshot = managed.Snapshot;
                    var result = Assert.Single(managed.Results);
                    Assert.Null(result.Fault);
                    Assert.Equal(expected, unchecked((ulong)result.Value!.Value.Bits));
                    if (sample >= 0)
                        Console.WriteLine(FormattableString.Invariant($"program-suite,ubytec-dotnet-temporal,{workload},{pairs},{sample},,{elapsed:F0},{managed.Events.Count},{allocated},,{expected}"));
                }
                continue;
            }
            int siteCells = 2 + plan.Functions.Count + plan.Functions.Sum(f => f.Code.Count);
            int flowCells = plan.Functions.Max(f => f.Code.Count * 69 + 65);
            // Exact native minimum includes the three-cell wide-origin arena header.
            int originCells = plan.Functions.Max(f => (f.Code.Count + 2) * (65 + f.Bindings.Count) + f.Code.Count * 2 + 4);
            int poolCells = 4096;
            var runtime = NativeRuntime.Value;
            var buffers = new List<nint>();
            long reserved = 0;
            nint Alloc(int cells)
            {
                reserved += cells * 8L;
                nint p = Marshal.AllocHGlobal(checked(cells * 8));
                buffers.Add(p);
                return p;
            }
            try
            {
                nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(256),
                    functions = Alloc(128), topology = Alloc(16), header = Alloc(6), names = Alloc(2304),
                    locations = Alloc(32), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                    designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                    sites = Alloc(siteCells), pool = Alloc(poolCells), layers = Alloc(128), work = Alloc(16),
                    flow = Alloc(flowCells), origins = Alloc(originCells), effects = Alloc(128),
                    digest = Alloc(4), hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                    frames = Alloc(13), arena = Alloc(4 + 16 * 6), loans = Alloc(18), operands = Alloc(1028),
                    states = Alloc(11), scalarQueue = Alloc(12), effect = Alloc(24),
                    events = Alloc(39 * eventCapacity);
                Marshal.Copy(bytes, 0, input, bytes.Length);
                Marshal.Copy(binding, 0, trusted, binding.Length);
                Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
                ulong Addr(nint p) => unchecked((ulong)(nuint)p);
                ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
                int Entry(string name) => runtime.AuthorityEntries["TemporalTyped" + name];
                int admitEntry = Entry("AdmitMediumBatch"), prepareEntry = Entry("PrepareMediumBatch"),
                    scheduleEntry = Entry("ScheduleMedium");
                ulong[] admit = [Addr(input), (ulong)bytes.Length, Addr(digest), Addr(hashScratch), 352,
                    Addr(types), 256, Addr(functions), 128, Addr(topology), 16, Addr(header), Addr(names), 2304,
                    Addr(locations), 32, Addr(grants), 0, Addr(authorities), 0, Addr(relations), 0,
                    Addr(designations), 0, Addr(trusted), (ulong)binding.Length, Addr(table), 11,
                    Addr(dynamicTable), 20, Addr(queue), 1, 1, 1, 1, Addr(sites), (ulong)siteCells, Addr(pool), (ulong)poolCells, 256,
                    Addr(layers), 128, Addr(work), 16, Addr(flow), (ulong)flowCells, Addr(origins), (ulong)originCells,
                    Addr(effects), 128, Addr(receipt), 18];
                ulong[] prepare = [Addr(receipt), 18, Addr(run), 11, 2, 16, 2,
                    Addr(frames), 13, Addr(arena), 100, Addr(loans), 18, Addr(operands), 1028];
                ulong[] schedule = [Addr(run), (ulong)fuel, Addr(states), 11, Addr(scalarQueue), 12, 1,
                    Addr(effect), 24, Addr(events), (ulong)(39 * eventCapacity)];
                double Ns(long start) => Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                void Admit()
                {
                    if (runtime.Image.Invoke(admitEntry, admit.AsSpan()) == 1) return;
                    ulong Probe(string name, params ulong[] args) =>
                        runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
                    void Check(string name, ulong actual) =>
                        Assert.True(actual == 1, $"{workload}/{pairs}: admission stage {name} returned {actual}");
                    Check("SHA256", Probe("Sha256", Addr(input), (ulong)bytes.Length, Addr(hashScratch), 352));
                    Check("digest", Probe("ShaMatches", Addr(hashScratch), Addr(digest)));
                    ulong[] readArgs = [.. admit.AsSpan(0, 2).ToArray(), .. admit.AsSpan(5, 30).ToArray()];
                    if (Probe("TemporalTypedReadMediumBatchCore", readArgs) != 1)
                    {
                        ulong trailer = Probe("TemporalTypedReadBatchRootsCore", Addr(input), (ulong)bytes.Length,
                            Addr(types), 256, Addr(functions), 128, Addr(topology), 16, 2);
                        Assert.True(trailer != 0, $"{workload}/{pairs}: wire prefix/function/root directory rejected");
                        ulong tail = Probe("TemporalTypedReadMediumTrailer", Addr(input), (ulong)bytes.Length,
                            trailer, Read(topology, 0), Addr(header), Addr(names), 2304, Addr(locations), 32,
                            Addr(grants), 0, Addr(authorities), 0, Addr(relations), 0, Addr(designations), 0,
                            Addr(trusted), (ulong)binding.Length);
                        Assert.True(tail != 0, $"{workload}/{pairs}: wire medium trailer rejected at {trailer}");
                        Check("wire static medium", Probe("TemporalTypedMediumInit", Addr(table), 11,
                            Read(topology, 0), Read(header, 0), Addr(locations), Read(header, 1), 32,
                            Addr(grants), Read(header, 2), 0));
                        Check("wire dynamic medium", Probe("TemporalTypedDynamicInit", Addr(dynamicTable), 20,
                            Addr(table), 1, Addr(authorities), Read(header, 3), 0, 1));
                        throw new InvalidOperationException($"{workload}/{pairs}: wire subprobes passed but combined admission rejected");
                    }
                    Check("sites", Probe("TemporalTypedBuildSites", Addr(input), (ulong)bytes.Length,
                        Addr(types), Addr(functions), Addr(sites), (ulong)siteCells));
                    Check("relations", Probe("TemporalTypedVerifyMediumRelations", Addr(input), (ulong)bytes.Length,
                        Addr(types), Addr(functions), Addr(sites), Addr(topology), Addr(relations), Addr(work), 16,
                        Addr(table), Addr(dynamicTable), 0));
                    Check("intern", Probe("TemporalTypedInternInit", Addr(pool), (ulong)poolCells, 256,
                        Addr(input), (ulong)bytes.Length, Addr(types), Addr(layers), 128));
                    Check("effects", Probe("TemporalTypedInferMediumEffects", Addr(input), (ulong)bytes.Length,
                        Addr(types), Addr(functions), Addr(sites), Addr(flow), (ulong)flowCells,
                        Addr(origins), (ulong)originCells, Addr(effects), 128, Addr(pool)));
                    throw new InvalidOperationException($"{workload}/{pairs}: all admission probes passed, but no receipt issued");
                }
                if (paged)
                {
                    // Establish exact materialized history before the timed runs.
                    Admit();
                    Assert.Equal(1UL, runtime.Image.Invoke(prepareEntry, prepare.AsSpan()));
                    ulong baselineCount = runtime.Image.Invoke(scheduleEntry, schedule.AsSpan());
                    Assert.InRange(baselineCount, 1UL, (ulong)eventCapacity);
                    Assert.Equal(2UL, Read(states, 0));
                    Assert.Equal(expected, Read(states, 5));
                    long[] baselineRows = new long[checked((int)baselineCount * 39)];
                    Marshal.Copy(events, baselineRows, 0, baselineRows.Length);
                    const int windowCells = 128 * 39, ownerCells = 871, causalCells = 4096, scratchCells = 512;
                    nint control = Alloc(20), window = Alloc(windowCells), owner = Alloc(ownerCells),
                        causalArena = Alloc(causalCells), scratch = Alloc(scratchCells), memo = Alloc(25),
                        depScratch = Alloc(4 * 39), descriptorScratch = Alloc(8);
                    ulong Call(int function, ulong[] args) => runtime.Image.Invoke(function, args.AsSpan());
                    int init = Entry("MediumPagedInit"), causalInit = Entry("MediumCausalCompactIntervalInit"),
                        optimized = Entry("ScheduleMediumPagedVirtualOptimized"), resolveEntry = Entry("MediumPagedResolve"),
                        catchEntry = Entry("MediumPagedCausalCatchUp"), virtualCatch = Entry("MediumVirtualCausalCatchUpFused"),
                        ackEntry = Entry("MediumPagedAcknowledge"), virtualAck = Entry("MediumVirtualAcknowledge"),
                        reconstruct = Entry("MediumVirtualRow");
                    ulong[] controlArgs = [Addr(control), 20];
                    ulong[] causalArgs = [Addr(owner), ownerCells, Addr(causalArena), causalCells, 1, 3];
                    ulong[] optimizedArgs = [Addr(run), (ulong)fuel, Addr(states), 11, Addr(scalarQueue), 12, 1,
                        Addr(effect), 24, Addr(window), windowCells, Addr(control), 20, 128,
                        Addr(owner), ownerCells, Addr(causalArena), causalCells, Addr(memo), 25];
                    ulong[] resolveArgs = [Addr(control), 20, Addr(window), 0, 0, 0, 0];
                    ulong[] catchArgs = [Addr(control), 20, Addr(owner), ownerCells, Addr(causalArena), causalCells,
                        Addr(scratch), scratchCells, 0];
                    ulong[] virtualCatchArgs = [Addr(control), 20, Addr(owner), ownerCells, Addr(causalArena), causalCells];
                    ulong[] ackArgs = [Addr(control), 20, 0];
                    ulong[] rowArgs = [Addr(descriptorScratch), 8, 0, 0, 39];
                    int[] dependencyFields = [12, 14, 21, 22];
                    long[] copy = new long[windowCells], zeros = new long[25];
                    var descriptors = new List<(ulong First, ulong Last, long[] Cells)>();
                    nint OrdinaryRow(ulong ordinal) => events + checked((int)((ordinal - 1) * 39 * 8));
                    int FindDescriptor(ulong ordinal)
                    {
                        int lo = 0, hi = descriptors.Count - 1;
                        while (lo <= hi)
                        {
                            int mid = lo + (hi - lo) / 2;
                            var descriptor = descriptors[mid];
                            if (ordinal < descriptor.First) hi = mid - 1;
                            else if (ordinal > descriptor.Last) lo = mid + 1;
                            else return mid;
                        }
                        return -1;
                    }
                    nint Dependency(ulong ordinal, int slot)
                    {
                        if (ordinal == 0) return 0;
                        int index = FindDescriptor(ordinal);
                        if (index < 0) return OrdinaryRow(ordinal);
                        var descriptor = descriptors[index];
                        nint destination = depScratch + slot * 39 * 8;
                        Marshal.Copy(descriptor.Cells, 0, descriptorScratch, 8);
                        rowArgs[2] = ordinal - descriptor.First;
                        rowArgs[3] = Addr(destination);
                        Assert.Equal(1UL, Call(reconstruct, rowArgs));
                        return destination;
                    }
                    for (int sample = -2; sample < 7; sample++)
                    {
                        descriptors.Clear();
                        long before = GC.GetTotalAllocatedBytes(precise: true);
                        long start = Stopwatch.GetTimestamp();
                        Admit();
                        Assert.Equal(1UL, Call(prepareEntry, prepare));
                        Assert.Equal(1UL, Call(init, controlArgs));
                        Assert.Equal(1UL, Call(causalInit, causalArgs));
                        Marshal.Copy(zeros, 0, memo, 25);
                        double preparation = Ns(start);
                        ulong accepted = 0, ordinaryRows = 0, virtualRows = 0;
                        start = Stopwatch.GetTimestamp();
                        for (int attempts = 0; ; attempts++)
                        {
                            Assert.True(attempts <= eventCapacity);
                            ulong status = Call(optimized, optimizedArgs);
                            if (status == 2) break;
                            if (status == 4)
                            {
                                for (int slot = 0; slot < dependencyFields.Length; slot++)
                                {
                                    ulong dependency = Read(window, dependencyFields[slot]);
                                    Assert.True(dependency <= accepted);
                                    resolveArgs[3 + slot] = Addr(Dependency(dependency, slot));
                                }
                                status = Call(resolveEntry, resolveArgs);
                            }
                            ulong last = Read(control, 1), count = Read(control, 18);
                            Assert.True(last > accepted && last <= baselineCount && count == last - accepted);
                            ackArgs[2] = last;
                            if (status == 5)
                            {
                                Assert.InRange(count, 1UL, 128UL);
                                Assert.Equal(1UL, Call(catchEntry, catchArgs));
                                int cells = checked((int)count * 39);
                                Marshal.Copy(window, copy, 0, cells);
                                Marshal.Copy(copy, 0, OrdinaryRow(accepted + 1), cells);
                                ordinaryRows += count;
                                Assert.Equal(1UL, Call(ackEntry, ackArgs));
                            }
                            else
                            {
                                Assert.True(status is 6 or 7, $"Unexpected scheduler status {status}");
                                if (status == 6) Assert.Equal(1UL, Call(virtualCatch, virtualCatchArgs));
                                var descriptor = new long[8];
                                Marshal.Copy(window, descriptor, 0, 8);
                                Assert.Equal(accepted, unchecked((ulong)descriptor[1]));
                                Assert.Equal(count, unchecked((ulong)descriptor[2]));
                                descriptors.Add((accepted + 1, last, descriptor));
                                virtualRows += count;
                                // In-memory retention only, not a durable provider acknowledgement.
                                Assert.Equal(1UL, Call(virtualAck, ackArgs));
                            }
                            accepted = last;
                        }
                        double execution = Ns(start);
                        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                        Assert.Equal(baselineCount, accepted);
                        Assert.Equal(accepted, ordinaryRows + virtualRows);
                        Assert.Equal(accepted, Read(owner, 2));
                        Assert.Equal(accepted, Read(control, 1));
                        Assert.Equal(2UL, Read(states, 0));
                        Assert.Equal(expected, Read(states, 5));
                        // Outside the measured interval, compare every ordinary and reconstructed
                        // virtual row on the first warmup, not merely the final value.
                        if (sample == -2)
                        {
                            for (ulong ordinal = 1; ordinal <= accepted; ordinal++)
                            {
                                Marshal.Copy(Dependency(ordinal, 0), copy, 0, 39);
                                Assert.True(copy.AsSpan(0, 39).SequenceEqual(
                                    baselineRows.AsSpan(checked((int)(ordinal - 1) * 39), 39)),
                                    $"Paged history mismatch at {workload}/{pairs}/{ordinal}");
                            }
                        }
                        if (sample >= 0)
                        {
                            Console.WriteLine(FormattableString.Invariant($"program-suite,ubytec-self-hosted-paged-optimized,{workload},{pairs},{sample},{preparation:F0},{execution:F0},{accepted},{allocated},{reserved},{expected}"));
                            ulong payload = ordinaryRows * 39 * 8 + (ulong)descriptors.Count * 64;
                            ulong indexBytes = (867 + Read(owner, 866) * 4 + Read(causalArena, 1)) * 8;
                            Console.WriteLine(FormattableString.Invariant($"program-paged-history,{workload},{pairs},{sample},{ordinaryRows},{virtualRows},{descriptors.Count},{payload},{indexBytes},{Read(memo, 16)},{Read(memo, 24)}"));
                        }
                    }
                    continue;
                }
                for (int sample = -2; sample < 7; sample++)
                {
                        long start = Stopwatch.GetTimestamp();
                        Admit();
                        Assert.Equal(1UL, runtime.Image.Invoke(prepareEntry, prepare.AsSpan()));
                        double preparation = Ns(start);
                        start = Stopwatch.GetTimestamp();
                        ulong count = runtime.Image.Invoke(scheduleEntry, schedule.AsSpan());
                        double execution = Ns(start);
                        Assert.InRange(count, 1UL, (ulong)eventCapacity);
                        Assert.Equal(2UL, Read(states, 0)); // completed, not exhausted
                        Assert.Equal(expected, Read(states, 5));
                        Assert.Equal(count, Read(events, checked((int)((count - 1) * 39 + 4))));
                        if (sample >= 0)
                        {
                            if (workload == "gcd-program")
                                Console.WriteLine(FormattableString.Invariant($"finite-program,ubytec-self-hosted-materialized,{pairs},{sample},{preparation:F0},{execution:F0},{count},,{reserved},{expected}"));
                            Console.WriteLine(FormattableString.Invariant($"program-suite,ubytec-self-hosted-materialized,{workload},{pairs},{sample},{preparation:F0},{execution:F0},{count},,{reserved},{expected}"));
                        }
                }
            }
            finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
        }
    }

    // These intentionally use the common scalar profile: packed nibble
    // sorting and generated matrix elements are not array-memory tests.
    private static string GeneralProgramSource(string workload, int n) => workload switch
    {
        "packed-sort" => $$"""
            process Root = Main
            module (name:"packed-sort",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_uint64
                {
                    t_uint64 i 0;
                    t_uint64 checksum 123;
                    while @i < {{n}}UL;
                        checksum = (@checksum * 33UL + SortBlock(@i)) & 1048575UL;
                        ++i;
                    end;
                    return @checksum;
                }
                func SortBlock(t_uint64 blockIndex) -> t_uint64
                {
                    t_uint64 seed 0;
                    t_uint64 packed 0;
                    t_uint64 place 0;
                    t_uint64 pass 0;
                    t_uint64 j 0;
                    t_uint64 a 0;
                    t_uint64 b 0;
                    seed = 123UL + @blockIndex * 31UL;
                    place = 1UL;
                    while @j < 8UL;
                        seed = (@seed * 17UL + 13UL) & 255UL;
                        packed = @packed + (@seed / 16UL) * @place;
                        place = @place * 16UL;
                        ++j;
                    end;
                    while @pass < 7UL;
                        j = 0UL;
                        place = 1UL;
                        while @j < 7UL - @pass;
                            a = (@packed / @place) % 16UL;
                            b = (@packed / (@place * 16UL)) % 16UL;
                            if @a > @b;
                                packed = @packed + (@a - @b) * @place * 15UL;
                            end;
                            place = @place * 16UL;
                            ++j;
                        end;
                        ++pass;
                    end;
                    return @packed;
                }
            }
            """,
        "matrix-generated" => $$"""
            process Root = Main
            module (name:"matrix-generated",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_uint64
                {
                    t_uint64 i 0;
                    t_uint64 j 0;
                    t_uint64 checksum 123;
                    while @i < {{n}}UL;
                        j = 0UL;
                        while @j < {{n}}UL;
                            checksum = (@checksum * 33UL + Dot(@i, @j)) & 1048575UL;
                            ++j;
                        end;
                        ++i;
                    end;
                    return @checksum;
                }
                func Dot(t_uint64 i,t_uint64 j) -> t_uint64
                {
                    t_uint64 k 0;
                    t_uint64 total 0;
                    while @k < {{n}}UL;
                        total = @total + ((@i * 17UL + @k * 13UL + 3UL) % 31UL) * ((@k * 7UL + @j * 11UL + 5UL) % 29UL);
                        ++k;
                    end;
                    return @total;
                }
            }
            """,
        "mandelbrot-fixed" => $$"""
            process Root = Main
            module (name:"mandelbrot-fixed",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    t_int64 i 0;
                    t_int64 j 0;
                    t_int64 checksum 123;
                    while @i < {{n}}L;
                        j = 0L;
                        while @j < {{n}}L;
                            checksum = (@checksum * 33L + Escape(@j * 768L / {{n}}L - 512L, @i * 512L / {{n}}L - 256L)) & 1048575L;
                            ++j;
                        end;
                        ++i;
                    end;
                    return @checksum;
                }
                func Escape(t_int64 cx,t_int64 cy) -> t_int64
                {
                    t_int64 x 0;
                    t_int64 y 0;
                    t_int64 nextX 0;
                    t_int64 steps 0;
                    while @steps < 16L;
                        if @x * @x + @y * @y > 262144L;
                            break;
                        end;
                        nextX = (@x * @x - @y * @y) / 256L + @cx;
                        y = (2L * @x * @y) / 256L + @cy;
                        x = @nextX;
                        ++steps;
                    end;
                    return @steps;
                }
            }
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(workload))
    };

    private static ulong GeneralProgramOracle(string workload, int n)
    {
        ulong checksum = 123;
        void Add(ulong value) => checksum = (checksum * 33 + value) & 1048575;
        if (workload == "gcd-program")
        {
            for (int i = 0; i < n; i++)
                Add((ulong)System.Numerics.BigInteger.GreatestCommonDivisor(123 + i * 17 % 997, 101 + i * 29 % 991));
        }
        else if (workload == "packed-sort")
        {
            for (int i = 0; i < n; i++)
            {
                int seed = 123 + i * 31;
                var digits = new int[8];
                for (int j = 0; j < 8; j++)
                {
                    seed = (seed * 17 + 13) & 255;
                    digits[j] = seed / 16;
                }
                Array.Sort(digits);
                ulong packed = 0;
                for (int j = 0; j < 8; j++) packed |= (ulong)digits[j] << (4 * j);
                Add(packed);
            }
        }
        else if (workload == "matrix-generated")
        {
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                Add((ulong)Enumerable.Range(0, n).Sum(k => ((i * 17 + k * 13 + 3) % 31) * ((k * 7 + j * 11 + 5) % 29)));
        }
        else if (workload == "mandelbrot-fixed")
        {
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                long cx = j * 768 / n - 512, cy = i * 512 / n - 256, x = 0, y = 0;
                ulong count = 0;
                while (count < 16 && x * x + y * y <= 262144)
                {
                    (x, y) = ((x * x - y * y) / 256 + cx, 2 * x * y / 256 + cy);
                    count++;
                }
                Add(count);
            }
        }
        else throw new ArgumentOutOfRangeException(nameof(workload));
        return checksum;
    }
}
