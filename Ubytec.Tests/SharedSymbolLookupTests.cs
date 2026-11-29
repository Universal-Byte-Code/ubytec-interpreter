using Ubytec.Language.Syntax.Scopes;
using Xunit;

namespace Ubytec.Tests;

public class SharedSymbolLookupTests
{
    private static Dictionary<string, Dictionary<string, int>> Peers() => new(StringComparer.Ordinal)
    {
        ["A"] = new(StringComparer.OrdinalIgnoreCase) { ["ADD"] = 7 },
        ["B"] = new(StringComparer.OrdinalIgnoreCase) { ["ADD"] = 7, ["SUB"] = 9 }
    };

    [Fact]
    public void ExactAndNearestDoNotUsePeerAmbiguityRules()
    {
        var owners = Peers();
        Assert.True(LexicalLookup.TryResolveQualified(owners, "B", "add", out int target));
        Assert.Equal(7, target);
        Assert.False(LexicalLookup.TryResolveQualified(owners, "a", "ADD", out target));
        Assert.Equal(0, target);
        Assert.False(LexicalLookup.TryResolveQualified(owners, "A", "SUB", out target));
        IReadOnlyDictionary<string, int>[] lexical =
        [
            new Dictionary<string, int>(StringComparer.Ordinal) { ["X"] = 1 },
            new Dictionary<string, int>(StringComparer.Ordinal) { ["X"] = 2, ["Y"] = 3 }
        ];
        Assert.True(LexicalLookup.TryResolve(lexical, "X", out target));
        Assert.Equal(1, target);
        Assert.True(LexicalLookup.TryResolve(lexical, "Y", out target));
        Assert.Equal(3, target);
        Assert.False(LexicalLookup.TryResolve(lexical, "x", out target));
        Assert.False(LexicalLookup.TryResolveExact(lexical[0], "Y", out target));
    }

    [Fact]
    public void UniquePeerLookupRejectsDistinctOwnersEvenWithEqualValues()
    {
        var owners = Peers();
        Assert.Equal(SymbolResolutionStatus.Found, LexicalLookup.ResolveUnique(owners, ["A", "A"], "add", out int target));
        Assert.Equal(7, target);
        Assert.Equal(SymbolResolutionStatus.Ambiguous, LexicalLookup.ResolveUnique(owners, ["A", "B"], "ADD", out target));
        Assert.Equal(0, target);
        Assert.Equal(SymbolResolutionStatus.Ambiguous, LexicalLookup.ResolveUnique(owners, ["B", "A"], "ADD", out target));
        Assert.Equal(0, target);
        Assert.Equal(SymbolResolutionStatus.Missing, LexicalLookup.ResolveUnique(owners, ["A"], "SUB", out target));
        Assert.Equal(0, target);
        Assert.Equal(SymbolResolutionStatus.Found, LexicalLookup.ResolveUnique(owners, ["A", "B"], "SUB", out target));
        Assert.Equal(9, target);
    }
}
