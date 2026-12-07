using System.Diagnostics;
using System.Text;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableAffineX64Tests
{
    private static PortableEntityTypeEntry I() => new(PrimitiveType.UInt64, TypeModifiers.None, 0);
    private static PortableTypedInstruction Push(ulong value) =>
        new(Op.Push, LiteralType: I(), LiteralBits: value);
    private static PortableTypedInstruction Scalar(byte opcode) => new(Op.Scalar, Opcode: opcode);
    private static PortableTypedInstruction Stack(byte opcode) => new(Op.Stack, Opcode: opcode);

    private static PortableTypedRegionPlan Plan(params PortableTypedInstruction[] body)
    {
        var function = new PortableTypedFunction([], 0, I(),
            body.Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray());
        return new(function, new PortableTypedLexicalTopology(function));
    }

    private static PortableTypedRegionPlan PairPlan(ulong a) =>
        Plan(Stack(0x14), Push(a), Scalar(0x22), Stack(0x16),
            Scalar(0x20), Stack(0x14), Scalar(0x25));

    [Fact]
    public void NativeLoweringUsesExactCertifiedScalarAndPairTransforms()
    {
        var scalar = Plan(Push(ulong.MaxValue), Scalar(0x22), Push(17), Scalar(0x20));
        var rng = new Random(55064);
        var body = new StringBuilder();
        var expected = new List<long>();
        foreach (ulong multiplier in new[] { 0UL, 1UL, 33UL, ulong.MaxValue, 0xFEDCBA9876543210UL })
        {
            var pair = PairPlan(multiplier);
            foreach (int n in new[] { 1, 2, 31, 257, 4096 })
            {
                ulong x = unchecked((ulong)rng.NextInt64()), y = ulong.MaxValue;
                Assert.True(pair.TryLowerAffineX64Cycle(0, n, true, out var native));
                Assert.Equal(8L * n, native.SemanticInstructions);
                Assert.Equal(3, native.PeakCells);
                Assert.Equal(2, native.Inputs);
                Assert.Equal(PrimitiveType.UInt64, native.Type);
                ulong ex = x, ey = y;
                for (int i = 0; i < n; i++)
                    (ex, ey) = (unchecked(multiplier * ex + ey), unchecked(ey + 1));
                body.AppendLine($"mov r8, 0x{x:X16}\nmov r9, 0x{y:X16}");
                body.Append(native.EmitBody());
                body.AppendLine("push rax\npush rdx\npush r8\npush r9");
                expected.AddRange(new[] { unchecked((long)ex), unchecked((long)ey),
                    unchecked((long)x), unchecked((long)y) });
                Assert.True(scalar.TryLowerAffineX64Cycle(0, n, false, out var scalarNative));
                Assert.Equal(5L * n, scalarNative.SemanticInstructions);
                Assert.Equal(1, scalarNative.Inputs);
                ex = x;
                for (int i = 0; i < n; i++) ex = unchecked(0UL - ex + 17);
                body.AppendLine($"mov r8, 0x{x:X16}\nmov r9, 0x{y:X16}");
                body.Append(scalarNative.EmitBody());
                body.AppendLine("push rax\npush rdx");
                expected.AddRange(new[] { unchecked((long)ex), unchecked((long)y) });
            }
        }
        Assert.Equal(expected.ToArray(), NativeStack.Run(body.ToString(), expected.Count));
    }

    [Fact]
    public void NativeLoweringRejectsNonlinearTrappingOrInvalidExtent()
    {
        Assert.False(PairPlan(33).TryLowerAffineX64Cycle(0, 0, true, out _));
        Assert.False(PairPlan(33).TryLowerAffineX64Cycle(1, 2, true, out _));
        Assert.False(Plan(Scalar(0x22), Stack(0x13)).TryLowerAffineX64Cycle(0, 2, true, out _));
        Assert.False(Plan(Push(0), Scalar(0x23)).TryLowerAffineX64Cycle(0, 2, false, out _));
    }

    // Resident arithmetic-only comparison. Installation, managed/native
    // transition, and mathematical power compilation are measured separately.
    // This does NOT measure temporal execution or journal admission.
    [Fact]
    public void ResidentAffineNativeKernelComparison()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_AFFINE_NATIVE_BENCH") != "1") return;
        const int iterations = 4096, calls = 2048, pairs = 24;
        var plan = PairPlan(33);
        var compileStart = Stopwatch.GetTimestamp();
        Assert.True(plan.TryLowerAffineX64Cycle(0, iterations, true, out var native));
        string emitted = native.EmitBody();
        long compileTicks = Stopwatch.GetTimestamp() - compileStart;
        var assembly = """
            scalar:
                mov r8, [rsp + 16]
                mov r9, [rsp + 8]
                mov ecx, 4096
            .loop:
                imul r8, r8, 33
                add r8, r9
                inc r9
                dec ecx
                jnz .loop
                mov rax, r8
                xor rax, r9
                ret
            affine:
                mov r8, [rsp + 16]
                mov r9, [rsp + 8]
            """ + "\n" + emitted + "xor rax, rdx\nret\n";
        var installStart = Stopwatch.GetTimestamp();
        using var resident = new NativeStack.Resident(new PortableX64Compilation(
            assembly, ["scalar", "affine"], [], []));
        long installTicks = Stopwatch.GetTimestamp() - installStart;
        ulong expected = 0;
        var arguments = new ulong[2];
        for (int i = 0; i < calls; i++)
        {
            ulong x = (ulong)i, y = unchecked(ulong.MaxValue - (ulong)i);
            for (int j = 0; j < iterations; j++)
                (x,y) = (unchecked(33 * x + y), unchecked(y + 1));
            expected = unchecked(expected + (x ^ y));
        }
        ulong Run(int entry)
        {
            ulong checksum = 0;
            for (int i = 0; i < calls; i++)
            {
                arguments[0] = (ulong)i;
                arguments[1] = unchecked(ulong.MaxValue - (ulong)i);
                checksum = unchecked(checksum + resident.Invoke(entry, arguments.AsSpan()));
            }
            return checksum;
        }
        Assert.Equal(expected, Run(0));
        Assert.Equal(expected, Run(1));
        double ToNs(long ticks) => ticks * (1e9 / Stopwatch.Frequency);
        Console.WriteLine(FormattableString.Invariant(
            $"affine_native_install,{ToNs(compileTicks):F1},{ToNs(installTicks):F1},{iterations},{calls}"));
        var ratios = new double[pairs];
        for (int i = 0; i < pairs; i++)
        {
            long Measure(int entry)
            {
                long start = Stopwatch.GetTimestamp();
                ulong actual = Run(entry);
                long elapsed = Stopwatch.GetTimestamp() - start;
                Assert.Equal(expected, actual);
                return elapsed;
            }
            long baseline, candidate;
            if ((i & 1) == 0) { baseline = Measure(0); candidate = Measure(1); }
            else { candidate = Measure(1); baseline = Measure(0); }
            ratios[i] = (double)candidate / baseline;
            Console.WriteLine(FormattableString.Invariant(
                $"affine_native_pair,{i},{ToNs(baseline)/calls:F3},{ToNs(candidate)/calls:F3},{ratios[i]:F6}"));
        }
        Array.Sort(ratios);
        Console.WriteLine(FormattableString.Invariant(
            $"affine_native_summary,{pairs},{iterations},{calls},{(ratios[11]+ratios[12])/2:F6}"));
    }
}
