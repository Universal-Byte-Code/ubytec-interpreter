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
    private sealed class Cell(EntityType content, bool readOnly)
    {
        internal readonly EntityType Content = content;
        internal readonly bool ReadOnly = readOnly;
        internal RuntimeBindingSlot<EntityOperand<TIdentity, TValue>> Slot;
    }

    private readonly Dictionary<TIdentity, Cell> cells = [];

    internal void Declare(TIdentity id, EntityType content, bool readOnly = false)
    {
        RequireLive(id);
        ArgumentNullException.ThrowIfNull(content);
        if (!cells.TryAdd(id, new Cell(content, readOnly)))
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
        cell.Slot.Set(value);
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
        cell.Slot.Set(value);
        return value;
    }

    /// <summary>Remove storage only after the runtime has retired its identity.
    /// The identity domain must never reuse retired identities.</summary>
    internal void Retire(TIdentity id)
    {
        if (isLive(id)) throw Invalid("Cannot retire storage for a live entity.");
        cells.Remove(id);
    }

    private void RequireType(Cell cell, EntityOperand<TIdentity, TValue> value)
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

    private Cell Get(TIdentity id)
    {
        RequireLive(id);
        return cells.TryGetValue(id, out var cell) ? cell : throw Invalid("Entity storage is not declared.");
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
