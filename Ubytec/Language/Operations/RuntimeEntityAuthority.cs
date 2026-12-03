using Ubytec.Language.Exceptions;
using Ubytec.Language.Portable;
using Id = Ubytec.Language.Portable.PortableScopedBindingInstanceId;

namespace Ubytec.Language.Operations;

/// <summary>Commit-owned authority of one invocation. Identity and authority
/// remain separate. Only a trusted lexical/call adapter may admit rights;
/// preparation can query but never publish them. No cross-context lending.</summary>
internal sealed class RuntimeEntityAuthority
{
    private readonly PortableRuntimeIdentity identity;
    private readonly PortableActivationId activation;
    private readonly Func<Id, bool> declared;

    internal RuntimeEntityAuthority(PortableRuntimeIdentity identity, PortableActivationId activation, Func<Id, bool> declared)
    {
        this.identity = identity;
        this.activation = activation;
        this.declared = declared;
    }
    // A component loan never grants authority over its parent or siblings.
    internal readonly record struct Target(Id Parent, string? Contract = null, int Leaf = -1,
        PortableAggregateContract.Selection? Subtree = null)
    {
        internal bool IsComponent => Contract is not null;

        // Scalar leaves already have a unique ordinal in the root contract.
        // Keep their existing identity; compound paths must retain the
        // full selection even when an ancestor and descendant occupy the
        // same logical cells.
        internal static Target ForSelection(Id parent, PortableAggregateContract.Selection selection) =>
            new(parent, selection.ParentFingerprint, selection.Offset,
                selection.Contract is null ? null : selection);

        internal bool Valid => !IsComponent
            ? Leaf == -1 && Subtree is null
            : Leaf >= 0 && (Subtree is null ||
                Subtree.Contract is not null && Subtree.ParentFingerprint == Contract && Subtree.Offset == Leaf);

        // Only a trusted operand adapter may supply a target. In particular
        // scalar ordinals must have been checked against the actual parent.
        internal bool Covers(Target other)
        {
            if (!Valid || !other.Valid || Parent != other.Parent) return false;
            if (!IsComponent) return true;
            if (!other.IsComponent || Contract != other.Contract) return false;
            if (Subtree is null) return other.Subtree is null && Leaf == other.Leaf;
            return other.Subtree is { } subtree ? Subtree.Contains(subtree) :
                other.Leaf >= Subtree.Offset && other.Leaf - Subtree.Offset < Subtree.CellCount;
        }
    }
    private readonly Dictionary<Target, EntityAccess> rights = [];
    // Only compound loans need a containment lookup. Ordinary scalar and
    // whole-binding access keeps its existing constant-time fast path.
    private readonly Dictionary<Id, List<Target>> compoundLoans = [];
    private bool admitted, closed;
    private HashSet<Target>? allowedReturns;
    private HashSet<Target>? allowedDerivedReturns;
    private RuntimeEntityAuthority? returnCaller;

    private bool Live(Id id) => id.Activation.Context == activation.Context &&
        identity.IsScopeLive(id.Scope) && declared(id);
    private bool Active => !closed && identity.IsActivationLive(activation);
    private void RequireActive()
    {
        if (!Active) throw Invalid("Entity authority activation is not live.");
    }

    internal EntityAccess Access(Id id) => Access(new Target(id));

