using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using Id = Ubytec.Language.Portable.PortableScopedBindingInstanceId;
using Step = Ubytec.Language.Portable.PortableAggregateContract.Step;

namespace Ubytec.Tests;

public sealed class RuntimeEntityAuthorityTests
{
    private sealed class Environment
    {
        internal readonly PortableRuntimeIdentity Identity = new();
        internal readonly HashSet<Id> Declared = [];
        internal readonly PortableLoadedInstanceId Loaded;
        internal readonly PortableRuntimeContextId Context;
        internal readonly PortableActivationId Root;
        internal readonly PortableScopeInstanceId Scope;
        internal readonly RuntimeEntityAuthority Owner;
        internal readonly Id X, Y;

        internal Environment()
        {
            Loaded = Identity.RegisterManagedSource([2u], [1]);
            Context = Identity.CreateContext();
            Root = Identity.Enter(Context, Loaded, 0);
            Scope = Identity.EnterScope(Root);
            Owner = new(Identity, Root, Declared.Contains);
            X = Declare(Owner, Scope, 0);
            Y = Declare(Owner, Scope, 1, true);
            Owner.AdmitSourceLoans(null, []);
        }

        internal Id Declare(RuntimeEntityAuthority bank, PortableScopeInstanceId scope, uint index, bool readOnly = false)
        {
            var id = Identity.ResolveScopedBindingIdentity(scope, index);
            Declared.Add(id);
            bank.AdmitOwned(id, readOnly);
            return id;
        }

        internal (PortableActivationId Id, RuntimeEntityAuthority Bank) Enter()
        {
            var id = Identity.Enter(Context, Loaded, 0);
            return (id, new(Identity, id, Declared.Contains));
        }
    }

    private static PortableLoanSummary Summary(PortableLoanAccess[] access, params int[] returns) =>
        new(Array.AsReadOnly(access), Array.AsReadOnly(returns));

    [Fact]
    public void VerifiedLoanLendsOnlyRequiredRightsAndExactReturnIdentity()
    {
        var e = new Environment();
        var child = e.Enter();
        child.Bank.AdmitVerifiedLoans(e.Owner, [e.X, e.Y],
            Summary([PortableLoanAccess.Read, PortableLoanAccess.None], 0));
        Assert.Equal(EntityAccess.Read, child.Bank.Access(e.X));
        Assert.Equal(EntityAccess.None, child.Bank.Access(e.Y));
        child.Bank.RequireVerifiedReturn(e.X);
        Assert.Throws<SyntaxException>(() => child.Bank.RequireVerifiedReturn(e.Y));
        Assert.Equal(EntityAccess.Read | EntityAccess.Write, e.Owner.Access(e.X));
        e.Identity.Leave(child.Id);
        child.Bank.Close();
        Assert.Equal(EntityAccess.None, child.Bank.Access(e.X));
    }

    [Fact]
    public void FailedBatchDoesNotGrantEarlierArgumentsAndCanBeRetried()
    {
        var e = new Environment();
        var child = e.Enter();
        Assert.Throws<SyntaxException>(() => child.Bank.AdmitVerifiedLoans(e.Owner, [e.X, e.Y],
            Summary([PortableLoanAccess.Read, PortableLoanAccess.Write])));
        Assert.Equal(EntityAccess.None, child.Bank.Access(e.X));
        child.Bank.AdmitVerifiedLoans(e.Owner, [e.X, e.X],
            Summary([PortableLoanAccess.Read, PortableLoanAccess.Write]));
        Assert.Equal(EntityAccess.Read | EntityAccess.Write, child.Bank.Access(e.X));
        Assert.Throws<SyntaxException>(() => child.Bank.AdmitVerifiedLoans(e.Owner, [], Summary([])));
    }

