using System.Text.Json;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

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
    // Static slot addresses are local to the admitted context, never bearer
    // authority. This semantic adapter admits only UInt64 shared/message
    // observations; guest scalar slots need typed provenance and activation
    // lifetime in the portable verifier before they can be exposed.
    private readonly SortedDictionary<(ulong Context, uint Slot), PortableDeclassificationCapability> _releaseSlots = new();

    internal void BindReleaseSlot(PortableRuntimeContextId context, EntityAuthoritySignature signature,
        PortableDeclassificationCapability capability)
    {
        RequireBoundary();
        ArgumentNullException.ThrowIfNull(signature);
        var grant = ResolveRelease(capability);
        if (context.Session != Session || !_live.Contains(context.Ordinal) || grant.Context != context ||
            grant.Revoked is not null || grant.Consumed is not null || Round >= grant.Through ||
            signature.Operation != EntityAuthorityOperation.Release ||
            signature.Slot >= PortableCallableTable.MaxSlotsPerFunction ||
            signature.Subject != EntityType.Of(PrimitiveType.UInt64) || signature.Result != signature.Subject)
            throw new UnauthorizedAccessException("Incompatible release slot admission.");
        var source = Publication.ReadCommitted(grant.Source);
        if (source.Effect?.Kind is not (PortableTemporalEffectKind.SharedRead or PortableTemporalEffectKind.MessageReceive))
            throw new UnauthorizedAccessException("Release slot requires a typed UInt64 observation.");
        if (_releaseSlots.Count >= _maxEvents ||
            _releaseSlots.ContainsKey((context.Ordinal, signature.Slot)))
            throw new InvalidOperationException("Release slot already admitted or bank limit exceeded.");
        _releaseSlots.Add((context.Ordinal, signature.Slot), capability);
    }

    private PortableDeclassificationCapability ResolveReleaseSlot(PortableTurnKey key, uint slot)
    {
        RequireCommitTurn(key);
        if (!_releaseSlots.TryGetValue((key.Context.Ordinal, slot), out var capability))
            throw new UnauthorizedAccessException("No authority admitted to this context slot.");
        return capability;
    }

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
        foreach (var pair in _releaseSlots)
            rows.Add(JsonSerializer.Serialize(new
            {
                AuthorityContext = pair.Key.Context, AuthoritySlot = pair.Key.Slot,
                ReleaseOrdinal = pair.Value.Ordinal, Operation = EntityAuthorityOperation.Release,
                Subject = PrimitiveType.UInt64
            }), true);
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
