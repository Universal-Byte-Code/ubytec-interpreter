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

    internal static ulong Bits(Operand operand) => operand is Operand.Value value
        ? value.Content.UnsignedBits
        : throw new InvalidOperationException("Scalar cell operation requires an ordinary value, not a designation.");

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
