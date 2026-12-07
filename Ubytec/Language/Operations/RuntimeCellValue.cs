using Ubytec.Language.Portable;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Operations;

/// <summary>Ordinary scalar payload for both managed profiles. Default denotes
/// a legacy wire cell without a source-level type, not UInt64 or a reference.
/// Type information is attached only at boundaries that establish it.</summary>
internal readonly record struct RuntimeCellValue(PrimitiveType Type, long Bits,
    PortableEventVisibility Visibility = PortableEventVisibility.Public)
{
    internal ulong UnsignedBits => unchecked((ulong)Bits);

    internal static PortableEventVisibility Join(PortableEventVisibility a, PortableEventVisibility b)
    {
        PortableResourceCipher.ValidateVisibility(a);
        PortableResourceCipher.ValidateVisibility(b);
        return a == PortableEventVisibility.Secret || b == PortableEventVisibility.Secret
            ? PortableEventVisibility.Secret : PortableEventVisibility.Public;
    }

    internal RuntimeCellValue Classify(PortableEventVisibility floor) => this with { Visibility = Join(Visibility, floor) };
}

/// <summary>Private, monotonic program-counter label for one speculative turn.
/// Observing a predicate or a potentially faulting input raises the floor
/// even when the result is public or the predicate is false. The owner
/// transfers the label only when the exact prepared turn commits.</summary>
internal sealed class RuntimeControlVisibility(PortableEventVisibility initial)
{
    internal PortableEventVisibility Floor { get; private set; } = initial;
    internal void Observe(RuntimeCellValue value) => Floor = RuntimeCellValue.Join(Floor, value.Visibility);
    internal bool Truth(RuntimeCellValue value)
    {
        Observe(value);
        return value.Bits != 0;
    }
    internal ulong Selector(RuntimeCellValue value)
    {
        Observe(value);
        return value.UnsignedBits;
    }
    internal RuntimeCellValue Classify(RuntimeCellValue value) => value.Classify(Floor);
}

// Optional scalar-only access for admitted storage. This does not admit
// designations or turn an identity into a numeric cell.
internal interface IRuntimeScalarStack
{
    RuntimeCellValue ReadScalar(int index);
    void WriteScalar(int index, RuntimeCellValue value);
}

internal static class RuntimeCellOperand
{
    // Finite immutable public constants, not a value-dependent cache.
    private static readonly Operand PublicFalse = new Operand.Value(new(PrimitiveType.Bool, 0));
    private static readonly Operand PublicTrue = new Operand.Value(new(PrimitiveType.Bool, 1));

    internal static Operand MaterializeScalar(RuntimeCellValue value, bool publicBooleanMemo) =>
        publicBooleanMemo && value.Type == PrimitiveType.Bool && value.Visibility == PortableEventVisibility.Public &&
        value.Bits is 0 or 1 ? (value.Bits == 0 ? PublicFalse : PublicTrue) : new Operand.Value(value);

    // Fixed, lazily initialized tables of immutable public constants.
    // No guest-dependent insertion, no secret lookup, no canonicalization.
    private const int SmallIntegerCount = 256;
    private static Operand[] MakeSmallIntegers(PrimitiveType type)
    {
        var table = new Operand[SmallIntegerCount];
        for (int i = 0; i < table.Length; ++i)
            table[i] = new Operand.Value(new(type, i));
        return table;
    }

    private static class PublicInt64Constants
    {
        internal static readonly Operand[] Values = MakeSmallIntegers(PrimitiveType.Int64);
    }

    private static class PublicUInt64Constants
    {
        internal static readonly Operand[] Values = MakeSmallIntegers(PrimitiveType.UInt64);
    }

    internal static Operand MaterializeArithmeticScalar(RuntimeCellValue value,
        bool publicBooleanMemo, bool publicSmallIntegerMemo)
    {
        if (publicSmallIntegerMemo && value.Visibility == PortableEventVisibility.Public &&
            (ulong)value.Bits < SmallIntegerCount)
        {
            if (value.Type == PrimitiveType.Int64) return PublicInt64Constants.Values[(int)value.Bits];
            if (value.Type == PrimitiveType.UInt64) return PublicUInt64Constants.Values[(int)value.Bits];
        }
        return MaterializeScalar(value, publicBooleanMemo);
    }

    internal static Operand Raw(ulong bits) => Typed(PrimitiveType.Default, bits);
    internal static Operand Typed(PrimitiveType type, ulong bits, PortableEventVisibility visibility = PortableEventVisibility.Public) =>
        new Operand.Value(Cell(type, bits, visibility));

