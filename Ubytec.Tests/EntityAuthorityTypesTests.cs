using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<int, long>;

namespace Ubytec.Tests;

public class EntityAuthorityTypesTests
{
    private static readonly EntityType I64 = EntityType.Of(PrimitiveType.Int64);
    private static readonly EntityType U64 = EntityType.Of(PrimitiveType.UInt64);
    private static ScalarExpressionFragment Parse(string source) =>
        ScalarExpressions.Parse([new SyntaxToken(source, 1, 0, source.Length, [])]);

    private static EntityExpressionTypes Types() => new(
        name => name == "u" ? U64 : I64,
        canAssignOrdinary: (_, _) => true,
        authority: name => name switch
        {
            "release" => new(0, EntityAuthorityOperation.Release, I64, I64),
            "read" => new(1, EntityAuthorityOperation.Read, new EntityType.Designation(I64), I64),
            "decrypt" => new(2, EntityAuthorityOperation.Decrypt, U64, I64),
            _ => throw new SyntaxException(0xBAD08C, "Unknown authority.")
        });

    [Theory]
    [InlineData("declassify @x using release", 0u, EntityAuthorityOperation.Release, "evaluate")]
    [InlineData("@x<release>", 0u, EntityAuthorityOperation.Release, "evaluate")]
    [InlineData("@x<read>", 1u, EntityAuthorityOperation.Read, "symbol")]
    [InlineData("@u<decrypt>", 2u, EntityAuthorityOperation.Decrypt, "evaluate")]
    public void ResolveByDeclaredOperationNotSpelling(string source, uint slot, EntityAuthorityOperation operation, string subject)
    {
        var types = Types();
        var expression = Parse(source);
        var use = types.ResolveAuthority(expression);
        Assert.Equal(slot, use.Signature.Slot);
        Assert.Equal(operation, use.Signature.Operation);
        Assert.Equal(subject, use.Subject.Operator);
        Assert.Equal(I64, types.Infer(expression));
    }

    [Theory]
    [InlineData("declassify @x using read")]
    [InlineData("declassify @u using decrypt")]
    [InlineData("@u<release>")]
    [InlineData("@x<decrypt>")]
    [InlineData("(@x + 1)<read>")]
    [InlineData("@x<missing>")]
    public void RejectWrongAuthorityEvenWithScalarConversions(string source) =>
        Assert.Throws<SyntaxException>(() => Types().Infer(Parse(source)));

    [Fact]
    public void SignatureCannotConvertReleaseOrTreatDesignationAsScalar()
    {
        Assert.Throws<SyntaxException>(() => new EntityAuthoritySignature(0, EntityAuthorityOperation.Release, I64, U64));
        Assert.Throws<SyntaxException>(() => new EntityAuthoritySignature(0, EntityAuthorityOperation.Release,
            new EntityType.Designation(I64), I64));
        Assert.Throws<SyntaxException>(() => new EntityAuthoritySignature(0, EntityAuthorityOperation.Read, I64, I64));
        Assert.Throws<SyntaxException>(() => Types().Infer(Parse("@x<release>").Operands[1]));
    }

    [Fact]
    public void TypedAuthorityCannotExecuteSpeculativelyOrMutateItsSubject()
    {
        int effects = 0;
        var runtime = new EntityEvaluation<int, long>(
            _ => { effects++; return 1; },
            _ => { effects++; return new Operand.Value(42); },
            (_, value) => { effects++; return value; },
            ScalarLiterals.Cell, b => b ? 1 : 0, (a, b) => a == b, (a, b) => a == b,
            types: Types());
        Assert.Throws<SyntaxException>(() => runtime.Evaluate(Parse("(@x + 1)<release>")));
        Assert.Throws<SyntaxException>(() => runtime.Evaluate(Parse("((x = 7) + @x)<release>")));
        Assert.Equal(0, effects);
    }
}
