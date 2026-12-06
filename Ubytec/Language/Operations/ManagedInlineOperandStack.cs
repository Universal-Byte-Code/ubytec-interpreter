using System.Collections;
using System.Runtime.InteropServices;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Ubytec.Language.Portable;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Operations;

// Experimental managed hybrid backing. Public ordinary cells reside inline;
// identities, aggregate operands and nonpublic cells retain their exact
// reference representation. This is not guarded or encrypted storage.
// The closed typed runtime attaches this backing only by experimental opt-in.
internal sealed class ManagedInlineOperandStack : IRuntimeDifferentialStack<Operand>, IRuntimeScalarStack, IRuntimeStackMoves
{
    private readonly record struct Slot(RuntimeCellValue Scalar, Operand? Reference)
    {
        internal static Slot From(Operand operand, bool preservePublicReference)
        {
            ArgumentNullException.ThrowIfNull(operand);
            return !preservePublicReference && operand is Operand.Value value && value.Content.Visibility == PortableEventVisibility.Public
                ? new(value.Content, null) : new(default, operand);
        }

        internal static Slot FromScalar(RuntimeCellValue value) =>
            value.Visibility == PortableEventVisibility.Public
                ? new(value, null) : new(default, new Operand.Value(value));

        internal RuntimeCellValue ReadScalar() =>
            Reference is null ? Scalar : RuntimeCellOperand.Scalar(Reference);

        internal Operand Materialize() => Reference ?? new Operand.Value(Scalar);

        internal bool Matches(Operand operand) =>
            Reference is null
                ? operand is Operand.Value value && value.Content == Scalar
                : EqualityComparer<Operand>.Default.Equals(Reference, operand);
    }

    private readonly List<Slot> slots;
    private readonly bool preservePublicReference;

    internal ManagedInlineOperandStack(int capacity = 0, bool preservePublicReference = false)
    {
        slots = new(capacity);
        this.preservePublicReference = preservePublicReference;
    }

    public int Count => slots.Count;
    public bool IsReadOnly => false;
    public Operand this[int index]
    {
        get => slots[index].Materialize();
        set => slots[index] = Slot.From(value, preservePublicReference);
    }

    public RuntimeCellValue ReadScalar(int index) => slots[index].ReadScalar();
    public void WriteScalar(int index, RuntimeCellValue value) => slots[index] = Slot.FromScalar(value);
    // Concrete arithmetic entry point: one bounds check for the required
    // extent, no IList/IRuntimeScalarStack dispatch and no intermediate
    // copies of the hybrid slot. Never keep a span across a list resize.
    internal bool TryApplyScalar(byte opcode, PrimitiveType resultType)
    {
        bool unary = RuntimeCellOperand.IsUnary(opcode);
        int count = slots.Count;
        if (count < (unary ? 1 : 2))
            throw new InvalidOperationException("Evaluation stack underflow.");
        var span = CollectionsMarshal.AsSpan(slots);
        int top = count - 1;
        if (unary)
        {
            span[top] = Slot.FromScalar(RuntimeCellOperand.UnaryValue(opcode,
                span[top].ReadScalar(), resultType));
            return true;
        }
        if (!RuntimeCellOperand.TryBinaryValue(opcode, span[top - 1].ReadScalar(),
                span[top].ReadScalar(), resultType, out var value))
            return false;
        span[top - 1] = Slot.FromScalar(value);
        slots.RemoveAt(top);
        return true;
    }

    public void EnsureCapacity(int capacity) => slots.EnsureCapacity(capacity);
    public void RemoveSuffix(int count) => slots.RemoveRange(slots.Count - count, count);
    public void RotateSuffix(int depth, int count)
    {
        int start = slots.Count - depth;
        // The admitted differential receipts rotate one or two original
        // cells. Shift the overlapping remainder once, not once per cell.
        // List indexer writes also invalidate any existing enumerator.
        if (depth >= 2 && depth <= slots.Count && count is 1 or 2 && count < depth)
        {
            var suffix = CollectionsMarshal.AsSpan(slots).Slice(start, depth);
            var first = suffix[0];
            if (count == 1)
            {
                suffix[1..].CopyTo(suffix);
                slots[slots.Count - 1] = first;
            }
            else
            {
                var second = suffix[1];
                suffix[2..].CopyTo(suffix);
                slots[slots.Count - 2] = first;
                slots[slots.Count - 1] = second;
            }
            return;
        }
        // Preserve the existing generic movement behavior for other shapes.
        for (int i = 0; i < count; ++i) MoveCellToTop(start);
    }

    public void AppendPublicScalar(RuntimeCellValue value)
    {
        if (value.Visibility != PortableEventVisibility.Public)
            throw new InvalidOperationException("Inline scalar receipt requires public visibility.");
        slots.Add(Slot.FromScalar(value));
    }

    public void Append(Operand value) => slots.Add(Slot.From(value, preservePublicReference));
    public void Add(Operand value) => Append(value);
    public void CopyCellToTop(int index) => slots.Add(slots[index]);
    public void MoveCellToTop(int index)
    {
        var slot = slots[index];
        if (index == slots.Count - 1) return;
        slots.RemoveAt(index);
        slots.Add(slot);
    }

    public void Clear() => slots.Clear();
    public void Insert(int index, Operand value) => slots.Insert(index, Slot.From(value, preservePublicReference));
    public void RemoveAt(int index) => slots.RemoveAt(index);
    public int IndexOf(Operand value)
    {
        for (int i = 0; i < slots.Count; ++i)
            if (slots[i].Matches(value)) return i;
        return -1;
    }

    public bool Contains(Operand value) => IndexOf(value) >= 0;
    public bool Remove(Operand value)
    {
        int index = IndexOf(value);
        if (index < 0) return false;
        RemoveAt(index);
        return true;
    }

    public void CopyTo(Operand[] array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (index < 0 || index > array.Length || Count > array.Length - index)
            throw new ArgumentOutOfRangeException(nameof(index));
        for (int i = 0; i < Count; ++i) array[index + i] = this[i];
    }

    public IEnumerator<Operand> GetEnumerator()
    {
        foreach (var slot in slots) yield return slot.Materialize();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public List<Operand> Snapshot()
    {
        var snapshot = new List<Operand>(Count);
        foreach (var slot in slots) snapshot.Add(slot.Materialize());
        return snapshot;
    }

    public void Replace(IReadOnlyList<Operand> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (ReferenceEquals(this, values)) return;
        if (values is ManagedInlineOperandStack other)
        {
            CopyFrom(other);
            return;
        }
        // Capture the source before mutating this stack in case it is a
        // read-only projection of the same backing.
        var replacement = new List<Slot>(values.Count);
        for (int i = 0; i < values.Count; ++i) replacement.Add(Slot.From(values[i], preservePublicReference));
        slots.Clear();
        slots.AddRange(replacement);
    }

    public void CopyFrom(IRuntimeStackBacking<Operand> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ReferenceEquals(this, source)) return;
        if (source is not ManagedInlineOperandStack other)
        {
            Replace(source.Snapshot());
            return;
        }
        slots.Clear();
        slots.AddRange(other.slots);
    }
}
