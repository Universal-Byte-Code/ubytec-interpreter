using System.Collections;
using System.Text.Json;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Owned, fixed prefix of the committed semantic trace. Public
/// events retain their immutable typed representation; the existing
/// version-local JSON projection is produced only when explicitly read.
/// Secret rows retain an independent encrypted binary history, never
/// plaintext event objects. No key or lifetime is borrowed from the ledger.
/// </summary>
internal sealed class PortableSnapshotTrace : IReadOnlyList<string>, IDisposable
{
    // Public rows require exactly one reference. Secret rows own a separate
    // encrypted payload and a payload-free order, never a plaintext event.
    private sealed record ProtectedEntry(PortableOrderedEvent Order, PortableEncryptedEventPayload Secret);
    private object[] entries;
    private IReadOnlyList<PortablePublishedEvent>? publicPrefix;
    internal bool UsesSharedPages => publicPrefix is not null;
    private readonly bool hasSecrets;
    private bool sharedPublicRows;
    private AesGcm? cipher;
    private readonly object gate = new();
    private bool disposed;

    internal PortableSnapshotTrace(IReadOnlyList<PortablePublishedEvent> committed)
    {
        ArgumentNullException.ThrowIfNull(committed);
        publicPrefix = PortableEventPublication.CapturePublicPrefix(committed);
        if (publicPrefix is not null)
        {
            entries = Array.Empty<object>();
            return;
        }
        entries = new object[committed.Count];
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var value = committed[i];
                if (value.Visibility == PortableEventVisibility.Public)
                    entries[i] = value;
                else if (value.Visibility == PortableEventVisibility.Secret)
                {
                    hasSecrets = true;
                    if (cipher is null)
                    {
                        Span<byte> key = stackalloc byte[32];
                        try { RandomNumberGenerator.Fill(key); cipher = new AesGcm(key, 16); }
                        finally { CryptographicOperations.ZeroMemory(key); }
                    }
                    var order = value.ProjectPublic();
                    entries[i] = new ProtectedEntry(order,
                        PortableEncryptedEventPayload.Seal(cipher, value, order, checked((ulong)i + 1)));
                }
                else throw new InvalidDataException("Unknown event visibility.");
            }
        }
        catch
        {
            Array.Clear(entries);
            cipher?.Dispose();
            cipher = null;
            throw;
        }
    }

    public int Count
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return publicPrefix?.Count ?? entries.Length;
            }
        }
    }

    public string this[int index]
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return Format(publicPrefix is not null ? publicPrefix[index] : Open(entries[index]));
            }
        }
    }

    // A public-only outcome can own the same immutable prefix as the
    // snapshot. The view owns the array, never the disposable trace or
    // ledger. Mixed traces keep the existing independent event copy.
    internal IReadOnlyList<PortablePublishedEvent>? SharePublicEvents(int expectedCount)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (publicPrefix is not null)
                return publicPrefix.Count == expectedCount ? publicPrefix : null;
            if (hasSecrets || entries.Length != expectedCount) return null;
            sharedPublicRows = true;
            return new PublicEventView(entries);
        }
    }

    private sealed class PublicEventView(object[] rows) : IReadOnlyList<PortablePublishedEvent>
    {
        public int Count => rows.Length;
        public PortablePublishedEvent this[int index] => (PortablePublishedEvent)rows[index];
        public IEnumerator<PortablePublishedEvent> GetEnumerator()
        {
            for (int i = 0; i < rows.Length; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Only the canonical committed public event may enter this projection.
    // Property order, nulls and replay-local ordinal normalization are
    // deliberately identical to the previous eager snapshot serializer.
    internal static string Format(PortablePublishedEvent e) => JsonSerializer.Serialize(new
        {
            e.CommitSequence, e.LogicalTime, Context = e.Id.Context.Ordinal, e.Id.Sequence, e.Visibility,
            Lifecycle = e.Lifecycle?.Kind, Activation = e.Lifecycle?.Activation.Ordinal ?? e.Instruction?.Activation.Ordinal,
            Instance = e.Lifecycle?.Instance.Ordinal ?? e.Instruction?.Instance.Ordinal,
            Function = e.Lifecycle?.FunctionIndex ?? e.Instruction?.Occurrence.FunctionIndex,
            Occurrence = e.Instruction?.Occurrence, e.Scalar,
            Dependency = e.Dependency is { } d ? new[] { d.Context.Ordinal, d.Sequence } : null,
            Kind = e.Effect?.Kind, Round = e.Effect?.Round, Value = e.Effect?.Value, Aux = e.Effect?.Auxiliary,
            Shared = e.Effect?.Shared, Message = e.Effect?.Message, Typed = e.Effect?.Typed,
            DesignationMessage = e.Effect?.DesignationMessage,
            ReferentType = e.Effect?.ReferentType, Aggregate = e.Effect?.Aggregate,
            AggregateMessage = e.Effect?.AggregateMessage,
            AggregateValueMessage = e.Effect?.AggregateValueMessage,
            Dependencies = e.Effect?.Dependencies.Select(d => new[] { d.Context.Ordinal, d.Sequence }).ToArray()
        });

    // Compare the same logical fields as the historical normalized trace.
    // Session GUIDs on event IDs are deliberately not replay identities.
    // Do not deduplicate effect edges: their original order and multiplicity
    // are part of the trace, unlike the public structural projection.
    private static bool SameId(PortableRuntimeEventId? a, PortableRuntimeEventId? b) =>
        a is { } left ? b is { } right && left.Context.Ordinal == right.Context.Ordinal &&
            left.Sequence == right.Sequence : b is null;

    internal static bool SamePublicEvent(PortablePublishedEvent a, PortablePublishedEvent b)
    {
        if (a.CommitSequence != b.CommitSequence || a.LogicalTime != b.LogicalTime ||
            !SameId(a.Id, b.Id) || a.Visibility != b.Visibility ||
            a.Lifecycle?.Kind != b.Lifecycle?.Kind ||
            (a.Lifecycle?.Activation.Ordinal ?? a.Instruction?.Activation.Ordinal) !=
                (b.Lifecycle?.Activation.Ordinal ?? b.Instruction?.Activation.Ordinal) ||
            (a.Lifecycle?.Instance.Ordinal ?? a.Instruction?.Instance.Ordinal) !=
                (b.Lifecycle?.Instance.Ordinal ?? b.Instruction?.Instance.Ordinal) ||
            (a.Lifecycle?.FunctionIndex ?? a.Instruction?.Occurrence.FunctionIndex) !=
                (b.Lifecycle?.FunctionIndex ?? b.Instruction?.Occurrence.FunctionIndex) ||
            a.Instruction?.Occurrence != b.Instruction?.Occurrence ||
            a.Scalar != b.Scalar || !SameId(a.Dependency, b.Dependency))
            return false;
        var x = a.Effect;
        var y = b.Effect;
        if (x is null || y is null) return x is null && y is null;
        if (x.Kind != y.Kind || x.Round != y.Round || x.Value != y.Value ||
            x.Auxiliary != y.Auxiliary || x.Shared != y.Shared || x.Message != y.Message ||
            x.Typed != y.Typed || x.DesignationMessage != y.DesignationMessage ||
            x.ReferentType != y.ReferentType || x.Aggregate != y.Aggregate ||
            x.AggregateMessage != y.AggregateMessage || x.AggregateValueMessage != y.AggregateValueMessage ||
            x.Dependencies.Count != y.Dependencies.Count)
            return false;
        for (int i = 0; i < x.Dependencies.Count; ++i)
            if (!SameId(x.Dependencies[i], y.Dependencies[i])) return false;
        return true;
    }

    private PortablePublishedEvent Open(object entry) => entry switch
    {
        PortablePublishedEvent value => value,
        ProtectedEntry secret => secret.Secret.Open(cipher!, secret.Order),
        _ => throw new InvalidDataException("Unknown snapshot row representation.")
    };

    internal PortablePublishedEvent ReadEvent(int index)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return publicPrefix is not null ? publicPrefix[index] : Open(entries[index]);
        }
    }

    internal static bool ReplayEquals(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Count != right.Count) return false;
        if (left is not PortableSnapshotTrace a || right is not PortableSnapshotTrace b)
            return left.SequenceEqual(right, StringComparer.Ordinal);
        for (int i = 0; i < a.Count; ++i)
        {
            if (!SamePublicEvent(a.ReadEvent(i), b.ReadEvent(i))) return false;
        }
        return true;
    }

    public IEnumerator<string> GetEnumerator()
    {
        for (int i = 0; i < Count; ++i) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            // A separately returned public view still owns the immutable
            // prefix. Secret rows are never shared through this path.
            if (!sharedPublicRows) Array.Clear(entries);
            entries = Array.Empty<object>();
            publicPrefix = null;
            cipher?.Dispose();
            cipher = null;
        }
    }
}