    internal EntityAccess Access(Target target)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.EntityAuthority);
        if (!target.Valid || !Active || !Live(target.Parent)) return EntityAccess.None;
        var access = rights.GetValueOrDefault(target);
        if (!target.IsComponent) return access;
        access |= rights.GetValueOrDefault(new Target(target.Parent));
        if (compoundLoans.TryGetValue(target.Parent, out var grants))
            foreach (var grant in grants)
                if (grant.Covers(target)) access |= rights[grant];
        return access;
    }

    private bool Knows(Target target) => target.Valid && (rights.ContainsKey(target) ||
        target.IsComponent && (rights.ContainsKey(new Target(target.Parent)) ||
            compoundLoans.TryGetValue(target.Parent, out var grants) && grants.Any(g => g.Covers(target))));

    // Only the admitted lexical declaration callback may call this.
    internal void AdmitOwned(Id id, bool readOnly)
    {
        RequireActive();
        if (id.Activation != activation || !Live(id) ||
            !rights.TryAdd(new Target(id), readOnly ? EntityAccess.Read : EntityAccess.Read | EntityAccess.Write))
            throw Invalid("Invalid owned entity authority admission.");
    }

    internal void RetireOwned(Id id)
    {
        if (id.Activation != activation || identity.IsScopeLive(id.Scope))
            throw Invalid("Cannot retire authority for a live or foreign owned entity.");
        rights.Remove(new Target(id));
    }

    // Source has no normalized loan summary yet. Preserve its identity-only
    // forwarding semantics; only the caller's actual rights can be inherited.
    internal void AdmitSourceLoans(RuntimeEntityAuthority? caller, IReadOnlyList<Id?> arguments) =>
        Admit(caller, arguments.Select(a => a is Id id ? (Target?)new Target(id) : null).ToArray(), null);

    // For a future typed portable executor: only the verifier-derived
    // requirements are lent. This method does not validate operand types;
    // that remains the admitted execution plan and storage's responsibility.
    internal void AdmitVerifiedLoans(RuntimeEntityAuthority caller, IReadOnlyList<Id?> arguments,
        PortableLoanSummary summary) => Admit(caller, arguments.Select(a => a is Id id ? (Target?)new Target(id) : null).ToArray(), summary);

    internal void AdmitVerifiedPathLoans(RuntimeEntityAuthority caller, IReadOnlyList<Target?> arguments,
        PortableLoanSummary summary) => Admit(caller, arguments, summary);

    private void Admit(RuntimeEntityAuthority? caller, IReadOnlyList<Target?> arguments, PortableLoanSummary? summary)
    {
        RequireActive();
        if (admitted || caller is not null && (!ReferenceEquals(identity, caller.identity) ||
            !identity.IsDirectCaller(caller.activation, activation) || !caller.Active) ||
            caller is null && arguments.Any(x => x.HasValue))
            throw Invalid("Invalid entity loan invocation boundary.");
        if (summary is not null && summary.Access.Count != arguments.Count)
            throw Invalid("Invalid entity loan summary arity.");

        // Validate the complete argument list before granting any rights.
        var proposed = new Dictionary<Target, EntityAccess>();
        for (int i = 0; i < arguments.Count; i++)
        {
            var required = summary is null ? EntityAccess.None : (EntityAccess)summary.Access[i];
            if ((required & ~(EntityAccess.Read | EntityAccess.Write)) != 0)
                throw Invalid("Invalid entity loan access requirement.");
            if (arguments[i] is not Target target)
            {
                if (required != EntityAccess.None) throw Invalid("Loan requires a designation argument.");
                continue;
            }
            var id = target.Parent;
            if (!target.Valid)
                throw Invalid("Malformed component authority target.");
            if (caller is null || id.Activation == activation || !Live(id) || !caller.Live(id))
                throw Invalid("Entity loan target is not live in the caller context.");
            var available = caller.Access(target);
            if (summary is not null && (!caller.Knows(target) || (available & required) != required))
                throw Invalid("Entity loan is not authorized by the caller.");
            // Aliases share one dynamic entity; union requirements, never
            // manufacture a permission absent from the parent activation.
            proposed[target] = proposed.GetValueOrDefault(target) | (summary is null ? available : required);
        }

        HashSet<Target>? returns = null;
        HashSet<Target>? derivedReturns = null;
        if (summary is not null)
        {
            returns = [];
            derivedReturns = [];
            foreach (int index in summary.ReturnArguments)
            {
                if ((uint)index >= (uint)arguments.Count || arguments[index] is not Target target)
                    throw Invalid("Invalid verified designation return origin.");
                returns.Add(target);
            }
            foreach (int index in summary.DerivedReturns)
            {
                if ((uint)index >= (uint)arguments.Count || arguments[index] is not Target target ||
                    target.IsComponent && target.Subtree is null)
                    throw Invalid("Invalid verified derived designation return origin.");
                derivedReturns.Add(target);
            }
        }

        foreach (var pair in proposed)
        {
            rights.Add(pair.Key, pair.Value);
            if (pair.Key.Subtree is not null)
            {
                if (!compoundLoans.TryGetValue(pair.Key.Parent, out var grants))
                    compoundLoans.Add(pair.Key.Parent, grants = []);
                grants.Add(pair.Key);
            }
        }
        allowedReturns = returns;
        allowedDerivedReturns = derivedReturns;
        returnCaller = caller;
        admitted = true;
    }

    // Check before retiring the callee. Returning identity never changes the
    // caller's authority bank; it already owns its original permissions.
    internal void RequireVerifiedReturn(Id id) => RequireVerifiedReturn(new Target(id));

    internal void RequireVerifiedReturn(Target target)
    {
        RequireActive();
        if (!target.Valid || !Live(target.Parent) || target.Parent.Activation == activation ||
            returnCaller is not { Active: true } caller || !caller.Live(target.Parent) || !caller.Knows(target))
            throw Invalid("Designation return has no live caller authority origin.");
        bool exact = allowedReturns?.Contains(target) == true;
        bool descendant = target.IsComponent && allowedDerivedReturns?.Any(parent =>
            parent != target && parent.Covers(target)) == true;
        if (!exact && !descendant)
            throw Invalid("Designation return is not a live admitted argument origin.");
    }

    internal void Close()
    {
        rights.Clear();
        compoundLoans.Clear();
        allowedReturns?.Clear();
        allowedDerivedReturns?.Clear();
        returnCaller = null;
        closed = true;
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
