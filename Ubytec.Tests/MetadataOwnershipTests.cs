using Ubytec.Language.Syntax.Fast.Metadata;
using Ubytec.Language.Grammar;
using Xunit;

namespace Ubytec.Tests;

public class MetadataOwnershipTests
{
    [Fact]
    public void CopiesShareGrowthAndDisposalWithoutDoubleFree()
    {
        var first = new MetadataRegistry(1);
        var alias = first;
        try
        {
            first.Add("one", 1);
            alias.Add("two", 2);
            for (int i = 0; i < 32; i++) first.Add("key" + i, i);
            Assert.Equal(34u, alias.Count);
            Assert.True(alias.TryGetValue("two", out var value));
            Assert.Equal("2", value);
            Assert.True(alias.TryGetByIndex(33, out var key, out var last));
            Assert.Equal("key31", key);
            Assert.Equal("31", last);
            Assert.False(alias.TryGetValue(new string('x', 64), out _));
            alias.Dispose();
            Assert.Equal(0u, first.Count);
            Assert.Throws<ObjectDisposedException>(() => first.Add("three", 3));
        }
        finally { first.Dispose(); alias.Dispose(); }
    }

    [Fact]
    public void InvalidEntryDoesNotChangeCountOrExistingValues()
    {
        using var registry = new MetadataRegistry(1);
        // A using variable is readonly; use an alias intentionally.
        var alias = registry;
        alias.Add("key", "value");
        Assert.Throws<ArgumentException>(() => alias.Add("bad", new string('é', 128)));
        Assert.Equal(1u, alias.Count);
        Assert.True(alias.TryGetValue("key", out var value));
        Assert.Equal("value", value);
    }

    [Fact]
    public void RepeatedBundledInitializationPreservesTokenization()
    {
        string code = "push 42";
        var first = LexicalAnalyst.TokenizeWithGrammar(code, null)
            .Select(t => (t.Source, string.Join(",", t.Scopes))).ToArray();
        for (int i = 0; i < 20; i++)
            Assert.Equal(first, LexicalAnalyst.TokenizeWithGrammar(code, null)
                .Select(t => (t.Source, string.Join(",", t.Scopes))).ToArray());
    }
}
