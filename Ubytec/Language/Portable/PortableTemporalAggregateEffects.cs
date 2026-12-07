using static Ubytec.Language.Portable.PortableSnapshotResources;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>One logical leaf effect on an aggregate individual. Leaf is
/// the contract's canonical cell ordinal, not an address or individual ID.</summary>
[CLSCompliant(false)]
public sealed record PortableAggregateEffectData(ulong Location, string Contract, int? Leaf,
    PrimitiveType? Primitive, ulong BeforeVersion, ulong AfterVersion, ulong? Before, ulong? After,
    string? InitialContent = null, string? ContentDigest = null);

internal enum PortableAggregateOperation { Read, Write, Retire }

/// <summary>Immutable proposal for the trusted managed aggregate adapter.
/// The projection path is data, never authority or an independent identity.</summary>
internal sealed class PortableAggregateRequest
{
    internal PortableAggregateOperation Operation { get; }
    internal PortableAggregateDesignation Target { get; }
    internal IReadOnlyList<PortableAggregateContract.Step> Path { get; }
    internal RuntimeCellValue? Value { get; }

    internal PortableAggregateRequest(PortableAggregateOperation operation, PortableAggregateDesignation target,
        IEnumerable<PortableAggregateContract.Step>? path = null, RuntimeCellValue? value = null)
    {
        Operation = operation;
        Target = target;
        var steps = (path ?? []).Take(PortableAggregateContract.MaxDepth + 1).ToArray();
        if (steps.Length > PortableAggregateContract.MaxDepth)
            throw new InvalidDataException("Aggregate projection extent limit.");
        Path = Array.AsReadOnly(steps);
        Value = value;
    }
}

/// <summary>Owned, canonical public creation proposal. The type contract
/// and initial value are not authority: the coordinator selects the grant.</summary>
internal sealed class PortableAggregateCreationRequest
{
    internal Guid Binder { get; }
    internal string Contract { get; }
    private readonly byte[] initial;
    internal ReadOnlySpan<byte> Initial => initial;

    internal PortableAggregateCreationRequest(Guid binder, PortableAggregateValue value)
    {
        Binder = binder;
        Contract = value.Fingerprint;
        initial = value.Bytes.ToArray();
    }

    internal PortableAggregateCreationRequest(Guid binder, PortableAggregateContract contract,
        IReadOnlyList<RuntimeCellValue> cells)
    {
        ArgumentNullException.ThrowIfNull(contract);
        Binder = binder;
        Contract = contract.Fingerprint;
        initial = contract.Encode(cells);
    }
}

public sealed partial class PortableTemporalCoordinator
{
    // Public fixed aggregates only. The lifetime byte budget, like the
    // identity budget, is not replenished by retirement.
    internal const int MaxAggregateLifetimeBytes = 4 * 1024 * 1024;
    private int _aggregateAllocatedBytes;
    private sealed class AggregateCell(Guid medium, ulong mediumOrdinal, PortableAggregateContract contract, byte[] initial)
    {
        internal Guid Medium { get; } = medium;
        internal ulong MediumOrdinal { get; } = mediumOrdinal;
        internal PortableAggregateContract Contract { get; } = contract;
        internal byte[] Initial { get; } = initial;
        internal byte[] Value = initial;
        internal ulong Version;
        internal PortableRuntimeEventId? Writer;
        internal readonly SortedDictionary<(ulong Context, Guid Binder), PortableSharedRights> Grants = new();
        internal readonly SortedDictionary<(ulong Context, Guid Binder, int Leaf), PortableSharedRights> LeafGrants = new();
        internal (ulong Context, Guid Binder)? Creator;
        internal readonly HashSet<(ulong Context, Guid Binder)> Resolved = [];
        internal readonly HashSet<(ulong Context, Guid Binder, int Leaf)> ComponentResolutions = [];
        internal bool Created;
    }
    private readonly SortedDictionary<ulong, AggregateCell> _aggregateCells = new();
    private readonly Dictionary<Guid, ulong> _mediumOrdinals = new();
    private readonly Dictionary<(ulong Context, Guid Binder), Guid> _mediumBindings = new();
    private sealed record AggregateCreationAuthority(Guid Medium, PortableAggregateContract Contract,
        PortableSharedRights Rights, int Remaining, IReadOnlyDictionary<int, PortableSharedRights> Leaves);
    private readonly Dictionary<(ulong Context, Guid Binder, string Contract), AggregateCreationAuthority> _aggregateCreators = new();

