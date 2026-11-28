using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>
/// A scalar storage location. Resolution itself must not emit instructions.
/// Prepare evaluates the location once, Read optionally retains it, and Write
/// consumes it and returns either the stored value or the saved previous value.
/// All operations preserve the caller's evaluation stack below the location.
/// </summary>
internal sealed record ScalarPlace(UType Type, Action Prepare, Action<bool> Read, Action<bool> Write)
{
    internal static ScalarPlace Frame(UType type, Action load, Action store) =>
        new(type, () => { }, _ => load(), previous =>
        {
            store();
            if (!previous) load();
        });

    /// <summary>
    /// Address-backed ordinary memory. Prepare pushes one address; typed load
    /// consumes an address and pushes a value; typed store consumes address/value.
    /// The resolver must enforce lifetime, bounds and mutability; this helper
    /// is not a layout or address-validation mechanism and is not for volatile I/O.
    /// </summary>
    internal static ScalarPlace Address(UType type, Action prepare, Action load,
        Action store, Action<byte> emit) =>
        new(type, prepare, retain =>
        {
            if (retain) emit(StackOperations.DUP.OP);
            load();
        }, previous =>
        {
            if (previous)
            {
                // address old new -> old address new -> old
                emit(StackOperations.ROT.OP);
                emit(StackOperations.SWAP.OP);
                store();
            }
            else
            {
                // address new -> address address new -> address -> stored
                emit(StackOperations.OVER.OP);
                emit(StackOperations.SWAP.OP);
                store();
                load();
            }
        });
}
