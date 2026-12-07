namespace Ubytec.Language.Operations;

/// <summary>Shared integer-cell arithmetic used by managed execution profiles.
/// A false result denotes an arithmetic trap; no host divide is attempted.</summary>
internal static class ScalarCellOperations
{
    internal static bool TryBinary(byte op, ulong left, ulong right, out ulong result)
    {
        long l = unchecked((long)left), r = unchecked((long)right);
        if ((op is 0x23 or 0x24 or 0x29 or 0x2A) && right == 0 ||
            (op is 0x23 or 0x24) && l == long.MinValue && r == -1)
        {
            result = 0;
            return false;
        }
        static ulong Bool(bool value) => value ? 1UL : 0UL;
        result = op switch
        {
            0x20 => unchecked(left + right), 0x21 => unchecked(left - right), 0x22 => unchecked(left * right),
            0x23 => unchecked((ulong)(l / r)), 0x24 => unchecked((ulong)(l % r)),
            0x29 => left / right, 0x2A => left % right,
            0x30 => left & right, 0x31 => left | right, 0x32 => left ^ right,
            0x34 => left << (int)(right & 63), 0x35 => unchecked((ulong)(l >> (int)(right & 63))),
            0x36 => left >> (int)(right & 63),
            0x40 => Bool(left == right), 0x41 => Bool(left != right),
            0x42 => Bool(l < r), 0x43 => Bool(l <= r), 0x44 => Bool(l > r), 0x45 => Bool(l >= r),
            0x46 => Bool(left < right), 0x47 => Bool(left <= right), 0x48 => Bool(left > right), 0x49 => Bool(left >= right),
            _ => throw new InvalidDataException("Unsupported private operation.")
        };
        return true;
    }

    internal static ulong Power(ulong value, ulong exponent)
    {
        ulong result = 1;
        while (exponent != 0)
        {
            if ((exponent & 1) != 0) result = unchecked(result * value);
            value = unchecked(value * value);
            exponent >>= 1;
        }
        return result;
    }
}