    // Shared scalar/aggregate nominal binder admission. The witness is
    // selected by the host, never derived from a nominal name or guest value.
    private bool MediumBindingCompatible(ulong context, Guid binder, Guid medium) =>
        medium != Guid.Empty && binder != Guid.Empty &&
        (!_mediumBindings.TryGetValue((context, binder), out var prior) || prior == medium);

    private ulong RegisterMedium(Guid medium)
    {
        if (!_mediumOrdinals.TryGetValue(medium, out ulong ordinal))
        {
            ordinal = checked((ulong)_mediumOrdinals.Count + 1);
            _mediumOrdinals.Add(medium, ordinal);
        }
        return ordinal;
    }

    internal void BindTypedMedium(PortableRuntimeContextId context, Guid binder, Guid medium)
    {
        RequireInitial();
        if (context.Session != Session || !_live.Contains(context.Ordinal) ||
            !MediumBindingCompatible(context.Ordinal, binder, medium))
            throw new InvalidDataException("A contextual binder cannot resolve to multiple media.");
        RegisterMedium(medium);
        _mediumBindings[(context.Ordinal, binder)] = medium;
    }

    internal PortableSharedLocationId AdmitAggregate(Guid medium, PortableAggregateContract contract,
        ReadOnlySpan<byte> initial)
    {
        RequireInitial();
        ArgumentNullException.ThrowIfNull(contract);
        if (medium == Guid.Empty || _nextSharedLocation >= (ulong)_maxLocations ||
            contract.ByteCount > MaxAggregateLifetimeBytes - _aggregateAllocatedBytes)
            throw new InvalidDataException("Aggregate identity or lifetime allocation limit.");
        // Validate the owned copy, not mutable caller memory.
        if (initial.Length != contract.ByteCount) throw new InvalidDataException("Aggregate content extent mismatch.");
        byte[] owned = initial.ToArray();
        contract.Validate(owned);
        ulong mediumOrdinal = RegisterMedium(medium);
        ulong ordinal = checked(++_nextSharedLocation);
        _aggregateCells.Add(ordinal, new(medium, mediumOrdinal, contract, owned));
        _aggregateAllocatedBytes += owned.Length;
        return new(Session, ordinal);
    }

    internal PortableAggregateDesignation GrantAggregate(PortableRuntimeContextId context,
        PortableSharedLocationId location, Guid binder, PortableSharedRights rights)
    {
        RequireInitial();
        const PortableSharedRights all = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Retire;
        if (context.Session != Session || !_live.Contains(context.Ordinal) || binder == Guid.Empty ||
            location.Session != Session || !_aggregateCells.TryGetValue(location.Ordinal, out var cell) ||
            (rights & ~all) != 0 || cell.Grants.ContainsKey((context.Ordinal, binder)) ||
            !MediumBindingCompatible(context.Ordinal, binder, cell.Medium))
            throw new InvalidDataException("Invalid aggregate resolution or access grant.");
        BindTypedMedium(context, binder, cell.Medium);
        cell.Grants.Add((context.Ordinal, binder), rights);
        return new(cell.Medium, location, new(binder), cell.Contract.Fingerprint);
    }

