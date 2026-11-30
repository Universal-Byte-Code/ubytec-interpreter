using System.Text.Json;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>One logical leaf effect on an aggregate individual. Leaf is
/// the contract's canonical cell ordinal, not an address or individual ID.</summary>
public sealed record PortableAggregateEffectData(ulong Location, string Contract, int? Leaf,
    PrimitiveType? Primitive, ulong BeforeVersion, ulong AfterVersion, ulong? Before, ulong? After);

internal sealed record PortableAggregateDesignation(Guid Medium, PortableSharedLocationId Location,
    EntityDomain.CommonMedium Domain, string Contract);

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

public sealed partial class PortableTemporalCoordinator
{
    // Public fixed aggregates only. The lifetime byte budget, like the
    // identity budget, is not replenished by retirement.
    internal const int MaxAggregateLifetimeBytes = 4 * 1024 * 1024;
    private int _aggregateAllocatedBytes;
    private sealed record AggregateGrant(Guid Binder, PortableSharedRights Rights);
    private sealed class AggregateCell(Guid medium, ulong mediumOrdinal, PortableAggregateContract contract, byte[] initial)
    {
        internal Guid Medium { get; } = medium;
        internal ulong MediumOrdinal { get; } = mediumOrdinal;
        internal PortableAggregateContract Contract { get; } = contract;
        internal byte[] Initial { get; } = initial;
        internal byte[] Value = initial;
        internal ulong Version;
        internal PortableRuntimeEventId? Writer;
        internal readonly SortedDictionary<ulong, AggregateGrant> Grants = new();
    }
    private readonly SortedDictionary<ulong, AggregateCell> _aggregateCells = new();
    private readonly Dictionary<Guid, ulong> _aggregateMedia = new();
    private readonly Dictionary<(ulong Context, Guid Binder), Guid> _aggregateBindings = new();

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
        if (!_aggregateMedia.TryGetValue(medium, out ulong mediumOrdinal))
        {
            mediumOrdinal = checked((ulong)_aggregateMedia.Count + 1);
            _aggregateMedia.Add(medium, mediumOrdinal);
        }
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
            (rights & ~all) != 0 || cell.Grants.ContainsKey(context.Ordinal) ||
            _aggregateBindings.TryGetValue((context.Ordinal, binder), out var prior) && prior != cell.Medium)
            throw new InvalidDataException("Invalid aggregate resolution or access grant.");
        _aggregateBindings[(context.Ordinal, binder)] = cell.Medium;
        cell.Grants.Add(context.Ordinal, new(binder, rights));
        return new(cell.Medium, location, new(binder), cell.Contract.Fingerprint);
    }

    // Only the trusted serial adapter may commit a prepared aggregate
    // operation. No worker obtains mutable aggregate storage.
    internal RuntimeCellValue? CommitAggregate(PortableTurnKey key, PortableAggregateRequest request)
    {
        RequireCommitTurn(key);
        ArgumentNullException.ThrowIfNull(request);
        var target = request.Target;
        if (target is null || target.Location.Session != Session ||
            !_aggregateCells.TryGetValue(target.Location.Ordinal, out var cell) ||
            target.Medium != cell.Medium || !StringComparer.Ordinal.Equals(target.Contract, cell.Contract.Fingerprint) ||
            !_aggregateBindings.TryGetValue((key.Context.Ordinal, target.Domain.Binder), out var resolved) || resolved != cell.Medium ||
            !cell.Grants.TryGetValue(key.Context.Ordinal, out var grant) || grant.Binder != target.Domain.Binder ||
            ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new InvalidDataException("Aggregate designation is not live and resolvable in this public context.");
        var required = request.Operation switch
        {
            PortableAggregateOperation.Read => PortableSharedRights.Read,
            PortableAggregateOperation.Write => PortableSharedRights.Write,
            PortableAggregateOperation.Retire => PortableSharedRights.Retire,
            _ => throw new InvalidDataException("Invalid aggregate operation.")
        };
        if ((grant.Rights & required) != required)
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
                    cell.Version, version, (grant.Rights & PortableSharedRights.Read) != 0 ? before.UnsignedBits : null,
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
            Round, target.Location.Ordinal, deps, Aggregate: detail));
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

    private void CaptureAggregateResources(PortableProtectedSequence<string> rows)
    {
        if (_aggregateAllocatedBytes == 0) return;
        rows.Add(JsonSerializer.Serialize(new { AggregateAllocatedBytes = _aggregateAllocatedBytes,
            MaxAggregateLifetimeBytes, AggregateMedia = _aggregateMedia.Count }), false);
        foreach (var pair in _aggregateCells)
        {
            var cell = pair.Value;
            rows.Add(JsonSerializer.Serialize(new { AggregateLocation = pair.Key, Medium = cell.MediumOrdinal,
                Contract = cell.Contract.Fingerprint, Initial = Convert.ToHexString(cell.Initial),
                Value = Convert.ToHexString(cell.Value), cell.Version,
                Writer = cell.Writer is { } writer ? new[] { writer.Context.Ordinal, writer.Sequence } : null,
                Grants = cell.Grants.Select(g => new { Context = g.Key, g.Value.Binder, Rights = (int)g.Value.Rights }).ToArray() }), false);
        }
        foreach (var pair in _aggregateBindings.OrderBy(p => p.Key.Context).ThenBy(p => p.Key.Binder))
            rows.Add(JsonSerializer.Serialize(new { AggregateContext = pair.Key.Context, pair.Key.Binder,
                Medium = _aggregateMedia[pair.Value] }), false);
    }

    private void RetireAggregateResources()
    {
        _aggregateCells.Clear();
        _aggregateMedia.Clear();
        _aggregateBindings.Clear();
        _aggregateAllocatedBytes = 0;
    }
}