    private static RuntimeCellValue Cell(PrimitiveType type, ulong bits, PortableEventVisibility visibility = PortableEventVisibility.Public) =>
        new(type, unchecked((long)bits), visibility);

    internal static RuntimeCellValue Scalar(Operand operand) => operand is Operand.Value value
        ? value.Content : throw new InvalidOperationException("Scalar cell operation requires an ordinary value, not a designation.");

    internal static bool IsInteger(PrimitiveType type) => type is
        PrimitiveType.SByte or PrimitiveType.Byte or PrimitiveType.Char8 or PrimitiveType.Char16 or
        PrimitiveType.Int16 or PrimitiveType.UInt16 or PrimitiveType.Int32 or PrimitiveType.UInt32 or
        PrimitiveType.Int64 or PrimitiveType.UInt64;

    internal static bool IsUnsignedInteger(PrimitiveType type) => type is
        PrimitiveType.Byte or PrimitiveType.Char8 or PrimitiveType.Char16 or PrimitiveType.UInt16 or
        PrimitiveType.UInt32 or PrimitiveType.UInt64;

    // Intermediate arithmetic remains in the 64-bit cell domain; declared
    // storage and return boundaries canonicalize. Designations pass unchanged.
    internal static Operand CanonicalizeTyped(Operand operand)
    {
        if (operand is not Operand.Value value) return operand;
        ulong original = value.Content.UnsignedBits;
        ulong canonical = Canonical(value.Content.Type, original);
        // Keep the exact immutable operand when no conversion is required.
        // No cache, visibility change, or cross-context interning.
        return canonical == original ? operand : Typed(value.Content.Type, canonical, value.Content.Visibility);
    }

    internal static ulong Bits(Operand operand) => Scalar(operand).UnsignedBits;

    // Result typing is an explicit lowering decision: wire operations produce
    // untyped cells, while source operations preserve the inferred value type.
    internal static Operand Unary(byte opcode, Operand operand, PrimitiveType resultType) =>
        new Operand.Value(UnaryValue(opcode, Scalar(operand), resultType));

    internal static RuntimeCellValue UnaryValue(byte opcode, RuntimeCellValue operand, PrimitiveType resultType)
    {
        ulong bits = operand.UnsignedBits;
        ulong result = opcode switch
        {
            0x25 => unchecked(bits + 1),
            0x26 => unchecked(bits - 1),
            0x27 => unchecked(0UL - bits),
            0x28 => unchecked((long)bits) < 0 ? unchecked(0UL - bits) : bits,
            0x33 => ~bits,
            _ => throw new InvalidDataException("Unsupported scalar unary operation.")
        };
        return Cell(resultType, result, operand.Visibility);
    }

    internal static bool TryBinary(byte opcode, Operand left, Operand right,
        PrimitiveType resultType, out Operand result)
    {
        if (!TryBinaryValue(opcode, Scalar(left), Scalar(right), resultType, out var value))
        {
            result = left;
            return false;
        }
        result = new Operand.Value(value);
        return true;
    }

    internal static bool TryBinaryValue(byte opcode, RuntimeCellValue left, RuntimeCellValue right,
        PrimitiveType resultType, out RuntimeCellValue result)
    {
        if (!ScalarCellOperations.TryBinary(opcode, left.UnsignedBits, right.UnsignedBits, out ulong bits))
        {
            result = left;
            return false;
        }
        result = Cell(resultType, bits, RuntimeCellValue.Join(left.Visibility, right.Visibility));
        return true;
    }

    internal static Operand Power(Operand left, Operand right, PrimitiveType resultType) =>
        new Operand.Value(PowerValue(Scalar(left), Scalar(right), resultType));

    internal static RuntimeCellValue PowerValue(RuntimeCellValue left, RuntimeCellValue right, PrimitiveType resultType) =>
        Cell(resultType, ScalarCellOperations.Power(left.UnsignedBits, right.UnsignedBits),
            RuntimeCellValue.Join(left.Visibility, right.Visibility));

    // Stack adaptation for admitted wire operations. Read both operands before
    // mutating the stack; an arithmetic trap leaves the operand stack intact.
    internal static bool IsScalar(byte opcode) => opcode is >= 0x20 and <= 0x2A or >= 0x30 and <= 0x36 or >= 0x40 and <= 0x49;
    internal static bool IsUnary(byte opcode) => opcode is 0x25 or 0x26 or 0x27 or 0x28 or 0x33;

