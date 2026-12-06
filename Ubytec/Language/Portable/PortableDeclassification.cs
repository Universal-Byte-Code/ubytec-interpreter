using static Ubytec.Language.Portable.PortableSnapshotResources;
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
        if (!IsReleaseActive(grant, context) || Round >= grant.Through ||
            signature.Operation != EntityAuthorityOperation.Release ||
            signature.Slot >= PortableCallableTable.MaxSlotsPerFunction ||
            signature.Subject != EntityType.Of(PrimitiveType.UInt64) || signature.Result != signature.Subject)
            throw new UnauthorizedAccessException("Incompatible release slot admission.");
        _ = ReadReleaseValue(grant.Source, requireUInt64Resource: true);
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
    /// <summary>Issue a context-bound capability for one committed secret observation, valid through the specified round.</summary>
    [CLSCompliant(false)]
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

    // Common lifetime predicate for slot admission and committed release.
    // Grant identity, context identity and session identity are distinct.
    // Expiration is inclusive for execution, but binding at that boundary
    // cannot authorize a future turn.
    private bool IsReleaseActive(ReleaseGrant grant, PortableRuntimeContextId context) =>
        context.Session == Session && _live.Contains(context.Ordinal) &&
        grant.Context == context && grant.Source.Context == context &&
        ContextVisibility(context.Ordinal) == PortableEventVisibility.Secret &&
        grant.Revoked is null && grant.Consumed is null && Round <= grant.Through;

    /// <summary>Revoke the identified release capability at a coordinator boundary.</summary>
    public void RevokeDeclassification(PortableDeclassificationCapability capability)
    {
        RequireBoundary();
        var grant = ResolveRelease(capability);
        grant.Revoked ??= Round;
    }

    private ulong ReadReleaseValue(PortableRuntimeEventId source, bool requireUInt64Resource = false)
    {
        var observation = Publication.ReadCommitted(source);
        if (observation.Id != source || observation.Visibility != PortableEventVisibility.Secret ||
            observation.Domain != PortableEventDomain.Semantic)
            throw new UnauthorizedAccessException("Declassification requires an exact committed secret semantic observation.");

        // Host scalar results have their own legacy contract. A UInt64
        // resource slot cannot use that untyped result as its subject.
        if (!requireUInt64Resource && observation.Effect is null && observation.Scalar?.Result is ulong result)
            return result;

        if (observation.Effect is { } effect && effect.Id == source &&
            observation.Scalar is null && effect.DesignationMessage is null &&
            effect.Aggregate is null && effect.AggregateMessage is null &&
            effect.AggregateValueMessage is null && effect.ReferentType is null)
        {
            if (effect.Kind == PortableTemporalEffectKind.SharedRead &&
                effect.Shared is { } shared && effect.Message is null &&
                !shared.Written && shared.Before == shared.After &&
                shared.BeforeVersion == shared.AfterVersion && shared.After == effect.Value &&
                (!requireUInt64Resource || shared.Primitive == PrimitiveType.UInt64) &&
                PortableCallableTable.IsScalarSignatureType(shared.Primitive, 0, 1, false) &&
                RuntimeCellOperand.Canonical(shared.Primitive, shared.After) == shared.After)
                return shared.After;

            if (effect.Kind == PortableTemporalEffectKind.MessageReceive &&
                effect.Message is { } message && effect.Shared is null &&
                message.Destination == source.Context.Ordinal && message.Payload == effect.Value &&
                // Legacy untyped scalar channels carry UInt64 values.
                (!requireUInt64Resource || message.PayloadType is null or PrimitiveType.UInt64) &&
                PortableCallableTable.IsScalarSignatureType(message.PayloadType ?? PrimitiveType.UInt64, 0, 1, false) &&
                RuntimeCellOperand.Canonical(message.PayloadType ?? PrimitiveType.UInt64, message.Payload) == message.Payload)
                return message.Payload;
        }
        throw new UnauthorizedAccessException("Event has no compatible releasable scalar observation.");
    }

    private void CommitDeclassification(PortableTurnKey key, PortableDeclassificationCapability capability,
        bool requireUInt64Resource)
    {
        RequireCommitTurn(key);
        var grant = ResolveRelease(capability);
        if (!IsReleaseActive(grant, key.Context) || Round <= grant.Issued)
            throw new UnauthorizedAccessException("Declassification capability not valid for this turn.");
        // Revalidate the exact source and the actual invocation path.
        // The slot path never falls back to the untyped host result contract.
        ulong value = ReadReleaseValue(grant.Source, requireUInt64Resource);
        // Deliberate, narrowly scoped bypass of the context-label join.
        // The public projection is a new event, causally linked to the
        // exact source; the original event and context remain secret.
        Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.Declassify, Round, value,
            Array.AsReadOnly(new[] { grant.Source }), grant.Capability.Ordinal),
            PortableEventVisibility.Public);
        grant.Consumed = Round;
    }

    private void CaptureDeclassification(PortableSnapshotResources rows)
    {
        foreach (var pair in _releaseSlots)
            rows.Add(Row(F("AuthorityContext", pair.Key.Context), F("AuthoritySlot", pair.Key.Slot), F("ReleaseOrdinal", pair.Value.Ordinal), F("Operation", EntityAuthorityOperation.Release), F("Subject", PrimitiveType.UInt64)), true);
        foreach (var pair in _releases)
        {
            var g = pair.Value;
            // Normalized deterministic host evidence; no bearer token or key.
            rows.Add(Row(F("Release", pair.Key), F("Context", g.Context.Ordinal), F("SourceContext", g.Source.Context.Ordinal), F("SourceSequence", g.Source.Sequence), F("Issued", g.Issued), F("Through", g.Through), F("Revoked", g.Revoked), F("Consumed", g.Consumed)), true);
        }
    }
}
