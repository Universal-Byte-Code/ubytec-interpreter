using Ubytec.Language.Syntax.Scopes;
using Xunit;

namespace Ubytec.Tests;

public class ContextualAccessTests
{
    private sealed record Owner(string Name, IReadOnlyDictionary<string, int> Symbols);

    [Fact]
    public void ResolvedOwnerIsRetainedAndDenialDoesNotSelectAnAncestor()
    {
        Owner inner = new("inner", new Dictionary<string, int> { ["X"] = 1 });
        Owner outer = new("outer", new Dictionary<string, int> { ["X"] = 2 });
        Assert.True(LexicalLookup.TryResolveOwned(new[] {inner, outer}, o => o.Symbols, "X", out var resolved));
        Assert.Same(inner, resolved.Owner);
        Assert.Equal(1, resolved.Target);
        Assert.Equal(ContextAccessDecision.Denied, ContextualAccess.Evaluate(ContextAccessRule.ExactOwner,
            new(SameOwner: ReferenceEquals(outer, resolved.Owner))));
        Assert.Equal(1, resolved.Target);
    }

    [Fact]
    public void LexicalVisibilityDoesNotEstablishFrameAccessOrModuleMembership()
    {
        ContextAccessFacts facts = new(InLexicalOwner: true, SameFrame: false);
        Assert.True(ContextualAccess.Allows(ContextAccessRule.LexicalDeclaration, facts));
        Assert.False(ContextualAccess.Allows(ContextAccessRule.OwnFrame, facts));
        Assert.Equal(ContextAccessDecision.Unestablished, ContextualAccess.Evaluate(ContextAccessRule.SameModule, facts));
        Assert.False(ContextualAccess.Allows(ContextAccessRule.SameModule, facts));
    }

    [Fact]
    public void StaticRelationshipsRemainIndependent()
    {
        ContextAccessFacts facts = new(InLexicalOwner: false, SameFrame: false, SameModule: true, SameOwner: false);
        Assert.True(ContextualAccess.Allows(ContextAccessRule.SameModule, facts));
        Assert.False(ContextualAccess.Allows(ContextAccessRule.ExactOwner, facts));
        Assert.False(ContextualAccess.Allows(ContextAccessRule.LexicalDeclaration, facts));
        Assert.False(ContextualAccess.Allows(ContextAccessRule.OwnFrame, facts));
        Assert.False(ContextualAccess.Allows((ContextAccessRule)999, facts));
        Assert.Equal(ContextAccessDecision.Unestablished, ContextualAccess.Evaluate(ContextAccessRule.OwnFrame, default));
    }
}
