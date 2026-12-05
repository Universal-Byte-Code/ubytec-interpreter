using System.Security.Cryptography;
using System.Threading;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Outcome of supervised confidential execution.</summary>
public enum ConfidentialInvocationStatus
{
    /// <summary>Invocation completed normally.</summary>
    Completed,
    /// <summary>Invocation trapped.</summary>
    Trapped,
    /// <summary>Invocation was revoked.</summary>
    Revoked
}
/// <summary>Result of a supervised invocation.</summary>
[CLSCompliant(false)]
public sealed record ConfidentialInvocationResult(ConfidentialInvocationStatus Status, ulong? Value);

/// <summary>Opaque one-shot host capability. Not a guest scalar, transferable wire token,
/// key, or function address. An issuer instance is part of its authority.</summary>
public sealed class ConfidentialInvocationCapability
{
    internal ConfidentialInvocationCapability(ConfidentialInvocationSupervisor issuer, uint entry,
        IEnumerable<ConfidentialCallSite> sites, ConfidentialProtectedCallGrant[] protectedGrants)
    {
        Issuer = issuer;
        Entry = entry;
        Sites = new HashSet<ConfidentialCallSite>(sites);
        ProtectedGrants = Array.AsReadOnly(protectedGrants.ToArray());
    }

    internal ConfidentialInvocationSupervisor Issuer { get; }
    internal uint Entry { get; }
    private HashSet<ConfidentialCallSite> Sites { get; }
    internal IReadOnlyList<ConfidentialProtectedCallGrant> ProtectedGrants { get; }
    private int spent;
    internal bool Allows(ConfidentialCallSite site) => Sites.Contains(site);
    internal bool TryConsume() => Interlocked.Exchange(ref spent, 1) == 0;
}

/// <summary>Trusted host reference supervisor. Keep this instance, its providers,
/// authorizer and Issue method outside guest authority. This is not a TEE, process
/// sandbox or remote API. Only results/status are returned, never trace or code.
/// Each capability binds a single public root and exact clear-to-secret or
/// explicitly selected private-origin protected call sites.</summary>
public sealed class ConfidentialInvocationSupervisor
{
    private readonly ConfidentialMixedModule module;
    private readonly byte[] artifactPin;
    private readonly ExtensionOpcodeLink link;
    private readonly ConfidentialProtectionProfile profile;
    private readonly ConfidentialRecipient device, authority;
    private readonly IConfidentialKemDecapsulator deviceProvider, authorityProvider;
    private readonly Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorizeOpen;

    /// <summary>Bind the mixed artifact pin, extension link, recipient policy and trusted authorization adapters.</summary>
    public ConfidentialInvocationSupervisor(ConfidentialMixedModule module, ReadOnlySpan<byte> expectedArtifactDigest,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile, ConfidentialRecipient device,
        ConfidentialRecipient authority, IConfidentialKemDecapsulator deviceProvider,
        IConfidentialKemDecapsulator authorityProvider,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorizeOpen)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(deviceProvider);
        ArgumentNullException.ThrowIfNull(authorityProvider);
        ArgumentNullException.ThrowIfNull(authorizeOpen);
        if (expectedArtifactDigest.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(expectedArtifactDigest, module.ExportDigest()))
            throw new CryptographicException("Confidential artifact pin mismatch.");
        this.module = module; artifactPin = expectedArtifactDigest.ToArray(); this.link = link;
        this.profile = profile; this.device = device; this.authority = authority;
        this.deviceProvider = deviceProvider; this.authorityProvider = authorityProvider;
        this.authorizeOpen = authorizeOpen;
    }

    /// <summary>Explicit trusted-host grant. A public signature alone never grants
    /// entry. Only public zero-argument roots are supported by the temporal reference.
    /// Permission to enter a protected root is a separate affirmative decision.</summary>
    [CLSCompliant(false)]
    public ConfidentialInvocationCapability Issue(uint entrySlot, IEnumerable<ConfidentialCallSite> allowedSites,
        bool allowProtectedEntry = false,
        IEnumerable<ConfidentialProtectedCallGrant>? protectedGrants = null)
    {
        ArgumentNullException.ThrowIfNull(allowedSites);
        var entry = module.PublicEntries.SingleOrDefault(x => x.Slot == entrySlot);
        if (entry is null || entry.Interface.Arguments.Count != 0 ||
            module.IsProtected(entrySlot) && !allowProtectedEntry)
            throw new CryptographicException("Confidential entry is not authorized.");
        var sites = allowedSites.ToArray();
        if (sites.Length > module.BoundaryCalls.Count ||
            sites.Distinct().Count() != sites.Length ||
            sites.Any(site => !module.BoundaryCalls.Contains(site)))
            throw new CryptographicException("Grant contains an unknown or duplicate boundary call site.");
        var privateGrants = protectedGrants?.Take(1_000_001).ToArray() ?? [];
        if (privateGrants.Length > 1_000_000 || privateGrants.Distinct().Count() != privateGrants.Length)
            throw new CryptographicException("Invalid private-origin invocation grants.");
        // Private grants are resolved only after authenticated opening, never against guest claims.
        return new(this, entrySlot, sites, privateGrants);
    }

    /// <summary>Consume on attempt, including failed open or execution. The immutable
    /// per-run site set is checked before creating the callee activation, not spent
    /// per speculative turn. Loops may revisit a granted site in the same run.
    /// This API intentionally does not promise mid-run revocation.</summary>
    [CLSCompliant(false)]
    public ConfidentialInvocationResult Invoke(ConfidentialInvocationCapability capability,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000,
        int maxStackCells = 4096, int maxDepth = 128)
    {
        ArgumentNullException.ThrowIfNull(capability);
        if (!ReferenceEquals(capability.Issuer, this) || !capability.TryConsume())
            throw new CryptographicException("Unknown or consumed invocation capability.");
        if (quantum <= 0 || maxEvents <= 0 || maxInstructions <= 0 || maxStackCells <= 0 || maxDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantum));

        return ConfidentialMixedModuleCompiler.WithVerifiedImage(module, artifactPin, link, profile,
            device, authority, deviceProvider, authorityProvider, authorizeOpen, (image, catalog) =>
            {
                var privateSites = new HashSet<ConfidentialCallSite>();
                foreach (var grant in capability.ProtectedGrants)
                {
                    if (!catalog.ProtectedCalls.TryGetValue(grant, out var site))
                        throw new CryptographicException("Unknown protected invocation grant.");
                    privateSites.Add(site);
                }
                using var outcome = PortableTemporalScalarReference.RunCore(image, [capability.Entry],
                    quantum, maxEvents, maxInstructions, false, maxStackCells, maxDepth,
                    PortableExecutionProfile.DirectOnly, (caller, ordinal, target) =>
                        !module.IsProtected(target) || capability.Allows(new(caller, ordinal, target)) ||
                        privateSites.Contains(new(caller, ordinal, target)), isSecretFunction: module.IsProtected);
                if (outcome.Trace.Any(x => x.Kind == PortableScalarBoundaryKind.Trap))
                    return new ConfidentialInvocationResult(ConfidentialInvocationStatus.Trapped, null);
                return new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, outcome.Results[0]);
            });
    }
}
