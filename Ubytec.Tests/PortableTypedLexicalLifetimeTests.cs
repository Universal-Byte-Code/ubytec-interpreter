using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedLexicalLifetimeTests
{
    private static PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
    private static PortableEntityTypeEntry Void => new(PrimitiveType.Void, TypeModifiers.None, 0);
    private static PortableTypedInstruction Literal() => new(Op.Push, LiteralType: I());
    private static PortableTypedLexicalLayout Layout(int[] owners, int[] regions, params int[][] paths) =>
        new(paths, owners, regions);

    [Fact]
    public void EachIterationCanInitializeAndRetireItsOwnIndividual()
    {
        var f = new PortableTypedFunction([I()], 0, Void,
            [new(Op.Nop), Literal(), new(Op.Initialize, 0), new(Op.Designate, 0),
             new(Op.Evaluate), new(Op.Stack, Opcode: 0x12), Literal(), new(Op.BranchFalse, 9),
             new(Op.Jump, 1), new(Op.Return)],
            Layout([1], [1], [-1], [-1,1], [-1,1], [-1,1], [-1,1], [-1,1],
                [-1,1], [-1,1], [-1,1], [-1]));
        PortableDesignationProvenance.VerifyModule([f]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule(
            [f with { Lexical = f.Lexical! with { IterationRegions = [] } }]));
    }

    [Fact]
    public void ScopeExitCannotCarryLocalDesignationOnStack()
    {
        var f = new PortableTypedFunction([I()], 0, Void,
            [new(Op.Nop), Literal(), new(Op.Initialize, 0), new(Op.Designate, 0),
             new(Op.Stack, Opcode: 0x12), new(Op.Return)],
            Layout([1], [], [-1], [-1,1], [-1,1], [-1,1], [-1], [-1]));
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([f]));
    }

    [Fact]
    public void InnerIndividualCannotSurviveInOuterBinding()
    {
        var f = new PortableTypedFunction([I(), I(1)], 0, Void,
            [new(Op.Nop), Literal(), new(Op.Initialize, 0), new(Op.Designate, 0),
             new(Op.Initialize, 1), new(Op.Return)],
            Layout([1,-1], [], [-1], [-1,1], [-1,1], [-1,1], [-1,1], [-1]));
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([f]));
    }

    [Fact]
    public void OuterIndividualCanBeDesignatedAcrossNestedRetirement()
    {
        var f = new PortableTypedFunction([I(), I(1)], 1, I(),
            [new(Op.Nop), new(Op.Designate, 0), new(Op.Initialize, 1), new(Op.Designate, 0),
             new(Op.Evaluate), new(Op.Return)],
            Layout([-1,1], [], [-1], [-1,1], [-1,1], [-1,1], [-1], [-1]));
        PortableDesignationProvenance.VerifyModule([f]);
    }

    [Fact]
    public void BackEdgeCannotRebindOldIterationDesignationToNewIndividual()
    {
        var f = new PortableTypedFunction([I(), I()], 1, Void,
            [new(Op.Designate, 0), new(Op.Stack, Opcode: 0x12), Literal(), new(Op.Initialize, 1),
             new(Op.Designate, 1), new(Op.Jump, 1)],
            Layout([-1,1], [1], [-1], [-1,1], [-1,1], [-1,1], [-1,1], [-1,1]));
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([f]));
    }

    [Fact]
    public void JumpIntoRegionMiddleAndInactiveBindingAreRejectedEvenIfUnreachable()
    {
        var jump = new PortableTypedFunction([], 0, Void,
            [new(Op.Jump, 2), new(Op.Nop), new(Op.Return)],
            Layout([], [], [-1], [-1,1], [-1,1]));
        var inactive = new PortableTypedFunction([I()], 0, Void,
            [new(Op.Return), new(Op.Nop), new(Op.Trap), new(Op.Designate, 0), new(Op.Trap)],
            Layout([1], [], [-1], [-1,1], [-1,1], [-1], [-1]));
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([jump]));
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([inactive]));
    }
}
