using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Out-of-band evidence from a trusted source compilation.
/// Neither a guest AST declaration nor a guest-chosen function index
/// authenticates code ownership. Evidence binds the entire exact module
/// image, including its executable, entry, signatures and function order.</summary>
internal sealed class PortableNominalCodeOwnership
{
    private readonly byte[] digest;
    private readonly Residence residence;
    private readonly IReadOnlyList<PortableNominalCapabilityDelegation> sourceDelegations;

    internal PortableNominalCodeOwnership(ReadOnlySpan<byte> admittedImage, int count,
        string authority, string module, string version, IReadOnlyDictionary<int, NominalTypeIdentity> owners,
        IReadOnlyDictionary<int, TypeModifiers>? visibility = null,
        IReadOnlyList<PortableNominalLoanGrant>? confinedLoans = null,
        IReadOnlyList<PortableNominalReturnGrant>? confinedReturns = null,
        IReadOnlyList<PortableNominalCapabilityUse>? capabilityUses = null,
        IReadOnlyList<PortableNominalCapabilityDelegation>? delegations = null)
    {
        if (admittedImage.IsEmpty || admittedImage.Length > PortableModuleFormat.MaxModuleBytes ||
            count is < 1 or > PortableTypedFlow.MaxInstructions ||
            string.IsNullOrWhiteSpace(authority) || string.IsNullOrWhiteSpace(module) ||
            string.IsNullOrWhiteSpace(version) || owners.Count > count)
            throw new InvalidDataException("Invalid trusted code ownership extent.");
        var copy = new Dictionary<int, NominalTypeIdentity>();
        foreach (var (index, owner) in owners)
        {
            if ((uint)index >= (uint)count || owner.Authority != authority ||
                owner.Module != module || owner.Version != version || !copy.TryAdd(index, owner))
                throw new InvalidDataException("Invalid trusted nominal code residence.");
        }
        var flags = new Dictionary<int, TypeModifiers>();
        foreach (var (index, modifier) in visibility ?? new Dictionary<int, TypeModifiers>())
        {
            if (!copy.ContainsKey(index) || !flags.TryAdd(index, modifier))
                throw new InvalidDataException("Invalid trusted callable visibility index.");
        }
        var loans = (confinedLoans ?? []).Take(PortableTypedFlow.MaxInstructions + 1).ToArray();
        if (loans.Length > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Confined loan grant limit.");
        var returns = (confinedReturns ?? []).Take(PortableTypedFlow.MaxInstructions + 1).ToArray();
        if (returns.Length > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Confined return grant limit.");
        var uses = (capabilityUses ?? []).Take(PortableTypedFlow.MaxInstructions + 1).ToArray();
        if (uses.Length > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Nominal capability use limit.");
        var loanSites = loans.Select(g => (g.Function, g.Pc)).ToHashSet();
        var returnSites = returns.Select(g => (g.Function, g.Pc)).ToHashSet();
        var signatures = new Dictionary<(int Function, string Name), (PortableNominalCapabilityKind Kind, EntityType Subject)>();
        foreach (var use in uses)
        {
            if (string.IsNullOrEmpty(use.Name) || use.Name.Length > 1024 ||
                use.Subject is not EntityType.Designation { Domain: EntityDomain.Contextual, Content: not EntityType.Designation } ||
                !(use.Kind switch
                {
                    PortableNominalCapabilityKind.Loan => loanSites.Contains((use.Function, use.Pc)),
                    PortableNominalCapabilityKind.Exposure => returnSites.Contains((use.Function, use.Pc)),
                    _ => false
                }))
                throw new InvalidDataException("Capability use requires matching admitted authority.");
            var key = (use.Function, use.Name);
            var signature = (use.Kind, use.Subject);
            if (signatures.TryGetValue(key, out var previous) && previous != signature)
                throw new InvalidDataException("A scoped capability must have one exact operation and subject contract.");
            signatures[key] = signature;
        }
        var edges = (delegations ?? []).Take(PortableTypedFlow.MaxInstructions + 1).ToArray();
        if (edges.Length > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Source capability delegation limit.");
        sourceDelegations = Array.AsReadOnly(edges);
        digest = SHA256.HashData(admittedImage);
        residence = new Residence(count, authority, module, version,
            new ReadOnlyDictionary<int, NominalTypeIdentity>(copy),
            new ReadOnlyDictionary<int, TypeModifiers>(flags), Array.AsReadOnly(loans), Array.AsReadOnly(returns), Array.AsReadOnly(uses));
    }

    // Callers must own a stable snapshot of the admitted image. Admission
    // does not attest a different image, a re-linked plan or arbitrary
    // in-memory functions. This receipt is not a signature or wire format.
    internal Residence Admit(ReadOnlySpan<byte> image)
    {
        if (image.IsEmpty || image.Length > PortableModuleFormat.MaxModuleBytes ||
            !CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(image)))
            throw new InvalidDataException("Nominal code ownership does not match the admitted image.");
        return residence;
    }

    // A runtime bank is bound to this exact immutable receipt, not just
    // the image digest: different policies may admit the same executable.
    internal PortableNominalRuntimeAuthority CreateRuntimeAuthority(
        IReadOnlyList<PortableNominalCapabilityDelegation>? delegations = null)
    {
        // An explicit source policy is receipt-bound. Do not let a caller
        // remove it or introduce alternate edges for the same destination.
        if (sourceDelegations.Count != 0 && delegations is not null)
            throw new InvalidDataException("Source capability delegation policy cannot be replaced.");
        return new(this, residence.ConfinedLoans.Select(g => (g.Function, g.Pc))
            .Concat(residence.ConfinedReturns.Select(g => (g.Function, g.Pc))), residence.CapabilityUses,
            residence.ConfinedLoans, delegations ?? sourceDelegations);
    }

    internal sealed class Residence
    {
        private readonly int count;
        private readonly string authority, module, version;
        private readonly IReadOnlyDictionary<int, NominalTypeIdentity> owners;
        private readonly IReadOnlyDictionary<int, TypeModifiers> visibility;
        internal IReadOnlyList<PortableNominalLoanGrant> ConfinedLoans { get; }
        internal IReadOnlyList<PortableNominalReturnGrant> ConfinedReturns { get; }
        internal IReadOnlyList<PortableNominalCapabilityUse> CapabilityUses { get; }
        internal Residence(int count, string authority, string module, string version,
            IReadOnlyDictionary<int, NominalTypeIdentity> owners, IReadOnlyDictionary<int, TypeModifiers> visibility,
            IReadOnlyList<PortableNominalLoanGrant> confinedLoans, IReadOnlyList<PortableNominalReturnGrant> confinedReturns,
            IReadOnlyList<PortableNominalCapabilityUse> capabilityUses)
        {
            this.count = count;
            this.authority = authority;
            this.module = module;
            this.version = version;
            this.owners = owners;
            this.visibility = visibility;
            ConfinedLoans = confinedLoans;
            ConfinedReturns = confinedReturns;
            CapabilityUses = capabilityUses;
        }

        internal NominalTypeIdentity? OwnerOf(int function)
        {
            if ((uint)function >= (uint)count)
                throw new InvalidDataException("Function outside admitted code residence.");
            return owners.GetValueOrDefault(function);
        }

        internal TypeModifiers VisibilityOf(int function)
        {
            _ = OwnerOf(function);
            return visibility.GetValueOrDefault(function);
        }

        internal bool Allows(int function, NominalTypeIdentity memberOwner, TypeModifiers visibility) =>
            PortableNominalVisibility.Evaluate(visibility, memberOwner, OwnerOf(function),
                authority, module, version) == ContextAccessDecision.Allowed;
    }
}
