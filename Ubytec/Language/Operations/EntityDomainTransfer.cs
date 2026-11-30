using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Operations;

/// <summary>Trusted type-environment instantiation of a common-medium binder.
/// Instance is a nominal witness to the shared resolution medium, not an
/// individual identity or a capability. This is semantic admission evidence;
/// it must never be constructed from a guest-supplied integer or GUID.</summary>
internal sealed class EntityDomainEnvironment
{
    private readonly Dictionary<EntityDomain.CommonMedium, Guid> bindings = [];

    internal EntityDomainEnvironment(IEnumerable<(EntityDomain.CommonMedium Domain, Guid Instance)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var (domain, instance) in entries)
            if (domain is null || instance == Guid.Empty || !bindings.TryAdd(domain, instance))
                throw new InvalidDataException("Invalid common-medium domain binding.");
    }

    internal static EntityDomainEnvironment Empty { get; } = new([]);

    internal bool TryResolve(EntityDomain.CommonMedium domain, out Guid instance) =>
        bindings.TryGetValue(domain, out instance);
}

/// <summary>Type compatibility across a communication boundary. This does
/// not issue authority, resolve any individual or extend a lifetime. The
/// transfer contract must be checked before either of those operations.</summary>
internal static class EntityDomainTransfer
{
    internal static void RequireCompatible(EntityType expected, EntityType actual,
        EntityDomainEnvironment source, EntityDomainEnvironment destination)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        // Bindings are endpoint-local type names. Distinct nominal binders
        // can correspond only when the explicit contract instantiates both
        // in the exact same admitted resolution medium. No such mapping is
        // implied by equal names, content types or runtime session membership.
        while (expected is EntityType.Designation target && actual is EntityType.Designation origin)
        {
            if (target.Domain is not EntityDomain.CommonMedium targetDomain ||
                origin.Domain is not EntityDomain.CommonMedium originDomain ||
                !source.TryResolve(originDomain, out Guid sourceInstance) ||
                !destination.TryResolve(targetDomain, out Guid targetInstance) ||
                sourceInstance != targetInstance)
                throw new InvalidDataException("Designation transfer requires a common resolution medium.");
            expected = target.Content;
            actual = origin.Content;
        }
        // Every exposed designation layer must have a compatible domain.
        // Invariant ordinary payload types: no implicit numeric conversion.
        if (expected is not EntityType.Ordinary || actual is not EntityType.Ordinary || expected != actual)
            throw new InvalidDataException("Incompatible communication payload types.");
    }
}
