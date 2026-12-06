using static Ubytec.Language.Portable.PortableSnapshotResources;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Portable;

/// <summary>Public transport of identity, never of aggregate contents or authority.</summary>
[CLSCompliant(false)]
public sealed record PortableAggregateMessageEffectData(ulong Source, ulong Destination,
    Guid SourceBinder, Guid DestinationBinder, string Contract, ulong? Location, int? Leaf = null);

internal enum PortableAggregateDeliveryStatus { Sent, Received, Waiting, Invalidated }
internal readonly record struct PortableAggregateDelivery(PortableAggregateDeliveryStatus Status,
    PortableAggregateDesignation? Designation = null, int? Leaf = null);

public sealed partial class PortableTemporalCoordinator
{
    private sealed record AggregateResolution(Guid Medium, PortableSharedRights Rights, IReadOnlyDictionary<int, PortableSharedRights> Leaves);
    private sealed record AggregateMessage(PortableAggregateDesignation Identity, PortableRuntimeEventId Send, int? Leaf);
    private sealed class AggregateChannel(Guid medium, Guid from, Guid to, string contract,
        HashSet<PortableSharedLocationId> locations, bool allowCreated, bool component) : Queue<AggregateMessage>
    {
        internal Guid Medium { get; } = medium;
        internal Guid From { get; } = from;
        internal Guid To { get; } = to;
        internal string Contract { get; } = contract;
        internal HashSet<PortableSharedLocationId> Locations { get; } = locations;
        internal bool AllowCreated { get; } = allowCreated;
        internal bool Component { get; } = component;
    }
    private readonly Dictionary<(ulong Context, Guid Binder, string Contract), AggregateResolution> _aggregateResolution = new();
    private readonly SortedDictionary<(ulong Source, ulong Destination), AggregateChannel> _aggregateChannels = new();

    internal void GrantAggregateDynamicResolution(PortableRuntimeContextId context, Guid medium, Guid binder,
        PortableAggregateContract contract, PortableSharedRights rights, IReadOnlyList<PortableTypedAggregateLeafGrant>? leaves = null)
    {
        RequireInitial();
        ArgumentNullException.ThrowIfNull(contract);
        const PortableSharedRights all = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Retire;
        var key = (context.Ordinal, binder, contract.Fingerprint);
        if (context.Session != Session || !_live.Contains(context.Ordinal) ||
            !MediumBindingCompatible(context.Ordinal, binder, medium) || (rights & ~all) != 0 ||
            _aggregateResolution.Count >= 16384 || _aggregateResolution.ContainsKey(key))
            throw new InvalidDataException("Invalid aggregate dynamic resolution authority.");
        var policy = AdmitAggregatePolicyLeaves(contract, leaves);
        BindTypedMedium(context, binder, medium);
        _aggregateResolution.Add(key, new(medium, rights, policy));
    }

    internal void GrantAggregateChannel(PortableRuntimeContextId source, PortableRuntimeContextId destination,
        Guid medium, Guid from, Guid to, PortableAggregateContract contract,
        IEnumerable<PortableSharedLocationId> locations, bool allowCreated = false, bool component = false)
    {
        RequireInitial();
        ArgumentNullException.ThrowIfNull(contract);
        var key = (source.Ordinal, destination.Ordinal);
        if (source.Session != Session || destination.Session != Session || source == destination ||
            !_live.Contains(source.Ordinal) || !_live.Contains(destination.Ordinal) ||
            !_mediumBindings.TryGetValue((source.Ordinal, from), out var sourceMedium) || sourceMedium != medium ||
            !_mediumBindings.TryGetValue((destination.Ordinal, to), out var destinationMedium) || destinationMedium != medium ||
            _channels.ContainsKey(key) || _designationChannels.ContainsKey(key) || _aggregateChannels.ContainsKey(key) || _aggregateValueChannels.ContainsKey(key) ||
            _channels.Count + _designationChannels.Count + _aggregateChannels.Count + _aggregateValueChannels.Count >= _maxChannels)
            throw new InvalidDataException("Aggregate channel endpoints require an admitted common medium.");
        var allowed = locations.Take(_maxLocations == int.MaxValue ? _maxLocations : _maxLocations + 1).ToArray();
        if (allowed.Length > _maxLocations || allowed.Distinct().Count() != allowed.Length ||
            allowed.Any(id => id.Session != Session || !_aggregateCells.TryGetValue(id.Ordinal, out var cell) ||
                cell.Medium != medium || cell.Contract.Fingerprint != contract.Fingerprint ||
                !cell.Grants.ContainsKey((source.Ordinal, from)) || !cell.Grants.ContainsKey((destination.Ordinal, to))))
            throw new InvalidDataException("Aggregate channel membership requires resolution at both endpoints.");
        if (allowCreated && (!_aggregateResolution.TryGetValue((destination.Ordinal, to, contract.Fingerprint), out var policy) ||
            policy.Medium != medium))
            throw new InvalidDataException("Dynamic aggregate channel requires independent destination resolution.");
        var sourceDomain = new EntityDomain.CommonMedium(from);
        var destinationDomain = new EntityDomain.CommonMedium(to);
        EntityType content = component ? EntityType.Of(contract.ArrayElementType) : new EntityType.Aggregate(contract.Fingerprint);
        EntityDomainTransfer.RequireCompatible(new EntityType.Designation(content, destinationDomain),
            new EntityType.Designation(content, sourceDomain),
            new EntityDomainEnvironment([(sourceDomain, sourceMedium)]),
            new EntityDomainEnvironment([(destinationDomain, destinationMedium)]));
        _aggregateChannels.Add(key, new(medium, from, to, contract.Fingerprint, allowed.ToHashSet(), allowCreated, component));
    }

