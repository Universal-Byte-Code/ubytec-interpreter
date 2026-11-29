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
}
