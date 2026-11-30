using System.Buffers.Binary;
using System.Collections;
using System.Security.Cryptography;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Portable;

/// <summary>Committed or speculative scalar evaluation stack of one guarded activation.
/// The private layout is a type byte, eight little-endian payload bytes and a confidentiality byte.
/// It is neither a guest address space nor a portable binary format.
/// Individual operand reads still materialize temporary managed objects.</summary>
internal sealed class ConfidentialStackStorage : IRuntimeStackBacking<Operand>, IReadOnlyList<Operand>, IRuntimeScalarStack, IRuntimeStackMoves, IDisposable
{
    private const int Width = 10;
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
        PortableResourceCipher.ValidateVisibility(value.Visibility);
        target[0] = (byte)value.Type;
        BinaryPrimitives.WriteUInt64LittleEndian(target[1..], value.UnsignedBits);
        target[9] = (byte)value.Visibility;
    }

    public bool IsReadOnly => false;

    private int Offset(int index)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if ((uint)index >= (uint)count) throw new ArgumentOutOfRangeException(nameof(index));
        return index * Width;
    }

    public RuntimeCellValue ReadScalar(int index)
    {
        try
        {
            var cell = bytes.ReadOnlySpan.Slice(Offset(index), Width);
            var label = (PortableEventVisibility)cell[9];
            PortableResourceCipher.ValidateVisibility(label);
            return new((PrimitiveType)cell[0], BinaryPrimitives.ReadInt64LittleEndian(cell[1..]), label);
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void WriteScalar(int index, RuntimeCellValue value)
    {
        try { Write(bytes.Span.Slice(Offset(index), Width), value); }
        finally { GC.KeepAlive(bytes); }
    }

    public Operand this[int index]
    {
        get => new Operand.Value(ReadScalar(index));
        set => WriteScalar(index, Scalar(value));
    }

    public void Add(Operand value) => Append(value);

    public void CopyCellToTop(int index)
    {
        int offset = Offset(index);
        if (count >= capacity) throw new InvalidOperationException("Evaluation stack limit.");
        try
        {
            var target = bytes.Span;
            target.Slice(offset, Width).CopyTo(target.Slice(count * Width, Width));
            count++;
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void MoveCellToTop(int index)
    {
        int offset = Offset(index);
        if (index == count - 1) return;
        // Keep a single cell by value while shifting the overlapping suffix.
        // No operand wrapper, heap array or change in stack capacity.
        var value = ReadScalar(index);
        try
        {
            var target = bytes.Span;
            target.Slice(offset + Width, (count - index - 1) * Width).CopyTo(target[offset..]);
            Write(target.Slice((count - 1) * Width, Width), value);
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void RemoveAt(int index)
    {
        int offset = Offset(index);
        try
        {
            var target = bytes.Span;
            target.Slice(offset + Width, (count - index - 1) * Width).CopyTo(target[offset..]);
            CryptographicOperations.ZeroMemory(target.Slice((count - 1) * Width, Width));
            count--;
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Insert(int index, Operand item) => InsertScalar(index, Scalar(item));

    private void InsertScalar(int index, RuntimeCellValue value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if ((uint)index > (uint)count) throw new ArgumentOutOfRangeException(nameof(index));
        if (count >= capacity) throw new InvalidOperationException("Evaluation stack limit.");
        try
        {
            var target = bytes.Span;
            int offset = index * Width;
            target.Slice(offset, (count - index) * Width).CopyTo(target[(offset + Width)..]);
            Write(target.Slice(offset, Width), value);
            count++;
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Clear()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try { CryptographicOperations.ZeroMemory(bytes.Span[..(count * Width)]); count = 0; }
        finally { GC.KeepAlive(bytes); }
    }

    public int IndexOf(Operand item)
    {
        for (int i = 0; i < Count; i++) if (EqualityComparer<Operand>.Default.Equals(this[i], item)) return i;
        return -1;
    }
    public bool Contains(Operand item) => IndexOf(item) >= 0;
    public bool Remove(Operand item)
    {
        int index = IndexOf(item);
        if (index < 0) return false;
        RemoveAt(index);
        return true;
    }
    public void CopyTo(Operand[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (arrayIndex < 0 || arrayIndex > array.Length || Count > array.Length - arrayIndex)
            throw new ArgumentOutOfRangeException(nameof(arrayIndex));
        for (int i = 0; i < Count; i++) array[arrayIndex + i] = this[i];
    }
    public IEnumerator<Operand> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Native-to-native copy avoids materializing a complete managed snapshot.
    public void CopyFrom(IRuntimeStackBacking<Operand> source)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (source is not ConfidentialStackStorage other)
            throw new InvalidOperationException("Incompatible guarded stack backing.");
        if (ReferenceEquals(this, other)) return;
        CopyRangeFrom(other, 0, other.Count);
    }

    internal void CopyRangeFrom(ConfidentialStackStorage other, int start, int next)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (ReferenceEquals(this, other)) throw new InvalidOperationException("Transfer cannot alias source.");
        if (start < 0 || next < 0 || start > other.Count || next > other.Count - start)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (next > capacity) throw new InvalidOperationException("Evaluation stack limit.");
        try
        {
            var target = bytes.Span;
            other.bytes.ReadOnlySpan.Slice(start * Width, next * Width).CopyTo(target);
            if (next < count) CryptographicOperations.ZeroMemory(target.Slice(next * Width, (count - next) * Width));
            count = next;
        }
        finally { GC.KeepAlive(bytes); GC.KeepAlive(other.bytes); }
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
                    BinaryPrimitives.ReadUInt64LittleEndian(cell[1..]), (PortableEventVisibility)cell[9]));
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
        for (int i = 0; i < values.Count; i++) PortableResourceCipher.ValidateVisibility(Scalar(values[i]).Visibility);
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

    public void Append(Operand value) => AppendScalar(Scalar(value));

    internal void AppendScalar(RuntimeCellValue cell)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (count >= capacity) throw new InvalidOperationException("Evaluation stack limit.");
        try
        {
            Write(bytes.Span.Slice(count * Width, Width), cell);
            count++;
        }
        finally { GC.KeepAlive(bytes); }
    }

    // A private typed view over the same storage, not a second stack.
    // It contains no scalar payload and preserves the common kernel's moves.
    private ScalarList? scalarView;
    internal IList<RuntimeCellValue> ScalarView => scalarView ??= new(this);

    private sealed class ScalarList(ConfidentialStackStorage owner) : IList<RuntimeCellValue>, IRuntimeStackMoves
    {
        public int Count => owner.Count;
        public bool IsReadOnly => false;
        public RuntimeCellValue this[int index] { get => owner.ReadScalar(index); set => owner.WriteScalar(index, value); }
        public void Add(RuntimeCellValue value) => owner.AppendScalar(value);
        public void Clear() => owner.Clear();
        public void RemoveAt(int index) => owner.RemoveAt(index);
        public void CopyCellToTop(int index) => owner.CopyCellToTop(index);
        public void MoveCellToTop(int index) => owner.MoveCellToTop(index);
        public int IndexOf(RuntimeCellValue value)
        {
            for (int i = 0; i < Count; i++) if (this[i] == value) return i;
            return -1;
        }
        public bool Contains(RuntimeCellValue value) => IndexOf(value) >= 0;
        public bool Remove(RuntimeCellValue value)
        {
            int index = IndexOf(value);
            if (index < 0) return false;
            RemoveAt(index);
            return true;
        }
        public void Insert(int index, RuntimeCellValue value) => owner.InsertScalar(index, value);
        public void CopyTo(RuntimeCellValue[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            if (arrayIndex < 0 || arrayIndex > array.Length || Count > array.Length - arrayIndex)
                throw new ArgumentOutOfRangeException(nameof(arrayIndex));
            for (int i = 0; i < Count; i++) array[arrayIndex + i] = this[i];
        }
        public IEnumerator<RuntimeCellValue> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        count = 0;
        bytes.Dispose();
    }
}
