using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableDesignationProvenanceTests
{
    private static PortableEntityTypeEntry I(int depth = 0, TypeModifiers modifiers = TypeModifiers.None) =>
        new(PrimitiveType.Int64, modifiers, depth);
    private static PortableEntityTypeEntry Void => new(PrimitiveType.Void, TypeModifiers.None, 0);
    private static PortableTypedInstruction Literal() => new(Op.Push, LiteralType: I());

    [Fact]
    public void ExplicitLoanCanBeReturnedAndRetainsCallerOrigin()
    {
        var caller = new PortableTypedFunction([I(), I(1)], 0, I(),
            [Literal(), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Call, 1),
             new(Op.Initialize, 1), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var forward = new PortableTypedFunction([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        PortableDesignationProvenance.VerifyModule([caller, forward]);
    }

    [Fact]
    public void CannotReturnOwnBindingEvenWhenTypeMatches()
    {
        var escape = new PortableTypedFunction([I()], 0, I(1),
            [Literal(), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([escape]));
    }

    [Fact]
    public void LoadingReferenceThroughLoanDoesNotAuthorizeTransitiveAccess()
    {
        var read = new PortableTypedFunction([I(2)], 1, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([read]));
        var identity = new PortableTypedFunction([I(2)], 1,
            new(PrimitiveType.Bool, TypeModifiers.None, 0),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate),
             new(Op.Stack, Opcode: 0x13), new(Op.IdentityEqual), new(Op.Return)]);
        PortableDesignationProvenance.VerifyModule([identity]);
    }

    [Fact]
    public void BorrowedReferenceStorageCannotReceiveEscapingLocal()
    {
        var escape = new PortableTypedFunction([I(2), I()], 1, Void,
            [Literal(), new(Op.Initialize, 1), new(Op.Designate, 0), new(Op.Evaluate),
             new(Op.Designate, 1), new(Op.Store), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([escape]));
    }

    [Fact]
    public void UninitializedReadonlyAndDivergentOriginAreRejected()
    {
        var uninitialized = new PortableTypedFunction([I()], 0, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var readOnly = new PortableTypedFunction([I(0, TypeModifiers.ReadOnly)], 0, Void,
            [Literal(), new(Op.Initialize, 0), new(Op.Designate, 0), Literal(), new(Op.Store), new(Op.Return)]);
        var diamond = new PortableTypedFunction([I(), I()], 2, I(),
            [Literal(), new(Op.BranchFalse, 4), new(Op.Designate, 0), new(Op.Jump, 5),
             new(Op.Designate, 1), new(Op.Evaluate), new(Op.Return)]);
        foreach (var function in new[] { uninitialized, readOnly, diamond })
            Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([function]));
    }

    [Fact]
    public void EveryFunctionIsCheckedEvenIfNeverCalled()
    {
        var good = new PortableTypedFunction([], 0, I(), [Literal(), new(Op.Return)]);
        var bad = new PortableTypedFunction([I()], 0, I(1),
            [Literal(), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([good, bad]));
    }
}
