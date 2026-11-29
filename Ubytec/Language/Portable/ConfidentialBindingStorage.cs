using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Portable;

/// <summary>One native scalar bank per guarded activation. Only the commit
/// path writes or erases; preparation materializes private managed operands.
/// The verified lexical layout admits at most one live scope per binding index.
/// No guest address, designation or managed-host isolation is provided.</summary>
internal sealed class ConfidentialBindingStorage :
    IRuntimeBindingBacking<PortableScopedBindingInstanceId, PrimitiveType, Operand>, IDisposable
{
    private readonly ConfidentialPlaintextBuffer bytes;
    private readonly int count;

    internal ConfidentialBindingStorage(int count, ConfidentialPlaintextMemory memory)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        this.count = count;
        bytes = new ConfidentialPlaintextBuffer(checked(count * sizeof(ulong)), memory);
    }

    private int Offset(PortableScopedBindingInstanceId identity)
    {
        if (identity.BindingIndex >= (uint)count)
            throw new InvalidOperationException("Unknown native binding index.");
        return checked((int)identity.BindingIndex * sizeof(ulong));
    }

    public void Validate(PortableScopedBindingInstanceId identity, PrimitiveType content, Operand value)
    {
        _ = Offset(identity);
        if (value is not Operand.Value scalar || scalar.Content.Type != content)
            throw new InvalidOperationException("Native binding requires a matching scalar value.");
    }

    public void Write(PortableScopedBindingInstanceId identity, PrimitiveType content, Operand value)
    {
        Validate(identity, content, value);
        try
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.Span.Slice(Offset(identity), sizeof(ulong)),
                RuntimeCellOperand.Bits(value));
        }
        finally { GC.KeepAlive(bytes); }
    }

    public Operand Read(PortableScopedBindingInstanceId identity, PrimitiveType content)
    {
        try
        {
            return RuntimeCellOperand.Typed(content,
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.ReadOnlySpan.Slice(Offset(identity), sizeof(ulong))));
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Erase(PortableScopedBindingInstanceId identity)
    {
        try { CryptographicOperations.ZeroMemory(bytes.Span.Slice(Offset(identity), sizeof(ulong))); }
        finally { GC.KeepAlive(bytes); }
    }

    public void Dispose() => bytes.Dispose();
}