    [Fact]
    public void NestedLoanCannotEscalateOrSkipImmediateCaller()
    {
        var e = new Environment();
        var child = e.Enter();
        child.Bank.AdmitVerifiedLoans(e.Owner, [e.X], Summary([PortableLoanAccess.Read]));
        var grandchild = e.Enter();
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedLoans(e.Owner, [e.X],
            Summary([PortableLoanAccess.Read])));
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedLoans(child.Bank, [e.X],
            Summary([PortableLoanAccess.Write])));
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedLoans(child.Bank, [e.Y],
            Summary([PortableLoanAccess.None])));
        grandchild.Bank.AdmitVerifiedLoans(child.Bank, [e.X], Summary([PortableLoanAccess.Read]));
        Assert.Equal(EntityAccess.Read, grandchild.Bank.Access(e.X));
    }

    [Fact]
    public void RetiredScopeCannotBeReanimatedByReuseOfDeclarationIndex()
    {
        var e = new Environment();
        e.Identity.LeaveScope(e.Scope);
        e.Owner.RetireOwned(e.X);
        e.Owner.RetireOwned(e.Y);
        e.Declared.Remove(e.X);
        e.Declared.Remove(e.Y);
        var nextScope = e.Identity.EnterScope(e.Root);
        var next = e.Declare(e.Owner, nextScope, 0);
        Assert.NotEqual(e.X, next);
        Assert.Equal(EntityAccess.None, e.Owner.Access(e.X));
        Assert.Equal(EntityAccess.Read | EntityAccess.Write, e.Owner.Access(next));
        var child = e.Enter();
        Assert.Throws<SyntaxException>(() => child.Bank.AdmitVerifiedLoans(e.Owner, [e.X],
            Summary([PortableLoanAccess.Read])));
    }

    [Fact]
    public void CrossContextAndForeignBankLoansFail()
    {
        var e = new Environment();
        var other = e.Identity.CreateContext();
        var activation = e.Identity.Enter(other, e.Loaded, 0);
        var bank = new RuntimeEntityAuthority(e.Identity, activation, e.Declared.Contains);
        Assert.Throws<SyntaxException>(() => bank.AdmitVerifiedLoans(e.Owner, [e.X],
            Summary([PortableLoanAccess.None])));
        Assert.Equal(EntityAccess.None, bank.Access(e.X));
    }

    [Fact]
    public void ComponentLoansDoNotGrantParentOrSiblingAuthority()
    {
        var e = new Environment();
        var leaf = new RuntimeEntityAuthority.Target(e.X, new string('A', 64), 1);
        var sibling = leaf with { Leaf = 0 };
        var wrongContract = leaf with { Contract = new string('B', 64) };
        var child = e.Enter();
        child.Bank.AdmitVerifiedPathLoans(e.Owner, [leaf], Summary([PortableLoanAccess.Write], 0));
        Assert.Equal(EntityAccess.None, child.Bank.Access(e.X));
        Assert.Equal(EntityAccess.Write, child.Bank.Access(leaf));
        Assert.Equal(EntityAccess.None, child.Bank.Access(sibling));
        Assert.Equal(EntityAccess.None, child.Bank.Access(wrongContract));
        child.Bank.RequireVerifiedReturn(leaf);
        Assert.Throws<SyntaxException>(() => child.Bank.RequireVerifiedReturn(e.X));
        Assert.Throws<SyntaxException>(() => child.Bank.RequireVerifiedReturn(sibling));
        var grandchild = e.Enter();
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [sibling],
            Summary([PortableLoanAccess.None])));
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [new RuntimeEntityAuthority.Target(e.X)],
            Summary([PortableLoanAccess.None])));
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [leaf],
            Summary([PortableLoanAccess.Read])));
        grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [leaf], Summary([PortableLoanAccess.Write], 0));
        Assert.Equal(EntityAccess.Write, grandchild.Bank.Access(leaf));
        grandchild.Bank.RequireVerifiedReturn(leaf);
        e.Identity.Leave(grandchild.Id);
        grandchild.Bank.Close();
        e.Identity.Leave(child.Id);
        child.Bank.Close();
        Assert.Equal(EntityAccess.None, child.Bank.Access(leaf));
    }

    [Fact]
    public void WholeAndComponentLoansUnionOnlyOnTheExactPath()
    {
        var e = new Environment();
        var leaf = new RuntimeEntityAuthority.Target(e.X, new string('A', 64), 1);
        var child = e.Enter();
        child.Bank.AdmitVerifiedPathLoans(e.Owner, [new RuntimeEntityAuthority.Target(e.X), leaf],
            Summary([PortableLoanAccess.Read, PortableLoanAccess.Write]));
        Assert.Equal(EntityAccess.Read, child.Bank.Access(e.X));
        Assert.Equal(EntityAccess.Read | EntityAccess.Write, child.Bank.Access(leaf));
        Assert.Equal(EntityAccess.Read, child.Bank.Access(leaf with { Leaf = 0 }));
    }

    [Fact]
    public void CompoundLoansCoverDescendantsButNotEqualExtentAncestorsOrSiblings()
    {
        var e = new Environment();
        var module = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations("""
            module (name:"subtree-authority",version:"1",author:"Ubytec")
            {
                struct Root
                {
                    field t_Wrapper Left
                    field t_Wrapper Right
                }
                struct Wrapper
                {
                    field t_Inner Value
                }
                struct Inner
                {
                    field t_int64 Number
                }
            }
            """);
        var environment = PortableSourceNominalContracts.Bind(module, "origin");
        var root = environment.ByDeclaration[module.Structs[0].ID];
        var left = root.Select([new Step.Field("Left")]);
        var inner = left.Descend([new Step.Field("Value")]);
        var leaf = inner.Descend([new Step.Field("Number")]);
        var right = root.Select([new Step.Field("Right")]);
        var ancestor = RuntimeEntityAuthority.Target.ForSelection(e.X, left);
        var selected = RuntimeEntityAuthority.Target.ForSelection(e.X, inner);
        var descendant = RuntimeEntityAuthority.Target.ForSelection(e.X, leaf);
        var sibling = RuntimeEntityAuthority.Target.ForSelection(e.X, right);
        var other = RuntimeEntityAuthority.Target.ForSelection(e.Y, inner);
        var repeated = RuntimeEntityAuthority.Target.ForSelection(e.X,
            root.Select([new Step.Field("Left"), new Step.Field("Value")]));
        Assert.Equal(ancestor.Leaf, selected.Leaf);
        Assert.NotEqual(ancestor, selected);
        Assert.Equal(selected, repeated);
        Assert.Equal(new RuntimeEntityAuthority.Target(e.X, root.Fingerprint, leaf.Offset), descendant);

        var child = e.Enter();
        child.Bank.AdmitVerifiedPathLoans(e.Owner, [selected], Summary([PortableLoanAccess.Read], 0));
        Assert.Equal(EntityAccess.Read, child.Bank.Access(repeated));
        Assert.Equal(EntityAccess.Read, child.Bank.Access(descendant));
        Assert.Equal(EntityAccess.None, child.Bank.Access(ancestor));
        Assert.Equal(EntityAccess.None, child.Bank.Access(sibling));
        Assert.Equal(EntityAccess.None, child.Bank.Access(other));
        Assert.Equal(EntityAccess.None, child.Bank.Access(e.X));
        child.Bank.RequireVerifiedReturn(repeated);
        Assert.Throws<SyntaxException>(() => child.Bank.RequireVerifiedReturn(ancestor));
        Assert.Throws<SyntaxException>(() => child.Bank.RequireVerifiedReturn(descendant));

        var grandchild = e.Enter();
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [ancestor], Summary([PortableLoanAccess.None])));
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [sibling], Summary([PortableLoanAccess.None])));
        Assert.Throws<SyntaxException>(() => grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [descendant], Summary([PortableLoanAccess.Write])));
        grandchild.Bank.AdmitVerifiedPathLoans(child.Bank, [descendant], Summary([PortableLoanAccess.Read], 0));
        Assert.Equal(EntityAccess.Read, grandchild.Bank.Access(descendant));
        Assert.Equal(EntityAccess.None, grandchild.Bank.Access(selected));
        grandchild.Bank.RequireVerifiedReturn(descendant);
        e.Identity.Leave(grandchild.Id);
        grandchild.Bank.Close();
        e.Identity.Leave(child.Id);
        child.Bank.Close();
        Assert.Equal(EntityAccess.None, child.Bank.Access(descendant));

        var returning = e.Enter();
        returning.Bank.AdmitVerifiedPathLoans(e.Owner, [selected],
            new PortableLoanSummary([PortableLoanAccess.None], [], [0]));
        returning.Bank.RequireVerifiedReturn(descendant);
        Assert.Throws<SyntaxException>(() => returning.Bank.RequireVerifiedReturn(selected));
        Assert.Throws<SyntaxException>(() => returning.Bank.RequireVerifiedReturn(ancestor));
        Assert.Throws<SyntaxException>(() => returning.Bank.RequireVerifiedReturn(sibling));
        Assert.Throws<SyntaxException>(() => returning.Bank.RequireVerifiedReturn(other));
        Assert.Equal(EntityAccess.None, returning.Bank.Access(descendant));
        Assert.Equal(EntityAccess.Read | EntityAccess.Write, e.Owner.Access(descendant));
        e.Identity.Leave(returning.Id);
        returning.Bank.Close();
        Assert.Throws<SyntaxException>(() => returning.Bank.RequireVerifiedReturn(descendant));
    }
}