    internal PortableAggregateDelivery CommitAggregatePipe(PortableTurnKey key, PortableRuntimeContextId peer,
        bool send, Guid binder, string contract, PortableAggregateDesignation? designation = null, PortableTypedEventData? typed = null,
        bool component = false, int? leaf = null)
    {
        RequirePublicInterpreterTurn(key);
        if (peer.Session != Session || ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new InvalidDataException("Foreign or confidential aggregate channel endpoint.");
        var channel = send ? (key.Context.Ordinal, peer.Ordinal) : (peer.Ordinal, key.Context.Ordinal);
        if (!_aggregateChannels.TryGetValue(channel, out var queue) ||
            binder != (send ? queue.From : queue.To) || contract != queue.Contract || queue.Component != component ||
            (send && component) != leaf.HasValue)
            throw new InvalidDataException("Aggregate channel contract not admitted.");
        _typedWaits.TryGetValue(key.Context.Ordinal, out var waiting);
        if (waiting is not null && (send || waiting.Peer != peer || waiting.Site != typed?.Instruction))
            throw new InvalidDataException("Aggregate receive differs from retained wait.");
        PortableAggregateMessageEffectData Detail(ulong? location, int? ordinal = null) =>
            new(channel.Item1, channel.Item2, queue.From, queue.To, queue.Contract, location, ordinal);
        bool DynamicAllowed(AggregateCell cell) => queue.AllowCreated && cell.Created &&
            _aggregateResolution.TryGetValue((channel.Item2, queue.To, queue.Contract), out var resolution) &&
            resolution.Medium == queue.Medium;
        bool Valid(PortableAggregateDesignation target, AggregateCell cell, int? ordinal) =>
            target.Medium == queue.Medium && cell.Medium == queue.Medium &&
            target.Domain.Binder == queue.From && target.Contract == queue.Contract &&
            cell.Contract.Fingerprint == queue.Contract && target.Location.Session == Session &&
            (cell.Grants.ContainsKey((channel.Item1, queue.From)) || ordinal is int l &&
                cell.ComponentResolutions.Contains((channel.Item1, queue.From, l))) &&
            (!queue.Component || ordinal is int leafOrdinal && (uint)leafOrdinal < (uint)cell.Contract.CellCount) &&
            (queue.Locations.Contains(target.Location) && cell.Grants.ContainsKey((channel.Item2, queue.To)) || DynamicAllowed(cell));
        if (send)
        {
            if (designation is null || !_aggregateCells.TryGetValue(designation.Location.Ordinal, out var cell) ||
                !Valid(designation, cell, leaf) || !_live.Contains(peer.Ordinal) || _messageCount >= _maxMessages)
                throw new InvalidDataException("Aggregate designation cannot be delivered by this channel.");
            var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageSend, Round, 0, [], Typed: typed, AggregateMessage: Detail(designation.Location.Ordinal, leaf)));
            queue.Enqueue(new(designation, evt.Id, leaf));
            _messageCount++;
            return new(PortableAggregateDeliveryStatus.Sent);
        }
        if (designation is not null) throw new InvalidDataException("Aggregate receive cannot supply identity.");
        if (!queue.TryPeek(out var message))
        {
            if (!_live.Contains(peer.Ordinal) || _typedDeadlocked.Contains(key.Context.Ordinal))
                throw new InvalidDataException("Aggregate channel source retired or closed batch deadlocked.");
            if (waiting is not null) throw new InvalidOperationException("Blocked aggregate receive scheduled without a message.");
            var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageReceiveWait, Round, 0, [], Typed: typed, AggregateMessage: Detail(null)));
            _typedWaits.Add(key.Context.Ordinal, new(peer, typed?.Instruction, evt.Id));
            return new(PortableAggregateDeliveryStatus.Waiting);
        }
        var deps = new List<PortableRuntimeEventId> { message.Send };
        if (waiting is not null) deps.Add(waiting.Event);
        if (_retiredCells.TryGetValue(message.Identity.Location.Ordinal, out var retirement))
        {
            deps.Add(retirement);
            Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageReceiveInvalidated, Round, 0, deps.AsReadOnly(),
                Typed: typed, AggregateMessage: Detail(message.Identity.Location.Ordinal, message.Leaf)));
            queue.Dequeue(); _messageCount--; ClearTypedWait(key.Context.Ordinal);
            return new(PortableAggregateDeliveryStatus.Invalidated);
        }
        if (!_aggregateCells.TryGetValue(message.Identity.Location.Ordinal, out var live) || !Valid(message.Identity, live, message.Leaf))
            throw new InvalidDataException("Queued aggregate designation is not resolvable.");
        if (message.Leaf is int selected && DynamicAllowed(live) &&
            !live.ComponentResolutions.Contains((key.Context.Ordinal, queue.To, selected)) && _componentResolutionCount >= 131072)
            throw new InvalidDataException("Component resolution lifetime limit.");
        var result = message.Identity with { Domain = new(queue.To) };
        Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.MessageReceive, Round, 0, deps.AsReadOnly(),
            Typed: typed, AggregateMessage: Detail(result.Location.Ordinal, message.Leaf)));
        if (DynamicAllowed(live))
        {
            var rights = _aggregateResolution[(key.Context.Ordinal, queue.To, queue.Contract)].Rights;
            var grant = (key.Context.Ordinal, queue.To);
            if (message.Leaf is int ordinal)
            {
                if (live.ComponentResolutions.Add((grant.Item1, grant.Item2, ordinal))) _componentResolutionCount++;
            }
            else
            {
                live.Grants[grant] = live.Grants.GetValueOrDefault(grant) | rights;
                live.Resolved.Add(grant);
            }
        }
        queue.Dequeue(); _messageCount--; ClearTypedWait(key.Context.Ordinal);
        return new(PortableAggregateDeliveryStatus.Received, result, message.Leaf);
    }

    private void CaptureAggregateChannels(PortableSnapshotResources rows)
    {
        foreach (var pair in _aggregateResolution.OrderBy(p => p.Key.Context).ThenBy(p => p.Key.Binder)
                     .ThenBy(p => p.Key.Contract, StringComparer.Ordinal))
            rows.Add(Row(F("AggregateReceiver", pair.Key.Context), F("Binder", pair.Key.Binder), F("Contract", pair.Key.Contract), F("Medium", _mediumOrdinals[pair.Value.Medium]), F("Rights", (int)pair.Value.Rights), F("Leaves", pair.Value.Leaves.Select(l => Row(F("Leaf", l.Key), F("Rights", (int)l.Value))).ToArray())), false);
        foreach (var pair in _aggregateChannels)
            rows.Add(Row(F("Source", pair.Key.Source), F("Destination", pair.Key.Destination), F("AggregateContract", pair.Value.Contract), F("From", pair.Value.From), F("To", pair.Value.To), F("Medium", _mediumOrdinals[pair.Value.Medium]), F("AllowCreated", pair.Value.AllowCreated), F("Component", pair.Value.Component), F("Locations", pair.Value.Locations.Select(l => l.Ordinal).OrderBy(l => l).ToArray()), F("Designations", pair.Value.Select(m => Row(F("Location", m.Identity.Location.Ordinal), F("Leaf", m.Leaf), F("Sender", m.Send.Context.Ordinal), F("Sequence", m.Send.Sequence))).ToArray())), false);
    }
}
