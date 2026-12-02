namespace Ubytec.Language.Portable;

// Finite occupied arithmetic progression. First and Last are inclusive
// occupied coordinates, not arbitrary bounds. Singleton step is canonical 1.
internal readonly record struct PortableFiniteProgression
{
    internal ulong First { get; }
    internal ulong Last { get; }
    internal ulong Step { get; }
    internal UInt128 Count => (UInt128)((Last - First) / Step) + 1;

    internal PortableFiniteProgression(ulong first, ulong last, ulong step)
    {
        if (step == 0 || last < first || (last - first) % step != 0)
            throw new ArgumentException("Invalid finite progression.");
        First = first; Last = last; Step = first == last ? 1 : step;
    }

    private static ulong Gcd(ulong a, ulong b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    private static ulong Mod(Int128 value, ulong modulus)
    {
        Int128 r = value % modulus;
        return (ulong)(r < 0 ? r + modulus : r);
    }

    // Extended Euclid on coprime unsigned 64-bit operands. Signed
    // coefficients and their recurrence intermediates fit Int128.
    private static ulong Inverse(ulong value, ulong modulus)
    {
        ulong a = modulus, b = value % modulus;
        Int128 x = 0, y = 1;
        while (b != 0)
        {
            ulong q = a / b;
            (a, b) = (b, a % b);
            (x, y) = (y, checked(x - (Int128)q * y));
        }
        if (a != 1) throw new InvalidOperationException("Non-coprime CRT inverse.");
        return Mod(x, modulus);
    }

    internal PortableFiniteProgression? Intersect(PortableFiniteProgression other)
    {
        ulong lo = Math.Max(First, other.First);
        ulong hi = Math.Min(Last, other.Last);
        if (lo > hi) return null;
        if (First == Last)
            return (First - other.First) % other.Step == 0 ? this : null;
        if (other.First == other.Last)
            return (other.First - First) % Step == 0 ? other : null;

        // Equal steps need only a residue test. lo and hi are
        // occupied endpoints of the same residue when compatible.
        if (Step == other.Step)
            return First % Step == other.First % Step ? new(lo, hi, Step) : null;

        ulong g = Gcd(Step, other.Step);
        Int128 delta = (Int128)other.First - First;
        if (delta % g != 0) return null;
        ulong q = other.Step / g;
        ulong k = q == 1 ? 0 : (ulong)(((UInt128)Mod(delta / g, q) *
            Inverse(Step / g, q)) % q);
        UInt128 period = (UInt128)Step * q;
        // The product plus First fits UInt128: each factor is <= 2^64-1.
        UInt128 z = ((UInt128)First + (UInt128)Step * k) % period;
        if (z < lo)
        {
            UInt128 diff = lo - z;
            UInt128 cycles = diff / period + (diff % period == 0 ? 0U : 1U);
            z += cycles * period;
        }
        if (z > hi) return null;
        UInt128 last = z + ((hi - z) / period) * period;
        // A period wider than the finite domain cannot have two
        // occupied points. Collapse before narrowing to ulong.
        return new((ulong)z, (ulong)last, z == last ? 1 : checked((ulong)period));
    }

    internal static PortableFiniteProgression FromRun(PortableSymbolicCausalBoundary state,
        PortableCausalBoundary.UniformInterval run) =>
        new(checked((ulong)(run.Start * state.Stride + state.Residue)),
            checked((ulong)((run.End - 1) * state.Stride + state.Residue)), state.Stride);
}
