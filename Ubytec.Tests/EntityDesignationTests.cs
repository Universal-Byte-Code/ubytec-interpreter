using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class EntityDesignationTests
{
    private static ScalarExpressionFragment Parse(string source) =>
        ScalarExpressions.Parse([new SyntaxToken(source, 1, 0, source.Length, [])]);

    [Fact]
    public void EvaluationIsAComposableOperator()
    {
        var expression = Parse("@@buffer.items[Next()]");
        Assert.Equal("evaluate", expression.Operator);
        Assert.Equal("evaluate", expression.Operands[0].Operator);
        Assert.Equal("index", expression.Operands[0].Operands[0].Operator);
        Assert.Equal("evaluate", Parse("@(buffer.items[1])").Operator);
        Assert.Equal("post++", Parse("@buffer++").Operator);
        Assert.Equal("evaluate", Parse("@buffer++").Operands[0].Operator);
        Assert.Throws<SyntaxException>(() => ScalarExpressions.EmitValue(Parse("@@x"), null,
            _ => PrimitiveType.Int64, _ => { }, _ => { }, _ => { }, _ => { }));
    }

    [Theory]
    [InlineData("buffer", false)]
    [InlineData("@buffer", true)]
    [InlineData("buffer.items[Next()].value", false)]
    [InlineData("@buffer.items[Next()].value", true)]
    public void DesignationAndEvaluationAreIndependentOfPath(string source, bool evaluated)
    {
        Assert.True(EntityDesignation.TryResolve(Parse(source), out var designation));
        Assert.Equal("buffer", designation.RootName);
        Assert.Equal(evaluated, designation.Evaluated);
        var root = designation.Path;
        while (root.Operator is "member" or "index") root = root.Operands[0];
        Assert.Equal("symbol", root.Operator);
        Assert.Equal("buffer", root.Value);
        Assert.Equal(new[] { "buffer" }, ScalarExpressions.References(Parse(source)).ToArray());
    }

    [Theory]
    [InlineData("buffer")]
    [InlineData("buffer.items[2]")]
    [InlineData("buffer + 1")]
    public void DesignationIsNotImplicitlyEvaluatedAsAnInteger(string source)
    {
        var error = Assert.Throws<SyntaxException>(() => ScalarExpressions.EmitValue(
            Parse(source), null, _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
        Assert.Contains("designation is not a scalar value", error.Message);
    }

    [Fact]
    public void MutationConsumesDesignation()
    {
        var operations = new List<string>();
        ScalarExpressions.EmitValue(Parse("x = 42"), null, _ => PrimitiveType.Int64,
            v => operations.Add($"push:{v}"), n => operations.Add($"load:{n}"),
            n => operations.Add($"store:{n}"), _ => throw new InvalidOperationException());
        Assert.Equal(new[] { "push:42", "store:x", "load:x" }, operations);
    }

    [Theory]
    [InlineData("@x = 42")]
    [InlineData("@x++")]
    [InlineData("++@x")]
    [InlineData("@buffer.items[1] = 42")]
    public void EvaluatedTargetIsRejected(string source)
    {
        var error = Assert.Throws<SyntaxException>(() => ScalarExpressions.EmitValue(
            Parse(source), null, _ => PrimitiveType.Int64, _ => { }, _ => { }, _ => { }, _ => { }));
        Assert.Contains("unevaluated designation", error.Message);
    }

    [Theory]
    [InlineData("a == a", 1)]
    [InlineData("a != a", 0)]
    [InlineData("a == b", 0)]
    [InlineData("a != b", 1)]
    public void IdentityComparisonNeverReadsStoredValues(string source, int expected)
    {
        var stack = new List<ulong>();
        var resolved = new List<string>();
        ScalarExpressions.EmitValue(Parse(source), null, name =>
        {
            resolved.Add(name);
            return PrimitiveType.Int64;
        }, stack.Add, _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException());
        Assert.Equal((ulong)expected, Assert.Single(stack));
        Assert.Equal(2, resolved.Count);
    }

    [Theory]
    [InlineData("a == @b")]
    [InlineData("@a != b")]
    [InlineData("a == 42")]
    public void MixedEqualityIsRejected(string source) =>
        Assert.Throws<SyntaxException>(() => ScalarExpressions.EmitValue(Parse(source), null,
            _ => PrimitiveType.Int64, _ => { }, _ => { }, _ => { }, _ => { }));

    [Fact]
    public void SourceStatementUsesDesignationWithoutAtPrefix()
    {
        const string source = "module (name:\"designation\",version:\"0.1\",author:\"Ubytec\")\n{\nfunc Main() -> t_int64\n{\nt_int64 x 0;\nx = 41;\nx++;\nreturn @x;\n}\n}";
        var compiled = Ubytec.Language.AST.SourceCompiler.Compile(source);
        Assert.Equal(42L, Assert.Single(NativeStack.Run(
            $"call {compiled.GetFunctionLabel("Main")}\n  push rax", 1, compiled.Assembly)));
    }
}
