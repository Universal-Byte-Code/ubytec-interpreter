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

/// <summary>Identity-keyed operand storage. Turn updates contain only
/// changed cells. Lifetime changes are always applied directly by the
/// authorized scope transition, never by an instruction workspace.</summary>
internal sealed class RuntimeBindingBank<TIdentity, TContent, TValue> where TIdentity : notnull
{
    private readonly Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> cells = new();
    private ulong version;

    internal Update BeginUpdate() => new(this);

    internal bool TryDeclare(TIdentity identity, TContent content, bool readOnly = false)
    {
        if (cells.ContainsKey(identity)) return false;
        ulong next = checked(version + 1);
        cells.Add(identity, new(content, readOnly));
        version = next;
        return true;
    }

    internal bool TryGet(TIdentity identity, out RuntimeBindingCell<TContent, TValue> cell) =>
        cells.TryGetValue(identity, out cell);

    internal RuntimeBindingCell<TContent, TValue> Get(TIdentity identity) =>
        cells.TryGetValue(identity, out var cell) ? cell :
            throw new InvalidOperationException("Binding storage is not declared.");

    internal void Set(TIdentity identity, TValue value)
    {
        var cell = Get(identity);
        cell.Slot.Set(value);
        ulong next = checked(version + 1);
        cells[identity] = cell;
        version = next;
    }

    internal bool Remove(TIdentity identity)
    {
        if (!cells.ContainsKey(identity)) return false;
        ulong next = checked(version + 1);
        cells.Remove(identity);
        version = next;
        return true;
    }

    /// <summary>Read-your-writes overlay of an unchanged admitted bank.
    /// Version checks reject stale updates even when a binding was retired
    /// and a different one admitted at the same static index. Single use.</summary>
    internal sealed class Update(RuntimeBindingBank<TIdentity, TContent, TValue> owner)
    {
        private readonly ulong startVersion = owner.version;
        private readonly Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> changed =
            new(owner.cells.Comparer);
        private bool consumed;
        internal int ChangedCount => changed.Count;

        private void RequireCurrent()
        {
            if (consumed || owner.version != startVersion)
                throw new InvalidOperationException("Binding update is stale or consumed.");
        }

        internal bool TryGet(TIdentity identity, out RuntimeBindingCell<TContent, TValue> cell)
        {
            RequireCurrent();
            return changed.TryGetValue(identity, out cell) || owner.TryGet(identity, out cell);
        }

        internal RuntimeBindingCell<TContent, TValue> Get(TIdentity identity) =>
            TryGet(identity, out var cell) ? cell :
                throw new InvalidOperationException("Binding storage is not declared.");

        internal void Set(TIdentity identity, TValue value)
        {
            var cell = Get(identity);
            cell.Slot.Set(value);
            changed[identity] = cell;
        }

        internal void Validate(RuntimeBindingBank<TIdentity, TContent, TValue> target)
        {
            if (!ReferenceEquals(target, owner))
                throw new InvalidOperationException("Foreign binding update.");
            RequireCurrent();
            if (changed.Count != 0) _ = checked(owner.version + 1);
        }

        internal void Commit(RuntimeBindingBank<TIdentity, TContent, TValue> target)
        {
            Validate(target);
            consumed = true;
            if (changed.Count == 0) return;
            foreach (var pair in changed) owner.cells[pair.Key] = pair.Value;
            owner.version++;
        }
    }
}
