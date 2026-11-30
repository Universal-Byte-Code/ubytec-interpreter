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
    internal string PolicyDigest { get; }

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
        // A replay must bind the policy as well as the executable. Canonical
        // ordering and explicit lengths make this independent of collection
        // enumeration, process identity and runtime object hashes.
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, new System.Text.UTF8Encoding(false, true), leaveOpen: true))
        {
            writer.Write("UBYTEC-NOMINAL-AUTHORITY-POLICY-V0");
            writer.Write(digest);
            writer.Write(count);
            writer.Write(authority);
            writer.Write(module);
            writer.Write(version);
            writer.Write(copy.Count);
            foreach (var (index, owner) in copy.OrderBy(p => p.Key))
            {
                writer.Write(index);
                writer.Write(owner.DeclarationId.ToByteArray());
                writer.Write((ulong)flags.GetValueOrDefault(index));
            }
            writer.Write(loans.Length);
            foreach (var loan in loans.OrderBy(x => x.Function).ThenBy(x => x.Pc)
                .ThenBy(x => x.Argument).ThenBy(x => x.Access))
            {
                writer.Write(loan.Function); writer.Write(loan.Pc);
                writer.Write(loan.Argument); writer.Write((int)loan.Access);
            }
            writer.Write(returns.Length);
            foreach (var grant in returns.OrderBy(x => x.Function).ThenBy(x => x.Pc).ThenBy(x => x.Argument))
            {
                writer.Write(grant.Function); writer.Write(grant.Pc); writer.Write(grant.Argument);
            }
            writer.Write(uses.Length);
            foreach (var use in uses.OrderBy(x => x.Function).ThenBy(x => x.Pc)
                .ThenBy(x => x.Name, StringComparer.Ordinal))
            {
                writer.Write(use.Function); writer.Write(use.Pc); writer.Write(use.Name);
                writer.Write((int)use.Kind);
                // Admission already requires a single-layer contextual
                // designation. Encode its exact semantic content explicitly.
                switch (((EntityType.Designation)use.Subject).Content)
                {
                    case EntityType.Aggregate aggregate:
                        writer.Write((byte)1); writer.Write(aggregate.Fingerprint); break;
                    case EntityType.Ordinary ordinary:
                        writer.Write((byte)2); writer.Write((int)ordinary.Type.Type);
                        writer.Write((ulong)ordinary.Type.Modifiers);
                        writer.Write(ordinary.Type.FixedArraySize);
                        writer.Write(ordinary.Type.ID.HasValue);
                        if (ordinary.Type.ID is Guid id) writer.Write(id.ToByteArray());
                        break;
                    default: throw new InvalidDataException("Unsupported nominal authority subject.");
                }
            }
            writer.Write(edges.Length);
            foreach (var edge in edges.OrderBy(x => x.Caller).ThenBy(x => x.Pc).ThenBy(x => x.Callee)
                .ThenBy(x => x.ChildName, StringComparer.Ordinal).ThenBy(x => x.ParentName, StringComparer.Ordinal)
                .ThenBy(x => x.Limit))
            {
                writer.Write(edge.Caller); writer.Write(edge.Pc); writer.Write(edge.Callee);
                writer.Write(edge.ChildName); writer.Write(edge.ParentName);
                writer.Write(edge.Limit.HasValue);
                if (edge.Limit is { } limit) writer.Write((int)limit);
            }
        }
        PolicyDigest = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

    internal void RequireDescriptor(PortableNominalAuthorityDescriptor descriptor)
    {
        var requested = descriptor.Uses.Select(u => new PortableNominalCapabilityUse(u.Function, u.Pc,
            u.Name, u.Kind, u.Subject.ToEntityType())).ToHashSet();
        var loanSites = residence.ConfinedLoans.Select(g => (g.Function, g.Pc, g.Argument)).ToHashSet();
        if (!requested.SetEquals(residence.CapabilityUses) || !descriptor.Edges.ToHashSet().SetEquals(sourceDelegations) ||
            descriptor.Uses.Any(u => u.Kind == PortableNominalCapabilityKind.Loan &&
                !loanSites.Contains((u.Function, u.Pc, u.Argument))))
            throw new InvalidDataException("Ownership policy does not cover the exact authority descriptor.");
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