    internal static bool TryApplyScalar(IList<Operand> stack, byte opcode, PrimitiveType resultType,
        bool publicBooleanMemo = false)
    {
        if (stack.Count < (IsUnary(opcode) ? 1 : 2))
            throw new InvalidOperationException("Evaluation stack underflow.");
        if (stack is IRuntimeScalarStack native)
        {
            int top = stack.Count - 1;
            if (IsUnary(opcode))
            {
                native.WriteScalar(top, UnaryValue(opcode, native.ReadScalar(top), resultType));
                return true;
            }
            if (!TryBinaryValue(opcode, native.ReadScalar(top - 1), native.ReadScalar(top), resultType, out var value))
                return false;
            native.WriteScalar(top - 1, value);
            stack.RemoveAt(top);
            return true;
        }
        if (IsUnary(opcode))
        {
            stack[^1] = Unary(opcode, stack[^1], resultType);
            return true;
        }
        if (!TryBinaryValue(opcode, Scalar(stack[^2]), Scalar(stack[^1]), resultType, out var result))
            return false;
        stack.RemoveAt(stack.Count - 1);
        stack[^1] = MaterializeScalar(result, publicBooleanMemo);
        return true;
    }

    internal static ulong? ProjectBits(Operand? operand) => operand is null ? null : Bits(operand);

    internal static ulong Canonical(PrimitiveType type, ulong value) => type switch
    {
        PrimitiveType.Bool => value == 0 ? 0UL : 1UL,
        PrimitiveType.Byte or PrimitiveType.Char8 => (byte)value,
        PrimitiveType.SByte => unchecked((ulong)(long)(sbyte)value),
        PrimitiveType.UInt16 or PrimitiveType.Char16 => (ushort)value,
        PrimitiveType.Int16 => unchecked((ulong)(long)(short)value),
        PrimitiveType.UInt32 => (uint)value,
        PrimitiveType.Int32 => unchecked((ulong)(long)(int)value),
        PrimitiveType.Int64 or PrimitiveType.UInt64 => value,
        _ => throw new InvalidDataException("Not a scalar cell type.")
    };

    internal static bool TryEnterBlock(IList<Operand> stack, RuntimeBlockContract contract)
    {
        if (contract.Inputs is not { } inputs) return true;
        int first = stack.Count - inputs.Count;
        if (first < 0) throw new InvalidOperationException("Block input underflow.");
        // Preserve the admitted wire conversion order. The surrounding turn
        // owns publication; no conversion touches live storage.
        for (int i = 0; i < inputs.Count; i++)
        {
            if (stack is IRuntimeScalarStack native)
            {
                if (!TryConvertValue(native.ReadScalar(first + i), inputs[i], contract.Checked, out var scalar)) return false;
                native.WriteScalar(first + i, scalar);
            }
            else
            {
                if (!TryConvert(stack[first + i], inputs[i], contract.Checked, out var value)) return false;
                stack[first + i] = value;
            }
        }
        return true;
    }

    internal static bool TryExitBlock(IList<Operand> stack, RuntimeBlockContract contract)
    {
        if (contract.Result == PrimitiveType.Void) return true;
        if (stack.Count == 0) throw new InvalidOperationException("Block result underflow.");
        if (stack is IRuntimeScalarStack native)
        {
            int top = stack.Count - 1;
            if (!TryConvertValue(native.ReadScalar(top), contract.Result, contract.Checked, out var scalar)) return false;
            native.WriteScalar(top, scalar);
            return true;
        }
        if (!TryConvert(stack[^1], contract.Result, contract.Checked, out var value)) return false;
        stack[^1] = value;
        return true;
    }

    internal static bool TryConvert(Operand operand, PrimitiveType type, bool check, out Operand converted)
    {
        if (!TryConvertValue(Scalar(operand), type, check, out var value))
        {
            converted = operand;
            return false;
        }
        converted = value == Scalar(operand) ? operand : new Operand.Value(value);
        return true;
    }

    internal static bool TryConvertValue(RuntimeCellValue operand, PrimitiveType type, bool check, out RuntimeCellValue converted)
    {
        ulong original = operand.UnsignedBits;
        ulong bits = Canonical(type, original);
        if (check && original != bits)
        {
            converted = operand;
            return false;
        }
        converted = Cell(type, bits, operand.Visibility);
        return true;
    }
}
