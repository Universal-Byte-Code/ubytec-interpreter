using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Tests;

public sealed class PortableAffinePairTests
{
    private static PortableEntityTypeEntry I() => new(PrimitiveType.UInt64, TypeModifiers.None, 0);
    private static PortableTypedInstruction Push(ulong value) =>
        new(Op.Push, LiteralType: I(), LiteralBits: value);
    private static PortableTypedInstruction Scalar(byte opcode) => new(Op.Scalar, Opcode: opcode);
    private static PortableTypedInstruction Stack(byte opcode) => new(Op.Stack, Opcode: opcode);

    [Fact]
    public void MatrixPowerMatchesIndependentIterationForCoupledAndSingularTransforms()
    {
        var rng = new Random(55063);
        for (int trial = 0; trial < 96; trial++)
        {
            ulong a = unchecked((ulong)rng.NextInt64()), b = unchecked((ulong)rng.NextInt64());
            ulong c = unchecked((ulong)rng.NextInt64()), d = unchecked((ulong)rng.NextInt64());
            ulong e = unchecked((ulong)rng.NextInt64()), f = unchecked((ulong)rng.NextInt64());
            if (trial % 4 == 0) { a = 0; b = 0; }
            if (trial % 4 == 1) { a = 1; b = 1; d = 0; e = 1; }
            var transform = new PortableAffinePair(new(a,b,c), new(d,e,f));
            ulong x = unchecked((ulong)rng.NextInt64()), y = ulong.MaxValue;
            foreach (int n in new[] { 0,1,2,3,7,31,64,257 })
            {
                ulong ex = x, ey = y;
                for (int i = 0; i < n; i++)
                    (ex, ey) = (unchecked(a * ex + b * ey + c), unchecked(d * ex + e * ey + f));
                Assert.Equal((ex, ey), transform.Power((ulong)n).Apply(x,y));
            }
        }
        var increment = new PortableAffinePair(new(1,0,0), new(0,1,1));
        Assert.Equal((42UL, ulong.MaxValue), increment.Power(ulong.MaxValue).Apply(42,0));
    }

    private static PortableTypedRegionPlan Plan(params PortableTypedInstruction[] body)
    {
        var function = new PortableTypedFunction([], 0, I(),
            body.Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray());
        return new(function, new PortableTypedLexicalTopology(function));
    }

    [Fact]
    public void SymbolicCompilerRecognizesCoupledMixAndMatchesActualStackEvaluator()
    {
        // [x,i] -> [i,x] -> [i,33*x] -> [i,33*x+i]
        // -> [33*x+i,i] -> [33*x+i,i+1].
        var plan = Plan(Stack(0x14), Push(33), Scalar(0x22), Stack(0x16),
            Scalar(0x20), Stack(0x14), Scalar(0x25));
        Assert.True(plan.TryCompileAffinePairCycle(0, out var certificate));
        Assert.Equal(8, certificate.Period);
        Assert.Equal(3, certificate.PeakCells);
        Assert.Equal(3, certificate.ArithmeticOperations);
        Assert.Equal(new PortableAffinePair(new(33,1,0), new(0,1,1)), certificate.Transform);
        foreach (int n in new[] { 1,2,3,31,257,4096 })
        {
            var initial = new List<Operand> {
                RuntimeCellOperand.Typed(PrimitiveType.UInt64, 999),
                RuntimeCellOperand.Typed(PrimitiveType.UInt64, ulong.MaxValue),
                RuntimeCellOperand.Typed(PrimitiveType.UInt64, 17) };
            var expected = new List<Operand>(initial);
            for (int i = 0; i < n; i++)
            {
                int pc = 0;
                for (int j = 0; j < certificate.Period; j++)
                {
                    pc = plan.Apply(pc, expected, 4, out int? reentry);
                    Assert.Null(reentry);
                }
                Assert.Equal(0, pc);
            }
            var actual = new List<Operand>(initial);
            Assert.True(plan.TryApplyAffinePairCycle(0,n,actual,4,out long operations));
            Assert.Equal(3L*n,operations);
            Assert.Equal(expected.Select(RuntimeCellOperand.Scalar), actual.Select(RuntimeCellOperand.Scalar));
            Assert.Same(initial[0],actual[0]);
        }
    }

