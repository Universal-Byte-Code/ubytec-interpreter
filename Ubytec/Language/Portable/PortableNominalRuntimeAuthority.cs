using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Portable;

/// <summary>Host-owned, receipt-scoped runtime admission of explicitly
/// verified capability uses. Revocation is monotonic for this bank and
/// linearizes against the authorization check, not against prior loans.
/// No guest value can name or manufacture this object.</summary>
internal sealed class PortableNominalRuntimeAuthority
{
    private readonly PortableNominalCodeOwnership receipt;
    private readonly HashSet<(int Function, int Pc)> admitted;
    private readonly HashSet<(int Function, int Pc)> revoked = [];
    private readonly object gate = new();
    private readonly Dictionary<(int Function, string Name), Capability> slots = [];
    private readonly Dictionary<(int Function, int Pc), HashSet<Capability>> dependencies = [];
    private readonly HashSet<Capability> revokedCapabilities = [];
    private readonly Capability[] orderedSlots;
    private readonly IReadOnlyDictionary<int, Capability[]> localSlots;
    // Guest surrender is activation-local; never revoke another invocation's
    // slot merely because it has the same normalized name or function index.
    private readonly Dictionary<Activation, HashSet<Capability>> surrendered = [];
    private readonly HashSet<Capability> delegated = [];
    // Membership is identity-based and local to this bank. An activation
    // constructed by a host or issued by another receipt/bank is not live here.
    private readonly HashSet<Activation> liveActivations = [];
    private readonly Dictionary<(int Caller, int Pc, int Callee), Dictionary<Capability, Capability>> transfers = [];

    // Per-invocation residence, never part of a guest operand or a
    // persistent slot. A child only borrows a live direct caller's handle.
    internal sealed class Activation(int function, Activation? parent,
        IReadOnlyDictionary<Capability, Capability> incoming)
    {
        internal int Function { get; } = function;
        internal Activation? Parent { get; } = parent;
        internal IReadOnlyDictionary<Capability, Capability> Incoming { get; } = incoming;
    }

    // Opaque runtime individual. A matching name, slot, or signature is
    // not identity; only a handle actually issued by this bank is admitted.
    internal sealed class Capability
    {
        internal int Function { get; }
        internal string Name { get; }
        internal PortableNominalCapabilityKind Kind { get; }
        internal EntityType Subject { get; }
        internal Capability(PortableNominalCapabilityUse use)
        {
            Function = use.Function;
            Name = use.Name;
            Kind = use.Kind;
            Subject = use.Subject;
        }
    }

