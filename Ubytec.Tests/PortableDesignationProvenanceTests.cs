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
    public void UninitializedAndReadonlyAreRejectedButSafeDiamondJoins()
    {
        var uninitialized = new PortableTypedFunction([I()], 0, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var readOnly = new PortableTypedFunction([I(0, TypeModifiers.ReadOnly)], 0, Void,
            [Literal(), new(Op.Initialize, 0), new(Op.Designate, 0), Literal(), new(Op.Store), new(Op.Return)]);
        var diamond = new PortableTypedFunction([I(), I()], 2, I(),
            [Literal(), new(Op.BranchFalse, 4), new(Op.Designate, 0), new(Op.Jump, 5),
             new(Op.Designate, 1), new(Op.Evaluate), new(Op.Return)]);
        foreach (var function in new[] { uninitialized, readOnly })
            Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([function]));
        PortableDesignationProvenance.VerifyModule([diamond]);
    }

    [Fact]
    public void MultipleLoanReturnOriginsAreAdmittedButLocalAlternativesCannotEscape()
    {
        var select = new PortableTypedFunction([I(1), I(1)], 2, I(1),
            [Literal(), new(Op.BranchFalse, 5), new(Op.Designate, 0), new(Op.Evaluate),
             new(Op.Jump, 7), new(Op.Designate, 1), new(Op.Evaluate), new(Op.Return)]);
        var caller = new PortableTypedFunction([I(), I()], 2, I(),
            [new(Op.Designate, 0), new(Op.Designate, 1), new(Op.Call, 1), new(Op.Evaluate), new(Op.Return)]);
        PortableDesignationProvenance.VerifyModule([caller, select]);

        var escape = new PortableTypedFunction([I(1), I()], 2, I(1),
            [Literal(), new(Op.BranchFalse, 5), new(Op.Designate, 0), new(Op.Evaluate),
             new(Op.Jump, 6), new(Op.Designate, 1), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([escape]));
    }

    [Fact]
    public void AmbiguousReferenceStoreWeaklyUpdatesAllPossibleDestinations()
    {
        var function = new PortableTypedFunction([I(1), I(), I(1), I(1)], 2, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Initialize, 2),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Initialize, 3),
             Literal(), new(Op.BranchFalse, 10), new(Op.Designate, 2), new(Op.Jump, 11),
             new(Op.Designate, 3), new(Op.Designate, 1), new(Op.Store),
             new(Op.Designate, 2), new(Op.Evaluate), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([function]));
    }

    [Fact]
    public void BackEdgeWideningRevisitsAnInitiallySafeReturn()
    {
        var function = new PortableTypedFunction([I(1), I(), I(1)], 2, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Initialize, 2),
             Literal(), new(Op.BranchFalse, 9), new(Op.Designate, 2),
             new(Op.Designate, 1), new(Op.Store), new(Op.Jump, 3),
             new(Op.Designate, 2), new(Op.Evaluate), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([function]));
    }

    [Fact]
    public void AnyReadonlyAlternativeRejectsStoreOrUnrestrictedLoan()
    {
        var store = new PortableTypedFunction([I(), I(0, TypeModifiers.ReadOnly)], 2, Void,
            [Literal(), new(Op.BranchFalse, 4), new(Op.Designate, 0), new(Op.Jump, 5),
             new(Op.Designate, 1), Literal(), new(Op.Store), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([store]));
        var caller = new PortableTypedFunction([I(0, TypeModifiers.ReadOnly)], 1, Void,
            [new(Op.Designate, 0), new(Op.Call, 1), new(Op.Return)]);
        var writer = new PortableTypedFunction([I(1)], 1, Void,
            [new(Op.Designate, 0), new(Op.Evaluate), Literal(), new(Op.Store), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([caller, writer]));
    }

    [Fact]
    public void ReadOnlyLoanIsAdmittedAndWriteEffectsPropagateThroughCalls()
    {
        var caller = new PortableTypedFunction([I(0, TypeModifiers.ReadOnly)], 1, I(),
            [new(Op.Designate, 0), new(Op.Call, 1), new(Op.Return)]);
        var relay = new PortableTypedFunction([I(1)], 1, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Call, 2), new(Op.Return)]);
        var reader = new PortableTypedFunction([I(1)], 1, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var summaries = PortableDesignationProvenance.InferModule([caller, relay, reader]);
        Assert.Equal(PortableLoanAccess.Read, summaries[1].Access[0]);
        Assert.Equal(PortableLoanAccess.Read, summaries[2].Access[0]);
        var writer = reader with { Code =
            [new(Op.Designate, 0), new(Op.Evaluate), Literal(), new(Op.Store), Literal(), new(Op.Return)] };
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([caller, relay, writer]));
    }

    [Fact]
    public void ExactReturnSummaryDoesNotConfuseUnusedLocalArgumentWithForwardedLoan()
    {
        var caller = new PortableTypedFunction([I(1), I()], 2, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Designate, 1), new(Op.Call, 1), new(Op.Return)]);
        var first = new PortableTypedFunction([I(1), I(1)], 2, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        var summaries = PortableDesignationProvenance.InferModule([caller, first]);
        Assert.Equal(0, Assert.Single(summaries[0].ReturnArguments));
        Assert.Equal(0, Assert.Single(summaries[1].ReturnArguments));
        Assert.All(summaries[1].Access, x => Assert.Equal(PortableLoanAccess.None, x));
        var second = first with { Code = [new(Op.Designate, 1), new(Op.Evaluate), new(Op.Return)] };
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule([caller, second]));
    }

    [Fact]
    public void RecursiveReturnAndReadRequirementsReachFixedPoint()
    {
        var recur = new PortableTypedFunction([I(1), I(1)], 2, I(1),
            [Literal(), new(Op.BranchFalse, 5), new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return),
             new(Op.Designate, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Stack, Opcode: 0x12),
             new(Op.Designate, 1), new(Op.Evaluate), new(Op.Designate, 0), new(Op.Evaluate),
             new(Op.Call, 0), new(Op.Return)]);
        var summary = Assert.Single(PortableDesignationProvenance.InferModule([recur]));
        Assert.Equal(new[] { 0, 1 }, summary.ReturnArguments.ToArray());
        Assert.All(summary.Access, x => Assert.Equal(PortableLoanAccess.Read, x));
    }

    [Fact]
    public void AliasedArgumentsDoNotCreateExclusiveRightsOrBypassReadonly()
    {
        var caller = new PortableTypedFunction([I()], 1, Void,
            [new(Op.Designate, 0), new(Op.Designate, 0), new(Op.Call, 1), new(Op.Return)]);
        var callee = new PortableTypedFunction([I(1), I(1)], 2, Void,
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Stack, Opcode: 0x12),
             new(Op.Designate, 1), new(Op.Evaluate), Literal(), new(Op.Store), new(Op.Return)]);
        var summaries = PortableDesignationProvenance.InferModule([caller, callee]);
        Assert.Equal(PortableLoanAccess.Read, summaries[1].Access[0]);
        Assert.Equal(PortableLoanAccess.Write, summaries[1].Access[1]);
        Assert.Throws<InvalidDataException>(() => PortableDesignationProvenance.VerifyModule(
            [caller with { Bindings = [I(0, TypeModifiers.ReadOnly)] }, callee]));
    }


    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(PortableDesignationProvenance.MaxFlowMemoCells)]
    public void FlowMemoPreservesFixedPointAndRejectsLateWrite(int memoCells)
    {
        var functions = FlowMemoChain(24);
        var expected = PortableDesignationProvenance.InferModule(functions, flowMemoCells: 0);
        var actual = PortableDesignationProvenance.InferModule(functions, flowMemoCells: memoCells);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < actual.Count; i++)
        {
            Assert.Equal(expected[i].Access.ToArray(), actual[i].Access.ToArray());
            Assert.Equal(expected[i].ReturnArguments.ToArray(), actual[i].ReturnArguments.ToArray());
            Assert.Equal(expected[i].DerivedReturns.ToArray(), actual[i].DerivedReturns.ToArray());
            Assert.Equal(PortableLoanAccess.Read, Assert.Single(actual[i].Access));
        }
        // A write discovered at the end must still propagate to the
        // read-only argument in the first function on a later visit.
        functions[0] = new([I(0, TypeModifiers.ReadOnly)], 1, I(),
            [new(Op.Designate, 0), new(Op.Call, 1), new(Op.Return)]);
        functions[^1] = functions[^1] with { Code =
            [new(Op.Designate, 0), new(Op.Evaluate), Literal(), new(Op.Store), Literal(), new(Op.Return)] };
        Assert.Throws<InvalidDataException>(() =>
            PortableDesignationProvenance.InferModule(functions, flowMemoCells: memoCells));
    }

    internal static PortableTypedFunction[] FlowMemoChain(int count)
    {
        var functions = new PortableTypedFunction[count];
        for (int i = 0; i < count - 1; i++)
            functions[i] = new([I(1)], 1, I(),
                [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Call, i + 1), new(Op.Return)]);
        functions[^1] = new([I(1)], 1, I(),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        return functions;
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
