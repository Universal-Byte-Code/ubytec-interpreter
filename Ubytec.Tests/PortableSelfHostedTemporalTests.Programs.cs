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
    public void FiniteGcdProgramComparison()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PROGRAM_BENCH") != "1") return;
        Console.WriteLine("finite-program,backend,pairs,sample,prepare_ns,execute_ns,events,managed_allocated_bytes,native_reserved_bytes,checksum");
        foreach (int pairs in new[] { 128, 512 })
        {
            string source = $$"""
                process Root = Main
                module (name:"finite-gcd",version:"0.1",author:"Ubytec")
                {
                    func Main() -> t_uint64
                    {
                        t_uint64 i 0
                        t_uint64 checksum 123
                        while @i < {{pairs}}UL
                            checksum = (@checksum * 33UL + Gcd(123UL + (@i * 17UL) % 997UL, 101UL + (@i * 29UL) % 991UL)) & 1048575UL
                            ++i
                        end
                        return @checksum
                    }
                    func Gcd(t_uint64 left,t_uint64 right) -> t_uint64
                    {
                        t_uint64 a 0
                        t_uint64 b 0
                        t_uint64 remainder 0
                        a = @left
                        b = @right
                        while @b != 0UL
                            remainder = @a % @b
                            a = @b
                            b = @remainder
                        end
                        return @a
                    }
                }
                """;
            var batch = PortableTypedProcessSource.Compile(source);
            var original = PortableTypedBinary.DecodeModule(batch.Image);
            // The common-medium scheduler requires an admitted medium.
            // No program instruction can access this unused resource.
            var medium = new PortableTypedProcessMedium("M", [new("Unused", 0)], []);
            var plan = original with { Topology = original.Topology! with { Media = [medium] } };
            byte[] bytes = PortableTypedBinary.EncodePayload(plan);
            byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
            ulong expected = 123;
            for (int i = 0; i < pairs; i++)
            {
                ulong gcd = (ulong)System.Numerics.BigInteger.GreatestCommonDivisor(
                    123 + i * 17 % 997, 101 + i * 29 % 991);
                expected = (expected * 33 + gcd) & 1048575;
            }
            int fuel = pairs * 512 + 1024, eventCapacity = fuel + 128;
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
                    sites = Alloc(512), pool = Alloc(512), layers = Alloc(128), work = Alloc(16),
                    flow = Alloc(32768), origins = Alloc(65536), effects = Alloc(128),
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
                    Addr(dynamicTable), 20, Addr(queue), 1, 1, 1, 1, Addr(sites), 512, Addr(pool), 512, 32,
                    Addr(layers), 128, Addr(work), 16, Addr(flow), 32768, Addr(origins), 65536,
                    Addr(effects), 128, Addr(receipt), 18];
                ulong[] prepare = [Addr(receipt), 18, Addr(run), 11, 2, 16, 2,
                    Addr(frames), 13, Addr(arena), 100, Addr(loans), 18, Addr(operands), 1028];
                ulong[] schedule = [Addr(run), (ulong)fuel, Addr(states), 11, Addr(scalarQueue), 12, 1,
                    Addr(effect), 24, Addr(events), (ulong)(39 * eventCapacity)];
                double Ns(long start) => Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                int entry = batch.Entries[0];
                for (int sample = -2; sample < 7; sample++)
                for (int variant = 0; variant < 2; variant++)
                {
                    bool native = (variant + sample + 2) % 2 == 0;
                    if (native)
                    {
                        long start = Stopwatch.GetTimestamp();
                        Assert.Equal(1UL, runtime.Image.Invoke(admitEntry, admit.AsSpan()));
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
                            Console.WriteLine(FormattableString.Invariant($"finite-program,ubytec-self-hosted-materialized,{pairs},{sample},{preparation:F0},{execution:F0},{count},,{reserved},{expected}"));
                    }
                    else
                    {
                        long before = GC.GetTotalAllocatedBytes(precise: true);
                        long start = Stopwatch.GetTimestamp();
                        var managed = PortableTypedTemporal.Run(plan.Functions, [entry], fuel: fuel,
                            maxDepth: 2, maxStack: 64, causalMode: PortableLiveCausalMode.Adaptive,
                            regionalScalarPublication: true, regionalCertificates: true,
                            regionalAffine: true, regionalAffineCycles: true, regionalAffinePairs: true);
                        double elapsed = Ns(start);
                        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                        using var snapshot = managed.Snapshot;
                        var result = Assert.Single(managed.Results);
                        Assert.Null(result.Fault);
                        Assert.Equal(expected, unchecked((ulong)result.Value!.Value.Bits));
                        if (sample >= 0)
                            Console.WriteLine(FormattableString.Invariant($"finite-program,ubytec-dotnet-temporal,{pairs},{sample},,{elapsed:F0},{managed.Events.Count},{allocated},,{expected}"));
                    }
                }
            }
            finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
        }
    }
}
