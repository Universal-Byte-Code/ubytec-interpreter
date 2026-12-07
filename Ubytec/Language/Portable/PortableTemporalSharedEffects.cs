using static Ubytec.Language.Portable.PortableSnapshotResources;
using Ubytec.Language.Syntax.TypeSystem;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Independent permissions over an admitted shared location.</summary>
[Flags]
public enum PortableSharedRights
{
    /// <summary>Observe the current cell value.</summary>
    Read = 1,
    /// <summary>Replace the cell value.</summary>
    Write = 2,
    /// <summary>Perform atomic read-modify-write operations.</summary>
    Atomic = 4,
    /// <summary>Retire an eligible public location.</summary>
    Retire = 8
}
/// <summary>Identity of an admitted shared location; not a grant.</summary>
/// <param name="Session">Owning runtime session.</param>
/// <param name="Ordinal">Non-reused location ordinal.</param>
[CLSCompliant(false)]
public readonly record struct PortableSharedLocationId(Guid Session, ulong Ordinal);
/// <summary>Operands for a proposed shared operation.</summary>
/// <param name="Location">Target location identity.</param>
/// <param name="Operand">Operation operand or replacement value.</param>
/// <param name="Expected">Comparison value for compare-exchange.</param>
[CLSCompliant(false)]
public readonly record struct PortableSharedRequest(PortableSharedLocationId Location, ulong Operand = 0, ulong Expected = 0);
/// <summary>Proposed scalar channel operation.</summary>
/// <param name="Peer">Other endpoint of the directed channel.</param>
/// <param name="Payload">Scalar payload for a send.</param>
[CLSCompliant(false)]
public readonly record struct PortableMessageRequest(PortableRuntimeContextId Peer, ulong Payload = 0);
/// <summary>Committed scalar shared-resource effect.</summary>
/// <param name="Location">Replay-local location ordinal.</param>
/// <param name="Before">Cell value before the operation.</param>
/// <param name="After">Cell value after the operation.</param>
/// <param name="BeforeVersion">Version before admission.</param>
/// <param name="AfterVersion">Version after admission.</param>
/// <param name="Operand">Requested operand.</param>
/// <param name="Expected">Requested comparison value.</param>
/// <param name="Written">Whether the operation committed a write.</param>
/// <param name="Primitive">Admitted scalar representation.</param>
[CLSCompliant(false)]
public sealed record PortableSharedEffectData(ulong Location, ulong Before, ulong After,
    ulong BeforeVersion, ulong AfterVersion, ulong Operand, ulong Expected, bool Written, PrimitiveType Primitive = PrimitiveType.UInt64);
/// <summary>Committed scalar message metadata.</summary>
/// <param name="Source">Source context ordinal.</param>
/// <param name="Destination">Destination context ordinal.</param>
/// <param name="Payload">Transported scalar value.</param>
/// <param name="PayloadType">Declared scalar type when present.</param>
[CLSCompliant(false)]
public sealed record PortableMessageEffectData(ulong Source, ulong Destination, ulong Payload,
    PrimitiveType? PayloadType = null);
// Public-only designation transport metadata. Location is a replay-local
// identity ordinal in the admitted batch medium, not a scalar payload.
/// <summary>Public designation transport metadata; neither a scalar value nor a transferred grant.</summary>
/// <param name="Source">Source context ordinal.</param>
/// <param name="Destination">Destination context ordinal.</param>
/// <param name="SourceBinder">Source domain binder.</param>
/// <param name="DestinationBinder">Destination domain binder.</param>
/// <param name="Location">Replay-local location ordinal when present.</param>
/// <param name="Primitive">Referent primitive type.</param>
[CLSCompliant(false)]
public sealed record PortableDesignationMessageEffectData(ulong Source, ulong Destination,
    Guid SourceBinder, Guid DestinationBinder, ulong? Location, PrimitiveType Primitive = PrimitiveType.UInt64);

