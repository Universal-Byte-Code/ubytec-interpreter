using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Opaque host-issued operand for exactly one release of a previously
/// committed secret scalar observation. It is neither a numeric cell nor a
/// callable slot and cannot be minted by a worker or guest.
/// </summary>
public sealed class PortableDeclassificationCapability
{
    internal PortableDeclassificationCapability(ulong ordinal) => Ordinal = ordinal;
    internal ulong Ordinal { get; }
}

public sealed partial class PortableTemporalCoordinator
{
    private sealed class ReleaseGrant(PortableDeclassificationCapability capability,
        PortableRuntimeContextId context, PortableRuntimeEventId source, ulong issued, ulong through)
    {
        internal readonly PortableDeclassificationCapability Capability = capability;
        internal readonly PortableRuntimeContextId Context = context;
        internal readonly PortableRuntimeEventId Source = source;
        internal readonly ulong Issued = issued, Through = through;
        internal ulong? Revoked, Consumed;
    }

    private readonly SortedDictionary<ulong, ReleaseGrant> _releases = new();

    // Host authorization between rounds. No raw scalar supplied by the
    // requestor: the capability selects one immutable observation, not an
    // arbitrary value with the same bits or a whole confidentiality domain.
    public PortableDeclassificationCapability GrantDeclassification(PortableRuntimeContextId context,
        PortableRuntimeEventId source, ulong validThroughRound)
    {
        RequireBoundary();
        if (context.Session != Session || !_live.Contains(context.Ordinal) ||
            source.Context != context || ContextVisibility(context.Ordinal) != PortableEventVisibility.Secret ||
            validThroughRound <= Round || _releases.Count >= _maxEvents)
            throw new UnauthorizedAccessException("Invalid declassification grant.");
        _ = ReadReleaseValue(source);
        var capability = new PortableDeclassificationCapability(checked((ulong)_releases.Count + 1));
        _releases.Add(capability.Ordinal, new(capability, context, source, Round, validThroughRound));
        return capability;
    }

    private ReleaseGrant ResolveRelease(PortableDeclassificationCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        if (!_releases.TryGetValue(capability.Ordinal, out var grant) ||
            !ReferenceEquals(grant.Capability, capability))
            throw new UnauthorizedAccessException("Foreign or unknown declassification capability.");
        return grant;
    }

    public void RevokeDeclassification(PortableDeclassificationCapability capability)
    {
        RequireBoundary();
        var grant = ResolveRelease(capability);
        grant.Revoked ??= Round;
    }

    private ulong ReadReleaseValue(PortableRuntimeEventId source)
    {
        var eventValue = Publication.ReadCommitted(source);
        if (eventValue.Visibility != PortableEventVisibility.Secret)
            throw new UnauthorizedAccessException("Declassification source must be secret.");
        // Only defined scalar observation results are eligible. Do not
        // implicitly release metadata, faults, control state or raw arguments.
        if (eventValue.Scalar?.Result is ulong result) return result;
        if (eventValue.Effect is { Kind: PortableTemporalEffectKind.SharedRead or PortableTemporalEffectKind.MessageReceive } effect)
            return effect.Value;
        throw new UnauthorizedAccessException("Event has no releasable scalar observation.");
    }

    private void CommitDeclassification(PortableTurnKey key, PortableDeclassificationCapability capability)
    {
        RequireCommitTurn(key);
        var grant = ResolveRelease(capability);
        if (grant.Context != key.Context || grant.Revoked is not null || grant.Consumed is not null ||
            Round <= grant.Issued || Round > grant.Through ||
            ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Secret)
            throw new UnauthorizedAccessException("Declassification capability not valid for this turn.");
        ulong value = ReadReleaseValue(grant.Source);
        // Deliberate, narrowly scoped bypass of the context-label join.
        // The public projection is a new event, causally linked to the
        // exact source; the original event and context remain secret.
        Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.Declassify, Round, value,
            Array.AsReadOnly(new[] { grant.Source }), grant.Capability.Ordinal),
            PortableEventVisibility.Public);
        grant.Consumed = Round;
    }

    private void CaptureDeclassification(PortableProtectedSequence<string> rows)
    {
        foreach (var pair in _releases)
        {
            var g = pair.Value;
            // Normalized deterministic host evidence; no bearer token or key.
            rows.Add(JsonSerializer.Serialize(new
            {
                Release = pair.Key, Context = g.Context.Ordinal,
                SourceContext = g.Source.Context.Ordinal, SourceSequence = g.Source.Sequence,
                g.Issued, g.Through, g.Revoked, g.Consumed
            }), true);
        }
    }
}
