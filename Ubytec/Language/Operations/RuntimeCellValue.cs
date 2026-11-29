using Ubytec.Language.Portable;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Operations;

/// <summary>Ordinary scalar payload for both managed profiles. Default denotes
/// a legacy wire cell without a source-level type, not UInt64 or a reference.
/// Type information is attached only at boundaries that establish it.</summary>
internal sealed record RuntimeCellValue(PrimitiveType Type, long Bits)
{
    internal ulong UnsignedBits => unchecked((ulong)Bits);
}

internal static class RuntimeCellOperand
{
    internal static Operand Raw(ulong bits) => Typed(PrimitiveType.Default, bits);
    internal static Operand Typed(PrimitiveType type, ulong bits) =>
        new Operand.Value(new RuntimeCellValue(type, unchecked((long)bits)));

    internal static bool IsInteger(PrimitiveType type) => type is
        PrimitiveType.SByte or PrimitiveType.Byte or PrimitiveType.Char8 or PrimitiveType.Char16 or
        PrimitiveType.Int16 or PrimitiveType.UInt16 or PrimitiveType.Int32 or PrimitiveType.UInt32 or
        PrimitiveType.Int64 or PrimitiveType.UInt64;

    internal static bool IsUnsignedInteger(PrimitiveType type) => type is
        PrimitiveType.Byte or PrimitiveType.Char8 or PrimitiveType.Char16 or PrimitiveType.UInt16 or
        PrimitiveType.UInt32 or PrimitiveType.UInt64;

    // Intermediate arithmetic remains in the 64-bit cell domain; declared
    // storage and return boundaries canonicalize. Designations pass unchanged.
    internal static Operand CanonicalizeTyped(Operand operand) => operand is Operand.Value value
        ? Typed(value.Content.Type, Canonical(value.Content.Type, value.Content.UnsignedBits))
        : operand;

    internal static ulong Bits(Operand operand) => operand is Operand.Value value
        ? value.Content.UnsignedBits
        : throw new InvalidOperationException("Scalar cell operation requires an ordinary value, not a designation.");

    // Result typing is an explicit lowering decision: wire operations produce
    // untyped cells, while source operations preserve the inferred value type.
    internal static Operand Unary(byte opcode, Operand operand, PrimitiveType resultType)
    {
        ulong bits = Bits(operand);
        ulong result = opcode switch
        {
            0x25 => unchecked(bits + 1),
            0x26 => unchecked(bits - 1),
            0x27 => unchecked(0UL - bits),
            0x28 => unchecked((long)bits) < 0 ? unchecked(0UL - bits) : bits,
            0x33 => ~bits,
            _ => throw new InvalidDataException("Unsupported scalar unary operation.")
        };
        return Typed(resultType, result);
    }

    internal static bool TryBinary(byte opcode, Operand left, Operand right,
        PrimitiveType resultType, out Operand result)
    {
        if (!ScalarCellOperations.TryBinary(opcode, Bits(left), Bits(right), out ulong bits))
        {
            result = left;
            return false;
        }
        result = Typed(resultType, bits);
        return true;
    }

    internal static Operand Power(Operand left, Operand right, PrimitiveType resultType) =>
        Typed(resultType, ScalarCellOperations.Power(Bits(left), Bits(right)));

    // Stack adaptation for admitted wire operations. Read both operands before
    // mutating the stack; an arithmetic trap leaves the operand stack intact.
    internal static bool IsScalar(byte opcode) => opcode is >= 0x20 and <= 0x2A or >= 0x30 and <= 0x36 or >= 0x40 and <= 0x49;
    internal static bool IsUnary(byte opcode) => opcode is 0x25 or 0x26 or 0x27 or 0x28 or 0x33;

    internal static bool TryApplyScalar(IList<Operand> stack, byte opcode, PrimitiveType resultType)
    {
        if (stack.Count < (IsUnary(opcode) ? 1 : 2))
            throw new InvalidOperationException("Evaluation stack underflow.");
        if (IsUnary(opcode))
        {
            stack[^1] = Unary(opcode, stack[^1], resultType);
            return true;
        }
        if (!TryBinary(opcode, stack[^2], stack[^1], resultType, out var result))
            return false;
        stack.RemoveAt(stack.Count - 1);
        stack[^1] = result;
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
            if (!TryConvert(stack[first + i], inputs[i], contract.Checked, out var value)) return false;
            stack[first + i] = value;
        }
        return true;
    }

    internal static bool TryExitBlock(IList<Operand> stack, RuntimeBlockContract contract)
    {
        if (contract.Result == PrimitiveType.Void) return true;
        if (stack.Count == 0) throw new InvalidOperationException("Block result underflow.");
        if (!TryConvert(stack[^1], contract.Result, contract.Checked, out var value)) return false;
        stack[^1] = value;
        return true;
    }

    internal static bool TryConvert(Operand operand, PrimitiveType type, bool check, out Operand converted)
    {
        ulong original = Bits(operand);
        ulong bits = Canonical(type, original);
        if (check && original != bits)
        {
            converted = operand;
            return false;
        }
        converted = Typed(type, bits);
        return true;
    }
}
