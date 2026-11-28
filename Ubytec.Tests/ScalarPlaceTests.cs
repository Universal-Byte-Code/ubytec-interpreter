using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class ScalarPlaceTests
{
    private static Ubytec.Language.Syntax.ExpressionFragments.ScalarExpressionFragment Parse(string text) =>
        ScalarExpressions.Parse([new SyntaxToken(text, 1, 0, text.Length, [])]);

    [Fact]
    public void SelectorsComposeWithCallsAndExpressions()
    {
        var expression = Parse("@entity.items[Foo(@i + 1)].value = 42");
        Assert.Equal("=", expression.Operator);
        var member = expression.Operands[0];
        Assert.Equal("member", member.Operator);
        Assert.Equal("value", member.Value);
        var index = member.Operands[0];
        Assert.Equal("index", index.Operator);
        Assert.Equal("items", index.Operands[0].Value);
        Assert.Equal("call", index.Operands[1].Operator);
        Assert.Equal("+", index.Operands[1].Operands[0].Operator);
        Assert.Equal(new[] { "entity", "i" }, ScalarExpressions.References(expression).ToArray());
    }

    [Theory]
    [InlineData("@entity.field")]
    [InlineData("@entity.field = 42")]
    [InlineData("++@entity.field")]
    [InlineData("@array[2]++")]
    public void AggregateAccessFailsClosedUntilLayoutIsAvailable(string source)
    {
        var expression = Parse(source);
        var error = Assert.Throws<SyntaxException>(() => ScalarExpressions.EmitValue(
            expression, null, _ => PrimitiveType.Int64, _ => { }, _ => { }, _ => { }, _ => { }));
        Assert.Contains("aggregate layout", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@entity.")]
    [InlineData("@entity.@field")]
    [InlineData("@array[]")]
    [InlineData("@array[2")]
    public void MalformedAccessPathsAreRejected(string source) =>
        Assert.Throws<SyntaxException>(() => Parse(source));

    [Fact]
    public void FrameAssignmentReturnsCanonicalStoredValue()
    {
        var operations = new List<string>();
        ScalarExpressions.EmitValue(Parse("@x = 42"), null, _ => PrimitiveType.Int64,
            value => operations.Add($"push:{value}"), name => operations.Add($"load:{name}"),
            name => operations.Add($"store:{name}"), _ => throw new InvalidOperationException());
        Assert.Equal(new[] { "push:42", "store:x", "load:x" }, operations);
    }
}
