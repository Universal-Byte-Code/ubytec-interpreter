using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;
using Operand = Ubytec.Language.Operations.EntityOperand<int, long>;

namespace Ubytec.Tests;

public class EntityExpressionTypesTests
{
    private static readonly EntityType I64 = EntityType.Of(PrimitiveType.Int64);
    private static readonly EntityType U64 = EntityType.Of(PrimitiveType.UInt64);
    private static readonly EntityType Bool = EntityType.Of(PrimitiveType.Bool);
    private static EntityType Ref(EntityType type) => new EntityType.Designation(type);
    private static ScalarExpressionFragment Parse(string text) =>
        ScalarExpressions.Parse([new SyntaxToken(text, 1, 0, text.Length, [])]);

    private static EntityExpressionTypes Types() => new(name => name switch
    {
        "x" or "y" => I64,
        "u" => U64,
        "ref" => Ref(I64),
        "outer" => Ref(Ref(I64)),
        _ => throw new InvalidOperationException()
    }, callable: name => name switch
    {
        "Pick" => new([Ref(I64)], Ref(I64)),
        "Next" => new([], I64),
        _ => throw new InvalidOperationException()
    });

    [Fact]
    public void TypesOfNestedEvaluationsAndReferenceReturningCalls()
    {
        var types = Types();
        Assert.Equal(Ref(Ref(I64)), types.Infer(Parse("ref")));
        Assert.Equal(Ref(I64), types.Infer(Parse("@ref")));
        Assert.Equal(I64, types.Infer(Parse("@@ref")));
        Assert.Equal(I64, types.Infer(Parse("@@@outer")));
        Assert.Equal(I64, types.Infer(Parse("@Pick(x)")));
        Assert.Equal(Ref(I64), types.Infer(Parse("ref = y")));
        Assert.Equal(I64, types.Infer(Parse("@ref = 50")));
        Assert.Equal(Bool, types.Infer(Parse("x == @ref")));
        Assert.Equal(Bool, types.Infer(Parse("x == u")));
        Assert.Equal(Bool, types.Infer(Parse("@x == @@ref")));
        Assert.Equal(I64, EntityExpressionTypes.Load(types.Infer(Parse("@ref"))));
    }

    [Theory]
    [InlineData("@@x")]
    [InlineData("@x = 1")]
    [InlineData("x = y")]
    [InlineData("ref = 1")]
    [InlineData("ref = u")]
    [InlineData("outer = x")]
    [InlineData("x == @y")]
    [InlineData("Pick(@x)")]
    [InlineData("Pick(u)")]
    public void RejectsInvalidTypes(string source) =>
        Assert.Throws<SyntaxException>(() => Types().Infer(Parse(source)));

    [Fact]
    public void ReferenceTargetTypesAreInvariantEvenWithOrdinaryConversions()
    {
        var types = new EntityExpressionTypes(_ => I64, canAssignOrdinary: (_, _) => true);
        types.RequireAssignable(I64, U64);
        Assert.Throws<SyntaxException>(() => types.RequireAssignable(Ref(I64), Ref(U64)));
        Assert.Throws<SyntaxException>(() => types.RequireAssignable(Ref(Ref(I64)), Ref(Ref(U64))));
    }

    [Fact]
    public void NominalTypesUseIdentityNotSpellingOrDeclarationModifiers()
    {
        var id = Guid.NewGuid();
        var a = new EntityType.Ordinary(new UType(PrimitiveType.CustomType, TypeModifiers.ReadOnly, id, "A"));
        var b = new EntityType.Ordinary(new UType(PrimitiveType.CustomType, TypeModifiers.Local, id, "Alias"));
        Assert.Equal(a, b);
        Assert.NotEqual(a, new EntityType.Ordinary(new UType(PrimitiveType.CustomType, id: Guid.NewGuid(), name: "A")));
        Assert.NotEqual(a, new EntityType.Ordinary(new UType(PrimitiveType.CustomType, TypeModifiers.Nullable, id, "A")));
        Assert.NotEqual(Ref(a), a);
    }

    [Fact]
    public void TypeCheckRejectsBeforeExecutingAnyOperand()
    {
        int effects = 0;
        var runtime = new EntityEvaluation<int, long>(
            _ => { effects++; return 1; },
            _ => { effects++; return new Operand.Value(42); },
            (_, value) => { effects++; return value; },
            ScalarLiterals.Cell, b => b ? 1 : 0, (a, b) => a == b, (a, b) => a == b,
            call: (_, _) => { effects++; return new Operand.Value(1); }, types: Types());
        Assert.Throws<SyntaxException>(() => runtime.Evaluate(Parse("ref = Next()")));
        Assert.Throws<SyntaxException>(() => runtime.Evaluate(Parse("Pick(@x)")));
        Assert.Equal(0, effects);
    }

    [Fact]
    public void MemberAndIndexTypesComposeThroughEvaluatedReference()
    {
        var item = new EntityType.Ordinary(new UType(PrimitiveType.CustomType, id: Guid.NewGuid(), name: "Item"));
        var array = new EntityType.Ordinary(new UType(PrimitiveType.CustomType,
            TypeModifiers.IsArray, item.Type.ID, "Item", 4));
        var types = new EntityExpressionTypes(_ => Ref(array),
            memberContent: (type, name) => type == item && name == "value" ? I64 : throw new InvalidOperationException(),
            indexContent: (type, idx) => type == array && idx == I64 ? item : throw new InvalidOperationException());
        Assert.Equal(Ref(I64), types.Infer(Parse("(@ref)[0].value")));
        Assert.Equal(I64, types.Infer(Parse("@((@ref)[0].value)")));
        Assert.Equal(I64, types.Infer(Parse("(@ref)[0].value = 42")));
    }
}
