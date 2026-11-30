using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>One native scalar bank per guarded activation. Only the commit
/// path writes or erases; preparation materializes private managed operands.
/// The verified lexical layout admits at most one live scope per binding index.
/// No guest address, designation or managed-host isolation is provided.</summary>
internal sealed class ConfidentialBindingStorage :
    IRuntimeBindingBacking<PortableScopedBindingInstanceId, PrimitiveType, RuntimeCellValue>, IDisposable
{
    private const int Width = sizeof(ulong) + 1;
    private readonly ConfidentialPlaintextBuffer bytes;
    private readonly int count;

    internal ConfidentialBindingStorage(int count, ConfidentialPlaintextMemory memory)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        this.count = count;
        bytes = new ConfidentialPlaintextBuffer(checked(count * Width), memory);
    }

    private int Offset(PortableScopedBindingInstanceId identity)
    {
        if (identity.BindingIndex >= (uint)count)
            throw new InvalidOperationException("Unknown native binding index.");
        return checked((int)identity.BindingIndex * Width);
    }

    public void Validate(PortableScopedBindingInstanceId identity, PrimitiveType content, RuntimeCellValue value)
    {
        _ = Offset(identity);
        PortableResourceCipher.ValidateVisibility(value.Visibility);
        if (value.Type != content)
            throw new InvalidOperationException("Native binding requires a matching scalar value.");
    }

    public void Write(PortableScopedBindingInstanceId identity, PrimitiveType content, RuntimeCellValue value)
    {
        Validate(identity, content, value);
        try
        {
            var slot = bytes.Span.Slice(Offset(identity), Width);
            BinaryPrimitives.WriteUInt64LittleEndian(slot, value.UnsignedBits);
            slot[sizeof(ulong)] = (byte)value.Visibility;
        }
        finally { GC.KeepAlive(bytes); }
    }

    public RuntimeCellValue Read(PortableScopedBindingInstanceId identity, PrimitiveType content)
    {
        try
        {
            var slot = bytes.ReadOnlySpan.Slice(Offset(identity), Width);
            var label = (PortableEventVisibility)slot[sizeof(ulong)];
            PortableResourceCipher.ValidateVisibility(label);
            return new RuntimeCellValue(content, BinaryPrimitives.ReadInt64LittleEndian(slot), label);
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Erase(PortableScopedBindingInstanceId identity)
    {
        try { CryptographicOperations.ZeroMemory(bytes.Span.Slice(Offset(identity), Width)); }
        finally { GC.KeepAlive(bytes); }
    }

    public void Dispose() => bytes.Dispose();
}