public sealed partial class PortableTemporalCoordinator
{
    private sealed class Cell(PortableResourceCipher.Value initial, PortableEventVisibility visibility, PrimitiveType primitive = PrimitiveType.UInt64)
    {
        internal readonly PortableResourceCipher.Value Initial = initial;
        internal PortableResourceCipher.Value Value = initial;
        internal PortableEventVisibility Visibility { get; } = visibility;
        internal PrimitiveType Primitive { get; } = primitive;
        internal ulong Version;
        internal PortableRuntimeEventId? Writer;
        internal readonly SortedDictionary<ulong, PortableSharedRights> Grants = new();
    }
    private sealed record Message(PortableResourceCipher.Value Payload, PortableRuntimeEventId Send);
    private sealed class Channel(PortableEventVisibility visibility, PrimitiveType? payloadType = null) : Queue<Message>
    {
        internal PortableEventVisibility Visibility { get; } = visibility;
        internal PrimitiveType? PayloadType { get; } = payloadType;
    }
    private readonly PortableResourceCipher _resourceCipher = new();
    private readonly SortedDictionary<ulong, Cell> _cells = new();
    // Tombstones retain identity and causal history, not cell contents.
    // The total allocation budget includes retired individuals.
    private readonly SortedDictionary<ulong, PortableRuntimeEventId> _retiredCells = new();
    private ulong _nextSharedLocation;
    private sealed record CreationAuthority(Guid Medium, PortableSharedRights Rights, int Remaining);
    private readonly Dictionary<(ulong Context, Guid Binder, PrimitiveType Primitive), CreationAuthority> _creationAuthorities = new();
    private sealed record DynamicResolutionAuthority(Guid Medium, PortableSharedRights Rights);
    private readonly Dictionary<(ulong Context, Guid Binder, PrimitiveType Primitive), DynamicResolutionAuthority> _dynamicResolution = new();
    private readonly Dictionary<ulong, Guid> _createdMedia = new();
    private readonly HashSet<(ulong Context, Guid Binder, ulong Location)> _dynamicResolved = new();
    private readonly SortedDictionary<(ulong Source, ulong Destination), Channel> _channels = new();
    private sealed record DesignationMessage(PortableMediumDesignation Designation, PortableRuntimeEventId Send);
    private sealed class DesignationChannel(Guid medium, EntityDomain.CommonMedium source,
        EntityDomain.CommonMedium destination, HashSet<PortableSharedLocationId> locations, bool allowCreated, PrimitiveType primitive) : Queue<DesignationMessage>
    {
        internal Guid Medium { get; } = medium;
        internal EntityDomain.CommonMedium Source { get; } = source;
        internal EntityDomain.CommonMedium Destination { get; } = destination;
        internal HashSet<PortableSharedLocationId> Locations { get; } = locations;
        internal bool AllowCreated { get; } = allowCreated;
        internal PrimitiveType Primitive { get; } = primitive;
    }
    private readonly SortedDictionary<(ulong Source, ulong Destination), DesignationChannel> _designationChannels = new();
    private readonly Dictionary<ulong, PortableMessageRequest> _blocked = new();
    private sealed record TypedWait(PortableRuntimeContextId Peer, PortableTypedInstructionSite? Site,
        PortableRuntimeEventId Event);
    private readonly Dictionary<ulong, TypedWait> _typedWaits = new();
    private readonly HashSet<ulong> _typedDeadlocked = new();
    private readonly int _maxLocations, _maxChannels, _maxMessages;
    private int _messageCount;

    /// <summary>Number of blocked scalar receive requests.</summary>
    public int BlockedReceiveCount => _blocked.Count;
    /// <summary>Number of pending messages counted against the shared queue budget.</summary>
    public int QueuedMessageCount => _messageCount;

    // Host admission only, before the first round. Names alone are not grants.
    /// <summary>Create an unsigned scalar location during initial host admission.</summary>
    [CLSCompliant(false)]
    public PortableSharedLocationId CreateSharedLocation(ulong initial, PortableEventVisibility visibility = PortableEventVisibility.Public) =>
        CreateSharedLocationCore(initial, visibility, PrimitiveType.UInt64);

    internal PortableSharedLocationId CreateTypedSharedLocation(ulong initial, PrimitiveType primitive) =>
        CreateSharedLocationCore(initial, PortableEventVisibility.Public, primitive);

    private PortableSharedLocationId CreateSharedLocationCore(ulong initial, PortableEventVisibility visibility, PrimitiveType primitive)
    {
        RequireInitial();
        if (!PortableCallableTable.IsScalarSignatureType(primitive, 0, 1, false) || RuntimeCellOperand.Canonical(primitive, initial) != initial)
            throw new InvalidDataException("Noncanonical shared initial content.");
        if (_nextSharedLocation >= (ulong)_maxLocations) throw new InvalidOperationException("Shared lifetime allocation limit.");
        ulong ordinal = checked(++_nextSharedLocation);
        var value = _resourceCipher.Seal(initial, visibility, 1, ordinal, 0, 0);
        _cells.Add(ordinal, new(value, visibility, primitive));
        return new(Session, ordinal);
    }

    /// <summary>Grant the specified rights to a live context during initial host admission.</summary>
    [CLSCompliant(false)]
    public void GrantShared(PortableRuntimeContextId context, PortableSharedLocationId location, PortableSharedRights rights)
    {
        RequireInitial();
        if (context.Session != Session || !_live.Contains(context.Ordinal) ||
            location.Session != Session || !_cells.TryGetValue(location.Ordinal, out var cell) ||
            rights == 0 || (rights & ~(PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic | PortableSharedRights.Retire)) != 0 ||
            (rights & PortableSharedRights.Retire) != 0 && cell.Visibility != PortableEventVisibility.Public)
            throw new InvalidDataException("Invalid shared grant.");
        cell.Grants.Add(context.Ordinal, rights);
    }

    // A directional channel grants its source send and its destination receive, and nothing else.
    /// <summary>Admit a directional scalar channel; source may send and destination may receive.</summary>
    [CLSCompliant(false)]
    public void GrantChannel(PortableRuntimeContextId source, PortableRuntimeContextId destination,
        PortableEventVisibility visibility = PortableEventVisibility.Public) =>
        GrantScalarChannel(source, destination, visibility, null);

    internal void GrantTypedScalarChannel(PortableRuntimeContextId source, PortableRuntimeContextId destination,
        PrimitiveType payloadType)
    {
        if (!PortableCallableTable.IsScalarSignatureType(payloadType, 0, 1, false))
            throw new InvalidDataException("Invalid scalar channel payload type.");
        GrantScalarChannel(source, destination, PortableEventVisibility.Public, payloadType);
    }

    private void GrantScalarChannel(PortableRuntimeContextId source, PortableRuntimeContextId destination,
        PortableEventVisibility visibility, PrimitiveType? payloadType)
    {
        RequireInitial();
        if (source.Session != Session || destination.Session != Session ||
            !_live.Contains(source.Ordinal) || !_live.Contains(destination.Ordinal))
            throw new InvalidDataException("Invalid channel endpoints.");
        if (_channels.Count + _designationChannels.Count + _aggregateChannels.Count + _aggregateValueChannels.Count >= _maxChannels ||
            _designationChannels.ContainsKey((source.Ordinal, destination.Ordinal)) || _aggregateChannels.ContainsKey((source.Ordinal, destination.Ordinal)) || _aggregateValueChannels.ContainsKey((source.Ordinal, destination.Ordinal)))
            throw new InvalidOperationException("Channel limit or conflicting channel contract.");
        PortableResourceCipher.ValidateVisibility(visibility);
        _channels.Add((source.Ordinal, destination.Ordinal), new(visibility, payloadType));
    }