    [Fact]
    public void CoupledCycleMatchesEveryShortFuelCutAndPeriodicHistory()
    {
        var function = new PortableTypedFunction([], 0, I(),
            [Push(ulong.MaxValue), Push(17), Stack(0x14), Push(33),
             Scalar(0x22), Stack(0x16), Scalar(0x20), Stack(0x14), Scalar(0x25), new(Op.Jump, 2)]);
        foreach (int fuel in Enumerable.Range(1, 45).Concat(new[] {4095,4096,4097,4098,8195}))
        {
            var reference = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Verify, specializeRegions: false);
            using var expected = reference.Snapshot;
            var optimized = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Adaptive, regionalScalarPublication: true,
                regionalCertificates: true, regionalAffine: true, regionalAffineCycles: true,
                regionalAffinePairs: true);
            using var actual = optimized.Snapshot;
            Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
            Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
            Assert.True(PortableSnapshotResources.ReplayEquals(expected.Resources, actual.Resources));
            Assert.Equal(expected.Round, actual.Round);
            Assert.Equal(reference.Events.Count, optimized.Events.Count);
            var a = reference.Results[0];
            var b = optimized.Results[0];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.GetType(), b.Fault?.GetType());
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(8 * b.AffinePairCycleIterations, b.AffinePairCycleInstructions);
            if (fuel < 18) Assert.Equal(0L, b.AffinePairCycleInstructions);
            if (fuel == 8195)
            {
                Assert.Equal(8192L, b.AffinePairCycleInstructions);
                Assert.Equal(2L, b.AffinePairCycleIntervals);
            }
        }
        var disabled = PortableTypedTemporal.Run([function], [0], fuel: 128,
            causalMode: PortableLiveCausalMode.Adaptive, regionalScalarPublication: true,
            regionalCertificates: true, regionalAffine: true, regionalAffineCycles: true);
        using var snapshot = disabled.Snapshot;
        Assert.Equal(0L, disabled.Results[0].AffinePairCycleInstructions);
    }

    [Fact]
    public void NonlinearTrappingUnbalancedAndOutOfSuffixOperationsReject()
    {
        foreach (var plan in new[] {
            Plan(Scalar(0x22), Stack(0x13)),
            Plan(Push(0), Scalar(0x23)),
            Plan(Stack(0x12), Scalar(0x25)),
            Plan(Stack(0x12), Stack(0x12), Stack(0x13), Stack(0x13)),
            Plan(Stack(0x15), Scalar(0x25))
        })
            Assert.False(plan.TryCompileAffinePairCycle(0,out _));
    }

    [Fact]
    public void DynamicGuardsRejectWithoutMutation()
    {
        var plan = Plan(Stack(0x14), Push(33), Scalar(0x22), Stack(0x16),
            Scalar(0x20), Stack(0x14), Scalar(0x25));
        var publicValue = RuntimeCellOperand.Typed(PrimitiveType.UInt64, 9);
        var secret = RuntimeCellOperand.Typed(PrimitiveType.UInt64, 7, PortableEventVisibility.Secret);
        var wrongType = RuntimeCellOperand.Typed(PrimitiveType.Int64, 7);
        foreach (var (values, limit) in new (Operand[], int)[] {
            ([publicValue], 3),
            ([publicValue, publicValue], 2),
            ([publicValue, secret], 3),
            ([wrongType, publicValue], 3),
            ([wrongType, wrongType], 3)
        })
        {
            var stack = values.ToList();
            Assert.False(plan.TryApplyAffinePairCycle(0, 5, stack, limit, out long operations));
            Assert.Equal(0L, operations);
            Assert.Equal(values, stack.ToArray());
        }
    }
}
