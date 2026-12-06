using static Ubytec.Language.Portable.PortableSnapshotResources;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Content transport has no medium witness, binder, location or access grant.</summary>
[CLSCompliant(false)]
public sealed record PortableAggregateValueMessageEffectData(ulong Source, ulong Destination,
    string Contract, string? ContentDigest);

public sealed partial class PortableTemporalCoordinator
{
    // One closed public value channel per directed endpoint pair. The queue
    // owns immutable ordinary values, not designations or individual identities.
    private sealed record AggregateValueMessage(PortableAggregateValue Value, PortableRuntimeEventId Send, string Digest);
    private sealed class AggregateValueChannel(PortableAggregateContract contract) : Queue<AggregateValueMessage>
    {
        internal PortableAggregateContract Contract { get; } = contract;
    }

    private readonly SortedDictionary<(ulong Source, ulong Destination), AggregateValueChannel> _aggregateValueChannels = new();
    private const int MaxAggregateValueQueuedBytes = 16 * 1024 * 1024;
    private int _aggregateValueQueuedBytes;

    internal void GrantAggregateValueChannel(PortableRuntimeContextId source, PortableRuntimeContextId destination,
        PortableAggregateContract contract)
    {
        RequireInitial();
        ArgumentNullException.ThrowIfNull(contract);
        var key = (source.Ordinal, destination.Ordinal);
        if (source.Session != Session || destination.Session != Session || source == destination ||
            !_live.Contains(source.Ordinal) || !_live.Contains(destination.Ordinal) ||
            ContextVisibility(source.Ordinal) != PortableEventVisibility.Public ||
            ContextVisibility(destination.Ordinal) != PortableEventVisibility.Public ||
            _channels.ContainsKey(key) || _designationChannels.ContainsKey(key) ||
            _aggregateChannels.ContainsKey(key) || _aggregateValueChannels.ContainsKey(key) ||
            _channels.Count + _designationChannels.Count + _aggregateChannels.Count + _aggregateValueChannels.Count >= _maxChannels)
            throw new InvalidDataException("Invalid aggregate value channel contract.");
        _aggregateValueChannels.Add(key, new(contract));
    }

    internal (PortableAggregateValue? Value, bool Waiting) CommitAggregateValuePipe(PortableTurnKey key,
        PortableRuntimeContextId peer, bool send, PortableAggregateContract contract,
        PortableAggregateValue? value = null, PortableTypedEventData? typed = null)
    {
        RequirePublicInterpreterTurn(key);
        ArgumentNullException.ThrowIfNull(contract);
        if (peer.Session != Session || ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new InvalidDataException("Foreign or confidential aggregate value channel endpoint.");
        var channel = send ? (key.Context.Ordinal, peer.Ordinal) : (peer.Ordinal, key.Context.Ordinal);
        if (!_aggregateValueChannels.TryGetValue(channel, out var queue) ||
            contract.Fingerprint != queue.Contract.Fingerprint || send != (value is not null))
            throw new InvalidDataException("Aggregate value channel contract not admitted.");
        _typedWaits.TryGetValue(key.Context.Ordinal, out var waiting);
        if (waiting is not null && (send || waiting.Peer != peer || waiting.Site != typed?.Instruction))
            throw new InvalidDataException("Aggregate value receive differs from retained wait.");

        PortableAggregateValueMessageEffectData Detail(string? digest) =>
            new(channel.Item1, channel.Item2, queue.Contract.Fingerprint, digest);

        if (send)
        {
            if (value!.Fingerprint != queue.Contract.Fingerprint || !_live.Contains(peer.Ordinal) ||
                _messageCount >= _maxMessages || queue.Contract.ByteCount > MaxAggregateValueQueuedBytes - _aggregateValueQueuedBytes)
                throw new InvalidDataException("Aggregate value send exceeds its contract or channel budget.");
            queue.Contract.Validate(value.Bytes);
            // Ordinary values are immutable; the queue can retain the backing
            // value without aliasing mutable individual storage.
            string digest = Convert.ToHexString(SHA256.HashData(value.Bytes));
            var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageSend, Round, 0, [], Typed: typed, AggregateValueMessage: Detail(digest)));
            queue.Enqueue(new(value, evt.Id, digest));
            _messageCount++;
            _aggregateValueQueuedBytes += queue.Contract.ByteCount;
            return (null, false);
        }

        if (!queue.TryPeek(out var message))
        {
            if (!_live.Contains(peer.Ordinal) || _typedDeadlocked.Contains(key.Context.Ordinal))
                throw new InvalidDataException("Aggregate value channel source retired or closed batch deadlocked.");
            if (waiting is not null) throw new InvalidOperationException("Blocked aggregate value receive scheduled without a message.");
            var evt = Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
                PortableTemporalEffectKind.MessageReceiveWait, Round, 0, [], Typed: typed, AggregateValueMessage: Detail(null)));
            _typedWaits.Add(key.Context.Ordinal, new(peer, typed?.Instruction, evt.Id));
            return (null, true);
        }
        var deps = waiting is null ? new[] { message.Send } : new[] { message.Send, waiting.Event };
        Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.MessageReceive, Round, 0, Array.AsReadOnly(deps),
            Typed: typed, AggregateValueMessage: Detail(message.Digest)));
        queue.Dequeue();
        _messageCount--;
        _aggregateValueQueuedBytes -= queue.Contract.ByteCount;
        ClearTypedWait(key.Context.Ordinal);
        return (message.Value, false);
    }

    private void CaptureAggregateValueChannels(PortableSnapshotResources rows)
    {
        foreach (var pair in _aggregateValueChannels)
            rows.Add(Row(F("Source", pair.Key.Source), F("Destination", pair.Key.Destination), F("AggregateValueContract", pair.Value.Contract.Fingerprint), F("Values", pair.Value.Select(m => Row(F("Content", Hex(m.Value.Bytes)), F("Digest", m.Digest), F("Sender", m.Send.Context.Ordinal), F("Sequence", m.Send.Sequence))).ToArray())), false);
    }
}