    internal PortableNominalRuntimeAuthority(PortableNominalCodeOwnership receipt,
        IEnumerable<(int Function, int Pc)> sites,
        IReadOnlyList<PortableNominalCapabilityUse> uses,
        IReadOnlyList<PortableNominalLoanGrant> loans,
        IReadOnlyList<PortableNominalCapabilityDelegation> delegations)
    {
        this.receipt = receipt;
        admitted = sites.Distinct().Take(PortableTypedFlow.MaxInstructions + 1).ToHashSet();
        if (admitted.Count > PortableTypedFlow.MaxInstructions || uses.Count > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Runtime authority site limit.");
        foreach (var use in uses)
        {
            if (!admitted.Contains((use.Function, use.Pc)))
                throw new InvalidDataException("Capability dependency is not an admitted site.");
            if (!slots.TryGetValue((use.Function, use.Name), out var capability))
                slots.Add((use.Function, use.Name), capability = new(use));
            else if (capability.Kind != use.Kind || capability.Subject != use.Subject)
                throw new InvalidDataException("Conflicting runtime capability signature.");
            if (!dependencies.TryGetValue((use.Function, use.Pc), out var required))
                dependencies.Add((use.Function, use.Pc), required = []);
            required.Add(capability);
        }
        // Stable ordinals belong to this exact admitted receipt, never to
        // a process address, a guest operand or a globally valid handle.
        orderedSlots = slots.Values.OrderBy(c => c.Function)
            .ThenBy(c => c.Name, StringComparer.Ordinal).ToArray();
        localSlots = orderedSlots.GroupBy(c => c.Function)
            .ToDictionary(g => g.Key, g => g.ToArray());
        if (delegations.Count > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Capability delegation extent.");
        // Conservative ceiling: intersect every loan grant on every use
        // site of a slot. For a destination, union every possible effect.
        // Multiple names at one site cannot accidentally widen a grant.
        var grantsBySite = loans.ToLookup(g => (g.Function, g.Pc));
        var ceilings = new Dictionary<Capability, (PortableLoanAccess All, PortableLoanAccess Any)>();
        foreach (var (site, required) in dependencies)
            foreach (var capability in required)
                foreach (var grant in grantsBySite[site])
                {
                    var previous = ceilings.TryGetValue(capability, out var value)
                        ? value : (PortableLoanAccess.Read | PortableLoanAccess.Write, PortableLoanAccess.None);
                    ceilings[capability] = (previous.Item1 & grant.Access, previous.Item2 | grant.Access);
                }
        foreach (var edge in delegations)
        {
            var parent = Resolve(edge.Caller, edge.ParentName);
            var child = Resolve(edge.Callee, edge.ChildName);
            if (parent.Kind != PortableNominalCapabilityKind.Loan || child.Kind != parent.Kind ||
                child.Subject != parent.Subject || !ceilings.TryGetValue(parent, out var source) ||
                !ceilings.TryGetValue(child, out var target) || (target.Any & ~source.All) != 0)
                throw new InvalidDataException("Capability delegation exceeds its source contract.");
            // A requested attenuation is a ceiling on the entire destination
            // slot, not a mutation of the parent or an extra grant. Since every
            // destination use fits the ceiling, every later re-delegation is
            // also bounded by its own source intersection.
            var limit = edge.Limit ?? source.All;
            const PortableLoanAccess valid = PortableLoanAccess.Read | PortableLoanAccess.Write;
            if ((limit & ~valid) != 0 || (edge.Limit.HasValue && limit == PortableLoanAccess.None) ||
                (limit & ~source.All) != 0 || (target.Any & ~limit) != 0)
                throw new InvalidDataException("Capability attenuation exceeds its source or excludes a destination effect.");
            if (!transfers.TryGetValue((edge.Caller, edge.Pc, edge.Callee), out var mapping))
                transfers.Add((edge.Caller, edge.Pc, edge.Callee), mapping = []);
            if (!mapping.TryAdd(child, parent))
                throw new InvalidDataException("Duplicate delegated destination capability.");
            delegated.Add(child);
        }
    }

    internal void RequirePlan(IReadOnlyList<PortableTypedFunction> functions)
    {
        foreach (var edge in transfers.Keys)
            if ((uint)edge.Caller >= (uint)functions.Count ||
                (uint)edge.Pc >= (uint)functions[edge.Caller].Code.Count ||
                functions[edge.Caller].Code[edge.Pc] is not { Operation: PortableTypedOperation.Call } call ||
                call.Argument != edge.Callee)
                throw new InvalidDataException("Capability delegation must identify the exact verified call edge.");
    }

    internal Activation Enter(int function, Activation? caller = null, int pc = -1)
    {
        lock (gate)
        {
            if (caller is not null && !liveActivations.Contains(caller))
                throw new InvalidDataException("Capability delegation requires a live caller.");
            var incoming = caller is not null &&
                transfers.TryGetValue((caller.Function, pc, function), out var mapping) ? mapping : [];
            foreach (var parent in incoming.Values) RequireCapability(caller!, parent);
            var activation = new Activation(function, caller, incoming);
            liveActivations.Add(activation);
            return activation;
        }
    }

    internal void Close(Activation activation)
    {
        lock (gate)
        {
            if (!liveActivations.Remove(activation))
                throw new InvalidDataException("Foreign or inactive capability activation.");
            surrendered.Remove(activation);
        }
    }

    private void RequireCapability(Activation activation, Capability capability)
    {
        for (int depth = 0; depth < 128; depth++)
        {
            if (!liveActivations.Contains(activation) || activation.Function != capability.Function ||
                revokedCapabilities.Contains(capability) ||
                surrendered.TryGetValue(activation, out var retired) && retired.Contains(capability))
                throw new InvalidDataException("Inactive or revoked capability delegation.");
            if (!delegated.Contains(capability)) return;
            if (activation.Parent is not { } parent ||
                !activation.Incoming.TryGetValue(capability, out var source))
                throw new InvalidDataException("Delegated capability requires its exact caller loan.");
            activation = parent;
            capability = source;
        }
        throw new InvalidDataException("Capability delegation depth limit.");
    }

    internal void Require(Activation activation, int pc)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.NominalAuthority);
        lock (gate)
        {
            if (!liveActivations.Contains(activation) || revoked.Contains((activation.Function, pc)))
                throw new InvalidDataException("Nominal runtime authority inactive or revoked.");
            if (dependencies.TryGetValue((activation.Function, pc), out var required))
                foreach (var capability in required) RequireCapability(activation, capability);
        }
    }

