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

    // Metadata-only initialized slot for externally backed banks. The bank
    // must materialize a value before returning a cell to an adapter.
    internal void MarkExternallyInitialized()
    {
        value = default!;
        Initialized = true;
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

/// <summary>Optional commit-owned value storage. The bank retains identity,
/// content and initialization metadata; reads materialize a private snapshot.
/// Validate must not mutate storage, and Write must accept validated values.
/// The activation owns disposal; updates never own or release the backing.</summary>
internal interface IRuntimeBindingBacking<TIdentity, TContent, TValue>
{
    void Validate(TIdentity identity, TContent content, TValue value);
    void Write(TIdentity identity, TContent content, TValue value);
    TValue Read(TIdentity identity, TContent content);
    void Erase(TIdentity identity);
}

/// <summary>Identity-keyed operand storage. Turn updates contain only
/// changed cells. Lifetime changes are always applied directly by the
/// authorized scope transition, never by an instruction workspace.</summary>
internal sealed class RuntimeBindingBank<TIdentity, TContent, TValue>(
    IRuntimeBindingBacking<TIdentity, TContent, TValue>? backing = null) where TIdentity : notnull
{
    private readonly Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> cells = new();
    private ulong version;

    internal Update BeginUpdate() => new(this);

    private void ValidateBacking(TIdentity identity, TContent content, TValue value) =>
        backing?.Validate(identity, content, value);

    internal bool TryDeclare(TIdentity identity, TContent content, bool readOnly = false)
    {
        if (cells.ContainsKey(identity)) return false;
        ulong next = checked(version + 1);
        cells.Add(identity, new(content, readOnly));
        version = next;
        return true;
    }

    internal bool TryGet(TIdentity identity, out RuntimeBindingCell<TContent, TValue> cell)
    {
        if (!cells.TryGetValue(identity, out cell)) return false;
        if (backing is not null && cell.Slot.Initialized)
            cell.Slot.Set(backing.Read(identity, cell.Content));
        return true;
    }

    internal RuntimeBindingCell<TContent, TValue> Get(TIdentity identity) =>
        TryGet(identity, out var cell) ? cell :
            throw new InvalidOperationException("Binding storage is not declared.");

    private void Publish(TIdentity identity, RuntimeBindingCell<TContent, TValue> cell)
    {
        if (backing is not null && cell.Slot.TryRead(out var value))
        {
            backing.Write(identity, cell.Content, value);
            cell.Slot.MarkExternallyInitialized();
        }
        cells[identity] = cell;
    }

    internal void Set(TIdentity identity, TValue value)
    {
        var cell = Get(identity);
        cell.Slot.Set(value);
        backing?.Validate(identity, cell.Content, value);
        ulong next = checked(version + 1);
        Publish(identity, cell);
        version = next;
    }

    internal bool Remove(TIdentity identity)
    {
        if (!cells.ContainsKey(identity)) return false;
        ulong next = checked(version + 1);
        backing?.Erase(identity);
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
            owner.ValidateBacking(identity, cell.Content, value);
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
            foreach (var pair in changed) owner.Publish(pair.Key, pair.Value);
            owner.version++;
            changed.Clear();
        }
    }
}
