using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Exceptions;
using Xunit;

namespace Ubytec.Tests;

public class AuthorityExpressionSyntaxTests
{
    private static ScalarExpressionFragment Parse(string expression)
    {
        using var token = new SyntaxToken(expression, 0, 0, expression.Length, []);
        return ScalarExpressions.Parse([token]);
    }

    [Theory]
    [InlineData("@value<releaseCapability>", "authority-apply")]
    [InlineData("declassify @value using releaseCapability", "declassify")]
    [InlineData("DECLASSIFY @value using releaseCapability", "declassify")]
    public void AuthorityApplicationAndExplicitReleaseAreDistinctNodes(string source, string operation)
    {
        var expression = Parse(source);
        Assert.Equal(operation, expression.Operator);
        Assert.Equal("evaluate", expression.Operands[0].Operator);
        Assert.Equal("value", expression.Operands[0].Operands[0].Value);
        Assert.Equal("authority", expression.Operands[1].Operator);
        Assert.Equal("releaseCapability", expression.Operands[1].Value);
        Assert.Empty(expression.Operands[1].Operands);
        Assert.Equal(new[] { "value" }, ScalarExpressions.References(expression).ToArray());
        Assert.Equal(new[] { "releaseCapability" }, ScalarExpressions.AuthorityReferences(expression).ToArray());
    }

    [Fact]
    public void GroupedAuthorityApplicationComposesWithArithmetic()
    {
        var expression = Parse("(@a + @b)<releaseCapability> + 1");
        Assert.Equal("+", expression.Operator);
        var application = expression.Operands[0];
        Assert.Equal("authority-apply", application.Operator);
        Assert.Equal("+", application.Operands[0].Operator);
        Assert.Equal("releaseCapability", application.Operands[1].Value);
    }

    [Theory]
    [InlineData("@a < @b", "<")]
    [InlineData("@a < b > @c", ">")]
    [InlineData("@a<b", "<")]
    [InlineData("@a <= @b", "<=")]
    [InlineData("@a >> 1", ">>")]
    public void ComparisonsAndShiftsRetainTheirGrammar(string source, string operation)
    {
        Assert.Equal(operation, Parse(source).Operator);
    }

    [Theory]
    [InlineData("declassify @value")]
    [InlineData("declassify @value using 42")]
    [InlineData("declassify @value using @cap")]
    [InlineData("@value<42>")]
    [InlineData("@value<cap + 1>")]
    public void MalformedAuthorityOperandsFailClosed(string source)
    {
        Assert.Throws<SyntaxException>(() => Parse(source));
    }

    [Theory]
    [InlineData("@value<releaseCapability>")]
    [InlineData("declassify @value using releaseCapability")]
    public void LegacyScalarLoweringRejectsAuthorityBeforeAnyEmission(string source)
    {
        int emitted = 0;
        Assert.Throws<SyntaxException>(() => ScalarExpressions.EmitValue(Parse(source), null,
            _ => throw new InvalidOperationException("Scalar resolver called for authority expression."),
            _ => emitted++, _ => emitted++, _ => emitted++, _ => emitted++));
        Assert.Equal(0, emitted);
    }

    [Fact]
    public void NamedDelegationIsDistinctFromAuthorityApplicationAndAssignment()
    {
        var node = Parse("Child(@target)<borrowed=original> + 1");
        Assert.Equal("+", node.Operator);
        var delegation = node.Operands[0];
        Assert.Equal("delegate-call", delegation.Operator);
        Assert.Equal("call", delegation.Operands[0].Operator);
        Assert.Equal("borrowed", delegation.Operands[1].Value);
        Assert.Equal("original", delegation.Operands[2].Value);
        Assert.All(delegation.Operands.Skip(1), n => Assert.Equal("authority", n.Operator));
    }

    [Fact]
    public void MultipleDelegationsDoNotSplitTheEnclosingArgumentList()
    {
        var node = Parse("Outer(Child(@target)<a=x,b=y>,2)");
        Assert.Equal("call", node.Operator);
        Assert.Equal(2, node.Operands.Length);
        var delegation = node.Operands[0];
        Assert.Equal("delegate-call", delegation.Operator);
        Assert.Equal(5, delegation.Operands.Length);
        Assert.Equal(new[] { "a", "x", "b", "y" },
            delegation.Operands.Skip(1).Select(n => n.Value).ToArray());
        Assert.All(delegation.Operands.Skip(1), n => Assert.Equal("authority", n.Operator));
    }

    [Theory]
    [InlineData("counter.Read()<borrowed=original>", "method-call")]
    [InlineData("invoke(counter,0)<borrowed=original>", "call")]
    public void DelegationRetainsTheUnderlyingInvocationKind(string source, string operation)
    {
        var node = Parse(source);
        Assert.Equal("delegate-call", node.Operator);
        Assert.Equal(operation, node.Operands[0].Operator);
        Assert.Equal("borrowed", node.Operands[1].Value);
        Assert.Equal("original", node.Operands[2].Value);
    }

    [Fact]
    public void AttenuationIsAuthorityMetadataNotMemberSelection()
    {
        var node = Parse("Child(n)<a=x.read,b=y>");
        var source = node.Operands[2];
        Assert.Equal("authority-attenuation", source.Operator);
        Assert.Equal("read", source.Value);
        Assert.Equal("authority", Assert.Single(source.Operands).Operator);
        Assert.Equal("x", source.Operands[0].Value);
        Assert.Equal(new[] { "a", "x", "b", "y" },
            ScalarExpressions.AuthorityReferences(node).ToArray());
        Assert.Throws<SyntaxException>(() => Parse("Child(n)<a=x.unknown>"));
    }
}
