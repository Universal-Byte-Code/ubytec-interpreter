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
    private readonly Dictionary<Id, EntityAccess> rights = [];
    private bool admitted, closed;
    private HashSet<Id>? allowedReturns;

    private bool Live(Id id) => id.Activation.Context == activation.Context &&
        identity.IsScopeLive(id.Scope) && declared(id);
    private bool Active => !closed && identity.IsActivationLive(activation);
    private void RequireActive()
    {
        if (!Active) throw Invalid("Entity authority activation is not live.");
    }

    internal EntityAccess Access(Id id) =>
        Active && Live(id) ? rights.GetValueOrDefault(id) : EntityAccess.None;

    // Only the admitted lexical declaration callback may call this.
    internal void AdmitOwned(Id id, bool readOnly)
    {
        RequireActive();
        if (id.Activation != activation || !Live(id) ||
            !rights.TryAdd(id, readOnly ? EntityAccess.Read : EntityAccess.Read | EntityAccess.Write))
            throw Invalid("Invalid owned entity authority admission.");
    }

    internal void RetireOwned(Id id)
    {
        if (id.Activation != activation || identity.IsScopeLive(id.Scope))
            throw Invalid("Cannot retire authority for a live or foreign owned entity.");
        rights.Remove(id);
    }

    // Source has no normalized loan summary yet. Preserve its identity-only
    // forwarding semantics; only the caller's actual rights can be inherited.
    internal void AdmitSourceLoans(RuntimeEntityAuthority? caller, IReadOnlyList<Id?> arguments) =>
        Admit(caller, arguments, null);

    // For a future typed portable executor: only the verifier-derived
    // requirements are lent. This method does not validate operand types;
    // that remains the admitted execution plan and storage's responsibility.
    internal void AdmitVerifiedLoans(RuntimeEntityAuthority caller, IReadOnlyList<Id?> arguments,
        PortableLoanSummary summary) => Admit(caller, arguments, summary);

    private void Admit(RuntimeEntityAuthority? caller, IReadOnlyList<Id?> arguments, PortableLoanSummary? summary)
    {
        RequireActive();
        if (admitted || caller is not null && (!ReferenceEquals(identity, caller.identity) ||
            !identity.IsDirectCaller(caller.activation, activation) || !caller.Active) ||
            caller is null && arguments.Any(x => x.HasValue))
            throw Invalid("Invalid entity loan invocation boundary.");
        if (summary is not null && summary.Access.Count != arguments.Count)
            throw Invalid("Invalid entity loan summary arity.");

        // Validate the complete argument list before granting any rights.
        var proposed = new Dictionary<Id, EntityAccess>();
        for (int i = 0; i < arguments.Count; i++)
        {
            var required = summary is null ? EntityAccess.None : (EntityAccess)summary.Access[i];
            if ((required & ~(EntityAccess.Read | EntityAccess.Write)) != 0)
                throw Invalid("Invalid entity loan access requirement.");
            if (arguments[i] is not Id id)
            {
                if (required != EntityAccess.None) throw Invalid("Loan requires a designation argument.");
                continue;
            }
            if (caller is null || id.Activation == activation || !Live(id) || !caller.Live(id))
                throw Invalid("Entity loan target is not live in the caller context.");
            var available = caller.Access(id);
            if (summary is not null && (!caller.rights.ContainsKey(id) || (available & required) != required))
                throw Invalid("Entity loan is not authorized by the caller.");
            // Aliases share one dynamic entity; union requirements, never
            // manufacture a permission absent from the parent activation.
            proposed[id] = proposed.GetValueOrDefault(id) | (summary is null ? available : required);
        }

        HashSet<Id>? returns = null;
        if (summary is not null)
        {
            returns = [];
            foreach (int index in summary.ReturnArguments)
            {
                if ((uint)index >= (uint)arguments.Count || arguments[index] is not Id target)
                    throw Invalid("Invalid verified designation return origin.");
                returns.Add(target);
            }
        }

        foreach (var pair in proposed) rights.Add(pair.Key, pair.Value);
        allowedReturns = returns;
        admitted = true;
    }

    // Check before retiring the callee. Returning identity never changes the
    // caller's authority bank; it already owns its original permissions.
    internal void RequireVerifiedReturn(Id id)
    {
        RequireActive();
        if (allowedReturns is null || !allowedReturns.Contains(id) || !Live(id) ||
            id.Activation == activation)
            throw Invalid("Designation return is not a live admitted argument origin.");
    }

    internal void Close()
    {
        rights.Clear();
        allowedReturns?.Clear();
        closed = true;
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
