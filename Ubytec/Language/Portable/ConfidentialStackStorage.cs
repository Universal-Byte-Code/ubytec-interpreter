using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Portable;

/// <summary>Committed scalar evaluation stack of one guarded activation.
/// The private layout is a type byte and eight little-endian payload bytes.
/// It is neither a guest address space nor a portable binary format.
/// Prepared turns still materialize temporary managed operands.</summary>
internal sealed class ConfidentialStackStorage : IRuntimeStackBacking<Operand>, IDisposable
{
    private const int Width = 9;
    private readonly ConfidentialPlaintextBuffer bytes;
    private readonly int capacity;
    private int count;
    private bool disposed;

    internal ConfidentialStackStorage(int capacity, ConfidentialPlaintextMemory memory)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        this.capacity = capacity;
        bytes = new ConfidentialPlaintextBuffer(checked(capacity * Width), memory);
    }

    public int Count
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return count;
        }
    }

    private static RuntimeCellValue Scalar(Operand value) => value is Operand.Value ordinary
        ? ordinary.Content : throw new InvalidOperationException("Guarded scalar stack cannot store a designation.");

    private static void Write(Span<byte> target, RuntimeCellValue value)
    {
        target[0] = (byte)value.Type;
        BinaryPrimitives.WriteUInt64LittleEndian(target[1..], value.UnsignedBits);
    }

    public List<Operand> Snapshot()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var result = new List<Operand>(count);
        try
        {
            var source = bytes.ReadOnlySpan;
            for (int i = 0; i < count; i++)
            {
                var cell = source.Slice(i * Width, Width);
                result.Add(RuntimeCellOperand.Typed((PrimitiveType)cell[0],
                    BinaryPrimitives.ReadUInt64LittleEndian(cell[1..])));
            }
            return result;
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Replace(IReadOnlyList<Operand> values)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (values.Count > capacity) throw new InvalidOperationException("Evaluation stack limit.");
        // Validate every cell before touching committed storage.
        for (int i = 0; i < values.Count; i++) _ = Scalar(values[i]);
        try
        {
            var target = bytes.Span;
            for (int i = 0; i < values.Count; i++)
                Write(target.Slice(i * Width, Width), Scalar(values[i]));
            if (values.Count < count)
                CryptographicOperations.ZeroMemory(target.Slice(values.Count * Width, (count - values.Count) * Width));
            count = values.Count;
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Append(Operand value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (count >= capacity) throw new InvalidOperationException("Evaluation stack limit.");
        var cell = Scalar(value);
        try
        {
            Write(bytes.Span.Slice(count * Width, Width), cell);
            count++;
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        count = 0;
        bytes.Dispose();
    }
}