    internal void GrantDesignationChannel(PortableRuntimeContextId source, PortableRuntimeContextId destination,
        Guid medium, Guid sourceBinder, Guid destinationBinder, IEnumerable<PortableSharedLocationId> locations, bool allowCreated = false, PrimitiveType primitive = PrimitiveType.UInt64)
    {
        RequireInitial();
        var key = (source.Ordinal, destination.Ordinal);
        if (source.Session != Session || destination.Session != Session ||
            !_live.Contains(source.Ordinal) || !_live.Contains(destination.Ordinal) ||
            medium == Guid.Empty || sourceBinder == Guid.Empty || destinationBinder == Guid.Empty ||
            _channels.ContainsKey(key) || _designationChannels.ContainsKey(key) || _aggregateChannels.ContainsKey(key) || _aggregateValueChannels.ContainsKey(key) ||
            _channels.Count + _designationChannels.Count + _aggregateChannels.Count + _aggregateValueChannels.Count >= _maxChannels)
            throw new InvalidDataException("Invalid designation channel contract.");
        var allowed = locations.ToHashSet();
        if (allowed.Any(id => id.Session != Session || !_cells.TryGetValue(id.Ordinal, out var cell) ||
                cell.Visibility != PortableEventVisibility.Public || cell.Primitive != primitive) ||
            !PortableCallableTable.IsScalarSignatureType(primitive, 0, 1, false))
            throw new InvalidDataException("Designation channel requires admitted public individuals.");
        var from = new EntityDomain.CommonMedium(sourceBinder);
        var to = new EntityDomain.CommonMedium(destinationBinder);
        EntityDomainTransfer.RequireCompatible(new EntityType.Designation(EntityType.Of(primitive), to),
            new EntityType.Designation(EntityType.Of(primitive), from),
            new([(from, medium)]), new([(to, medium)]));
        if (!MediumBindingCompatible(source.Ordinal, sourceBinder, medium) ||
            !MediumBindingCompatible(destination.Ordinal, destinationBinder, medium))
            throw new InvalidDataException("Designation channel medium does not match endpoint binding.");
        if (allowCreated && (!_dynamicResolution.TryGetValue((destination.Ordinal, destinationBinder, primitive), out var resolution) ||
            resolution.Medium != medium))
            throw new InvalidDataException("Dynamic channel requires explicit destination resolution authority.");
        BindTypedMedium(source, sourceBinder, medium);
        BindTypedMedium(destination, destinationBinder, medium);
        _designationChannels.Add(key, new(medium, from, to, allowed, allowCreated, primitive));
    }

