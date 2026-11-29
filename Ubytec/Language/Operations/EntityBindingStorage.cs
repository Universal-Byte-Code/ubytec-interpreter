using Ubytec.Language.Exceptions;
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
    Func<TValue, EntityType.Ordinary> ordinaryType)
    where TIdentity : notnull
{
    private readonly RuntimeBindingBank<TIdentity, EntityType, EntityOperand<TIdentity, TValue>> cells = new();
    private RuntimeBindingBank<TIdentity, EntityType, EntityOperand<TIdentity, TValue>>.Update? pending;

    // Source expression continuations are still advanced by the authorized
    // commit adapter. Their binding effects nevertheless use the same private
    // overlay as wire preparation, including writes through designations.
    internal void RunUpdate(Action operation)
    {
        if (pending is not null) throw new InvalidOperationException("Nested binding update.");
        var update = cells.BeginUpdate();
        pending = update;
        try
        {
            operation();
            update.Commit(cells);
        }
        finally { pending = null; }
    }

    private void Set(TIdentity id, EntityOperand<TIdentity, TValue> value)
    {
        if (pending is { } update) update.Set(id, value);
        else cells.Set(id, value);
    }

    private void RequireLifetimeBoundary()
    {
        if (pending is not null) throw new InvalidOperationException("Lifetime changes require a separate boundary.");
    }

    internal void Declare(TIdentity id, EntityType content, bool readOnly = false)
    {
        RequireLifetimeBoundary();
        RequireLive(id);
        ArgumentNullException.ThrowIfNull(content);
        if (!cells.TryDeclare(id, content, readOnly))
            throw Invalid("Entity storage is already declared.");
    }

    /// <summary>Describe a declared entity without reading its value or granting access.</summary>
    internal EntityType Describe(TIdentity id) => Get(id).Content;

    /// <summary>Initialize exactly once, including readonly storage. The trusted
    /// environment may declare multiple cells before initializing their references.</summary>
    internal void Initialize(TIdentity id, EntityOperand<TIdentity, TValue> value)
    {
        var cell = Get(id);
        if (cell.Slot.Initialized) throw Invalid("Entity is already initialized.");
        RequireType(cell, value);
        Set(id, value);
    }

    internal EntityOperand<TIdentity, TValue> Read(TIdentity id, Func<TIdentity, EntityAccess> access)
    {
        var cell = Get(id);
        RequireAccess(id, access, EntityAccess.Read);
        return cell.Slot.TryRead(out var value) ? value : throw Invalid("Entity is not initialized.");
    }

    internal EntityOperand<TIdentity, TValue> Write(TIdentity id, EntityOperand<TIdentity, TValue> value,
        Func<TIdentity, EntityAccess> access)
    {
        var cell = Get(id);
        RequireAccess(id, access, EntityAccess.Write);
        if (cell.ReadOnly) throw Invalid("Entity is readonly.");
        if (!cell.Slot.Initialized) throw Invalid("Entity is not initialized.");
        RequireType(cell, value);
        Set(id, value);
        return value;
    }

    /// <summary>Remove storage only after the runtime has retired its identity.
    /// The identity domain must never reuse retired identities.</summary>
    internal void Retire(TIdentity id)
    {
        RequireLifetimeBoundary();
        if (isLive(id)) throw Invalid("Cannot retire storage for a live entity.");
        cells.Remove(id);
    }

    private void RequireType(RuntimeBindingCell<EntityType, EntityOperand<TIdentity, TValue>> cell,
        EntityOperand<TIdentity, TValue> value)
    {
        EntityType actual = value switch
        {
            EntityOperand<TIdentity, TValue>.Value ordinary => ordinaryType(ordinary.Content),
            EntityOperand<TIdentity, TValue>.Designation designation => new EntityType.Designation(Describe(designation.Identity)),
            _ => throw Invalid("Unknown operand.")
        };
        if (actual != cell.Content)
            throw Invalid("Incompatible stored operand type.");
    }

    private RuntimeBindingCell<EntityType, EntityOperand<TIdentity, TValue>> Get(TIdentity id)
    {
        RequireLive(id);
        bool found = pending is { } update ? update.TryGet(id, out var cell) : cells.TryGet(id, out cell);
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
