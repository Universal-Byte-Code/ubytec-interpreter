using System.Collections;
using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Owned, fixed prefix of the committed semantic trace. Public
/// events retain their immutable typed representation; the existing
/// version-local JSON projection is produced only when explicitly read.
/// Secret rows retain an independent encrypted normalized history, never
/// plaintext event objects. No key or lifetime is borrowed from the ledger.
/// </summary>
internal sealed class PortableSnapshotTrace : IReadOnlyList<string>, IDisposable
{
    private readonly record struct Entry(PortablePublishedEvent? Public, int SecretIndex);
    private readonly Entry[] entries;
    private readonly PortableProtectedSequence<string> secrets = new();
    private readonly object gate = new();
    private bool disposed;

    internal PortableSnapshotTrace(IReadOnlyList<PortablePublishedEvent> committed)
    {
        ArgumentNullException.ThrowIfNull(committed);
        entries = new Entry[committed.Count];
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var value = committed[i];
                if (value.Visibility == PortableEventVisibility.Public)
                    entries[i] = new(value, -1);
                else if (value.Visibility == PortableEventVisibility.Secret)
                {
                    int ordinal = secrets.Count;
                    secrets.Add(Format(value), true);
                    entries[i] = new(null, ordinal);
                }
                else throw new InvalidDataException("Unknown event visibility.");
            }
            secrets.Seal();
        }
        catch
        {
            Array.Clear(entries);
            secrets.Dispose();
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
                return entries.Length;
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
                var entry = entries[index];
                return entry.Public is { } value ? Format(value) : secrets[entry.SecretIndex];
            }
        }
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
            Array.Clear(entries);
            secrets.Dispose();
        }
    }
}
