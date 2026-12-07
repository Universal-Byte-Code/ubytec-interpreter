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
    private ulong singleGeneration;
    private IRuntimeBindingBacking<TIdentity, TContent, TValue>? storage = backing;

    // Managed-only zero/one-write receipt. No mutable object, dictionary,
    // native scratch, or live-cell alias is retained by preparation.
    internal readonly record struct SingleUpdate(
        RuntimeBindingBank<TIdentity, TContent, TValue>? Owner,
        ulong Version, ulong Generation, bool HasWrite = false,
        TIdentity Identity = default!, RuntimeBindingCell<TContent, TValue> Cell = default)
    {
        internal bool IsPresent => Owner is not null;
    }

    internal SingleUpdate BeginSingleUpdate()
    {
        if (storage is not null) throw new InvalidOperationException("Single update requires managed storage.");
        singleGeneration = checked(singleGeneration + 1);
        return new(this, version, singleGeneration);
    }

    internal void ValidateSingle(in SingleUpdate update)
    {
        if (storage is not null || !ReferenceEquals(update.Owner, this) ||
            update.Version != version || update.Generation == 0 || update.Generation != singleGeneration)
            throw new InvalidOperationException("Single binding update is stale, foreign or consumed.");
        if (update.HasWrite) _ = checked(version + 1);
    }

    internal SingleUpdate StageSingle(in SingleUpdate update, TIdentity identity, TValue value)
    {
        ValidateSingle(update);
        if (update.HasWrite) throw new InvalidOperationException("Single update already has a write.");
        var cell = Get(identity);
        cell.Slot.Set(value);
        return update with { HasWrite = true, Identity = identity, Cell = cell };
    }

    internal void CommitSingle(in SingleUpdate update)
    {
        ValidateSingle(update);
        ulong nextGeneration = checked(singleGeneration + 1);
        if (update.HasWrite)
        {
            Publish(update.Identity, update.Cell);
            version++;
        }
        // Even a zero-write receipt is consumed. Opening another receipt
        // or changing the bank also invalidates every earlier copy.
        singleGeneration = nextGeneration;
    }

    // A scratch storage is exclusive to one outstanding update; the adapter
    // owns its lifetime and must discard an earlier update before reusing it.
    internal Update BeginUpdate(IRuntimeBindingBacking<TIdentity, TContent, TValue>? scratch = null)
    {
        if (scratch is not null && ReferenceEquals(storage, scratch))
            throw new InvalidOperationException("Binding overlay cannot alias committed storage.");
        return new(this, scratch);
    }

    // The serial owner has consumed the last overlay. No identity or
    // declaration changes; the version invalidates outstanding updates.
    internal void MigrateBacking(IRuntimeBindingBacking<TIdentity, TContent, TValue> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (storage is not null) throw new InvalidOperationException("Binding bank already backed.");
        ulong next = checked(version + 1);
        foreach (var pair in cells)
            if (pair.Value.Slot.TryRead(out var value))
                destination.Validate(pair.Key, pair.Value.Content, value);
        foreach (var pair in cells)
            if (pair.Value.Slot.TryRead(out var value))
                destination.Write(pair.Key, pair.Value.Content, value);
        foreach (var key in cells.Keys.ToArray())
        {
            var cell = cells[key];
            if (!cell.Slot.Initialized) continue;
            cell.Slot.MarkExternallyInitialized();
            cells[key] = cell;
        }
        storage = destination;
        version = next;
    }

    private void ValidateBacking(TIdentity identity, TContent content, TValue value) =>
        storage?.Validate(identity, content, value);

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
        if (storage is not null && cell.Slot.Initialized)
            cell.Slot.Set(storage.Read(identity, cell.Content));
        return true;
    }

    internal RuntimeBindingCell<TContent, TValue> Get(TIdentity identity) =>
        TryGet(identity, out var cell) ? cell :
            throw new InvalidOperationException("Binding storage is not declared.");

    private void Publish(TIdentity identity, RuntimeBindingCell<TContent, TValue> cell)
    {
        if (storage is not null && cell.Slot.TryRead(out var value))
        {
            storage.Write(identity, cell.Content, value);
            cell.Slot.MarkExternallyInitialized();
        }
        cells[identity] = cell;
    }

    internal void Set(TIdentity identity, TValue value)
    {
        if (!cells.TryGetValue(identity, out var cell))
            throw new InvalidOperationException("Binding storage is not declared.");
        cell.Slot.Set(value);
        storage?.Validate(identity, cell.Content, value);
        ulong next = checked(version + 1);
        Publish(identity, cell);
        version = next;
    }

    internal bool Remove(TIdentity identity)
    {
        if (!cells.ContainsKey(identity)) return false;
        ulong next = checked(version + 1);
        storage?.Erase(identity);
        cells.Remove(identity);
        version = next;
        return true;
    }

    /// <summary>Read-your-writes overlay of an unchanged admitted bank.
    /// Version checks reject stale updates even when a binding was retired
    /// and a different one admitted at the same static index. Single use.</summary>
    internal sealed class Update(RuntimeBindingBank<TIdentity, TContent, TValue> owner,
        IRuntimeBindingBacking<TIdentity, TContent, TValue>? scratch)
    {
        private readonly ulong startVersion = owner.version;
        // Most turns write zero or one binding. Keep a single sparse
        // change until a second distinct identity requires a dictionary.
        private sealed class SingleChange(TIdentity identity, RuntimeBindingCell<TContent, TValue> cell)
        {
            internal readonly TIdentity Identity = identity;
            internal RuntimeBindingCell<TContent, TValue> Cell = cell;
        }

        private object? changed;
        private bool consumed;
        internal int ChangedCount => changed switch
        {
            null => 0,
            SingleChange => 1,
            Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> many => many.Count,
            _ => throw new InvalidOperationException("Invalid binding overlay.")
        };

        private bool TryChanged(TIdentity identity, out RuntimeBindingCell<TContent, TValue> cell)
        {
            if (changed is SingleChange single && owner.cells.Comparer.Equals(single.Identity, identity))
            {
                cell = single.Cell;
                return true;
            }
            if (changed is Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> many)
                return many.TryGetValue(identity, out cell);
            cell = default;
            return false;
        }

        private void RecordChange(TIdentity identity, RuntimeBindingCell<TContent, TValue> cell)
        {
            if (changed is null)
                changed = new SingleChange(identity, cell);
            else if (changed is SingleChange single)
            {
                if (owner.cells.Comparer.Equals(single.Identity, identity))
                    single.Cell = cell;
                else
                    changed = new Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>>(owner.cells.Comparer)
                    {
                        [single.Identity] = single.Cell,
                        [identity] = cell
                    };
            }
            else ((Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>>)changed)[identity] = cell;
        }

        private void RequireCurrent()
        {
            if (consumed || owner.version != startVersion)
                throw new InvalidOperationException("Binding update is stale or consumed.");
        }

        internal bool TryGet(TIdentity identity, out RuntimeBindingCell<TContent, TValue> cell)
        {
            RequireCurrent();
            if (!TryChanged(identity, out cell)) return owner.TryGet(identity, out cell);
            if (scratch is not null && cell.Slot.Initialized)
                cell.Slot.Set(scratch.Read(identity, cell.Content));
            return true;
        }

        internal RuntimeBindingCell<TContent, TValue> Get(TIdentity identity) =>
            TryGet(identity, out var cell) ? cell :
                throw new InvalidOperationException("Binding storage is not declared.");

        private RuntimeBindingCell<TContent, TValue> Metadata(TIdentity identity)
        {
            RequireCurrent();
            if (TryChanged(identity, out var cell)) return cell;
            if (owner.cells.TryGetValue(identity, out cell)) return cell;
            throw new InvalidOperationException("Binding storage is not declared.");
        }

        internal bool IsInitialized(TIdentity identity) => Metadata(identity).Slot.Initialized;

        internal void Set(TIdentity identity, TValue value)
        {
            var cell = Metadata(identity);
            cell.Slot.Set(value);
            owner.ValidateBacking(identity, cell.Content, value);
            if (scratch is not null)
            {
                scratch.Validate(identity, cell.Content, value);
                // Reserve metadata before writing so Discard can erase a slot
                // even if its storage write fails and the session aborts.
                cell.Slot.MarkExternallyInitialized();
                RecordChange(identity, cell);
                scratch.Write(identity, cell.Content, value);
            }
            else RecordChange(identity, cell);
        }

        internal void Validate(RuntimeBindingBank<TIdentity, TContent, TValue> target)
        {
            if (!ReferenceEquals(target, owner))
                throw new InvalidOperationException("Foreign binding update.");
            RequireCurrent();
            if (ChangedCount != 0) _ = checked(owner.version + 1);
        }

        internal void Commit(RuntimeBindingBank<TIdentity, TContent, TValue> target)
        {
            Validate(target);
            try
            {
                if (changed is null) return;
                if (changed is SingleChange single) PublishChange(single.Identity, single.Cell);
                else
                    foreach (var pair in (Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>>)changed)
                        PublishChange(pair.Key, pair.Value);
                owner.version++;
            }
            finally { Discard(); }
        }

        private void PublishChange(TIdentity identity, RuntimeBindingCell<TContent, TValue> cell)
        {
            if (scratch is not null && cell.Slot.Initialized)
                cell.Slot.Set(scratch.Read(identity, cell.Content));
            owner.Publish(identity, cell);
        }

        // Never publishes or changes the owner's version. Safe after a stale
        // update or successful commit, and required before scratch reuse.
        internal void Discard()
        {
            if (consumed) return;
            consumed = true;
            if (changed is SingleChange single)
            {
                if (scratch is not null) scratch.Erase(single.Identity);
                single.Cell = default;
            }
            else if (changed is Dictionary<TIdentity, RuntimeBindingCell<TContent, TValue>> many)
            {
                if (scratch is not null)
                    foreach (var key in many.Keys) scratch.Erase(key);
                many.Clear();
            }
            changed = null;
        }
    }
}
