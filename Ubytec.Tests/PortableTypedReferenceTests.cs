using Ubytec.Language.Portable;
using Ubytec.Language.Operations;
using RegionalOperand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedReferenceTests
{
    private static PortableEntityTypeEntry I(int depth = 0, TypeModifiers modifiers = TypeModifiers.None) =>
        new(PrimitiveType.Int64, modifiers, depth);
    private static PortableTypedInstruction Number(ulong bits) => new(Op.Push, LiteralType: I(), LiteralBits: bits);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinarySlotAndLocalWorkspaceMatchReferenceAtEveryFuelCut(bool parallel)
    {
        var function = new PortableTypedFunction([I()], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Nop), new(Op.Designate, 0),
                new(Op.Nop), new(Op.Evaluate), new(Op.Nop), new(Op.Return)]);
        int[] entries = parallel ? [0, 0] : [0];
        for (int fuel = 1; fuel <= function.Code.Count + 1; fuel++)
        {
            var reference = PortableTypedTemporal.Run([function], entries, fuel: fuel, parallel: parallel,
                causalMode: PortableLiveCausalMode.Verify, specializeRegions: false);
            using var expected = reference.Snapshot;
            var optimized = PortableTypedTemporal.Run([function], entries, fuel: fuel, parallel: parallel,
                causalMode: PortableLiveCausalMode.Verify);
            using var actual = optimized.Snapshot;
            Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
            Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
            Assert.True(PortableSnapshotResources.ReplayEquals(expected.Resources, actual.Resources));
            Assert.Equal(expected.Round, actual.Round);
            for (int i = 0; i < entries.Length; i++)
            {
                var a = reference.Results[i];
                var b = optimized.Results[i];
                Assert.Equal(a.Value, b.Value);
                Assert.Equal(a.RemainingFuel, b.RemainingFuel);
                Assert.Equal(a.Fault?.GetType(), b.Fault?.GetType());
                Assert.Equal(a.Fault?.Message, b.Fault?.Message);
                if (fuel == function.Code.Count + 1)
                {
                    Assert.True(b.OrdinaryTurnReceipts > 0);
                    Assert.Equal(41L, b.Value!.Value.Bits);
                }
            }
        }
    }

    [Fact]
    public void CanonicalNopPrefixIsBoundedByBudgetAndNonNopInstructions()
    {
        var function = new PortableTypedFunction([], 0, I(),
            [new(Op.Nop), new(Op.Nop), new(Op.Nop), Number(41), new(Op.Nop), new(Op.Return)]);
        var plan = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function));
        Assert.Equal(3, plan.GetCanonicalNopPrefix(0, 256));
        Assert.Equal(2, plan.GetCanonicalNopPrefix(0, 2));
        Assert.Equal(2, plan.GetCanonicalNopPrefix(1, 256));
        Assert.Equal(0, plan.GetCanonicalNopPrefix(3, 256));
        Assert.Equal(0, plan.GetCanonicalNopPrefix(4, 256));
        Assert.Equal(0, plan.GetCanonicalNopPrefix(-1, 256));
        Assert.Equal(0, plan.GetCanonicalNopPrefix(function.Code.Count, 256));
        Assert.Equal(0, plan.GetCanonicalNopPrefix(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.GetCanonicalNopPrefix(0, -1));

        var disabled = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function),
            recurrentRegions: false);
        Assert.Equal(0, disabled.GetCanonicalNopPrefix(0, 256));

        // Construct a diagnostic plan without admitting this noncanonical
        // instruction to the executor. A decoded NOP kind is not enough.
        var noncanonical = function with
        {
            Code = [new(Op.Nop), new(Op.Nop, 1), new(Op.Nop), Number(41), new(Op.Return)]
        };
        var malformed = new PortableTypedRegionPlan(noncanonical, new PortableTypedLexicalTopology(noncanonical));
        Assert.Equal(1, malformed.GetCanonicalNopPrefix(0, 256));
        Assert.Equal(0, malformed.GetCanonicalNopPrefix(1, 256));
    }

    [Fact]
    public void CertifiedPrefixMemoMatchesScansAcrossCollisionsAndFuelCuts()
    {
        var code = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 70)
            .Concat(Enumerable.Range(0, 40).SelectMany(i => new[]
                { Number((ulong)i), new PortableTypedInstruction(Op.Scalar, Opcode: 0x20) }))
            .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray();
        var function = new PortableTypedFunction([], 0, I(), code);
        var plan = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function));
        foreach (int pc in Enumerable.Range(-1, code.Length + 2).Concat(Enumerable.Range(0, code.Length).Reverse()))
            foreach (int budget in new[] { 0, 1, 2, 31, 32, 63, 128, 256 })
            {
                var certified = plan.GetCertifiedPrefixes(pc, budget);
                Assert.Equal(plan.GetCanonicalNopPrefix(pc, budget), certified.Nop);
                Assert.Equal(plan.GetPublicScalarPrefix(pc, budget), certified.Scalar);
            }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RegionalCertificatesReuseExactResidentProofWithoutChangingReplay(bool scalar)
    {
        var code = new List<PortableTypedInstruction>();
        if (scalar) code.Add(Number(1));
        int target = code.Count;
        for (int i = 0; i < 48; ++i)
        {
            code.Add(scalar ? Number(2) : new(Op.Nop));
            code.Add(scalar ? new(Op.Scalar, Opcode: 0x20) : new(Op.Nop));
        }
        code.Add(new(Op.Jump, target));
        var function = new PortableTypedFunction([], 0, I(), code);
        foreach (int fuel in new[] { 1, 2, 95, 96, 97, 98, 99, 194, 195, 196, 197, 1024, 4096 })
        {
            var reference = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Verify, specializeRegions: false);
            using var expected = reference.Snapshot;
            var optimized = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Adaptive, regionalNopPublication: !scalar,
                regionalScalarPublication: scalar, regionalCertificates: true);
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
            if (fuel == 4096)
            {
                Assert.True(b.RegionalCertificateHits > 20);
                Assert.True(b.RegionalCertificateMisses > 0);
                Assert.Equal(scalar ? b.VirtualScalarIntervals : b.VirtualNopIntervals,
                    b.RegionalCertificateHits + b.RegionalCertificateMisses);
            }
        }
    }

    [Fact]
    public void CanonicalNopPrefixDoesNotCrossControlOrLexicalEntryBoundaries()
    {
        var loop = new PortableTypedFunction([], 0, I(),
            [new(Op.Nop), new(Op.Nop), new(Op.Nop), new(Op.Jump, 2)]);
        var control = new PortableTypedRegionPlan(loop, new PortableTypedLexicalTopology(loop));
        Assert.Equal(1, control.GetCanonicalNopPrefix(0, 256));
        Assert.Equal(0, control.GetCanonicalNopPrefix(1, 256));
        Assert.Equal(1, control.GetCanonicalNopPrefix(2, 256));
        Assert.Equal(0, control.GetCanonicalNopPrefix(3, 256));

        var scoped = new PortableTypedFunction([], 0, I(),
            [new(Op.Nop), new(Op.Nop), new(Op.Nop), new(Op.Nop), Number(41), new(Op.Return)],
            new PortableTypedLexicalLayout(
                Enumerable.Range(0, 6).Select(i => (IReadOnlyList<int>)(i is 2 or 3 ? new[] {-1, 2} : new[] {-1})).ToArray(),
                [], []));
        var lexical = new PortableTypedRegionPlan(scoped, new PortableTypedLexicalTopology(scoped));
        Assert.Equal(1, lexical.GetCanonicalNopPrefix(0, 256));
        Assert.Equal(0, lexical.GetCanonicalNopPrefix(1, 256));
        Assert.Equal(1, lexical.GetCanonicalNopPrefix(2, 256));
        Assert.Equal(0, lexical.GetCanonicalNopPrefix(3, 256));
    }

    [Fact]
    public void CanonicalNopPrefixRespectsCoordinatorObservationBudgetWithoutPublishing()
    {
        var function = new PortableTypedFunction([], 0, I(),
            [new(Op.Nop), new(Op.Nop), new(Op.Nop), new(Op.Nop), Number(41), new(Op.Return)]);
        var plan = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function));
        using var c = new PortableTemporalCoordinator();
        var context = c.CreateContext();
        c.QueueAdmission(new(1, 3, PortableAdmissionKind.CancelContext, context.Ordinal));
        var budget = c.GetExclusiveTypedRegionBudget(context, 256, 100);
        Assert.Equal(2, plan.GetCanonicalNopPrefix(0, budget));
        Assert.Equal(1, plan.GetCanonicalNopPrefix(0, c.GetExclusiveTypedRegionBudget(context, 256, 1)));
        Assert.Equal(0UL, c.Round);
        Assert.Single(c.Events);
        Assert.Empty(c.Journal);
        c.CreateContext();
        Assert.Equal(0, plan.GetCanonicalNopPrefix(0, c.GetExclusiveTypedRegionBudget(context, 256, 100)));
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    [InlineData((int)PortableLiveCausalMode.Disabled)]
    public void ExclusiveNopIntervalsPreserveScalarReplayAtFuelCuts(int modeValue)
    {
        var mode = (PortableLiveCausalMode)modeValue;
        var loop = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray());
        foreach (int fuel in new[] { 1, 2, 3, 4, 95, 96, 97, 98, 99, 194, 195, 196, 197, 1024 })
        {
            var baseline = PortableTypedTemporal.Run([loop], [0], fuel: fuel, causalMode: mode);
            using var expected = baseline.Snapshot;
            var optimized = PortableTypedTemporal.Run([loop], [0], fuel: fuel, causalMode: mode,
                regionalNopExecution: true);
            using var actual = optimized.Snapshot;
            Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
            Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
            Assert.True(PortableSnapshotResources.ReplayEquals(expected.Resources, actual.Resources));
            Assert.Equal(expected.Round, actual.Round);
            Assert.Equal(baseline.Events.Count, optimized.Events.Count);
            Assert.Equal(baseline.IndexedCausalEvents, optimized.IndexedCausalEvents);
            var a = baseline.Results[0];
            var b = optimized.Results[0];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.GetType(), b.Fault?.GetType());
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(a.HotRegionContinuations, b.HotRegionContinuations);
            Assert.Equal(a.CausalRegionContinuations, b.CausalRegionContinuations);
            Assert.Equal(0L, a.RegionalNopInstructions);
            Assert.InRange(b.RegionalNopInstructions, 0L, (long)fuel);
            if (fuel == 1024)
            {
                Assert.True(b.RegionalNopIntervals > 0);
                Assert.True(b.RegionalNopInstructions > b.RegionalNopIntervals);
            }
        }
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    [InlineData((int)PortableLiveCausalMode.Disabled)]
    public void VirtualNopExecutionPreservesExactFuelPrefixes(int modeValue)
    {
        var mode = (PortableLiveCausalMode)modeValue;
        var loop = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray());
        foreach (int fuel in new[] { 1, 2, 3, 4, 31, 32, 33, 95, 96, 97, 98, 99, 194, 195, 196, 197, 1024 })
        {
            var baseline = PortableTypedTemporal.Run([loop], [0], fuel: fuel, causalMode: PortableLiveCausalMode.Verify);
            using var expected = baseline.Snapshot;
            var optimized = PortableTypedTemporal.Run([loop], [0], fuel: fuel, causalMode: mode,
                regionalNopPublication: true);
            using var actual = optimized.Snapshot;
            Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
            Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
            Assert.True(PortableSnapshotResources.ReplayEquals(expected.Resources, actual.Resources));
            Assert.Equal(expected.Round, actual.Round);
            Assert.Equal(baseline.Events.Count, optimized.Events.Count);
            var a = baseline.Results[0];
            var b = optimized.Results[0];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.GetType(), b.Fault?.GetType());
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            if (mode == PortableLiveCausalMode.Adaptive && fuel == 1024)
            {
                Assert.True(b.VirtualNopIntervals > 0);
                Assert.True(b.VirtualNopInstructions > b.VirtualNopIntervals);
            }
            if (mode != PortableLiveCausalMode.Adaptive)
                Assert.Equal(0L, b.VirtualNopInstructions);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VirtualScalarRegionsMatchEveryFuelCutAndPreciseTrap(bool trap)
    {
        var code = new List<PortableTypedInstruction> { Number(1) };
        for (int i = 0; i < 32; ++i)
        {
            code.Add(Number(trap && i == 16 ? 0UL : 2UL));
            code.Add(new(Op.Scalar, Opcode: trap && i == 16 ? (byte)0x23 : (byte)0x20));
        }
        code.Add(new(Op.Nop));
        code.Add(new(Op.Return));
        var function = new PortableTypedFunction([], 0, I(), code);
        for (int fuel = 1; fuel <= code.Count + 1; ++fuel)
        {
            var reference = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Verify, specializeRegions: false);
            using var expected = reference.Snapshot;
            var optimized = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Adaptive, regionalScalarPublication: true);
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
            if (!trap && fuel == code.Count + 1)
            {
                Assert.Null(b.Fault);
                Assert.Equal(65L, b.Value!.Value.Bits);
                Assert.True(b.VirtualScalarInstructions >= 60);
                Assert.True(b.VirtualScalarIntervals > 0);
            }
        }
    }

    [Fact]
    public void AffineCompilerMatchesScalarEvaluatorAtEveryPrefixAndRejectsUnsafeGuards()
    {
        var random = new Random(5506);
        for (int trial = 0; trial < 24; ++trial)
        {
            var code = new List<PortableTypedInstruction>();
            if ((trial & 1) != 0) code.Add(new(Op.Scalar, Opcode: 0x22));
            for (int i = 0; i < 16; ++i)
            {
                if (i % 3 == 0)
                    code.Add(new(Op.Scalar, Opcode: new byte[] { 0x25, 0x26, 0x27, 0x33 }[random.Next(4)]));
                else
                {
                    code.Add(Number(unchecked((ulong)random.NextInt64())));
                    code.Add(new(Op.Scalar, Opcode: (byte)(0x20 + random.Next(3))));
                }
                if (i % 4 == 0) code.Add(new(Op.Nop));
            }
            code.Add(new(Op.Nop));
            code.Add(new(Op.Return));
            var function = new PortableTypedFunction([], 0, I(), code);
            var plan = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function));
            int accepted = 0;
            for (int count = 2; count < code.Count - 1; ++count)
            {
                ulong x = unchecked((ulong)random.NextInt64());
                var initial = new List<RegionalOperand> {
                    RuntimeCellOperand.Typed(PrimitiveType.Int64, ulong.MaxValue),
                    RuntimeCellOperand.Typed(PrimitiveType.Int64, x) };
                var expected = new List<RegionalOperand>(initial);
                var actual = new List<RegionalOperand>(initial);
                Assert.True(plan.TryApplyPublicScalarInterval(0, count, expected, 4));
                if (!plan.TryApplyAffineInterval(0, count, actual, 4, out int operations))
                {
                    Assert.Equal(initial, actual);
                    continue;
                }
                accepted++;
                Assert.True(operations >= 2);
                Assert.Equal(expected.Select(RuntimeCellOperand.Scalar), actual.Select(RuntimeCellOperand.Scalar));
                // Secret/wrong type/insufficient stack must not mutate the scratch.
                var secret = new List<RegionalOperand> {
                    RuntimeCellOperand.Typed(PrimitiveType.Int64, x, PortableEventVisibility.Secret),
                    RuntimeCellOperand.Typed(PrimitiveType.Int64, x, PortableEventVisibility.Secret) };
                var before = secret.ToArray();
                Assert.False(plan.TryApplyAffineInterval(0, count, secret, 4, out _));
                Assert.Equal(before, secret.ToArray());
                var empty = new List<RegionalOperand>();
                Assert.False(plan.TryApplyAffineInterval(0, count, empty, 4, out _));
                Assert.Empty(empty);
                var bounded = new List<RegionalOperand>(initial);
                Assert.False(plan.TryApplyAffineInterval(0, count, bounded, 1, out _));
                Assert.Equal(initial, bounded);
            }
            Assert.True(accepted > 12);
        }
        var trapping = new PortableTypedFunction([], 0, I(),
            [Number(1), new(Op.Scalar, Opcode: 0x20), Number(0),
             new(Op.Scalar, Opcode: 0x23), new(Op.Nop), new(Op.Return)]);
        var trapPlan = new PortableTypedRegionPlan(trapping, new PortableTypedLexicalTopology(trapping));
        var input = new List<RegionalOperand> { RuntimeCellOperand.Typed(PrimitiveType.Int64, 42) };
        Assert.False(trapPlan.TryApplyAffineInterval(0, 4, input, 4, out _));
        Assert.Equal(42UL, RuntimeCellOperand.Bits(Assert.Single(input)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AffineRegionalExecutionPreservesEveryFuelPrefix(bool trap)
    {
        var code = new List<PortableTypedInstruction> { Number(ulong.MaxValue) };
        for (int i = 0; i < 24; ++i)
        {
            code.Add(Number(trap && i == 16 ? 0UL : (ulong)(i + 2)));
            code.Add(new(Op.Scalar, Opcode: trap && i == 16 ? (byte)0x23 : (byte)(0x20 + i % 3)));
            code.Add(new(Op.Scalar, Opcode: 0x27));
        }
        code.Add(new(Op.Nop));
        code.Add(new(Op.Return));
        var function = new PortableTypedFunction([], 0, I(), code);
        for (int fuel = 1; fuel <= code.Count + 1; ++fuel)
        {
            var reference = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Verify, specializeRegions: false);
            using var expected = reference.Snapshot;
            var optimized = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Adaptive, regionalScalarPublication: true,
                regionalCertificates: true, regionalAffine: true);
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
            if (!trap && fuel == code.Count + 1)
            {
                Assert.Null(b.Fault);
                Assert.True(b.AffineArithmeticOperations >= 40);
                Assert.True(b.AffineIntervals > 0);
            }
        }
    }

    [Fact]
    public void AffineCyclePowerMatchesRepeatedCompositionAndDegenerateCases()
    {
        var random = new Random(55062);
        foreach (ulong a in new[] { 0UL, 1UL, 2UL, 33UL, ulong.MaxValue })
            foreach (ulong b in new[] { 0UL, 1UL, 17UL, ulong.MaxValue })
                foreach (ulong iterations in new[] { 0UL, 1UL, 2UL, 3UL, 31UL, 64UL, 257UL })
                {
                    ulong x = unchecked((ulong)random.NextInt64());
                    ulong expected = x;
                    for (ulong i = 0; i < iterations; i++) expected = unchecked(a * expected + b);
                    var power = PortableTypedRegionPlan.PowerAffine(a, b, iterations);
                    Assert.Equal(expected, unchecked(power.A * x + power.B));
                }
        Assert.Equal((1UL, unchecked(17UL * ulong.MaxValue)),
            PortableTypedRegionPlan.PowerAffine(1, 17, ulong.MaxValue));
        Assert.Equal((0UL, 17UL), PortableTypedRegionPlan.PowerAffine(0, 17, ulong.MaxValue));
    }

    [Fact]
    public void AffineCycleCompilerMatchesRepeatedScalarBodyAndGuardsStack()
    {
        var function = new PortableTypedFunction([], 0, I(),
            [Number(1), Number(33), new(Op.Scalar, Opcode: 0x22), Number(17),
             new(Op.Scalar, Opcode: 0x20), new(Op.Scalar, Opcode: 0x27), new(Op.Jump, 1)]);
        var plan = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function));
        Assert.Equal(0, plan.GetAffineCyclePeriod(0));
        Assert.Equal(6, plan.GetAffineCyclePeriod(1));
        Assert.Equal(0, plan.GetAffineCyclePeriod(2));
        foreach (int iterations in new[] { 1, 2, 3, 64, 257, 1024 })
        {
            var initial = new List<RegionalOperand> {
                RuntimeCellOperand.Typed(PrimitiveType.Int64, 42),
                RuntimeCellOperand.Typed(PrimitiveType.Int64, ulong.MaxValue) };
            var expected = new List<RegionalOperand>(initial);
            var actual = new List<RegionalOperand>(initial);
            for (int i = 0; i < iterations; i++)
                Assert.True(plan.TryApplyPublicScalarInterval(1, 5, expected, 3));
            Assert.True(plan.TryApplyAffineCycle(1, 6, iterations, actual, 3, out long operations));
            Assert.Equal(3L * iterations, operations);
            Assert.Equal(expected.Select(RuntimeCellOperand.Scalar), actual.Select(RuntimeCellOperand.Scalar));
            var bounded = new List<RegionalOperand>(initial);
            Assert.False(plan.TryApplyAffineCycle(1, 6, iterations, bounded, 2, out _));
            Assert.Equal(initial.ToArray(), bounded.ToArray());
            var secret = new List<RegionalOperand> {
                RuntimeCellOperand.Typed(PrimitiveType.Int64, 42, PortableEventVisibility.Secret) };
            var before = secret.ToArray();
            Assert.False(plan.TryApplyAffineCycle(1, 6, iterations, secret, 3, out _));
            Assert.Equal(before, secret.ToArray());
        }
        var nonaffine = function with { Code = [Number(1), Number(33), new(Op.Scalar, Opcode: 0x23),
            Number(17), new(Op.Scalar, Opcode: 0x20), new(Op.Jump, 1)] };
        var rejected = new PortableTypedRegionPlan(nonaffine, new PortableTypedLexicalTopology(nonaffine));
        Assert.Equal(0, rejected.GetAffineCyclePeriod(1));
    }

    [Fact]
    public void AffineCycleExecutionPreservesReplayAtAllShortFuelCutsAndQuantumBoundaries()
    {
        var function = new PortableTypedFunction([], 0, I(),
            [Number(ulong.MaxValue), Number(33), new(Op.Scalar, Opcode: 0x22), Number(17),
             new(Op.Scalar, Opcode: 0x20), new(Op.Scalar, Opcode: 0x27), new(Op.Jump, 1)]);
        foreach (int fuel in Enumerable.Range(1, 40).Concat(new[] { 4094, 4095, 4096, 4097, 8193 }))
        {
            var reference = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Verify, specializeRegions: false);
            using var expected = reference.Snapshot;
            var optimized = PortableTypedTemporal.Run([function], [0], fuel: fuel,
                causalMode: PortableLiveCausalMode.Adaptive, regionalScalarPublication: true,
                regionalCertificates: true, regionalAffine: true, regionalAffineCycles: true);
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
            Assert.Equal(6 * b.AffineCycleIterations, b.AffineCycleInstructions);
            if (fuel < 13) Assert.Equal(0L, b.AffineCycleInstructions);
            if (fuel == 8193)
            {
                Assert.True(b.AffineCycleInstructions >= 8180);
                Assert.InRange(b.AffineCycleIntervals, 2L, 3L);
            }
        }
    }

    [Fact]
    public void ScalarRegionPublicationDoesNotActivateForParallelOrOracleModes()
    {
        var function = new PortableTypedFunction([], 0, I(),
            [Number(2), Number(3), new(Op.Scalar, Opcode: 0x20),
             Number(4), new(Op.Scalar, Opcode: 0x20), new(Op.Nop), new(Op.Return)]);
        foreach (var (mode, participants, parallel) in new[]
        {
            (PortableLiveCausalMode.Verify, 1, false),
            (PortableLiveCausalMode.Sparse, 1, false),
            (PortableLiveCausalMode.Disabled, 1, false),
            (PortableLiveCausalMode.Adaptive, 2, false),
            (PortableLiveCausalMode.Adaptive, 2, true)
        })
        {
            var run = PortableTypedTemporal.Run([function], Enumerable.Repeat(0, participants).ToArray(),
                causalMode: mode, parallel: parallel, regionalScalarPublication: true);
            using var snapshot = run.Snapshot;
            Assert.All(run.Results, result =>
            {
                Assert.Null(result.Fault);
                Assert.Equal(9L, result.Value!.Value.Bits);
                Assert.Equal(0L, result.VirtualScalarInstructions);
            });
        }
    }

    [Fact]
    public void ExclusiveNopIntervalsAreOptInAndDoNotCrossOtherParticipants()
    {
        var loop = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 16)
                .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray());
        foreach (var (parallel, participants, enabled) in new[]
        {
            (false, 1, false), (true, 1, true), (false, 2, true), (true, 2, true)
        })
        {
            var execution = PortableTypedTemporal.Run([loop], Enumerable.Repeat(0, participants).ToArray(),
                fuel: 128, parallel: parallel, causalMode: PortableLiveCausalMode.Verify,
                regionalNopExecution: enabled);
            using var snapshot = execution.Snapshot;
            Assert.All(execution.Results, result =>
            {
                Assert.Equal(0L, result.RegionalNopIntervals);
                Assert.Equal(0L, result.RegionalNopInstructions);
            });
        }
    }

    [Fact]
    public void VerifiedCallMutatesCallerIndividualAndReturnsItsIdentity()
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), Number(55), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var result = PortableTypedReference.Run([root, change]);
        Assert.Equal(55L, result.Value!.Value.Bits);
        Assert.Equal(2, result.Scopes.Count(s => s.Enter));
        Assert.Equal(2, result.Scopes.Count(s => !s.Enter));
        var temporal = PortableTypedTemporal.Run([root, change], [0, 0], parallel: true);
        using var trace = temporal.Snapshot;
        Assert.All(temporal.Results, item =>
        {
            Assert.Null(item.Fault);
            Assert.Equal(55L, item.Value!.Value.Bits);
        });
        Assert.NotEmpty(temporal.Events);
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    public void OrdinaryBindingReceiptsPreserveWorkspaceWritesLoansAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), Number(55), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, ordinaryTurnReceipts: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            Assert.Equal(0L, baseline.Results[i].OrdinaryTurnReceipts);
            Assert.True(optimized.Results[i].OrdinaryTurnReceipts > 0);
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    public void OrdinaryLocalWorkspacesMatchLeasedWorkspacesAcrossLoansAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), Number(55), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, ordinaryLocalWorkspaces: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; ++i)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            Assert.Equal(baseline.Results[i].OrdinaryTurnReceipts, optimized.Results[i].OrdinaryTurnReceipts);
            Assert.Equal(0L, baseline.Results[i].OrdinaryLocalWorkspaceReceipts);
            Assert.True(optimized.Results[i].OrdinaryLocalWorkspaceReceipts > 0);
        }
    }

    [Fact]
    public void ManagedSingleBindingReceiptsRejectForeignStaleAndConsumedCopies()
    {
        var bank = new Ubytec.Language.Operations.RuntimeBindingBank<int, string, string>();
        var foreign = new Ubytec.Language.Operations.RuntimeBindingBank<int, string, string>();
        Assert.True(bank.TryDeclare(1, "type"));
        var empty = bank.BeginSingleUpdate();
        var staged = bank.StageSingle(empty, 1, "first");
        Assert.False(bank.Get(1).Slot.Initialized);
        Assert.Throws<InvalidOperationException>(() => foreign.ValidateSingle(staged));
        Assert.Throws<InvalidOperationException>(() => bank.StageSingle(staged, 1, "second"));
        bank.CommitSingle(staged);
        Assert.True(bank.Get(1).Slot.TryRead(out var value));
        Assert.Equal("first", value);
        Assert.Throws<InvalidOperationException>(() => bank.CommitSingle(staged));
        Assert.Throws<InvalidOperationException>(() => bank.CommitSingle(empty));
        var read = bank.BeginSingleUpdate();
        bank.CommitSingle(read);
        Assert.Throws<InvalidOperationException>(() => bank.CommitSingle(read));
        var stale = bank.BeginSingleUpdate();
        bank.Set(1, "new");
        Assert.Throws<InvalidOperationException>(() => bank.CommitSingle(stale));
        var abandoned = bank.BeginSingleUpdate();
        var current = bank.BeginSingleUpdate();
        Assert.Throws<InvalidOperationException>(() => bank.CommitSingle(abandoned));
        bank.CommitSingle(current);
        Assert.True(bank.Get(1).Slot.TryRead(out value));
        Assert.Equal("new", value);
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    public void SingleBindingReceiptsPreserveReplayLoansAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), Number(55), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, singleBindingReceipts: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            Assert.Equal(0L, baseline.Results[i].SingleBindingReceipts);
            Assert.True(optimized.Results[i].SingleBindingReceipts > 0);
            Assert.Equal(optimized.Results[i].OrdinaryLocalWorkspaceReceipts, optimized.Results[i].SingleBindingReceipts);
        }
    }

    [Theory]
    [InlineData(false, 128, false)]
    [InlineData(true, 128, false)]
    [InlineData(false, 7, false)]
    [InlineData(true, 128, true)]
    public void BindingStackSuffixPreservesReplayLoansAndStoreResult(bool parallel, int fuel, bool storeResult)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var code = new List<PortableTypedInstruction>
        {
            new(Op.Designate, 0), new(Op.Evaluate), Number(55),
            new(storeResult ? Op.StoreResult : Op.Store)
        };
        if (storeResult) code.Add(new(Op.Stack, Opcode: 0x12));
        code.AddRange([new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1), code.ToArray());
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, bindingStackSuffix: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.GetType(), optimized.Results[i].Fault?.GetType());
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            Assert.Equal(baseline.Results[i].SingleBindingReceipts, optimized.Results[i].SingleBindingReceipts);
            Assert.True(optimized.Results[i].SingleBindingReceipts > 0);
            if (fuel == 128)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(55L, optimized.Results[i].Value!.Value.Bits);
            }
        }
    }

    [Theory]
    [InlineData(false, 128, false, true, false)]
    [InlineData(true, 128, true, true, false)]
    [InlineData(false, 7, false, true, false)]
    [InlineData(true, 7, false, true, false)]
    [InlineData(false, 128, true, false, false)]
    [InlineData(true, 128, false, false, false)]
    [InlineData(false, 128, false, true, true)]
    [InlineData(true, 128, true, true, true)]
    [InlineData(false, 7, false, true, true)]
    [InlineData(true, 7, false, true, true)]
    [InlineData(false, 128, true, false, true)]
    [InlineData(true, 128, false, false, true)]
    public void DirectOrdinaryCommitPreservesReplayLoansAndStoreResult(bool parallel, int fuel, bool storeResult, bool single, bool combined)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var code = new List<PortableTypedInstruction>
        {
            new(Op.Designate, 0), new(Op.Evaluate), Number(55),
            new(storeResult ? Op.StoreResult : Op.Store)
        };
        if (storeResult) code.Add(new(Op.Stack, Opcode: 0x12));
        code.AddRange([new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1), code.ToArray());
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, singleBindingReceipts: single, directOrdinaryCommit: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, singleBindingReceipts: single,
            certifiedRegionAdmission: combined, certifiedRegionContinuation: combined,
            directRegionEventIdentity: combined, prevalidatedLocalCommit: combined);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.GetType(), optimized.Results[i].Fault?.GetType());
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            Assert.Equal(baseline.Results[i].SingleBindingReceipts, optimized.Results[i].SingleBindingReceipts);
            Assert.Equal(baseline.Results[i].OrdinaryTurnReceipts, optimized.Results[i].OrdinaryTurnReceipts);
            Assert.True(optimized.Results[i].OrdinaryTurnReceipts > 0);
            Assert.Equal(single, optimized.Results[i].SingleBindingReceipts > 0);
            if (fuel == 128)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(55L, optimized.Results[i].Value!.Value.Bits);
            }
        }
    }

    [Fact]
    public void DesignationMemoChecksDynamicIdentityAndRetiresOnlyMatchingSlots()
    {
        var memo = new Ubytec.Language.Operations.RuntimeDesignationMemo<int, string>();
        var first = memo.Get(0, 11);
        Assert.Same(first, memo.Get(0, 11));
        var collision = memo.Get(16, 22);
        Assert.NotSame(first, collision);
        memo.Retire(0, 11);
        Assert.Same(collision, memo.Get(16, 22));
        memo.Retire(16, 22);
        Assert.NotSame(collision, memo.Get(16, 22));
        var laterScope = memo.Get(16, 33);
        Assert.Equal(33, laterScope.Identity);
        Assert.NotSame(collision, laterScope);
        Assert.Equal(11, first.Identity);
        Assert.Equal(2L, memo.Hits);
    }

    [Fact]
    public void PrimitiveDescriptorMemoPreservesExactTypesAndInvalidTypeRejection()
    {
        for (int i = 1; i <= (int)PrimitiveType.Float128; i++)
        {
            var type = (PrimitiveType)i;
            var expected = Ubytec.Language.Syntax.TypeSystem.EntityType.Of(type);
            var cached = Ubytec.Language.Syntax.TypeSystem.EntityType.OfCached(type);
            Assert.Equal(expected, cached);
            Assert.Same(cached, Ubytec.Language.Syntax.TypeSystem.EntityType.OfCached(type));
        }
        foreach (var type in new[] { PrimitiveType.Void, PrimitiveType.Default, PrimitiveType.CustomType, PrimitiveType.Unknown })
            Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(
                () => Ubytec.Language.Syntax.TypeSystem.EntityType.OfCached(type));
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    public void DesignationAndPrimitiveMemoPreserveReplayLoansAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), Number(55), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, designationMemo: false, primitiveTypeMemo: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            Assert.Equal(0L, baseline.Results[i].DesignationMemoHits);
            if (fuel == 128) Assert.True(optimized.Results[i].DesignationMemoHits > 0);
        }
    }

    [Theory]
    [InlineData(false, 3, false)]
    [InlineData(true, 3, false)]
    [InlineData(false, 256, false)]
    [InlineData(true, 256, false)]
    [InlineData(false, 256, true)]
    [InlineData(true, 256, true)]
    public void FastLocalCommitPreservesReplayAndExactFuel(bool parallel, int fuel, bool returns)
    {
        var code = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
            .Concat(returns ? new[] { Number(42), new PortableTypedInstruction(Op.Return) }
                : new[] { new PortableTypedInstruction(Op.Jump, 0) }).ToArray();
        var root = new PortableTypedFunction([], 0, I(), code);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, fastLocalCommit: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.GetType(), optimized.Results[i].Fault?.GetType());
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            if (returns)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(42L, optimized.Results[i].Value!.Value.Bits);
            }
            else
            {
                Assert.NotNull(optimized.Results[i].Fault);
                Assert.Equal(0, optimized.Results[i].RemainingFuel);
            }
        }
    }

    [Theory]
    [InlineData(false, 128, false)]
    [InlineData(true, 128, false)]
    [InlineData(false, 256, true)]
    [InlineData(true, 256, true)]
    public void DirectLocalCommitPreservesReplayAndExactFuel(bool parallel, int fuel, bool returns)
    {
        var code = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
            .Concat(returns ? new[] { Number(42), new PortableTypedInstruction(Op.Return) }
                : new[] { new PortableTypedInstruction(Op.Jump, 0) }).ToArray();
        var root = new PortableTypedFunction([], 0, I(), code);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, directLocalCommit: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, directLocalCommit: true);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.GetType(), optimized.Results[i].Fault?.GetType());
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            if (returns)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(42L, optimized.Results[i].Value!.Value.Bits);
            }
            else
            {
                Assert.NotNull(optimized.Results[i].Fault);
                Assert.Equal(0, optimized.Results[i].RemainingFuel);
            }
        }
    }

    [Fact]
    public void PublicBooleanMemoPreservesExactTypeBitsAndVisibility()
    {
        foreach (long bits in new long[] { 0, 1 })
        {
            var value = new Ubytec.Language.Operations.RuntimeCellValue(PrimitiveType.Bool, bits);
            var first = Ubytec.Language.Operations.RuntimeCellOperand.MaterializeScalar(value, true);
            Assert.Same(first, Ubytec.Language.Operations.RuntimeCellOperand.MaterializeScalar(value, true));
            Assert.Equal(value, Ubytec.Language.Operations.RuntimeCellOperand.Scalar(first));
            Assert.NotSame(first, Ubytec.Language.Operations.RuntimeCellOperand.MaterializeScalar(value, false));
            var secret = value with { Visibility = PortableEventVisibility.Secret };
            var hidden = Ubytec.Language.Operations.RuntimeCellOperand.MaterializeScalar(secret, true);
            Assert.NotSame(hidden, Ubytec.Language.Operations.RuntimeCellOperand.MaterializeScalar(secret, true));
            Assert.Equal(secret, Ubytec.Language.Operations.RuntimeCellOperand.Scalar(hidden));
        }
        foreach (var value in new[] {
            new Ubytec.Language.Operations.RuntimeCellValue(PrimitiveType.Bool, 2),
            new Ubytec.Language.Operations.RuntimeCellValue(PrimitiveType.Int64, 1) })
        {
            var first = Ubytec.Language.Operations.RuntimeCellOperand.MaterializeScalar(value, true);
            Assert.NotSame(first, Ubytec.Language.Operations.RuntimeCellOperand.MaterializeScalar(value, true));
            Assert.Equal(value, Ubytec.Language.Operations.RuntimeCellOperand.Scalar(first));
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void PublicBooleanMemoPreservesComparisonReplayAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([], 0, I(),
            [Number(1), Number(1), new(Op.Scalar, Opcode: 0x40), new(Op.BranchFalse, 6),
             Number(42), new(Op.Return), Number(0), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, publicBooleanMemo: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    public void LocalScratchSwapPreservesMixedWorkspaceReplayLoansAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), Number(55), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, swapLocalScratch: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Theory]
    [InlineData(false, 128, false)]
    [InlineData(true, 128, false)]
    [InlineData(false, 32, true)]
    [InlineData(true, 32, true)]
    public void UnchangedLocalStackPreservesNonemptyStackAndExactReplay(bool parallel, int fuel, bool loop)
    {
        var code = new List<PortableTypedInstruction> { Number(42) };
        code.AddRange(Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 16));
        code.Add(loop ? new(Op.Jump, 1) : new(Op.Jump, 18));
        code.Add(new(Op.Return));
        var root = new PortableTypedFunction([], 0, I(), code.ToArray());
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, unchangedLocalStack: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Theory]
    [InlineData(false, 128, false)]
    [InlineData(true, 128, false)]
    [InlineData(false, 4, false)]
    [InlineData(true, 128, true)]
    public void LocalStackSuffixPreservesArithmeticBranchesTrapsAndFuel(bool parallel, int fuel, bool trap)
    {
        var root = new PortableTypedFunction([], 0, I(),
            [Number(42), Number(2), Number(trap ? 0UL : 1UL),
             new(Op.Scalar, Opcode: 0x23), new(Op.Stack, Opcode: 0x12),
             Number(1), Number(1), new(Op.Scalar, Opcode: 0x40),
             new(Op.BranchFalse, 10), new(Op.Jump, 10), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, localStackSuffix: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.GetType(), optimized.Results[i].Fault?.GetType());
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Theory]
    [InlineData(0x13, 0)]
    [InlineData(0x16, 0)]
    [InlineData(0x17, 0)]
    [InlineData(0x1D, 2)]
    public void ExtendedSuffixMatchesCoreStackOperationsAndPreservesOperandIdentity(int opcode, int argument)
    {
        var function = new PortableTypedFunction([], 0, I(),
            [new(Op.Stack, argument, (byte)opcode), new(Op.Return)]);
        var plan = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function));
        var input = new[] {
            Ubytec.Language.Operations.RuntimeCellOperand.Typed(PrimitiveType.Int64, 11),
            Ubytec.Language.Operations.RuntimeCellOperand.Typed(PrimitiveType.Int64, 22, PortableEventVisibility.Secret),
            Ubytec.Language.Operations.RuntimeCellOperand.Typed(PrimitiveType.Int64, 33) };
        var original = input.ToList();
        var expected = input.ToList();
        int expectedNext = plan.Apply(0, expected, 16, out var expectedReentry);
        Assert.True(plan.TryPrepareSuffix(0, original, 16, out int next, out var reentry,
            out int remove, out var append, extended: true));
        Assert.Equal(input, original.ToArray());
        original.RemoveRange(original.Count - remove, remove);
        if (append is not null) original.Add(append);
        Assert.Equal(expectedNext, next);
        Assert.Equal(expectedReentry, reentry);
        Assert.Equal(expected.Count, original.Count);
        for (int i = 0; i < expected.Count; i++) Assert.Same(expected[i], original[i]);
        if (opcode != 0x17)
        {
            Assert.False(plan.TryPrepareSuffix(0, input, input.Length, out _, out _, out _, out _, extended: true));
            Assert.Throws<InvalidOperationException>(() => plan.Apply(0, input.ToList(), input.Length, out _));
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(true, 4)]
    public void ExtendedSuffixPreservesPowerAndStackReplay(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([], 0, I(),
            [Number(2), Number(3), new(Op.Power), new(Op.Stack, Opcode: 0x13),
             new(Op.Stack, Opcode: 0x16), new(Op.Stack, 2, 0x1D),
             new(Op.Stack, Opcode: 0x17), new(Op.Stack, Opcode: 0x12),
             new(Op.Stack, Opcode: 0x12), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, extendedStackSuffix: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            if (fuel == 128)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(8L, optimized.Results[i].Value!.Value.Bits);
            }
        }
    }

    [Theory]
    [InlineData(0x14, 0, 2, 1)]
    [InlineData(0x15, 0, 3, 1)]
    [InlineData(0x1A, 0, 4, 2)]
    [InlineData(0x1B, 0, 6, 2)]
    [InlineData(0x1E, 5, 6, 1)]
    public void LocalRotationPlanMatchesCoreMovement(int opcode, int argument, int depth, int count)
    {
        var function = new PortableTypedFunction([], 0, I(),
            [new(Op.Stack, argument, (byte)opcode), new(Op.Return)]);
        var plan = new PortableTypedRegionPlan(function, new PortableTypedLexicalTopology(function));
        Assert.True(plan.TryPrepareRotation(0, 8, 8, out int actualDepth, out int actualCount));
        Assert.Equal(depth, actualDepth);
        Assert.Equal(count, actualCount);
        Assert.False(plan.TryPrepareRotation(0, depth - 1, 8, out _, out _));
        Assert.False(plan.TryPrepareRotation(0, 8, 7, out _, out _));
        var input = Enumerable.Range(1, 8).Select(i =>
            Ubytec.Language.Operations.RuntimeCellOperand.Typed(PrimitiveType.Int64, (ulong)i)).ToArray();
        var expected = input.Take(8 - depth).Concat(input.Skip(8 - depth + count))
            .Concat(input.Skip(8 - depth).Take(count)).ToArray();
        var stack = input.ToList();
        plan.Apply(0, stack, 8, out _);
        for (int i = 0; i < 8; i++) Assert.Same(expected[i], stack[i]);
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(true, 8)]
    public void LocalRotationPreservesReplayAndFuel(bool parallel, int fuel)
    {
        var code = Enumerable.Range(1, 6).Select(i => Number((ulong)i)).ToList();
        code.AddRange([new(Op.Stack, Opcode: 0x14), new(Op.Stack, Opcode: 0x15),
            new(Op.Stack, Opcode: 0x1A), new(Op.Stack, Opcode: 0x1B), new(Op.Stack, 5, 0x1E)]);
        code.AddRange(Enumerable.Repeat(new PortableTypedInstruction(Op.Stack, Opcode: 0x12), 5));
        code.Add(new(Op.Return));
        var root = new PortableTypedFunction([], 0, I(), code.ToArray());
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, localStackRotation: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(true, 8)]
    public void IndexedStackEditsPreserveReplayAndFuel(bool parallel, int fuel)
    {
        var code = Enumerable.Range(1, 16).Select(i => Number((ulong)i)).ToList();
        code.AddRange([new(Op.Stack, 15, 0x1E), new(Op.Stack, 0, 0x1E),
            new(Op.Stack, 14, 0x18), new(Op.Stack, 0, 0x18)]);
        code.AddRange(Enumerable.Repeat(new PortableTypedInstruction(Op.Stack, Opcode: 0x12), 13));
        code.Add(new(Op.Return));
        var root = new PortableTypedFunction([], 0, I(), code.ToArray());
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, indexedStackEdits: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            if (fuel == 128)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(2L, optimized.Results[i].Value!.Value.Bits);
            }
        }
    }

    [Fact]
    public void PublicSmallIntegerMemoIsFiniteAndPreservesTypeBitsAndVisibility()
    {
        foreach (var type in new[] { PrimitiveType.Int64, PrimitiveType.UInt64 })
        {
            for (int i = 0; i < 256; ++i)
            {
                var cell = new Ubytec.Language.Operations.RuntimeCellValue(type, i);
                var first = Ubytec.Language.Operations.RuntimeCellOperand.MaterializeArithmeticScalar(cell, false, true);
                Assert.Same(first, Ubytec.Language.Operations.RuntimeCellOperand.MaterializeArithmeticScalar(cell, false, true));
                Assert.Equal(cell, Ubytec.Language.Operations.RuntimeCellOperand.Scalar(first));
                Assert.NotSame(first, Ubytec.Language.Operations.RuntimeCellOperand.MaterializeArithmeticScalar(cell, false, false));
            }
        }
        foreach (var cell in new[] {
            new Ubytec.Language.Operations.RuntimeCellValue(PrimitiveType.Int64, -1),
            new Ubytec.Language.Operations.RuntimeCellValue(PrimitiveType.UInt64, 256),
            new Ubytec.Language.Operations.RuntimeCellValue(PrimitiveType.Int16, 1),
            new Ubytec.Language.Operations.RuntimeCellValue(PrimitiveType.Int64, 42, PortableEventVisibility.Secret) })
        {
            var first = Ubytec.Language.Operations.RuntimeCellOperand.MaterializeArithmeticScalar(cell, false, true);
            Assert.NotSame(first, Ubytec.Language.Operations.RuntimeCellOperand.MaterializeArithmeticScalar(cell, false, true));
            Assert.Equal(cell, Ubytec.Language.Operations.RuntimeCellOperand.Scalar(first));
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(true, 3)]
    public void PublicSmallIntegerMemoPreservesArithmeticReplayAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([], 0, I(),
            [Number(254), new(Op.Scalar, Opcode: 0x25), new(Op.Scalar, Opcode: 0x25),
             new(Op.Scalar, Opcode: 0x26), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, publicSmallIntegerMemo: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, publicSmallIntegerMemo: true);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; ++i)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            if (fuel == 128)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(255L, optimized.Results[i].Value!.Value.Bits);
            }
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(true, 9)]
    public void InlineOperandStackPreservesMixedBindingCallAndScalarReplay(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Number(41), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate),
             new(Op.Scalar, Opcode: 0x25), new(Op.Return)]);
        var change = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), Number(55), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, inlineOperandStack: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, change], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, inlineOperandStack: true);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            if (fuel == 128)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(56L, optimized.Results[i].Value!.Value.Bits);
            }
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(true, 7)]
    public void InlineMovementAndBranchElisionPreservesReplay(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([], 0, I(),
            [Number(40), new(Op.Scalar, Opcode: 0x25), new(Op.Stack, Opcode: 0x13),
             new(Op.Stack, Opcode: 0x19), new(Op.Stack, Opcode: 0x17),
             new(Op.Stack, Opcode: 0x12), new(Op.Stack, Opcode: 0x16),
             new(Op.Stack, 1, 0x1D), new(Op.Stack, Opcode: 0x12),
             new(Op.Stack, Opcode: 0x12), new(Op.Stack, Opcode: 0x12),
             Number(1), Number(1), new(Op.Scalar, Opcode: 0x40),
             new(Op.BranchFalse, 16), new(Op.Jump, 16), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, inlineOperandStack: true, inlineMaterializationElision: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, inlineOperandStack: true);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < 2; ++i)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            if (fuel == 128)
            {
                Assert.Null(optimized.Results[i].Fault);
                Assert.Equal(41L, optimized.Results[i].Value!.Value.Bits);
            }
        }
    }

    [Fact]
    public void ReadonlyLoanAndIdentityOnlyForwardingWorkWithAttenuatedRights()
    {
        var root = new PortableTypedFunction([I(0, TypeModifiers.ReadOnly)], 0, I(),
            [Number(42), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Call, 2), new(Op.Return)]);
        var forward = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var read = new PortableTypedFunction([I(1)], 1, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        Assert.Equal(42L, PortableTypedReference.Run([root, forward, read]).Value!.Value.Bits);
    }

    [Fact]
    public void IterationRetiresAndReadmitsDistinctScopes()
    {
        var root = new PortableTypedFunction([I(), I()], 0, I(),
            [Number(2), new(Op.Initialize, 0),
             Number(7), new(Op.Initialize, 1), new(Op.Designate, 0),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Scalar, Opcode: 0x26), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.BranchFalse, 13), new(Op.Jump, 2),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)],
            new PortableTypedLexicalLayout(
                Enumerable.Range(0, 16).Select(i => (IReadOnlyList<int>)(i >= 2 && i <= 12 ? new[] {-1,2} : new[] {-1})).ToArray(),
                [-1,2], [2]));
        var result = PortableTypedReference.Run([root]);
        Assert.Equal(0L, result.Value!.Value.Bits);
        var iterations = result.Scopes.Where(s => s.Region == 2 && s.Enter).Select(s => s.Scope).ToArray();
        Assert.Equal(2, iterations.Length);
        Assert.NotEqual(iterations[0], iterations[1]);
        Assert.Equal(iterations, result.Scopes.Where(s => s.Region == 2 && !s.Enter).Select(s => s.Scope).ToArray());
        var temporal = PortableTypedTemporal.Run([root], [0], maxIndividuals: 2);
        using var trace = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(0L, temporal.Results[0].Value!.Value.Bits);
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 10)]
    [InlineData(true, 10)]
    public void SpecializedRegionsPreserveLoopScopeReplayAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I()], 0, I(),
            [Number(2), new(Op.Initialize, 0),
             Number(7), new(Op.Initialize, 1), new(Op.Designate, 0),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Scalar, Opcode: 0x26), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.BranchFalse, 13), new(Op.Jump, 2),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)],
            new PortableTypedLexicalLayout(
                Enumerable.Range(0, 16).Select(i => (IReadOnlyList<int>)(i >= 2 && i <= 12 ? new[] {-1,2} : new[] {-1})).ToArray(),
                [-1,2], [2]));
        var generic = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel, specializeRegions: false);
        using var baseline = generic.Snapshot;
        var compiled = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel);
        using var actual = compiled.Snapshot;
        Assert.Equal(generic.Events.Count, compiled.Events.Count);
        Assert.True(PortableSnapshotTrace.ReplayEquals(baseline.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(baseline.Contexts, actual.Contexts));
        for (int i = 0; i < generic.Results.Count; i++)
        {
            Assert.Equal(generic.Results[i].Value, compiled.Results[i].Value);
            Assert.Equal(generic.Results[i].RemainingFuel, compiled.Results[i].RemainingFuel);
            Assert.Equal(generic.Results[i].Fault?.GetType(), compiled.Results[i].Fault?.GetType());
            Assert.Equal(generic.Results[i].Fault?.Message, compiled.Results[i].Fault?.Message);
        }
        if (fuel == 128) Assert.All(compiled.Results, r => Assert.Equal(0L, r.Value!.Value.Bits));
        else Assert.All(compiled.Results, r => Assert.IsType<InvalidDataException>(r.Fault));
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 14)]
    [InlineData(true, 14)]
    public void RecurrentRegionPlanningPreservesReplayAcrossIterationAndFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([I(), I()], 0, I(),
            [Number(3), new(Op.Initialize, 0), new(Op.Nop), new(Op.Nop),
             Number(7), new(Op.Initialize, 1), new(Op.Designate, 0),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Scalar, Opcode: 0x26), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.BranchFalse, 15), new(Op.Jump, 2),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)],
            new PortableTypedLexicalLayout(
                Enumerable.Range(0, 18).Select(i => (IReadOnlyList<int>)(i >= 2 && i <= 14 ? new[] {-1,2} : new[] {-1})).ToArray(),
                [-1,2], [2]));
        var plan = new PortableTypedRegionPlan(root, new PortableTypedLexicalTopology(root));
        Assert.True(plan.TryGetRegion(2, out var region));
        Assert.Equal(2, region.Start);
        Assert.Equal(5, region.End);
        Assert.True(region.Continues(2, 3));
        Assert.False(region.Continues(4, 5));
        Assert.False(plan.TryGetRegion(5, out _));
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel, recurrentRegions: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Events.Count, optimized.Events.Count);
        for (int i = 0; i < baseline.Results.Count; i++)
        {
            var a = baseline.Results[i];
            var b = optimized.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.GetType(), b.Fault?.GetType());
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(0L, a.HotRegionContinuations);
            if (fuel == 128) Assert.True(b.HotRegionContinuations > 0);
        }
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 5)]
    [InlineData(true, 5)]
    public void CausalPlanningFeedbackPromotesFirstVisitWithoutChangingReplayOrFuel(bool parallel, int fuel)
    {
        var root = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 16)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, causalPlanningFeedback: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Events.Count, optimized.Events.Count);
        Assert.Equal(baseline.IndexedCausalEvents, optimized.IndexedCausalEvents);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = optimized.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.GetType(), b.Fault?.GetType());
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(0L, a.CausalRegionContinuations);
            Assert.True(b.CausalRegionContinuations > 0);
        }
    }

    [Fact]
    public void CausalFeedbackDoesNotActivateWithoutAdaptiveSurface()
    {
        var root = new PortableTypedFunction([], 0, I(),
            [new(Op.Nop), new(Op.Nop), Number(42), new(Op.Return)]);
        foreach (var mode in new[] { PortableLiveCausalMode.Disabled, PortableLiveCausalMode.Sparse })
        {
            var outcome = PortableTypedTemporal.Run([root], [0], causalMode: mode);
            using var snapshot = outcome.Snapshot;
            Assert.Null(outcome.Results[0].Fault);
            Assert.Equal(0L, outcome.Results[0].CausalRegionContinuations);
        }
    }

    [Fact]
    public void CausalRegionObservationRequiresCompleteContiguousLocalVisits()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var owner = new PortableActivationId(ctx, 1);
        var other = new PortableActivationId(ctx, 2);
        var region = new PortableTypedRegionPlan.Region(10, 13);
        var observation = new PortableCausalRegionObservation();
        const PortableCausalContinuation stable = PortableCausalContinuation.StableLocalBase;
        bool Observe(int pc, ulong seq, PortableActivationId? activation = null,
            PortableCausalContinuation evidence = stable) =>
            observation.Observe(activation ?? owner, region, pc, new(ctx, seq), evidence);
        Assert.False(Observe(11, 1));
        Assert.False(Observe(12, 2));
        Assert.False(Observe(10, 3));
        Assert.False(Observe(11, 5)); // sequence gap
        Assert.False(Observe(12, 6));
        Assert.False(Observe(10, 7));
        Assert.False(Observe(11, 8, other)); // activation change
        Assert.False(Observe(12, 9));
        Assert.False(Observe(10, 10));
        Assert.False(Observe(11, 11, evidence: PortableCausalContinuation.Boundary));
        Assert.False(Observe(12, 12));
        Assert.False(Observe(10, 13));
        Assert.False(Observe(11, 14));
        Assert.True(Observe(12, 15));
        Assert.False(Observe(12, 16));
        Assert.False(Observe(10, 17));
        observation.Reset();
        Assert.False(Observe(11, 18));
        Assert.False(Observe(12, 19));
    }

    [Fact]
    public void CausalRegionHistoryDoesNotAliasCollidingRegions()
    {
        var history = new PortableCausalRegionHistory();
        var first = new PortableTypedRegionPlan.Region(0, 100);
        var collision = new PortableTypedRegionPlan.Region(16, 116);
        Assert.False(history.Contains(first));
        history.Record(first);
        Assert.True(history.Contains(first));
        Assert.False(history.Contains(new(0, 99)));
        Assert.False(history.Contains(collision));
        history.Record(collision);
        Assert.False(history.Contains(first));
        Assert.True(history.Contains(collision));
        Assert.False(history.Contains(default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StableCausalVisitsWarmLaterActivationsWithoutChangingReplay(bool parallel)
    {
        var leaf = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var root = new PortableTypedFunction([I()], 0, I(),
            [new(Op.Call, 1), new(Op.Initialize, 0), new(Op.Call, 1), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, leaf], [0], fuel: 512, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, causalPlanningFeedback: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, leaf], [0], fuel: 512, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.Null(baseline.Results[0].Fault);
        Assert.Null(optimized.Results[0].Fault);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Results[0].Value, optimized.Results[0].Value);
        Assert.Equal(baseline.Results[0].RemainingFuel, optimized.Results[0].RemainingFuel);
        Assert.Equal(0L, baseline.Results[0].StableCausalRegionVisits);
        Assert.Equal(0L, baseline.Results[0].CausalRegionMetadataHints);
        Assert.True(optimized.Results[0].StableCausalRegionVisits >= 2);
        Assert.True(optimized.Results[0].CausalRegionMetadataHints > 0);
    }

    [Fact]
    public void SharedCausalShapesNormalizePlacementButPreserveLiteralAndOpcodeIdentity()
    {
        var memo = new PortableTypedRegionPlan.ShapeMemo();
        var body = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
            .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray();
        var firstFunction = new PortableTypedFunction([], 0, I(), body);
        var shiftedFunction = new PortableTypedFunction([I()], 0, I(),
            new[] { Number(1), new PortableTypedInstruction(Op.Initialize, 0) }.Concat(body).ToArray());
        var changedFunction = firstFunction with
        {
            Code = body.Take(96).Append(Number(43)).Append(new PortableTypedInstruction(Op.Return)).ToArray()
        };
        var first = new PortableTypedRegionPlan(firstFunction, new PortableTypedLexicalTopology(firstFunction), sharedShapes: memo);
        var shifted = new PortableTypedRegionPlan(shiftedFunction, new PortableTypedLexicalTopology(shiftedFunction), sharedShapes: memo);
        var changed = new PortableTypedRegionPlan(changedFunction, new PortableTypedLexicalTopology(changedFunction), sharedShapes: memo);
        Assert.True(first.TryGetRegion(0, out var a));
        Assert.True(shifted.TryGetRegion(2, out var b));
        Assert.True(changed.TryGetRegion(0, out var c));
        Assert.False(shifted.HasStableCausalShape(b));
        first.RecordStableCausalVisit(a);
        Assert.True(first.HasStableCausalVisit(a));
        Assert.False(shifted.HasStableCausalVisit(b));
        Assert.True(shifted.HasStableCausalShape(b));
        Assert.False(changed.HasStableCausalShape(c));
        Assert.False(shifted.HasStableCausalShape(new(2, b.End - 1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedCausalShapeWarmsDifferentFunctionWithoutChangingReplay(bool parallel)
    {
        var body = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
            .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray();
        var leaf = new PortableTypedFunction([], 0, I(), body);
        var shifted = new PortableTypedFunction([I()], 0, I(),
            new[] { Number(1), new PortableTypedInstruction(Op.Initialize, 0) }.Concat(body).ToArray());
        var root = new PortableTypedFunction([I()], 0, I(),
            [new(Op.Call, 1), new(Op.Initialize, 0), new(Op.Call, 2), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, leaf, shifted], [0], fuel: 512, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, causalShapeMemo: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, leaf, shifted], [0], fuel: 512, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.Null(baseline.Results[0].Fault);
        Assert.Null(optimized.Results[0].Fault);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Results[0].Value, optimized.Results[0].Value);
        Assert.Equal(baseline.Results[0].RemainingFuel, optimized.Results[0].RemainingFuel);
        Assert.Equal(0L, baseline.Results[0].SharedCausalShapeHits);
        Assert.True(optimized.Results[0].SharedCausalShapeHits > 0);
        Assert.True(optimized.Results[0].CausalRegionMetadataHints > baseline.Results[0].CausalRegionMetadataHints);
    }

    [Theory]
    [InlineData(false, 128)]
    [InlineData(true, 128)]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    public void CausalFrontierReusePreservesRoundOrderAcrossUnequalParticipants(bool parallel, int fuel)
    {
        PortableTypedFunction Body(int length, ulong result) => new([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), length)
                .Append(Number(result)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var functions = new[] { Body(3, 11), Body(24, 22), Body(40, 33) };
        var baseline = PortableTypedTemporal.Run(functions, [0, 1, 2], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, causalFrontierReuse: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run(functions, [0, 1, 2], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Events.Count, optimized.Events.Count);
        Assert.Equal(baseline.IndexedCausalEvents, optimized.IndexedCausalEvents);
        Assert.Equal(0L, baseline.CausalFrontierReuses);
        Assert.True(optimized.CausalFrontierReuses > 0);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = optimized.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.GetType(), b.Fault?.GetType());
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
        }
    }

    [Theory]
    [InlineData(false, 128, true)]
    [InlineData(true, 128, true)]
    [InlineData(false, 8, true)]
    [InlineData(true, 8, true)]
    [InlineData(true, 128, false)]
    public void CertifiedStableRoundDispatchPreservesReplayAcrossRetirementAndFuel(
        bool parallel, int fuel, bool adaptive)
    {
        PortableTypedFunction Body(int length, ulong result) => new([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), length)
                .Append(Number(result)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var functions = new[] { Body(3, 11), Body(24, 22), Body(40, 33) };
        var baseline = PortableTypedTemporal.Run(functions, [0, 1, 2], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, causalAdaptivePreparation: adaptive,
            stableRoundDispatch: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run(functions, [0, 1, 2], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, causalAdaptivePreparation: adaptive,
            stableRoundDispatch: true);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.CausalFrontierReuses, optimized.CausalFrontierReuses);
        Assert.Equal(0L, baseline.StableRoundDispatches);
        Assert.True(optimized.StableRoundDispatches > 0);
        Assert.Equal(optimized.CausalFrontierReuses, optimized.StableRoundDispatches);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.GetType(), optimized.Results[i].Fault?.GetType());
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Fact]
    public void CausalFrontierReuseRequiresAdaptiveCausalEvidence()
    {
        var root = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 16)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        foreach (var mode in new[] { PortableLiveCausalMode.Disabled, PortableLiveCausalMode.Sparse })
        {
            var run = PortableTypedTemporal.Run([root], [0, 0], causalMode: mode);
            using var snapshot = run.Snapshot;
            Assert.Equal(0L, run.CausalFrontierReuses);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StablePreparationPolicyExploresThenChoosesLowerMeasuredCost(bool fasterSerial)
    {
        var policy = new PortableTemporalCoordinator.StablePreparationPolicy();
        for (int i = 0; i < PortableTemporalCoordinator.StablePreparationPolicy.TrialRounds; ++i)
        {
            Assert.True(policy.IsTrial);
            Assert.Equal((i & 1) == 0, policy.ChooseSerial);
            bool serial = policy.ChooseSerial;
            policy.Complete(serial, serial == fasterSerial ? 10 : 100);
        }
        Assert.False(policy.IsTrial);
        for (int i = 0; i < PortableTemporalCoordinator.StablePreparationPolicy.RecheckRounds; ++i)
        {
            Assert.Equal(fasterSerial, policy.ChooseSerial);
            policy.Complete(policy.ChooseSerial, 0);
        }
        Assert.True(policy.IsTrial);
        Assert.True(policy.ChooseSerial);
    }

    [Fact]
    public void AdaptiveRecheckBackoffIsBoundedAndResetsOnCostOrMembershipChange()
    {
        var policy = new PortableTemporalCoordinator.StablePreparationPolicy();
        var legacy = new PortableTemporalCoordinator.StablePreparationPolicy(recheckBackoff: false);
        static void Train(PortableTemporalCoordinator.StablePreparationPolicy p, long serial, long parallel)
        {
            Assert.True(p.IsTrial);
            for (int i = 0; i < PortableTemporalCoordinator.StablePreparationPolicy.TrialRounds; i++)
            {
                bool choose = p.ChooseSerial;
                p.Complete(choose, choose ? serial : parallel);
            }
            Assert.False(p.IsTrial);
        }
        static void Exploit(PortableTemporalCoordinator.StablePreparationPolicy p)
        {
            int interval = p.RecheckInterval;
            for (int i = 0; i < interval; ++i)
            {
                Assert.False(p.IsTrial);
                p.Complete(p.ChooseSerial, 0);
            }
            Assert.True(p.IsTrial);
        }
        for (int cycle = 0; cycle < 7; ++cycle)
        {
            Train(policy, 10, 100);
            Train(legacy, 10, 100);
            Assert.True(policy.ChooseSerial);
            Assert.Equal(Math.Min(2048, 128 << cycle), policy.RecheckInterval);
            Assert.Equal(128, legacy.RecheckInterval);
            Exploit(policy);
            Exploit(legacy);
        }
        Train(policy, 100, 10);
        Assert.False(policy.ChooseSerial);
        Assert.Equal(128, policy.RecheckInterval);
        Exploit(policy);
        Train(policy, 100, 10);
        Assert.Equal(256, policy.RecheckInterval);
        Exploit(policy);
        Train(policy, 11, 10);
        Assert.Equal(128, policy.RecheckInterval);
        Exploit(policy);
        Train(policy, 100, 10);
        Assert.Equal(256, policy.RecheckInterval);
        policy.Reset();
        Assert.True(policy.IsTrial);
        Assert.True(policy.ChooseSerial);
        Assert.Equal(128, policy.RecheckInterval);
        Train(policy, 100, 10);
        Assert.Equal(128, policy.RecheckInterval);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void AdaptiveRecheckBackoffPreservesLongRecurrentReplay(int participants)
    {
        var root = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray());
        var entries = Enumerable.Repeat(0, participants).ToArray();
        var baseline = PortableTypedTemporal.Run([root], entries, fuel: 1024, parallel: true,
            causalMode: PortableLiveCausalMode.Verify, adaptiveRecheckBackoff: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], entries, fuel: 1024, parallel: true,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        for (int i = 0; i < participants; ++i)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Theory]
    [InlineData(2, 256)]
    [InlineData(4, 256)]
    [InlineData(4, 32)]
    public void CausalAdaptivePreparationPreservesDeterministicReplayAndFuel(int participants, int fuel)
    {
        var root = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var entries = Enumerable.Repeat(0, participants).ToArray();
        var baseline = PortableTypedTemporal.Run([root], entries, fuel: fuel, parallel: true,
            causalMode: PortableLiveCausalMode.Verify, causalAdaptivePreparation: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root], entries, fuel: fuel, parallel: true,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Events.Count, optimized.Events.Count);
        Assert.Equal(baseline.CausalFrontierReuses, optimized.CausalFrontierReuses);
        Assert.Equal(0L, baseline.CausalSerialPreparationRounds + baseline.CausalParallelPreparationRounds);
        if (Environment.ProcessorCount > 1)
        {
            Assert.True(optimized.CausalSerialPreparationRounds > 0);
            Assert.True(optimized.CausalParallelPreparationRounds > 0);
        }
        for (int i = 0; i < participants; ++i)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Fact]
    public void AdaptivePreparationKeepsCostHistoryOnlyAcrossShortSameMembershipGaps()
    {
        using var plan = new PortableTemporalCoordinator.RoundPlan<int>();
        plan.Reserve(2);
        var participants = new ulong[] { 1, 2 };
        var session = Guid.NewGuid();
        for (int i = 0; i < 2; ++i)
            plan.Frontier[i] = new PortableTurnKey(1, new(session, participants[i]));
        int preparations = 0;
        int Prepare(PortableTurnKey key)
        {
            Interlocked.Increment(ref preparations);
            return (int)key.Context.Ordinal;
        }
        int trials = PortableTemporalCoordinator.StablePreparationPolicy.TrialRounds;
        for (int i = 0; i < trials; ++i)
            plan.PrepareAdaptive(participants, 2, Prepare);
        Assert.Equal((long)trials, plan.AdaptiveTrainingRounds);
        for (int i = 0; i < 3; ++i)
            plan.PauseAdaptivePreparation(participants);
        plan.PrepareAdaptive(participants, 2, Prepare);
        Assert.Equal((long)trials, plan.AdaptiveTrainingRounds);
        Assert.Equal(1L, plan.AdaptiveHistoryResumes);
        Assert.Equal(2 * (trials + 1), preparations);

        // A new membership array, even with equal coordinates, cannot
        // inherit an old policy. An extended gap also forces retraining.
        var changed = participants.ToArray();
        plan.PauseAdaptivePreparation(changed);
        plan.PrepareAdaptive(changed, 2, Prepare);
        Assert.Equal(trials + 1L, plan.AdaptiveTrainingRounds);
        for (int i = 0; i < PortableTemporalCoordinator.RoundPlan<int>.MaximumPreparationPause; ++i)
            plan.PauseAdaptivePreparation(changed);
        plan.PrepareAdaptive(changed, 2, Prepare);
        Assert.Equal(trials + 2L, plan.AdaptiveTrainingRounds);
        Assert.Equal(1L, plan.AdaptiveHistoryResumes);
        Assert.Equal(2 * (trials + 3), preparations);
        Assert.Equal(new[] { 1, 2 }, plan.Proposals);
    }

    [Fact]
    public void AdaptiveCostHistoryDoesNotAuthorizePreparationAcrossCausalBoundaries()
    {
        var leaf = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var root = new PortableTypedFunction([I()], 0, I(),
            [new(Op.Call, 1), new(Op.Initialize, 0), new(Op.Call, 1), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, leaf], [0, 0], fuel: 512, parallel: true,
            causalMode: PortableLiveCausalMode.Verify, adaptivePreparationHistory: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, leaf], [0, 0], fuel: 512, parallel: true,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.CausalFrontierReuses, optimized.CausalFrontierReuses);
        Assert.Equal(baseline.CausalSerialPreparationRounds + baseline.CausalParallelPreparationRounds,
            optimized.CausalSerialPreparationRounds + optimized.CausalParallelPreparationRounds);
        Assert.Equal(0L, baseline.AdaptiveHistoryResumes);
        for (int i = 0; i < 2; ++i)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Null(optimized.Results[i].Fault);
        }
    }

    [Theory]
    [InlineData(10, 100, true)]
    [InlineData(100, 10, false)]
    [InlineData(10, 11, false)]
    public void GapPreferenceRequiresDecisiveCompletedSerialTraining(long serial, long parallel, bool expected)
    {
        var policy = new PortableTemporalCoordinator.StablePreparationPolicy();
        Assert.False(policy.CanUseSerialGap);
        for (int i = 0; i < PortableTemporalCoordinator.StablePreparationPolicy.TrialRounds; i++)
        {
            Assert.False(policy.CanUseSerialGap);
            bool choice = policy.ChooseSerial;
            policy.Complete(choice, choice ? serial : parallel);
        }
        Assert.Equal(expected, policy.CanUseSerialGap);
        for (int i = 0; i < policy.RecheckInterval; i++)
            policy.Complete(policy.ChooseSerial, 0);
        Assert.False(policy.CanUseSerialGap);
        policy.Reset();
        Assert.False(policy.CanUseSerialGap);
    }

    [Fact]
    public void AdaptiveGapSerialPreservesFrontierReplayAndFuel()
    {
        var leaf = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var root = new PortableTypedFunction([I()], 0, I(),
            [new(Op.Call, 1), new(Op.Initialize, 0), new(Op.Call, 1), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, leaf], [0, 0], fuel: 512, parallel: true,
            causalMode: PortableLiveCausalMode.Verify, adaptiveGapSerial: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, leaf], [0, 0], fuel: 512, parallel: true,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(0L, baseline.AdaptiveSerialGapRounds);
        Assert.Equal(baseline.CausalFrontierReuses, optimized.CausalFrontierReuses);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Null(optimized.Results[i].Fault);
        }
    }

    [Fact]
    public void AdaptivePreparationAggregatesFailuresWithoutRepeatingProposals()
    {
        using var plan = new PortableTemporalCoordinator.RoundPlan<int>();
        plan.Reserve(4);
        var participants = new ulong[] { 1, 2, 3, 4 };
        var session = Guid.NewGuid();
        for (int i = 0; i < 4; ++i)
            plan.Frontier[i] = new PortableTurnKey(1, new(session, participants[i]));
        var seen = new List<ulong>();
        var exception = Assert.Throws<AggregateException>(() =>
            plan.PrepareAdaptive(participants, 4, key =>
            {
                seen.Add(key.Context.Ordinal);
                if ((key.Context.Ordinal & 1) == 0) throw new InvalidDataException("test failure");
                return (int)key.Context.Ordinal;
            }));
        Assert.Equal(2, exception.InnerExceptions.Count);
        Assert.Equal(participants, seen);
    }

    [Theory]
    [InlineData(false, 512)]
    [InlineData(true, 512)]
    [InlineData(false, 40)]
    [InlineData(true, 40)]
    public void JointRegionPlanningPreservesReplayAcrossActivationsAndFuel(bool parallel, int fuel)
    {
        var leaf = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        var root = new PortableTypedFunction([I()], 0, I(),
            [new(Op.Call, 1), new(Op.Initialize, 0), new(Op.Call, 1), new(Op.Return)]);
        var baseline = PortableTypedTemporal.Run([root, leaf], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, jointRegionPlanning: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([root, leaf], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Events.Count, optimized.Events.Count);
        Assert.Equal(baseline.IndexedCausalEvents, optimized.IndexedCausalEvents);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = optimized.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(a.CausalRegionContinuations, b.CausalRegionContinuations);
            Assert.Equal(a.HotRegionContinuations, b.HotRegionContinuations);
            Assert.Equal(a.StableCausalRegionVisits, b.StableCausalRegionVisits);
            Assert.Equal(a.CausalRegionMetadataHints, b.CausalRegionMetadataHints);
            Assert.Equal(0L, a.JointRegionReuses);
            Assert.True(b.JointRegionReuses > 0);
        }
    }

    [Fact]
    public void JointRegionPlanningRequiresCommittedAdaptiveEvidence()
    {
        var root = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(Number(42)).Append(new PortableTypedInstruction(Op.Return)).ToArray());
        foreach (var mode in new[] { PortableLiveCausalMode.Disabled, PortableLiveCausalMode.Sparse })
        {
            var result = PortableTypedTemporal.Run([root], [0], causalMode: mode);
            using var snapshot = result.Snapshot;
            Assert.Equal(0L, result.Results[0].JointRegionReuses);
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void OperationalRegionRecurrenceSuggestsActualJournalPeriodWithoutChangingReplay(bool parallel, int participants)
    {
        var loop = new PortableTypedFunction([], 0, I(),
            Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
                .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray());
        var entries = Enumerable.Repeat(0, participants).ToArray();
        var baseline = PortableTypedTemporal.Run([loop], entries, fuel: 2048, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify, operationalPeriodHints: false);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.Run([loop], entries, fuel: 2048, parallel: parallel,
            causalMode: PortableLiveCausalMode.Verify);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Events.Count, optimized.Events.Count);
        Assert.Equal(0, baseline.OperationalPeriodHints);
        Assert.True(optimized.OperationalPeriodHints > 0);
        for (int i = 0; i < participants; ++i)
        {
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
        }
    }

    [Fact]
    public void RegionHeatNeverMistakesEvictedOrCollidingEntriesForRecurrence()
    {
        var heat = new PortableTypedRegionHeat();
        Assert.False(heat.IsHot(0));
        Assert.False(heat.Observe(0));
        Assert.True(heat.Observe(0));
        Assert.True(heat.IsHot(0));
        Assert.False(heat.Observe(16));
        Assert.False(heat.IsHot(0));
        Assert.False(heat.IsHot(16));
        Assert.True(heat.Observe(16));
        Assert.True(heat.IsHot(16));
        Assert.False(heat.Observe(0));
    }

    [Fact]
    public void SpecializedScopePlanPreservesNoncontiguousBindingIndicesAndEmptyRegions()
    {
        var root = new PortableTypedFunction([I(), I(), I(), I()], 0, I(),
            [new(Op.Nop), new(Op.Nop), new(Op.Nop), Number(42), new(Op.Return)],
            new PortableTypedLexicalLayout(
                [new[] { -1 }, new[] { -1, 1 }, new[] { -1, 1, 2 }, new[] { -1 }, new[] { -1 }],
                [1, -1, 1, -1], []));
        var plan = new PortableTypedRegionPlan(root, new PortableTypedLexicalTopology(root));
        Assert.Equal(new[] { 1, 3 }, plan.Bindings(-1).ToArray());
        Assert.Equal(new[] { 0, 2 }, plan.Bindings(1).ToArray());
        Assert.True(plan.Bindings(2).IsEmpty);
        var generic = PortableTypedTemporal.Run([root], [0], specializeRegions: false);
        using var baseline = generic.Snapshot;
        var compiled = PortableTypedTemporal.Run([root], [0]);
        using var actual = compiled.Snapshot;
        Assert.Null(generic.Results[0].Fault);
        Assert.Null(compiled.Results[0].Fault);
        Assert.Equal(42L, compiled.Results[0].Value!.Value.Bits);
        Assert.True(PortableSnapshotTrace.ReplayEquals(baseline.Trace, actual.Trace));
        Assert.Equal(generic.Results[0].RemainingFuel, compiled.Results[0].RemainingFuel);
    }

    [Fact]
    public void EqualValuesDoNotCollapseIdentities()
    {
        var root = new PortableTypedFunction([I(), I()], 0, new(PrimitiveType.Bool, TypeModifiers.None, 0),
            [Number(42), new(Op.Initialize, 0), Number(42), new(Op.Initialize, 1),
             new(Op.Designate, 0), new(Op.Designate, 1), new(Op.IdentityEqual), new(Op.Return)]);
        Assert.Equal(0L, PortableTypedReference.Run([root]).Value!.Value.Bits);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FuelCountsInstructionsNotActivationOrScopeLifecycle(bool call, bool nested)
    {
        var root = new PortableTypedFunction([], 0, I(),
            [new(Op.Nop), call ? new(Op.Call, 1) : Number(42), new(Op.Return)],
            nested ? new PortableTypedLexicalLayout([new[] { -1 }, new[] { -1, 1 }, new[] { -1 }], [], []) : null);
        var callee = new PortableTypedFunction([], 0, I(), [Number(42), new(Op.Return)]);
        PortableTypedFunction[] functions = call ? [root, callee] : [root];
        int exact = call ? 5 : 3;
        var direct = PortableTypedReference.Run(functions, fuel: exact);
        Assert.Equal(42L, direct.Value!.Value.Bits);
        Assert.Equal((call ? 2 : 1) + (nested ? 1 : 0), direct.Scopes.Count(s => s.Enter));
        Assert.Equal(direct.Scopes.Count(s => s.Enter), direct.Scopes.Count(s => !s.Enter));
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run(functions, fuel: exact - 1));
        foreach (bool parallel in new[] { false, true })
        {
            var temporal = PortableTypedTemporal.Run(functions, [0, 0], fuel: exact, parallel: parallel);
            using var trace = temporal.Snapshot;
            Assert.All(temporal.Results, r =>
            {
                Assert.Null(r.Fault);
                Assert.Equal(42L, r.Value!.Value.Bits);
                Assert.Equal(call ? 2 : 1, r.Activations.Count(a => a.Kind == PortableLifecycleKind.Leave));
            });
            Assert.Equal(2 * direct.Scopes.Count(s => s.Enter),
                temporal.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.ScopeEnter));
            Assert.Equal(temporal.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.ScopeEnter),
                temporal.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.ScopeLeave));
            var exhausted = PortableTypedTemporal.Run(functions, [0, 0], fuel: exact - 1, parallel: parallel);
            using var exhaustedTrace = exhausted.Snapshot;
            Assert.All(exhausted.Results, r => Assert.IsType<InvalidDataException>(r.Fault));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalBudgetsCountInitializedBindingsAndArgumentLoanRows(bool parallel)
    {
        // Both argument positions designate the same individual. The managed
        // rights map merges aliases, but the native ABI needs two loan rows.
        var root = new PortableTypedFunction([I()], 0, I(),
            [Number(42), new(Op.Initialize, 0), new(Op.Designate, 0),
             new(Op.Designate, 0), new(Op.Call, 1), new(Op.Return)]);
        var read = new PortableTypedFunction([I(1), I(1)], 2, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var independent = new PortableTypedFunction([], 0, I(), [Number(99), new(Op.Return)]);
        PortableTypedFunction[] functions = [root, read, independent];
        foreach (var (individuals, loans) in new[] { (2, 2), (3, 1) })
        {
            var limited = PortableTypedTemporal.Run(functions, [0, 2], fuel: 20, parallel: parallel,
                maxIndividuals: individuals, maxLoans: loans);
            using var snapshot = limited.Snapshot;
            Assert.IsType<InvalidDataException>(limited.Results[0].Fault);
            Assert.Equal(15, limited.Results[0].RemainingFuel);
            Assert.Equal(1, limited.Results[0].Activations.Count(a => a.Kind == PortableLifecycleKind.Enter));
            Assert.Null(limited.Results[1].Fault);
            Assert.Equal(99L, limited.Results[1].Value!.Value.Bits);
        }
        var enough = PortableTypedTemporal.Run(functions, [0, 2], fuel: 20, parallel: parallel,
            maxIndividuals: 3, maxLoans: 2);
        using var enoughSnapshot = enough.Snapshot;
        Assert.All(enough.Results, r => Assert.Null(r.Fault));
        Assert.Equal(42L, enough.Results[0].Value!.Value.Bits);
        Assert.Equal(2, enough.Results[0].Activations.Count(a => a.Kind == PortableLifecycleKind.Enter));
        Assert.Throws<InvalidDataException>(() =>
            PortableTypedTemporal.Run(functions, [0], maxIndividuals: 0));
        Assert.Throws<InvalidDataException>(() =>
            PortableTypedTemporal.Run(functions, [0], maxLoans: 0));
    }

    [Fact]
    public void FuelTrapAndInvalidUnusedFunctionFailClosed()
    {
        var loop = new PortableTypedFunction([], 0, I(), [new(Op.Jump, 0)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run([loop], fuel: 10));
        var temporal = PortableTypedTemporal.Run([loop], [0, 0], fuel: 10);
        using var trace = temporal.Snapshot;
        Assert.All(temporal.Results, item => Assert.IsType<InvalidDataException>(item.Fault));
        var trap = loop with { Code = [new(Op.Trap)] };
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run([trap]));
        var good = loop with { Code = [Number(1), new(Op.Return)] };
        var bad = new PortableTypedFunction([], 0, I(1), [Number(1), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run([good, bad]));
    }
}