    internal void GrantAggregateLeaf(PortableRuntimeContextId context, PortableSharedLocationId location,
        Guid binder, int leaf, PortableSharedRights rights)
    {
        RequireInitial();
        const PortableSharedRights allowed = PortableSharedRights.Read | PortableSharedRights.Write;
        if (context.Session != Session || !_live.Contains(context.Ordinal) || location.Session != Session ||
            !_aggregateCells.TryGetValue(location.Ordinal, out var cell) || !cell.Grants.ContainsKey((context.Ordinal, binder)) ||
            (uint)leaf >= (uint)cell.Contract.CellCount || rights == 0 || (rights & ~allowed) != 0 ||
            !cell.LeafGrants.TryAdd((context.Ordinal, binder, leaf), rights))
            throw new InvalidDataException("Invalid aggregate leaf authority.");
    }

    private int _aggregatePolicyLeaves;
    private int _componentResolutionCount;
    private IReadOnlyDictionary<int, PortableSharedRights> AdmitAggregatePolicyLeaves(PortableAggregateContract contract,
        IReadOnlyList<PortableTypedAggregateLeafGrant>? leaves)
    {
        var result = new SortedDictionary<int, PortableSharedRights>();
        if ((leaves?.Count ?? 0) > Math.Min(contract.CellCount, 131072 - _aggregatePolicyLeaves))
            throw new InvalidDataException("Aggregate dynamic leaf policy extent.");
        foreach (var leaf in leaves ?? [])
            if ((uint)leaf.Leaf >= (uint)contract.CellCount || leaf.Rights == 0 ||
                (leaf.Rights & ~(PortableSharedRights.Read | PortableSharedRights.Write)) != 0 || !result.TryAdd(leaf.Leaf, leaf.Rights))
                throw new InvalidDataException("Invalid dynamic aggregate leaf policy.");
        _aggregatePolicyLeaves += result.Count;
        return new System.Collections.ObjectModel.ReadOnlyDictionary<int, PortableSharedRights>(result);
    }

    internal void GrantAggregateCreation(PortableRuntimeContextId context, Guid medium, Guid binder,
        PortableAggregateContract contract, PortableSharedRights rights, int limit, IReadOnlyList<PortableTypedAggregateLeafGrant>? leaves = null)
    {
        RequireInitial();
        ArgumentNullException.ThrowIfNull(contract);
        const PortableSharedRights all = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Retire;
        var key = (context.Ordinal, binder, contract.Fingerprint);
        if (context.Session != Session || !_live.Contains(context.Ordinal) ||
            !MediumBindingCompatible(context.Ordinal, binder, medium) || limit is < 1 or > 1024 ||
            (rights & ~all) != 0 || _aggregateCreators.Count >= 16384 || _aggregateCreators.ContainsKey(key))
            throw new InvalidDataException("Invalid aggregate creation authority.");
        var policy = AdmitAggregatePolicyLeaves(contract, leaves);
        BindTypedMedium(context, binder, medium);
        _aggregateCreators.Add(key, new(medium, contract, rights, limit, policy));
    }

