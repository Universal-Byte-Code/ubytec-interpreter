using System.Security.Cryptography;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

// Independently trusted code attribution. The host supplies the exact
// image digest and owner map from its own authenticated distribution or
// compilation evidence, never by trusting the embedded semantic AST.
internal sealed class PortableNominalCodeEvidence
{
    internal string ImageDigest { get; }
    internal string Authority { get; }
    internal string Module { get; }
    internal string Version { get; }
    internal IReadOnlyDictionary<int, NominalTypeIdentity> Owners { get; }
    internal IReadOnlyDictionary<int, TypeModifiers> Visibility { get; }

    internal PortableNominalCodeEvidence(string imageDigest, string authority, string module,
        string version, IReadOnlyDictionary<int, NominalTypeIdentity> owners,
        IReadOnlyDictionary<int, TypeModifiers> visibility)
    {
        if (imageDigest is null || imageDigest.Length != 64 ||
            imageDigest.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')) ||
            string.IsNullOrWhiteSpace(authority) || string.IsNullOrWhiteSpace(module) ||
            string.IsNullOrWhiteSpace(version) || owners.Count > PortableTypedFlow.MaxInstructions ||
            visibility.Count > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Invalid trusted nominal code evidence.");
        ImageDigest = imageDigest;
        Authority = authority; Module = module; Version = version;
        Owners = new System.Collections.ObjectModel.ReadOnlyDictionary<int, NominalTypeIdentity>(
            owners.ToDictionary(p => p.Key, p => p.Value));
        Visibility = new System.Collections.ObjectModel.ReadOnlyDictionary<int, TypeModifiers>(
            visibility.ToDictionary(p => p.Key, p => p.Value));
    }

    internal void RequireImage(ReadOnlySpan<byte> image)
    {
        if (image.IsEmpty || image.Length > PortableModuleFormat.MaxModuleBytes ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(ImageDigest), SHA256.HashData(image)))
            throw new InvalidDataException("Trusted nominal code evidence does not match image.");
    }
}

internal static class PortableNominalBinaryAdmission
{
    // Closed profile only. The caller must independently trust the code
    // evidence and nominal catalog. This function does not authenticate a
    // publisher or derive trusted attribution from untrusted bytes.
    internal static PortableNominalCodeOwnership Admit(ReadOnlySpan<byte> image,
        PortableSourceNominalContracts nominal, PortableNominalCodeEvidence evidence,
        Func<PortableNominalAuthorityUseDescriptor, PortableLoanAccess?>? authorizeLoan = null,
        Func<PortableNominalAuthorityUseDescriptor, IReadOnlyList<int>?>? authorizeReturn = null,
        Func<PortableNominalCapabilityDelegation, bool>? authorizeDelegation = null,
        Func<IReadOnlyList<PortableTypedFunction>, IReadOnlyList<PortableNominalLoanGrant>>? selectLoans = null)
    {
        if (image.IsEmpty || image.Length > PortableModuleFormat.MaxModuleBytes)
            throw new InvalidDataException("Nominal binary image extent.");
        byte[] snapshot = image.ToArray();
        evidence.RequireImage(snapshot);
        PortableBinaryVerifier.VerifyNominal(snapshot, nominal.Trusted);
        var container = PortableModuleFormat.Decode(snapshot, nominal.Trusted);
        var plan = PortableTypedBinary.DecodeModule(snapshot, nominal.Trusted);
        if (plan.Topology is not null || plan.Imports is { Count: > 0 } || plan.Exports is { Count: > 0 })
            throw new InvalidDataException("Nominal binary admission requires closed executable.");
        // Validate independently selected attribution before policy callbacks.
        foreach (var owner in evidence.Owners.Values)
            if (owner.Authority != evidence.Authority || owner.Module != evidence.Module ||
                owner.Version != evidence.Version || !nominal.Catalog.Declarations.Any(d => d.Identity == owner))
                throw new InvalidDataException("Code owner absent from trusted nominal catalog.");
        if (evidence.Owners.Keys.Any(i => (uint)i >= (uint)plan.Functions.Count) ||
            evidence.Visibility.Keys.Any(i => !evidence.Owners.ContainsKey(i)))
            throw new InvalidDataException("Invalid trusted code attribution index.");
        var section = container.GetSection(PortableModuleSectionKind.NominalAuthorityDescriptor);
        var descriptor = section is null ? new PortableNominalAuthorityDescriptor([], []) :
            PortableNominalAuthorityDescriptor.Decode(section.Payload.Span);
        descriptor.Verify(plan.Functions);

        const int max = PortableTypedFlow.MaxInstructions;
        var loans = (selectLoans?.Invoke(plan.Functions) ?? []).Take(max + 1).ToList();
        if (loans.Count > max) throw new InvalidDataException("Host loan grant limit.");
        var returns = new List<PortableNominalReturnGrant>();
        var uses = new List<PortableNominalCapabilityUse>();
        foreach (var use in descriptor.Uses)
        {
            if (use.Kind == PortableNominalCapabilityKind.Loan)
            {
                var limit = authorizeLoan?.Invoke(use);
                if (limit is null || loans.Count >= max)
                    throw new InvalidDataException("Source loan authority not admitted.");
                loans.Add(new(use.Function, use.Pc, use.Argument, limit.Value));
            }
            else
            {
                var origins = authorizeReturn?.Invoke(use);
                if (origins is null || origins.Count is < 1 or > 64 || origins.Count > max - returns.Count)
                    throw new InvalidDataException("Source return authority not admitted.");
                foreach (int argument in origins)
                    returns.Add(new(use.Function, use.Pc, argument));
            }
            uses.Add(new(use.Function, use.Pc, use.Name, use.Kind, use.Subject.ToEntityType()));
        }
        foreach (var edge in descriptor.Edges)
            if (authorizeDelegation?.Invoke(edge) != true)
                throw new InvalidDataException("Source capability delegation not admitted.");
        var ownership = new PortableNominalCodeOwnership(snapshot, plan.Functions.Count,
            evidence.Authority, evidence.Module, evidence.Version, evidence.Owners,
            evidence.Visibility, loans, returns, uses, descriptor.Edges);
        PortableNominalAccessVerifier.Verify(snapshot, nominal, ownership);
        ownership.CreateRuntimeAuthority().RequirePlan(plan.Functions);
        return ownership;
    }
}
