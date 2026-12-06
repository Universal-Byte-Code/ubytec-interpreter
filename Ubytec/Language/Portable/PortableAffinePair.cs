using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

// Affine transformations of a two-cell public integer suffix over Z/(2^64).
// This is value algebra only: it is not evidence of causal ordering,
// ownership, or a scheduler/ledger admission.
internal readonly record struct PortableAffinePair(
    PortableAffinePair.Form X, PortableAffinePair.Form Y)
{
    internal readonly record struct Form(ulong X, ulong Y, ulong Constant)
    {
        internal bool IsConstant => X == 0 && Y == 0;
        internal ulong Evaluate(ulong x, ulong y) => unchecked(X * x + Y * y + Constant);
        internal Form Add(Form other) => new(unchecked(X + other.X),
            unchecked(Y + other.Y), unchecked(Constant + other.Constant));
        internal Form Scale(ulong k) => new(unchecked(k * X), unchecked(k * Y),
            unchecked(k * Constant));
        internal Form Subtract(Form other) => Add(other.Scale(ulong.MaxValue));
        internal bool TryMultiply(Form other, out Form result)
        {
            if (IsConstant) { result = other.Scale(Constant); return true; }
            if (other.IsConstant) { result = Scale(other.Constant); return true; }
            result = default;
            return false;
        }
        internal Form Substitute(PortableAffinePair inner) =>
            inner.X.Scale(X).Add(inner.Y.Scale(Y)).Add(new(0, 0, Constant));
    }

    internal static PortableAffinePair Identity => new(new(1, 0, 0), new(0, 1, 0));
    // Outer after inner. Order is significant for coupled recurrences.
    internal PortableAffinePair Compose(PortableAffinePair inner) =>
        new(X.Substitute(inner), Y.Substitute(inner));

    internal PortableAffinePair Power(ulong iterations)
    {
        var result = Identity;
        var power = this;
        while (iterations != 0)
        {
            if ((iterations & 1) != 0) result = power.Compose(result);
            power = power.Compose(power);
            iterations >>= 1;
        }
        return result;
    }

    internal (ulong X, ulong Y) Apply(ulong x, ulong y) =>
        (X.Evaluate(x, y), Y.Evaluate(x, y));

    internal readonly record struct Cycle(int Period, int PeakCells,
        int ArithmeticOperations, PrimitiveType? Type, PortableAffinePair Transform);
}