    private void RequireInitial()
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Initial resource admission closed.");
    }

    private void CommitShared(ulong context, PortableTurnKind kind, PortableSharedRequest request,
        PortableTypedEventData? typed = null)
    {
        if (request.Location.Session != Session || !_cells.TryGetValue(request.Location.Ordinal, out var cell))
            throw new UnauthorizedAccessException("Unknown shared location.");
        var required = kind switch
        {
            PortableTurnKind.SharedRead => PortableSharedRights.Read,
            PortableTurnKind.SharedWrite => PortableSharedRights.Write,
            _ => PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic
        };
        if (!cell.Grants.TryGetValue(context, out var granted) || (granted & required) != required)
            throw new UnauthorizedAccessException("Shared operation not granted.");
        if ((kind == PortableTurnKind.SharedRead && request.Operand != 0) ||
            (kind != PortableTurnKind.SharedCompareExchange && request.Expected != 0))
            throw new InvalidDataException("Noncanonical shared request.");

        RequireResourceFlow(context, cell.Visibility);
        ulong before = _resourceCipher.Open(cell.Value, cell.Visibility, 1, request.Location.Ordinal, 0, cell.Version), after = before;
        bool written = false;
        PortableTemporalEffectKind effect;
        switch (kind)
        {
            case PortableTurnKind.SharedRead: effect = PortableTemporalEffectKind.SharedRead; break;
            case PortableTurnKind.SharedWrite:
                effect = PortableTemporalEffectKind.SharedWrite;
                after = RuntimeCellOperand.Canonical(cell.Primitive, request.Operand); written = true; break;
            case PortableTurnKind.SharedAdd:
                if (cell.Primitive != PrimitiveType.UInt64) throw new InvalidDataException("Legacy atomic add requires UInt64.");
                effect = PortableTemporalEffectKind.SharedAdd;
                after = unchecked(before + request.Operand); written = true; break;
            case PortableTurnKind.SharedCompareExchange:
                if (cell.Primitive != PrimitiveType.UInt64) throw new InvalidDataException("Legacy atomic CAS requires UInt64.");
                effect = PortableTemporalEffectKind.SharedCompareExchange;
                written = before == request.Expected;
                if (written) after = request.Operand;
                break;
            default: throw new InvalidDataException("Unsupported shared effect.");
        }
        ulong version = written ? checked(cell.Version + 1) : cell.Version;
        var detail = new PortableSharedEffectData(request.Location.Ordinal, before, after,
            cell.Version, version, request.Operand, request.Expected, written, cell.Primitive);
        var deps = cell.Writer is { } writer ? new[] { writer } : Array.Empty<PortableRuntimeEventId>();
        Publication.RequireCapacity();
        var nextValue = written ? _resourceCipher.Seal(after, cell.Visibility, 1, request.Location.Ordinal, 0, version) : cell.Value;
        var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(Id(context)),
            effect, Round, after, Array.AsReadOnly(deps), Shared: detail, Typed: typed), cell.Visibility);
        RaiseContextVisibility(context, cell.Visibility);
        if (written)
        {
            cell.Value = nextValue;
            cell.Version = version;
            cell.Writer = evt.Id;
        }
    }

    // A slot is resolved by the admitted adapter, not converted from guest
    // integer data. The actual location and rights belong to this medium.
    internal PortableSharedEffectData CommitTypedShared(PortableTurnKey key,
        PortableActivationId activation, int pc, PortableTypedOperation operation,
        PortableSharedLocationId location, ulong operand, ulong expected,
        PortableTypedOperation? occurrenceOperation = null, PrimitiveType primitive = PrimitiveType.UInt64)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context || location.Session != Session ||
            !_cells.TryGetValue(location.Ordinal, out var cell) || cell.Primitive != primitive ||
            cell.Visibility != PortableEventVisibility.Public ||
            ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new InvalidDataException("Typed public common-medium location not admitted.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        var occurrence = occurrenceOperation ?? operation;
        if (occurrence != operation &&
            !(operation == PortableTypedOperation.SharedRead && occurrence == PortableTypedOperation.Evaluate ||
              operation == PortableTypedOperation.SharedWrite &&
                occurrence is (PortableTypedOperation.Store or PortableTypedOperation.StoreResult)) ||
            site.Opcode != Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(occurrence).Encode()))
            throw new InvalidDataException("Invalid typed common-medium occurrence.");
        var kind = operation switch
        {
            PortableTypedOperation.SharedRead => PortableTurnKind.SharedRead,
            PortableTypedOperation.SharedWrite => PortableTurnKind.SharedWrite,
            PortableTypedOperation.SharedAdd => PortableTurnKind.SharedAdd,
            PortableTypedOperation.SharedCompareExchange => PortableTurnKind.SharedCompareExchange,
            _ => throw new InvalidDataException("Invalid typed shared operation.")
        };
        try
        {
            CommitShared(key.Context.Ordinal, kind, new(location, operand, expected),
                new(site.Activation, site));
        }
        catch (UnauthorizedAccessException error)
        {
            throw new InvalidDataException("Typed common-medium authority not granted.", error);
        }
        return Publication.Events[^1].Effect!.Shared!;
    }

    internal void GrantTypedCreation(PortableRuntimeContextId context, Guid medium, PortableTypedCreationGrant grant)
    {
        RequireInitial();
        const PortableSharedRights all = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic | PortableSharedRights.Retire;
        if (context.Session != Session || !_live.Contains(context.Ordinal) || medium == Guid.Empty ||
            grant.Binder == Guid.Empty || grant.Limit is < 1 or > 1024 || (grant.Rights & ~all) != 0 ||
            !PortableCallableTable.IsScalarSignatureType(grant.Primitive, 0, 1, false) ||
            !MediumBindingCompatible(context.Ordinal, grant.Binder, medium) ||
            _creationAuthorities.ContainsKey((context.Ordinal, grant.Binder, grant.Primitive)))
            throw new InvalidDataException("Invalid medium creation authority.");
        BindTypedMedium(context, grant.Binder, medium);
        _creationAuthorities.Add((context.Ordinal, grant.Binder, grant.Primitive), new(medium, grant.Rights, grant.Limit));
    }

    internal void GrantTypedDynamicResolution(PortableRuntimeContextId context, Guid medium, PortableTypedDynamicResolutionGrant grant)
    {
        RequireInitial();
        const PortableSharedRights all = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic | PortableSharedRights.Retire;
        if (context.Session != Session || !_live.Contains(context.Ordinal) || medium == Guid.Empty ||
            grant.Binder == Guid.Empty || (grant.Rights & ~all) != 0 ||
            !PortableCallableTable.IsScalarSignatureType(grant.Primitive, 0, 1, false) ||
            !MediumBindingCompatible(context.Ordinal, grant.Binder, medium) ||
            _dynamicResolution.ContainsKey((context.Ordinal, grant.Binder, grant.Primitive)))
            throw new InvalidDataException("Invalid dynamic resolution authority.");
        BindTypedMedium(context, grant.Binder, medium);
        _dynamicResolution.Add((context.Ordinal, grant.Binder, grant.Primitive), new(medium, grant.Rights));
    }

    internal PortableMediumDesignation CommitTypedCreation(PortableTurnKey key, PortableActivationId activation,
        int pc, EntityDomain.CommonMedium domain, ulong initial, PrimitiveType primitive = PrimitiveType.UInt64)
    {
        RequirePublicInterpreterTurn(key);
        var authorityKey = (key.Context.Ordinal, domain.Binder, primitive);
        if (activation.Context != key.Context || ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public ||
            !PortableCallableTable.IsScalarSignatureType(primitive, 0, 1, false) ||
            RuntimeCellOperand.Canonical(primitive, initial) != initial ||
            !_creationAuthorities.TryGetValue(authorityKey, out var authority) || authority.Remaining <= 0 ||
            _nextSharedLocation >= (ulong)_maxLocations)
            throw new InvalidDataException("Explicit creation authority and remaining lifetime capacity required.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        if (site.Opcode != Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.CreateDesignation).Encode()))
            throw new InvalidDataException("Invalid creation instruction occurrence.");
        Publication.RequireCapacity();
        ulong ordinal = checked(_nextSharedLocation + 1);
        var location = new PortableSharedLocationId(Session, ordinal);
        var value = _resourceCipher.Seal(initial, PortableEventVisibility.Public, 1, ordinal, 0, 0);
        var cell = new Cell(value, PortableEventVisibility.Public, primitive);
        if (authority.Rights != 0) cell.Grants.Add(key.Context.Ordinal, authority.Rights);
        var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.SharedCreate, Round, ordinal, [], Auxiliary: initial,
            Typed: new(site.Activation, site), ReferentType: primitive));
        cell.Writer = evt.Id;
        _cells.Add(ordinal, cell);
        _createdMedia.Add(ordinal, authority.Medium);
        _dynamicResolved.Add((key.Context.Ordinal, domain.Binder, ordinal));
        _nextSharedLocation = ordinal;
        _creationAuthorities[authorityKey] = authority with { Remaining = authority.Remaining - 1 };
        return new(authority.Medium, location, domain, primitive);
    }

    internal void CommitTypedRetirement(PortableTurnKey key, PortableActivationId activation, int pc,
        PortableSharedLocationId location, PrimitiveType primitive = PrimitiveType.UInt64)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context || location.Session != Session ||
            !_cells.TryGetValue(location.Ordinal, out var cell) || cell.Primitive != primitive ||
            cell.Visibility != PortableEventVisibility.Public ||
            ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public ||
            !cell.Grants.TryGetValue(key.Context.Ordinal, out var rights) ||
            (rights & PortableSharedRights.Retire) == 0)
            throw new InvalidDataException("Live public individual and explicit retirement authority required.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        if (site.Opcode != Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.RetireDesignation).Encode()))
            throw new InvalidDataException("Invalid retirement instruction occurrence.");
        var deps = cell.Writer is { } writer ? new[] { writer } : Array.Empty<PortableRuntimeEventId>();
        Publication.RequireCapacity();
        var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.SharedRetire, Round, location.Ordinal, Array.AsReadOnly(deps),
            Typed: new(site.Activation, site)));
        _retiredCells.Add(location.Ordinal, evt.Id);
        _cells.Remove(location.Ordinal);
    }

    private void CommitMessage(ulong context, PortableTurnKind kind, PortableMessageRequest request,
        PortableTypedEventData? typed = null, PortableRuntimeEventId? wait = null)
    {
        if (request.Peer.Session != Session) throw new UnauthorizedAccessException("Foreign message endpoint.");
        bool sending = kind == PortableTurnKind.Send;
        var key = sending ? (context, request.Peer.Ordinal) : (request.Peer.Ordinal, context);
        if (!_channels.TryGetValue(key, out var queue))
            throw new UnauthorizedAccessException("Message channel not granted.");
        if (queue.PayloadType.HasValue != (typed is not null))
            throw new InvalidDataException("Scalar channel execution profile mismatch.");
        RequireResourceFlow(context, queue.Visibility);
        if (sending)
        {
            if (!_live.Contains(request.Peer.Ordinal)) throw new InvalidOperationException("Destination terminated.");
            if (_messageCount >= _maxMessages) throw new InvalidOperationException("Message limit.");
            Publication.RequireCapacity();
            var eventId = Identity.AllocateEffect(Id(context));
            var payload = _resourceCipher.Seal(request.Payload, queue.Visibility, 2, key.Item1, key.Item2, eventId.Sequence);
            var evt = Publication.Publish(new PortableTemporalEffect(eventId,
                PortableTemporalEffectKind.MessageSend, Round, request.Payload, Array.Empty<PortableRuntimeEventId>(),
                Message: new(key.Item1, key.Item2, request.Payload, queue.PayloadType), Typed: typed), queue.Visibility);
            queue.Enqueue(new(payload, evt.Id));
            _messageCount++;
            RaiseContextVisibility(context, queue.Visibility);
        }
        else
        {
            if (request.Payload != 0) throw new InvalidDataException("Receive has no payload.");
            if (!queue.TryPeek(out var message))
            {
                _blocked[context] = request;
                // Availability itself is an observation, even without a
                // payload or a committed receive event.
                RaiseContextVisibility(context, queue.Visibility);
                return; // no event, no identity allocation, no partial effect
            }
            Publication.RequireCapacity();
            ulong payload = _resourceCipher.Open(message.Payload, queue.Visibility, 2, key.Item1, key.Item2, message.Send.Sequence);
            Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(Id(context)),
                PortableTemporalEffectKind.MessageReceive, Round, payload, Array.AsReadOnly(wait is { } registered ? new[] { message.Send, registered } : new[] { message.Send }),
                Message: new(key.Item1, key.Item2, payload, queue.PayloadType), Typed: typed), queue.Visibility);
            queue.Dequeue();
            _messageCount--;
            _blocked.Remove(context);
            RaiseContextVisibility(context, queue.Visibility);
        }
    }

    // This transport admits ordinary values only. A designation is
    // ill-typed here because the channel establishes no common resolution
    // domain. Future common-medium channels require a different contract.
    internal (ulong Payload, bool Received, bool Waiting) CommitTypedPipe(PortableTurnKey key,
        PortableActivationId activation, int pc, PortableRuntimeContextId peer, bool send, ulong payload,
        bool blocking = false, PrimitiveType payloadType = PrimitiveType.UInt64)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PipeCommit);
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context || peer.Session != Session)
            throw new InvalidDataException("Foreign typed pipe endpoint.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        var opcode = PortableTypedOpcodeCatalog.Identity(send ? PortableTypedOperation.Send :
            blocking ? PortableTypedOperation.Receive : PortableTypedOperation.TryReceive);
        if (site.Opcode != Convert.ToHexString(opcode.Encode()))
            throw new InvalidDataException("Invalid typed pipe occurrence.");
        var typed = new PortableTypedEventData(site.Activation, site);
        var channel = send ? (key.Context.Ordinal, peer.Ordinal) : (peer.Ordinal, key.Context.Ordinal);
        if (!_channels.TryGetValue(channel, out var queue) ||
            queue.Visibility != PortableEventVisibility.Public || queue.PayloadType != payloadType ||
            ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new InvalidDataException("Typed public pipe contract not granted.");
        if (send && RuntimeCellOperand.Canonical(payloadType, payload) != payload)
            throw new InvalidDataException("Noncanonical typed pipe value.");
        if (send && (!_live.Contains(peer.Ordinal) || _messageCount >= _maxMessages))
            throw new InvalidDataException("Typed pipe destination retired or queue limit reached.");
        _typedWaits.TryGetValue(key.Context.Ordinal, out var waiting);
        if (waiting is not null && (!blocking || send || waiting.Peer != peer || waiting.Site != site))
            throw new InvalidDataException("Typed receive continuation differs from admitted wait.");
        if (!send && queue.Count == 0)
        {
            if (blocking && (!_live.Contains(peer.Ordinal) || _typedDeadlocked.Contains(key.Context.Ordinal)))
                throw new InvalidDataException("Typed pipe cannot receive: peer retired or closed batch deadlocked.");
            if (blocking && waiting is not null)
                throw new InvalidOperationException("Blocked typed context was scheduled without a message.");
            var observed = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                blocking ? PortableTemporalEffectKind.MessageReceiveWait : PortableTemporalEffectKind.MessageReceiveEmpty,
                Round, 0, [], Message: new(channel.Item1, channel.Item2, 0, queue.PayloadType), Typed: typed));
            if (blocking)
                _typedWaits.Add(key.Context.Ordinal, new(peer, site, observed.Id));
            return (0, false, blocking);
        }
        CommitMessage(key.Context.Ordinal, send ? PortableTurnKind.Send : PortableTurnKind.Receive,
            new(peer, send ? payload : 0), typed, waiting?.Event);
        ClearTypedWait(key.Context.Ordinal);
        return (send ? 0 : Publication.Events[^1].Effect!.Message!.Payload, !send, false);
    }

    // The queue contains the opaque individual identity, never an encoded
    // scalar. Delivery translates only the nominal endpoint binder.
    internal (PortableMediumDesignation? Designation, bool Waiting) CommitTypedDesignationPipe(
        PortableTurnKey key, PortableActivationId activation, int pc, PortableRuntimeContextId peer,
        bool send, EntityDomain.CommonMedium binder, PortableMediumDesignation? payload, PrimitiveType primitive = PrimitiveType.UInt64)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context || peer.Session != Session ||
            ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new InvalidDataException("Foreign or confidential designation pipe endpoint.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        var opcode = PortableTypedOpcodeCatalog.Identity(send ? PortableTypedOperation.SendDesignation :
            PortableTypedOperation.ReceiveDesignation);
        if (site.Opcode != Convert.ToHexString(opcode.Encode()))
            throw new InvalidDataException("Invalid designation pipe occurrence.");
        var channel = send ? (key.Context.Ordinal, peer.Ordinal) : (peer.Ordinal, key.Context.Ordinal);
        if (!_designationChannels.TryGetValue(channel, out var queue) ||
            binder != (send ? queue.Source : queue.Destination) || queue.Primitive != primitive)
            throw new InvalidDataException("Designation pipe contract not admitted.");
        var typed = new PortableTypedEventData(site.Activation, site);
        PortableDesignationMessageEffectData Detail(ulong? location) =>
            new(channel.Item1, channel.Item2, queue.Source.Binder, queue.Destination.Binder, location, primitive);
        _typedWaits.TryGetValue(key.Context.Ordinal, out var waiting);
        if (waiting is not null && (send || waiting.Peer != peer || waiting.Site != site))
            throw new InvalidDataException("Designation receive continuation differs from wait.");
        bool DynamicAllowed(PortableMediumDesignation designation) => queue.AllowCreated &&
            designation.Location.Session == Session && designation.Primitive == primitive &&
            _createdMedia.TryGetValue(designation.Location.Ordinal, out var medium) && medium == queue.Medium &&
            _dynamicResolved.Contains((channel.Item1, queue.Source.Binder, designation.Location.Ordinal)) &&
            _dynamicResolution.TryGetValue((channel.Item2, queue.Destination.Binder, primitive), out var resolution) &&
            resolution.Medium == medium;
        if (send)
        {
            if (payload is null || payload.Medium != queue.Medium || payload.Domain != queue.Source ||
                payload.Location.Session != Session || payload.Primitive != primitive ||
                (!queue.Locations.Contains(payload.Location) && !DynamicAllowed(payload)) || !_cells.TryGetValue(payload.Location.Ordinal, out var payloadCell) || payloadCell.Primitive != primitive ||
                !_live.Contains(peer.Ordinal) || _messageCount >= _maxMessages)
                throw new InvalidDataException("Designation is not resoluble at both endpoints or queue unavailable.");
            var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageSend, Round, 0, [], Typed: typed,
                DesignationMessage: Detail(payload.Location.Ordinal)));
            queue.Enqueue(new(payload, evt.Id));
            _messageCount++;
            return (null, false);
        }
        if (payload is not null) throw new InvalidDataException("Receive cannot supply a designation.");
        if (!queue.TryPeek(out var message))
        {
            if (!_live.Contains(peer.Ordinal) || _typedDeadlocked.Contains(key.Context.Ordinal))
                throw new InvalidDataException("Designation source retired or closed batch deadlocked.");
            if (waiting is not null)
                throw new InvalidOperationException("Blocked designation context scheduled without a message.");
            var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageReceiveWait, Round, 0, [], Typed: typed,
                DesignationMessage: Detail(null)));
            _typedWaits.Add(key.Context.Ordinal, new(peer, site, evt.Id));
            return (null, true);
        }
        if (_retiredCells.TryGetValue(message.Designation.Location.Ordinal, out var retirement))
        {
            var dependencies = new List<PortableRuntimeEventId> { message.Send, retirement };
            if (waiting is { } invalidWait) dependencies.Add(invalidWait.Event);
            Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageReceiveInvalidated, Round, 0,
                dependencies.AsReadOnly(), Typed: typed, DesignationMessage: Detail(message.Designation.Location.Ordinal)));
            queue.Dequeue();
            _messageCount--;
            ClearTypedWait(key.Context.Ordinal);
            throw new InvalidDataException("Queued designation names a retired individual.");
        }
        bool dynamic = DynamicAllowed(message.Designation);
        if ((!queue.Locations.Contains(message.Designation.Location) && !dynamic) ||
            !_cells.TryGetValue(message.Designation.Location.Ordinal, out var liveCell) || liveCell.Primitive != primitive)
            throw new InvalidDataException("Queued designation is no longer resoluble.");
        var result = message.Designation with { Domain = queue.Destination };
        Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.MessageReceive, Round, 0,
            Array.AsReadOnly(waiting is { } w ? new[] { message.Send, w.Event } : new[] { message.Send }),
            Typed: typed, DesignationMessage: Detail(result.Location.Ordinal)));
        if (dynamic)
        {
            // Rights are preadmitted by the host for the destination context,
            // never copied from the sender or inferred from the designation.
            var rights = _dynamicResolution[(key.Context.Ordinal, queue.Destination.Binder, primitive)].Rights;
            if (rights != 0)
                liveCell.Grants[key.Context.Ordinal] = liveCell.Grants.GetValueOrDefault(key.Context.Ordinal) | rights;
            _dynamicResolved.Add((key.Context.Ordinal, queue.Destination.Binder, result.Location.Ordinal));
        }
        queue.Dequeue();
        _messageCount--;
        ClearTypedWait(key.Context.Ordinal);
        return (result, false);
    }

    private void ClearTypedWait(ulong context)
    {
        _typedWaits.Remove(context);
        _typedDeadlocked.Remove(context);
    }

    private bool TypedCanProgress(ulong context) =>
        !_typedWaits.TryGetValue(context, out var waiting) ||
        _typedDeadlocked.Contains(context) || !_live.Contains(waiting.Peer.Ordinal) ||
        (_channels.TryGetValue((waiting.Peer.Ordinal, context), out var scalar) && scalar.Count != 0) ||
        (_designationChannels.TryGetValue((waiting.Peer.Ordinal, context), out var designations) && designations.Count != 0) ||
        (_aggregateChannels.TryGetValue((waiting.Peer.Ordinal, context), out var aggregates) && aggregates.Count != 0) ||
        (_aggregateValueChannels.TryGetValue((waiting.Peer.Ordinal, context), out var values) && values.Count != 0);

    // Only the closed managed batch adapter invokes this at quiescence.
    // No external producer exists in this profile. Wake blocked contexts
    // for deterministic fault/unwind, not for synthetic message delivery.
    internal bool ResolveTypedQuiescence()
    {
        RequireBoundary();
        if (_live.Count == 0 || _live.Any(CanProgress) ||
            _live.Any(c => !_typedWaits.ContainsKey(c))) return false;
        foreach (ulong context in _live) _typedDeadlocked.Add(context);
        return true;
    }

    private bool CanProgress(ulong context) =>
        !_timers.ContainsKey(context) && TypedCanProgress(context) &&
        (!_blocked.TryGetValue(context, out var request) ||
            _channels[(request.Peer.Ordinal, context)].Count != 0);

    private IReadOnlyList<string> CaptureResources()
    {
        var rows = new PortableSnapshotResources();
        try
        {
            rows.Add(Row(F("MaxEvents", _maxEvents), F("MaxContexts", _maxContexts), F("MaxLocations", _maxLocations), F("MaxChannels", _maxChannels), F("MaxMessages", _maxMessages)), false);
            foreach (var pair in _cells)
            {
                var c = pair.Value;
                ulong initial = _resourceCipher.Open(c.Initial, c.Visibility, 1, pair.Key, 0, 0);
                ulong value = _resourceCipher.Open(c.Value, c.Visibility, 1, pair.Key, 0, c.Version);
                var writer = c.Writer is { } w ? new[] { w.Context.Ordinal, w.Sequence } : null;
                var grants = c.Grants.Select(g => Row(F("Context", g.Key), F("Rights", (int)g.Value))).ToArray();
                bool secret = c.Visibility == PortableEventVisibility.Secret;
                rows.Add(secret
                    ? Row(F("Location", pair.Key), F("Initial", initial), F("Value", value), F("Version", c.Version), F("Writer", writer), F("Grants", grants), F("Visibility", c.Visibility))
                    : Row(F("Location", pair.Key), F("Initial", initial), F("Value", value), F("Version", c.Version), F("Writer", writer), F("Grants", grants), F("Primitive", c.Primitive)), secret);
            }
            CaptureAggregateResources(rows);
            CaptureAggregateValueChannels(rows);
            foreach (var pair in _creationAuthorities.OrderBy(p => p.Key.Context).ThenBy(p => p.Key.Binder).ThenBy(p => p.Key.Primitive))
                rows.Add(Row(F("Creator", pair.Key.Context), F("Binder", pair.Key.Binder), F("Primitive", pair.Key.Primitive), F("Rights", (int)pair.Value.Rights), F("Remaining", pair.Value.Remaining)), false);
            foreach (var pair in _dynamicResolution.OrderBy(p => p.Key.Context).ThenBy(p => p.Key.Binder).ThenBy(p => p.Key.Primitive))
                rows.Add(Row(F("DynamicReceiver", pair.Key.Context), F("Binder", pair.Key.Binder), F("Primitive", pair.Key.Primitive), F("Rights", (int)pair.Value.Rights)), false);
            foreach (var resolved in _dynamicResolved.OrderBy(p => p.Context).ThenBy(p => p.Binder).ThenBy(p => p.Location))
                rows.Add(Row(F("DynamicContext", resolved.Context), F("Binder", resolved.Binder), F("Location", resolved.Location)), false);
            foreach (var pair in _retiredCells)
                rows.Add(Row(F("Location", pair.Key), F("Retired", true), F("Retirement", new[] { pair.Value.Context.Ordinal, pair.Value.Sequence })), false);
            foreach (var pair in _channels)
            {
                bool secret = pair.Value.Visibility == PortableEventVisibility.Secret;
                var messages = pair.Value.Select(m => Row(F("Payload", _resourceCipher.Open(m.Payload, pair.Value.Visibility, 2, pair.Key.Source, pair.Key.Destination, m.Send.Sequence)), F("Sender", m.Send.Context.Ordinal), F("Sequence", m.Send.Sequence)));
                rows.Add(secret
                    ? Row(F("Source", pair.Key.Source), F("Destination", pair.Key.Destination), F("Messages", messages), F("Visibility", pair.Value.Visibility))
                    : pair.Value.PayloadType is { } type
                        ? Row(F("Source", pair.Key.Source), F("Destination", pair.Key.Destination), F("PayloadType", type), F("Messages", messages))
                        : Row(F("Source", pair.Key.Source), F("Destination", pair.Key.Destination), F("Messages", messages)), secret);
            }
            foreach (var pair in _designationChannels)
                rows.Add(Row(F("Source", pair.Key.Source), F("Destination", pair.Key.Destination), F("SourceBinder", pair.Value.Source.Binder), F("DestinationBinder", pair.Value.Destination.Binder), F("AllowCreated", pair.Value.AllowCreated), F("Primitive", pair.Value.Primitive), F("Locations", pair.Value.Locations.Select(l => l.Ordinal).OrderBy(l => l).ToArray()), F("Designations", pair.Value.Select(m => Row(F("Location", m.Designation.Location.Ordinal), F("Sender", m.Send.Context.Ordinal), F("Sequence", m.Send.Sequence))).ToArray())), false);
            foreach (var pair in _blocked.OrderBy(p => p.Key))
            {
                bool secret = _channels[(pair.Value.Peer.Ordinal, pair.Key)].Visibility == PortableEventVisibility.Secret;
                rows.Add(Row(F("Blocked", pair.Key), F("Peer", pair.Value.Peer.Ordinal)), secret);
            }
            foreach (var pair in _typedWaits.OrderBy(p => p.Key))
                rows.Add(Row(F("TypedBlocked", pair.Key), F("Peer", pair.Value.Peer.Ordinal), F("Wait", pair.Value.Event.Sequence), F("Site", pair.Value.Site)), false);
            CaptureDeclassification(rows);
            rows.Seal();
            return rows;
        }
        catch { rows.Dispose(); throw; }
    }

    // Context closure makes inbound delivery impossible. Keep channel
    // contracts and all already committed event evidence, but release
    // undeliverable payloads and their shared queue budget. Outbound
    // messages to other contexts are intentionally left alone.
    private void RetireInboundMessages(ulong destination)
    {
        foreach (var pair in _channels)
        {
            if (pair.Key.Destination != destination) continue;
            _messageCount -= pair.Value.Count;
            pair.Value.Clear();
        }
        foreach (var pair in _designationChannels)
        {
            if (pair.Key.Destination != destination) continue;
            _messageCount -= pair.Value.Count;
            pair.Value.Clear();
        }
        foreach (var pair in _aggregateChannels)
        {
            if (pair.Key.Destination != destination) continue;
            _messageCount -= pair.Value.Count;
            pair.Value.Clear();
        }
        foreach (var pair in _aggregateValueChannels)
        {
            if (pair.Key.Destination != destination) continue;
            _messageCount -= pair.Value.Count;
            _aggregateValueQueuedBytes -= pair.Value.Count * pair.Value.Contract.ByteCount;
            pair.Value.Clear();
        }
    }

    private void RetireResources()
    {
        _resourceCipher.Dispose();
        _cells.Clear();
        RetireAggregateResources();
        _retiredCells.Clear();
        _creationAuthorities.Clear();
        _dynamicResolution.Clear();
        _createdMedia.Clear();
        _dynamicResolved.Clear();
        _channels.Clear();
        _designationChannels.Clear();
        _aggregateValueChannels.Clear();
        _aggregateValueQueuedBytes = 0;
        _blocked.Clear();
        _typedWaits.Clear();
        _typedDeadlocked.Clear();
        _messageCount = 0;
        _releaseSlots.Clear();
        _releases.Clear();
    }
}
