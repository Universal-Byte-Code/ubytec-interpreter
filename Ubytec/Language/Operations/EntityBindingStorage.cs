using Ubytec.Language.Exceptions;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Operations;

[Flags]
internal enum EntityAccess { None = 0, Read = 1, Write = 2 }

/// <summary>
/// Managed reference storage, parameterized by the runtime's identity domain.
/// Declaration and initialization are trusted environment operations, not
/// source-level capabilities. The supplied liveness and access checks must
/// belong to the current execution environment. No identity can be converted
/// to an address or grant access merely by being present in an operand.
/// </summary>
internal sealed class EntityBindingStorage<TIdentity, TValue>(
    Func<TIdentity, bool> isLive,
    Func<TValue, EntityType.Ordinary> ordinaryType,
    Func<Ubytec.Language.Portable.PortableMediumDesignation, EntityType.Designation>? describeMedium = null,
    Func<Ubytec.Language.Portable.PortableAggregateDesignation, Ubytec.Language.Portable.PortableAggregateContract, int, EntityType.Designation>? describeComponent = null)
    where TIdentity : notnull
{
    private readonly RuntimeBindingBank<TIdentity, EntityType, EntityOperand<TIdentity, TValue>> cells = new();
    internal PreparedUpdate PrepareUpdate() => new(this);

    // Closed managed adapter: ordinary instructions have at most one
    // write and never read after staging it. Reuse the same liveness,
    // access and type checks as the general speculative overlay.
    internal readonly record struct SingleUpdate(
        RuntimeBindingBank<TIdentity, EntityType, EntityOperand<TIdentity, TValue>>.SingleUpdate Receipt)
    {
        internal bool IsPresent => Receipt.IsPresent;
    }

    internal SingleUpdate PrepareSingleUpdate() => new(cells.BeginSingleUpdate());
    internal void ValidateSingle(in SingleUpdate update) => cells.ValidateSingle(update.Receipt);
    internal void CommitSingle(in SingleUpdate update) => cells.CommitSingle(update.Receipt);

    private void RequireUnwrittenSingle(in SingleUpdate update)
    {
        ValidateSingle(update);
        if (update.Receipt.HasWrite) throw new InvalidOperationException("Ordinary binding update already has a write.");
    }

    internal EntityOperand<TIdentity, TValue> ReadSingle(in SingleUpdate update, TIdentity id,
        Func<TIdentity, EntityAccess> access)
    {
        RequireUnwrittenSingle(update);
        var value = Read(id, access, null);
        ValidateSingle(update);
        return value;
    }

    internal SingleUpdate InitializeSingle(in SingleUpdate update, TIdentity id,
        EntityOperand<TIdentity, TValue> value)
    {
        RequireUnwrittenSingle(update);
        var cell = Get(id);
        if (cell.Slot.Initialized) throw Invalid("Entity is already initialized.");
        RequireType(cell, value, null);
        return new(cells.StageSingle(update.Receipt, id, value));
    }

    internal SingleUpdate WriteSingle(in SingleUpdate update, TIdentity id,
        EntityOperand<TIdentity, TValue> value, Func<TIdentity, EntityAccess> access)
    {
        RequireUnwrittenSingle(update);
        var cell = Get(id);
        RequireAccess(id, access, EntityAccess.Write);
        if (cell.ReadOnly) throw Invalid("Entity is readonly.");
        if (!cell.Slot.Initialized) throw Invalid("Entity is not initialized.");
        RequireType(cell, value, null);
        return new(cells.StageSingle(update.Receipt, id, value));
    }

    /// <summary>An explicit speculative storage view. It never installs
    /// itself on the live storage object; only Commit publishes changes.</summary>
    internal sealed class PreparedUpdate(EntityBindingStorage<TIdentity, TValue> owner)
    {
        private readonly RuntimeBindingBank<TIdentity, EntityType, EntityOperand<TIdentity, TValue>>.Update
            update = owner.cells.BeginUpdate();

        internal void Initialize(TIdentity id, EntityOperand<TIdentity, TValue> value) =>
            owner.Initialize(id, value, this);
        internal EntityOperand<TIdentity, TValue> Read(TIdentity id, Func<TIdentity, EntityAccess> access) =>
            owner.Read(id, access, this);
        internal EntityOperand<TIdentity, TValue> Write(TIdentity id, EntityOperand<TIdentity, TValue> value,
            Func<TIdentity, EntityAccess> access) => owner.Write(id, value, access, this);
        internal EntityOperand<TIdentity, TValue> Transform(TIdentity id, Func<EntityOperand<TIdentity, TValue>, EntityOperand<TIdentity, TValue>> transform,
            Func<TIdentity, EntityAccess> access) => owner.Transform(id, transform, access, this);
        internal bool TryGet(TIdentity id, out RuntimeBindingCell<EntityType, EntityOperand<TIdentity, TValue>> cell) =>
            update.TryGet(id, out cell);
        internal void Set(TIdentity id, EntityOperand<TIdentity, TValue> value) => update.Set(id, value);
        internal EntityOperand<TIdentity, TValue> ReadSubtree(
            EntityOperand<TIdentity, TValue>.SubtreeDesignation subtree,
            Func<EntityOperand<TIdentity, TValue>.SubtreeDesignation, EntityAccess> access) =>
            owner.ReadSubtree(subtree, access, this);
        internal EntityOperand<TIdentity, TValue> WriteSubtree(
            EntityOperand<TIdentity, TValue>.SubtreeDesignation subtree, EntityOperand<TIdentity, TValue> value,
            Func<EntityOperand<TIdentity, TValue>.SubtreeDesignation, EntityAccess> access) =>
            owner.WriteSubtree(subtree, value, access, this);
        internal void Validate(EntityBindingStorage<TIdentity, TValue> target) => update.Validate(target.cells);
        internal void Commit(EntityBindingStorage<TIdentity, TValue> target) => update.Commit(target.cells);
    }

    private void Set(TIdentity id, EntityOperand<TIdentity, TValue> value, PreparedUpdate? update)
    {
        if (update is null) cells.Set(id, value);
        else update.Set(id, value);
    }

    internal void Declare(TIdentity id, EntityType content, bool readOnly = false)
    {
        RequireLive(id);
        ArgumentNullException.ThrowIfNull(content);
        if (!cells.TryDeclare(id, content, readOnly))
            throw Invalid("Entity storage is already declared.");
    }

    /// <summary>Describe a declared entity without reading its value or granting access.</summary>
    internal EntityType Describe(TIdentity id) => Get(id).Content;

    /// <summary>Initialize exactly once, including readonly storage. The trusted
    /// environment may declare multiple cells before initializing their references.</summary>
    internal void Initialize(TIdentity id, EntityOperand<TIdentity, TValue> value) => Initialize(id, value, null);

    private void Initialize(TIdentity id, EntityOperand<TIdentity, TValue> value, PreparedUpdate? update)
    {
        var cell = Get(id, update);
        if (cell.Slot.Initialized) throw Invalid("Entity is already initialized.");
        RequireType(cell, value, update);
        Set(id, value, update);
    }

    internal EntityOperand<TIdentity, TValue> Read(TIdentity id, Func<TIdentity, EntityAccess> access) =>
        Read(id, access, null);

    private EntityOperand<TIdentity, TValue> Read(TIdentity id, Func<TIdentity, EntityAccess> access, PreparedUpdate? update)
    {
        var cell = Get(id, update);
        RequireAccess(id, access, EntityAccess.Read);
        return cell.Slot.TryRead(out var value) ? value : throw Invalid("Entity is not initialized.");
    }

    internal EntityOperand<TIdentity, TValue> Write(TIdentity id, EntityOperand<TIdentity, TValue> value,
        Func<TIdentity, EntityAccess> access) => Write(id, value, access, null);

    private EntityOperand<TIdentity, TValue> Write(TIdentity id, EntityOperand<TIdentity, TValue> value,
        Func<TIdentity, EntityAccess> access, PreparedUpdate? update)
    {
        var cell = Get(id, update);
        RequireAccess(id, access, EntityAccess.Write);
        if (cell.ReadOnly) throw Invalid("Entity is readonly.");
        if (!cell.Slot.Initialized) throw Invalid("Entity is not initialized.");
        RequireType(cell, value, update);
        Set(id, value, update);
        return value;
    }

    // Internal write-only transformation: no prior content escapes to guest code.
    internal EntityOperand<TIdentity, TValue> Transform(TIdentity id,
        Func<EntityOperand<TIdentity, TValue>, EntityOperand<TIdentity, TValue>> transform,
        Func<TIdentity, EntityAccess> access, PreparedUpdate? update = null)
    {
        var cell = Get(id, update);
        RequireAccess(id, access, EntityAccess.Write);
        if (cell.ReadOnly || !cell.Slot.TryRead(out var old)) throw Invalid("Cannot transform readonly or uninitialized entity.");
        return Write(id, transform(old), access, update);
    }

    /// <summary>Remove storage only after the runtime has retired its identity.
    /// The identity domain must never reuse retired identities.</summary>
    internal void Retire(TIdentity id)
    {
        if (isLive(id)) throw Invalid("Cannot retire storage for a live entity.");
        cells.Remove(id);
    }

    private void RequireType(RuntimeBindingCell<EntityType, EntityOperand<TIdentity, TValue>> cell,
        EntityOperand<TIdentity, TValue> value, PreparedUpdate? update)
    {
        EntityType actual = value switch
        {
            EntityOperand<TIdentity, TValue>.Value ordinary => ordinaryType(ordinary.Content),
            EntityOperand<TIdentity, TValue>.AggregateValue aggregate => new EntityType.Aggregate(aggregate.Content.Fingerprint),
            EntityOperand<TIdentity, TValue>.Designation designation => new EntityType.Designation(Get(designation.Identity, update).Content),
            EntityOperand<TIdentity, TValue>.ElementDesignation element => DescribeElement(element, update),
            EntityOperand<TIdentity, TValue>.SubtreeDesignation subtree => DescribeSubtree(subtree, update),
            EntityOperand<TIdentity, TValue>.MediumElementDesignation element => DescribeMediumElement(element),
            EntityOperand<TIdentity, TValue>.MediumDesignation designation =>
                (describeMedium ?? throw Invalid("No common-medium resolver admitted."))(designation.Identity),
            _ => throw Invalid("Unknown operand.")
        };
        if (actual != cell.Content)
            throw Invalid("Incompatible stored operand type.");
    }

    private EntityType.Designation DescribeMediumElement(EntityOperand<TIdentity, TValue>.MediumElementDesignation element)
    {
        if (describeComponent is not null) return describeComponent(element.Parent, element.Contract, element.Leaf);
        var parent = (describeMedium ?? throw Invalid("No common-medium resolver admitted."))(element.Parent);
        if (parent.Content != new EntityType.Aggregate(element.Contract.Fingerprint))
            throw Invalid("Component medium parent contract mismatch.");
        return new(EntityType.Of(element.Contract.LeafType(element.Leaf)), parent.Domain);
    }

    private EntityType.Designation DescribeSubtree(EntityOperand<TIdentity, TValue>.SubtreeDesignation subtree, PreparedUpdate? update)
    {
        if (Get(subtree.Parent, update).Content != new EntityType.Aggregate(subtree.Selection.ParentFingerprint))
            throw Invalid("Subtree parent contract mismatch.");
        return new(new EntityType.Aggregate(subtree.Selection.Contract!.Fingerprint));
    }

    // Only the admitted operand adapter supplies the access callback. It
    // receives the selected operand, not permission to read the parent.
    internal EntityOperand<TIdentity, TValue> ReadSubtree(
        EntityOperand<TIdentity, TValue>.SubtreeDesignation subtree,
        Func<EntityOperand<TIdentity, TValue>.SubtreeDesignation, EntityAccess> access,
        PreparedUpdate? update = null)
    {
        _ = DescribeSubtree(subtree, update);
        var parent = Read(subtree.Parent, _ => access(subtree), update);
        if (parent is not EntityOperand<TIdentity, TValue>.AggregateValue aggregate ||
            aggregate.Content.Fingerprint != subtree.Selection.ParentFingerprint)
            throw Invalid("Subtree parent content mismatch.");
        return new EntityOperand<TIdentity, TValue>.AggregateValue(aggregate.Content.Read(subtree.Selection));
    }

    internal EntityOperand<TIdentity, TValue> WriteSubtree(
        EntityOperand<TIdentity, TValue>.SubtreeDesignation subtree,
        EntityOperand<TIdentity, TValue> value,
        Func<EntityOperand<TIdentity, TValue>.SubtreeDesignation, EntityAccess> access,
        PreparedUpdate? update = null)
    {
        _ = DescribeSubtree(subtree, update);
        if (value is not EntityOperand<TIdentity, TValue>.AggregateValue replacement ||
            replacement.Content.Fingerprint != subtree.Selection.Contract!.Fingerprint)
            throw Invalid("Subtree store requires the exact selected aggregate type.");
        _ = Transform(subtree.Parent, old =>
            old is EntityOperand<TIdentity, TValue>.AggregateValue parent &&
                parent.Content.Fingerprint == subtree.Selection.ParentFingerprint
                ? new EntityOperand<TIdentity, TValue>.AggregateValue(parent.Content.Replace(subtree.Selection, replacement.Content))
                : throw Invalid("Subtree parent content mismatch."), _ => access(subtree), update);
        return value;
    }

    private EntityType.Designation DescribeElement(EntityOperand<TIdentity, TValue>.ElementDesignation element, PreparedUpdate? update)
    {
        if (Get(element.Parent, update).Content != new EntityType.Aggregate(element.Contract.Fingerprint))
            throw Invalid("Component parent contract mismatch.");
        return new(EntityType.Of(element.Contract.LeafType(element.Leaf)));
    }

    private RuntimeBindingCell<EntityType, EntityOperand<TIdentity, TValue>> Get(TIdentity id, PreparedUpdate? update = null)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.BindingLookup);
        RequireLive(id);
        bool found = update is not null ? update.TryGet(id, out var cell) : cells.TryGet(id, out cell);
        return found ? cell : throw Invalid("Entity storage is not declared.");
    }

    private void RequireLive(TIdentity id)
    {
        if (!isLive(id)) throw Invalid("Entity identity is not live.");
    }

    private static void RequireAccess(TIdentity id, Func<TIdentity, EntityAccess> access, EntityAccess required)
    {
        if ((access(id) & required) != required)
            throw Invalid("Entity access is not authorized.");
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
