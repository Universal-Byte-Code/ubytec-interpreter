using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class StaticDesignationIdentityTests
{
    private static CompilationScopes Scopes()
    {
        var scalar = StaticStorageLayout.Scalar(new UType(PrimitiveType.UInt16), 8);
        var item = StaticStorageLayout.Aggregate(
            new UType(PrimitiveType.CustomType, id: Guid.NewGuid(), name: "Item"),
            [("first", scalar), ("second", scalar)]);
        var root = StaticStorageLayout.Aggregate(
            new UType(PrimitiveType.CustomType, id: Guid.NewGuid(), name: "Root"),
            [("items", StaticStorageLayout.ArrayOf(item, 3))]);
        var storage = new ActivationStorageLayout();
        var frame = new ScopeContext { DeclaredByKeyword = "func", StartLabel = "identity_test" };
        frame.Symbols.Add("a", storage.ReserveBinding("a", root));
        frame.Symbols.Add("b", storage.ReserveBinding("b", root));
        frame.Callables.Add("Next", new CallableBinding("Next", "next_index", 0, new UType(PrimitiveType.Int64)));
        var scopes = new CompilationScopes();
        scopes.Push(frame);
        return scopes;
    }

    private static string Compile(string source) => ScalarExpressions.CompileNative(
        ScalarExpressions.Parse([new SyntaxToken(source, 1, 0, source.Length, [])]),
        null, Scopes());

    [Theory]
    [InlineData("a == a", 1)]
    [InlineData("a == b", 0)]
    [InlineData("a == a.items", 0)]
    [InlineData("a.items == a.items[0]", 0)]
    [InlineData("a.items[0] == a.items[0].first", 0)]
    [InlineData("a.items[0].first == a.items[0].second", 0)]
    [InlineData("a.items[0].second == a.items[1].first", 0)]
    [InlineData("a.items[2].second == a.items[2].second", 1)]
    [InlineData("a.items[2].second != b.items[2].second", 1)]
    [InlineData("a.items[Next()].first == a.items[Next()].first", 1)]
    [InlineData("a.items[Next()].first == b.items[Next()].first", 0)]
    public void IdentityIsIndependentOfStorageAndEvaluatesBothPaths(string source, int expected)
    {
        string body = Compile(source);
        Assert.DoesNotContain("lea ", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[rbp", body, StringComparison.OrdinalIgnoreCase);
        int expectedCalls = source.Contains("Next()", StringComparison.Ordinal) ? 2 : 0;
        Assert.Equal(expectedCalls, body.Split("call next_index", StringSplitOptions.None).Length - 1);
        Assert.Equal(new long[] { 999, expected }, NativeStack.Run("push 999\n" + body, 2,
            "next_index:\n  mov eax, 1\n  ret"));
    }

    [Theory]
    [InlineData("a.missing == b")]
    [InlineData("a.items[0].first[0] == a")]
    [InlineData("a.items == @b.items")]
    public void InvalidIdentityPathsAreRejected(string source) =>
        Assert.Throws<SyntaxException>(() => Compile(source));
}
