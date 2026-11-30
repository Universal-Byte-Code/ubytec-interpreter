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
        IReadOnlyList<PortableNominalCapabilityUse> uses)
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
                required.Any(revokedCapabilities.Contains))
                throw new InvalidDataException("Nominal runtime capability revoked.");
    }
}
