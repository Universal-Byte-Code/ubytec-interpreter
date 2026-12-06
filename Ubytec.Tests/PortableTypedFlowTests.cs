using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedFlowTests
{
    private static PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
    private static PortableEntityTypeEntry B() => new(PrimitiveType.Bool, TypeModifiers.None, 0);
    private static PortableTypedFunction Function(PortableTypedInstruction[] code) => new([I(), I(1)], 0, I(), code);
    private static IReadOnlyDictionary<int, IReadOnlyList<EntityType>> Verify(params PortableTypedInstruction[] code) =>
        PortableTypedFlow.Verify([Function(code)], 0);

    [Fact]
    public void HotTypedRegionMetadataPreservesExactSitesAcrossDirectMapCollisions()
    {
        var runtime = new PortableRuntimeIdentity();
        var code = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 192)
            .Append(new PortableTypedInstruction(Op.Return)).ToArray();
        var loaded = runtime.RegisterManagedTyped([Function(code)], new string('A', 64));
        var context = runtime.CreateContext();
        var active = runtime.EnterObserved(context, loaded, 0).Activation;
        var first = runtime.CurrentTypedInstructionEvent(active, 0);
        runtime.CurrentTypedInstructionEvent(active, 64);
        Assert.NotSame(first, runtime.CurrentTypedInstructionEvent(active, 0));

        var region = new PortableTypedRegionPlan.Region(0, 192);
        var sites = Enumerable.Range(0, 192)
            .Select(pc => runtime.CurrentTypedInstructionEvent(active, pc, region)).ToArray();
        for (int pass = 0; pass < 3; ++pass)
            for (int pc = 191; pc >= 0; --pc)
            {
                var value = runtime.CurrentTypedInstructionEvent(active, pc, region);
                Assert.Same(sites[pc], value);
                Assert.Equal(pc, value.Instruction!.InstructionOrdinal);
                Assert.Equal(active.Ordinal, value.Activation.ActivationOrdinal);
            }
        Assert.Same(sites[0], runtime.CurrentTypedInstructionEvent(active, 0));
        Assert.Same(sites[0], runtime.CurrentTypedInstructionEvent(active, 0, new(-1, int.MaxValue)));
        Assert.Throws<InvalidDataException>(() => runtime.CurrentTypedInstructionEvent(active, 999, region));

        var nested = runtime.EnterObserved(context, loaded, 0).Activation;
        var nestedSite = runtime.CurrentTypedInstructionEvent(nested, 0, region);
        Assert.NotSame(sites[0], nestedSite);
        Assert.Equal(nested.Ordinal, nestedSite.Activation.ActivationOrdinal);
        Assert.Throws<InvalidOperationException>(() => runtime.CurrentTypedInstructionEvent(active, 0, region));
        runtime.CloseObserved(nested);
        Assert.Same(sites[0], runtime.CurrentTypedInstructionEvent(active, 0, region));
        runtime.CloseObserved(active);
        runtime.Unload(loaded);
        runtime.RetireContext(context);
    }

    [Fact]
    public void DesignationDiamondJoinsBeforeRecursiveEvaluation()
    {
        var evidence = Verify(new(Op.Push, LiteralType: B()), new(Op.BranchFalse, 4),
            new(Op.Designate, 0), new(Op.Jump, 6),
            new(Op.Designate, 1), new(Op.Evaluate),
            new(Op.Evaluate), new(Op.Return));
        Assert.Equal(I(1).ToEntityType(), Assert.Single(evidence[6]));
        Assert.Equal(I().ToEntityType(), Assert.Single(evidence[7]));
    }

    [Fact]
    public void EqualDepthCannotHideDifferentTypesAtJoin()
    {
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Push, LiteralType: B()), new(Op.BranchFalse, 4),
            new(Op.Designate, 0), new(Op.Jump, 5), new(Op.Push, LiteralType: I()),
            new(Op.Trap)));
    }

    [Fact]
    public void LoopsReachFixedPointAndRejectTypeChangingBackEdges()
    {
        var evidence = Verify(new(Op.Designate, 0), new(Op.Push, LiteralType: B()),
            new(Op.BranchFalse, 4), new(Op.Jump, 1), new(Op.Evaluate), new(Op.Return));
        Assert.Equal(I(1).ToEntityType(), Assert.Single(evidence[1]));
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Designate, 0),
            new(Op.Evaluate), new(Op.Jump, 1)));
    }

    [Fact]
    public void CallsAndStorePreserveExactDesignationType()
    {
        var callee = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var caller = Function([new(Op.Designate, 1), new(Op.Designate, 0), new(Op.Call, 1),
            new(Op.Store), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var evidence = PortableTypedFlow.Verify([caller, callee], 0);
        Assert.Equal(I(1).ToEntityType(), evidence[3][1]);
        PortableTypedFlow.Verify([caller, callee], 1);
        Assert.Throws<InvalidDataException>(() => PortableTypedFlow.Verify(
            [caller with { Code = [new(Op.Push, LiteralType: I()), new(Op.Call, 1), new(Op.Trap)] }, callee], 0));
    }

    [Fact]
    public void ScalarForgeryPredicateAndReturnMismatchFail()
    {
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Push, LiteralType: I(1)), new(Op.Trap)));
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Designate, 0), new(Op.Scalar, Opcode: 0x25), new(Op.Return)));
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Designate, 0), new(Op.BranchFalse, 2), new(Op.Trap)));
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Designate, 0), new(Op.Return)));
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Push, LiteralType: I()), new(Op.Evaluate), new(Op.Return)));
        Assert.Throws<InvalidDataException>(() => Verify(new PortableTypedInstruction(Op.Nop)));
        Assert.Throws<InvalidDataException>(() => Verify(new(Op.Trap), new(Op.Jump, 99)));
    }
}