    // Function-local zero-based ordinal over the exact admitted named slots,
    // ordered ordinally by name. No guest handle, bank-wide slot or address.
    internal int LocalSlot(int function, string name)
    {
        var capability = Resolve(function, name);
        int index = Array.IndexOf(localSlots[function], capability);
        if (index < 0) throw new InvalidDataException("Unknown local capability slot.");
        return index;
    }

    private Capability ResolveLocal(int function, int slot)
    {
        if (!localSlots.TryGetValue(function, out var candidates) || (uint)slot >= (uint)candidates.Length)
            throw new InvalidDataException("Unknown local capability slot.");
        return candidates[slot];
    }

    // Relinquishing a lease never changes the source authority. Revocation
    // of a local root or borrowed slot does invalidate every descendant
    // whose authority chain passes through this exact activation.
    // Idempotent while the activation lives; no retired activation retained.
    internal bool Surrender(Activation activation, int slot)
    {
        lock (gate)
        {
            if (!liveActivations.Contains(activation))
                throw new InvalidDataException("Foreign or inactive capability activation.");
            var capability = ResolveLocal(activation.Function, slot);
            if (delegated.Contains(capability) && !activation.Incoming.ContainsKey(capability))
                throw new InvalidDataException("Cannot surrender a capability not bound to this activation.");
            if (!surrendered.TryGetValue(activation, out var retired))
                surrendered.Add(activation, retired = []);
            return retired.Add(capability);
        }
    }

    // Only the current activation's slot can be queried. A false result
    // describes availability, not a transferable proof or a grant.
    internal bool IsActive(Activation activation, int slot)
    {
        lock (gate)
        {
            if (!liveActivations.Contains(activation))
                throw new InvalidDataException("Foreign or inactive capability activation.");
            var capability = ResolveLocal(activation.Function, slot);
            try { RequireCapability(activation, capability); return true; }
            catch (InvalidDataException) { return false; }
        }
    }

    internal void RequireReceipt(PortableNominalCodeOwnership expected)
    {
        if (!ReferenceEquals(receipt, expected))
            throw new InvalidDataException("Runtime authority belongs to a different ownership receipt.");
    }

    // Host resolution only. Guest code may exercise the statically bound
    // slot, but cannot obtain this handle as an ordinary operand.
    internal Capability Resolve(int function, string name) =>
        slots.TryGetValue((function, name), out var capability) ? capability :
            throw new InvalidDataException("Unknown scoped capability.");

    internal ulong JournalSlot(int function, string name)
    {
        var capability = Resolve(function, name);
        int index = Array.IndexOf(orderedSlots, capability);
        if (index < 0) throw new InvalidDataException("Unknown nominal journal slot.");
        return checked((ulong)index + 1);
    }

    internal bool HasJournalSlot(ulong slot) => slot != 0 && slot <= (ulong)orderedSlots.Length;

    internal void RevokeJournalSlot(ulong slot)
    {
        if (!HasJournalSlot(slot)) throw new InvalidDataException("Unknown nominal journal slot.");
        _ = Revoke(orderedSlots[checked((int)(slot - 1))]);
    }

    internal bool Revoke(Capability capability)
    {
        lock (gate)
        {
            if (!slots.TryGetValue((capability.Function, capability.Name), out var issued) ||
                !ReferenceEquals(issued, capability))
                throw new InvalidDataException("Foreign or unissued runtime capability.");
            return revokedCapabilities.Add(capability);
        }
    }

    // Revokes all grants attached to this instruction atomically. This
    // affects future authorization boundaries, not completed operations.
    internal bool Revoke(int function, int pc)
    {
        lock (gate)
        {
            if (!admitted.Contains((function, pc)))
                throw new InvalidDataException("Unknown runtime authority site.");
            return revoked.Add((function, pc));
        }
    }

    internal void Require(int function, int pc)
    {
        lock (gate)
            if (revoked.Contains((function, pc)) ||
                dependencies.TryGetValue((function, pc), out var required) &&
                required.Any(c => revokedCapabilities.Contains(c) || delegated.Contains(c)))
                throw new InvalidDataException("Nominal runtime capability revoked.");
    }
}
