namespace Ubytec.Language.Operations;

/// <summary>Storage of an operand independent of identity, type, and access
/// policy. Empty is not zero or a null designation. The value-type slot can
/// be copied into a private speculative frame without changing the live slot.
/// The owner determines whether a particular update is admissible.</summary>
internal struct RuntimeBindingSlot<T>
{
    private T value;
    internal bool Initialized { get; private set; }

    internal bool TryRead(out T result)
    {
        result = value;
        return Initialized;
    }

    internal void Set(T next)
    {
        ArgumentNullException.ThrowIfNull(next);
        value = next;
        Initialized = true;
    }
}

/// <summary>A declared binding, independent of the identity domain and of
/// the policy governing initialization, access and retirement.</summary>
internal struct RuntimeBindingCell<TContent, TValue>(TContent content, bool readOnly)
{
    internal readonly TContent Content = content;
    internal readonly bool ReadOnly = readOnly;
    internal RuntimeBindingSlot<TValue> Slot;
}

/// <summary>Identity-keyed operand storage. Fork copies cell state, not
/// identities or authority. Only the owning execution adapter may commit
/// a fork, and must enforce liveness and access policy.</summary>
internal sealed class RuntimeBindingBank<TIdentity, TContent, TValue> where TIdentity : notnull
{
    private readonly Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> cells;

    internal RuntimeBindingBank() => cells = new();
    private RuntimeBindingBank(Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> cells) =>
        this.cells = new(cells, cells.Comparer);

    internal RuntimeBindingBank<TIdentity, TContent, TValue> Fork() => new(cells);

    internal bool TryDeclare(TIdentity identity, TContent content, bool readOnly = false) =>
        cells.TryAdd(identity, new(content, readOnly));

    internal bool TryGet(TIdentity identity, out RuntimeBindingCell<TContent, TValue> cell) =>
        cells.TryGetValue(identity, out cell);

    internal RuntimeBindingCell<TContent, TValue> Get(TIdentity identity) =>
        cells.TryGetValue(identity, out var cell) ? cell :
            throw new InvalidOperationException("Binding storage is not declared.");

    internal void Set(TIdentity identity, TValue value)
    {
        var cell = Get(identity);
        cell.Slot.Set(value);
        cells[identity] = cell;
    }

    internal bool Remove(TIdentity identity) => cells.Remove(identity);
}