    internal PortableAggregateDesignation CommitAggregateCreation(PortableTurnKey key,
        PortableAggregateCreationRequest request, PortableTypedEventData? typed = null)
    {
        RequirePublicInterpreterTurn(key);
        ArgumentNullException.ThrowIfNull(request);
        var authorityKey = (key.Context.Ordinal, request.Binder, request.Contract);
        if (ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public ||
            !_aggregateCreators.TryGetValue(authorityKey, out var authority) || authority.Remaining <= 0 ||
            !_mediumBindings.TryGetValue((key.Context.Ordinal, request.Binder), out var witness) || witness != authority.Medium ||
            _nextSharedLocation >= (ulong)_maxLocations ||
            authority.Contract.ByteCount > MaxAggregateLifetimeBytes - _aggregateAllocatedBytes)
            throw new InvalidDataException("Explicit aggregate creation authority and lifetime capacity required.");
        byte[] owned = request.Initial.ToArray();
        authority.Contract.Validate(owned);
        ulong ordinal = checked(_nextSharedLocation + 1);
        var cell = new AggregateCell(authority.Medium, _mediumOrdinals[authority.Medium], authority.Contract, owned);
        cell.Grants.Add((key.Context.Ordinal, request.Binder), authority.Rights);
        cell.Created = true;
        cell.Creator = (key.Context.Ordinal, request.Binder);
        var detail = new PortableAggregateEffectData(ordinal, authority.Contract.Fingerprint,
            null, null, 0, 0, null, null, Convert.ToHexString(owned));
        Publication.RequireCapacity();
        var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.AggregateCreate, Round, ordinal, [], Typed: typed, Aggregate: detail));
        cell.Writer = evt.Id;
        _aggregateCells.Add(ordinal, cell);
        _nextSharedLocation = ordinal;
        _aggregateAllocatedBytes += owned.Length;
        _aggregateCreators[authorityKey] = authority with { Remaining = authority.Remaining - 1 };
        return new(authority.Medium, new(Session, ordinal), new(request.Binder), authority.Contract.Fingerprint);
    }

    // Only the trusted serial adapter may commit a prepared aggregate
    // operation. No worker obtains mutable aggregate storage.
    internal RuntimeCellValue? CommitAggregate(PortableTurnKey key, PortableAggregateRequest request, PortableTypedEventData? typed = null)
    {
        RequirePublicInterpreterTurn(key);
        ArgumentNullException.ThrowIfNull(request);
        var target = request.Target;
        if (target is null || target.Location.Session != Session ||
            !_aggregateCells.TryGetValue(target.Location.Ordinal, out var cell) ||
            target.Medium != cell.Medium || !StringComparer.Ordinal.Equals(target.Contract, cell.Contract.Fingerprint) ||
            !_mediumBindings.TryGetValue((key.Context.Ordinal, target.Domain.Binder), out var resolved) || resolved != cell.Medium ||
            ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new InvalidDataException("Aggregate designation is not live and resolvable in this public context.");
        var principal = (key.Context.Ordinal, target.Domain.Binder);
        bool whole = cell.Grants.TryGetValue(principal, out var grant);
        if (request.Operation == PortableAggregateOperation.Retire && !whole)
            throw new InvalidDataException("Retirement requires whole identity resolution.");
        var required = request.Operation switch
        {
            PortableAggregateOperation.Read => PortableSharedRights.Read,
            PortableAggregateOperation.Write => PortableSharedRights.Write,
            PortableAggregateOperation.Retire => PortableSharedRights.Retire,
            _ => throw new InvalidDataException("Invalid aggregate operation.")
        };
        if (request.Operation != PortableAggregateOperation.Retire)
        {
            var (leaf, _) = cell.Contract.Locate(request.Path);
            bool component = cell.ComponentResolutions.Contains((principal.Item1, principal.Item2, leaf));
            if (!whole && !component) throw new InvalidDataException("Component identity is not resolved.");
            grant |= cell.LeafGrants.GetValueOrDefault((principal.Item1, principal.Item2, leaf));
            var policyKey = (principal.Item1, principal.Item2, cell.Contract.Fingerprint);
            if (cell.Creator == principal && _aggregateCreators.TryGetValue(policyKey, out var creator))
                grant |= creator.Leaves.GetValueOrDefault(leaf);
            if ((cell.Resolved.Contains(principal) || component) && _aggregateResolution.TryGetValue(policyKey, out var receiver))
                grant |= receiver.Leaves.GetValueOrDefault(leaf) | (component ? receiver.Rights & (PortableSharedRights.Read | PortableSharedRights.Write) : 0);
        }
        if ((grant & required) != required)
            throw new InvalidDataException("Aggregate access authority not granted.");
        if ((request.Operation == PortableAggregateOperation.Write) != request.Value.HasValue ||
            (request.Operation == PortableAggregateOperation.Retire) != (request.Path.Count == 0))
            throw new InvalidDataException("Noncanonical aggregate request.");

        var deps = Array.AsReadOnly(cell.Writer is { } writer ? new[] { writer } : Array.Empty<PortableRuntimeEventId>());
        var kind = PortableTemporalEffectKind.AggregateRetire;
        RuntimeCellValue? result = null;
        byte[]? next = null;
        ulong version = cell.Version;
        PortableAggregateEffectData detail;
        if (request.Operation == PortableAggregateOperation.Retire)
            detail = new(target.Location.Ordinal, cell.Contract.Fingerprint, null, null, version, version, null, null);
        else
        {
            var (offset, primitive) = cell.Contract.Locate(request.Path);
            var before = cell.Contract.Read(cell.Value, request.Path);
            if (request.Operation == PortableAggregateOperation.Write)
            {
                kind = PortableTemporalEffectKind.AggregateWrite;
                next = cell.Contract.Replace(cell.Value, request.Path, request.Value!.Value);
                version = checked(version + 1);
                // Write-only access does not return the previous value.
                detail = new(target.Location.Ordinal, cell.Contract.Fingerprint, offset, primitive,
                    cell.Version, version, (grant & PortableSharedRights.Read) != 0 ? before.UnsignedBits : null,
                    request.Value.Value.UnsignedBits);
            }
            else
            {
                kind = PortableTemporalEffectKind.AggregateRead;
                result = before;
                detail = new(target.Location.Ordinal, cell.Contract.Fingerprint, offset, primitive,
                    version, version, before.UnsignedBits, before.UnsignedBits);
            }
        }

        Publication.RequireCapacity();
        var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context), kind,
            Round, target.Location.Ordinal, deps, Typed: typed, Aggregate: detail));
        // Mutation follows successful publication, using the exact current
        // committed value rather than a speculative copy of the individual.
        if (next is not null)
        {
            cell.Value = next;
            cell.Version = version;
            cell.Writer = evt.Id;
        }
        else if (request.Operation == PortableAggregateOperation.Retire)
        {
            _retiredCells.Add(target.Location.Ordinal, evt.Id);
            _aggregateCells.Remove(target.Location.Ordinal);
        }
        return result;
    }

    internal PortableTypedEventData AggregateInstruction(PortableTurnKey key, PortableActivationId activation,
        int pc, PortableTypedOperation operation)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context) throw new InvalidDataException("Foreign aggregate activation.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        if (site.Opcode != Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(operation).Encode()))
            throw new InvalidDataException("Invalid aggregate instruction occurrence.");
        return new(site.Activation, site);
    }

    internal PortableAggregateValue CommitWholeAggregate(PortableTurnKey key, PortableAggregateDesignation target,
        PortableAggregateValue? replacement, PortableTypedEventData typed)
    {
        RequirePublicInterpreterTurn(key);
        var required = replacement is null ? PortableSharedRights.Read : PortableSharedRights.Write;
        if (target.Location.Session != Session || !_aggregateCells.TryGetValue(target.Location.Ordinal, out var cell) ||
            target.Medium != cell.Medium || target.Contract != cell.Contract.Fingerprint ||
            !_mediumBindings.TryGetValue((key.Context.Ordinal, target.Domain.Binder), out var witness) || witness != cell.Medium ||
            !cell.Grants.TryGetValue((key.Context.Ordinal, target.Domain.Binder), out var rights) ||
            (rights & required) != required || ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public ||
            replacement is not null && replacement.Fingerprint != target.Contract)
            throw new InvalidDataException("Aggregate content access is not admitted.");
        byte[] next = replacement is null ? cell.Value : replacement.CommittedStorage;
        cell.Contract.Validate(next);
        ulong version = replacement is null ? cell.Version : checked(cell.Version + 1);
        var deps = Array.AsReadOnly(cell.Writer is { } writer ? new[] { writer } : Array.Empty<PortableRuntimeEventId>());
        var detail = new PortableAggregateEffectData(target.Location.Ordinal, target.Contract,
            null, null, cell.Version, version, null, null,
            ContentDigest: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(next)));
        Publication.RequireCapacity();
        var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            replacement is null ? PortableTemporalEffectKind.AggregateRead : PortableTemporalEffectKind.AggregateWrite,
            Round, target.Location.Ordinal, deps, Typed: typed, Aggregate: detail));
        if (replacement is not null)
        {
            cell.Value = next;
            cell.Version = version;
            cell.Writer = evt.Id;
        }
        return replacement ?? PortableAggregateValue.FromCommitted(cell.Contract, next);
    }

    private void CaptureAggregateResources(PortableSnapshotResources rows)
    {
        if (_aggregateAllocatedBytes != 0 || _aggregateCreators.Count != 0)
            rows.Add(Row(F("AggregateAllocatedBytes", _aggregateAllocatedBytes), F("MaxAggregateLifetimeBytes", MaxAggregateLifetimeBytes)), false);
        foreach (var pair in _aggregateCreators.OrderBy(p => p.Key.Context).ThenBy(p => p.Key.Binder)
                     .ThenBy(p => p.Key.Contract, StringComparer.Ordinal))
            rows.Add(Row(F("AggregateCreator", pair.Key.Context), F("Binder", pair.Key.Binder), F("Contract", pair.Key.Contract), F("Medium", _mediumOrdinals[pair.Value.Medium]), F("Rights", (int)pair.Value.Rights), F("Remaining", pair.Value.Remaining), F("Leaves", pair.Value.Leaves.Select(l => Row(F("Leaf", l.Key), F("Rights", (int)l.Value))).ToArray())), false);
        foreach (var pair in _aggregateCells)
        {
            var cell = pair.Value;
            rows.Add(Row(F("AggregateLocation", pair.Key), F("Medium", cell.MediumOrdinal), F("Contract", cell.Contract.Fingerprint), F("Initial", Hex(cell.Initial)), F("Value", Hex(cell.Value)), F("Version", cell.Version), F("Writer", cell.Writer is { } writer ? new[] { writer.Context.Ordinal, writer.Sequence } : null), F("Created", cell.Created), F("Creator", cell.Creator is { } creator ? Row(F("Context", creator.Context), F("Binder", creator.Binder)) : null), F("Resolved", cell.Resolved.OrderBy(p => p.Context).ThenBy(p => p.Binder).Select(p => Row(F("Context", p.Context), F("Binder", p.Binder))).ToArray()), F("Grants", cell.Grants.Select(g => Row(F("Context", g.Key.Context), F("Binder", g.Key.Binder), F("Rights", (int)g.Value))).ToArray()), F("ComponentResolutions", cell.ComponentResolutions.OrderBy(p => p.Context).ThenBy(p => p.Binder).ThenBy(p => p.Leaf).Select(p => Row(F("Context", p.Context), F("Binder", p.Binder), F("Leaf", p.Leaf))).ToArray()), F("LeafGrants", cell.LeafGrants.Select(g => Row(F("Context", g.Key.Context), F("Binder", g.Key.Binder), F("Leaf", g.Key.Leaf), F("Rights", (int)g.Value))).ToArray())), false);
        }
        CaptureAggregateChannels(rows);
        foreach (var pair in _mediumBindings.OrderBy(p => p.Key.Context).ThenBy(p => p.Key.Binder))
            rows.Add(Row(F("MediumContext", pair.Key.Context), F("Binder", pair.Key.Binder), F("Medium", _mediumOrdinals[pair.Value])), false);
    }

    private void RetireAggregateResources()
    {
        _aggregateCells.Clear();
        _aggregateCreators.Clear();
        _aggregateResolution.Clear();
        _aggregateChannels.Clear();
        _mediumOrdinals.Clear();
        _mediumBindings.Clear();
        _aggregateAllocatedBytes = 0;
        _aggregatePolicyLeaves = 0;
        _componentResolutionCount = 0;
    }
}
