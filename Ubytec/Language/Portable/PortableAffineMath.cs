using System.Runtime.CompilerServices;

namespace Ubytec.Language.Portable;

// Shared coordinate algebra. Exact unsigned placement is used for
// causal dimensions. Modular placement is used only for lossless
// residual coding, where every observed coordinate is verified.
// Never use a modular residual as evidence of causal ordering.
internal static class PortableAffineMath
{
    internal static ulong Gcd(ulong a, ulong b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Distance(ulong a, ulong b) => a >= b ? a - b : b - a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsFiniteProgression(ulong first, ulong last, ulong step) =>
        first <= last && (first == last || (step != 0 && (last - first) % step == 0));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryNormalize(ulong anchor, ulong scale, ulong dimension, out ulong coordinate)
    {
        coordinate = 0;
        if (scale == 0 || dimension < anchor) return false;
        ulong delta = dimension - anchor;
        if (delta % scale != 0) return false;
        coordinate = delta / scale;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong AdvanceChecked(ulong anchor, ulong stride, ulong index) =>
        checked(anchor + stride * index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong AdvanceModular(ulong anchor, ulong stride, ulong index) =>
        unchecked(anchor + stride * index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ResidualModular(ulong value, ulong anchor) => unchecked(value - anchor);

    // Nonnegative PC placement is the unit-stride finite interval case.
    // Unsigned comparison rejects coordinates on either side of the range.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ContainsUnitInterval(int start, int end, int coordinate) =>
        coordinate >= start && coordinate < end;

    // Exact quotient and phase. The caller must supply a positive period.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong SplitPeriod(ulong offset, int period, out int phase)
    {
        ulong quotient = offset / (ulong)period;
        phase = (int)(offset % (ulong)period);
        return quotient;
    }
}
