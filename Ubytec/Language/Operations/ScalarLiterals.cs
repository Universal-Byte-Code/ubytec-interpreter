using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Ubytec.Language.Exceptions;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>Source literal grammar and exact integer decoding shared by scalar consumers.</summary>
internal static class ScalarLiterals
{
    internal const string IntegerPattern = @"(?:0[xX][0-9a-fA-F]+(?:_[0-9a-fA-F]+)*|0[bB][01]+(?:_[01]+)*|[0-9]+(?:_[0-9]+)*)(?:[uU][lL]|[lL][uU]|[uU]|[lL])?(?![A-Za-z0-9_])";
    internal const string CharacterPattern = @"'(?:\\.|[^'\\\r\n])'";
    private static readonly Regex Integer = new(@"\A(?<sign>[+-]?)(?<digits>0[xX][0-9a-fA-F]+(?:_[0-9a-fA-F]+)*|0[bB][01]+(?:_[01]+)*|[0-9]+(?:_[0-9]+)*)(?<suffix>[uU][lL]|[lL][uU]|[uU]|[lL])?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Character = new(@"\A" + CharacterPattern + @"\z", RegexOptions.CultureInvariant);

    internal static bool IsInteger(string source) => Integer.IsMatch(source);
    internal static bool IsCharacter(string source) => Character.IsMatch(source);
    internal static bool IsBoolean(string source) => source.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        source.Equals("false", StringComparison.OrdinalIgnoreCase);

    internal static PrimitiveType? ExplicitIntegerType(string source)
    {
        var match = Integer.Match(source);
        if (!match.Success) return null;
        string suffix = match.Groups["suffix"].Value.ToUpperInvariant();
        return suffix.Contains('U') ? PrimitiveType.UInt64 : suffix == "L" ? PrimitiveType.Int64 : null;
    }

    private static (BigInteger Value, int Radix, PrimitiveType? ExplicitType) Decode(string source)
    {
        var match = Integer.Match(source);
        if (!match.Success) throw Invalid(source);
        string digits = match.Groups["digits"].Value.Replace("_", "");
        int radix = digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 16 :
            digits.StartsWith("0b", StringComparison.OrdinalIgnoreCase) ? 2 : 10;
        BigInteger value = 0;
        foreach (char ch in radix == 10 ? digits : digits[2..])
        {
            int digit = ch is >= '0' and <= '9' ? ch - '0' : char.ToUpperInvariant(ch) - 'A' + 10;
            value = value * radix + digit;
        }
        if (match.Groups["sign"].Value == "-") value = -value;
        var type = ExplicitIntegerType(source);
        if (type == PrimitiveType.UInt64 && (value < 0 || value > ulong.MaxValue) ||
            type == PrimitiveType.Int64 && (value < long.MinValue || value > long.MaxValue))
            throw Invalid(source);
        return (value, radix, type);
    }

    internal static long Cell(string source)
    {
        if (IsBoolean(source)) return source.Equals("true", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (IsCharacter(source)) return CharacterValue(source);
        var (value, _, _) = Decode(source);
        if (value < long.MinValue || value > ulong.MaxValue) throw Invalid(source);
        return value < 0 ? (long)value : unchecked((long)(ulong)value);
    }

    internal static ulong TypedSharedCell(string source, PrimitiveType type)
    {
        if (type == PrimitiveType.Bool)
            return IsBoolean(source) ? unchecked((ulong)Cell(source)) : throw Invalid(source);
        if (type is PrimitiveType.Char8 or PrimitiveType.Char16)
        {
            char ch = CharacterValue(source);
            if (type == PrimitiveType.Char8 && ch > byte.MaxValue) throw Invalid(source);
            return ch;
        }
        var (value, _, explicitType) = Decode(source);
        if (type == PrimitiveType.UInt64 && explicitType != PrimitiveType.UInt64 ||
            explicitType.HasValue && explicitType.Value != type) throw Invalid(source);
        (BigInteger Min, BigInteger Max) bounds = type switch
        {
            PrimitiveType.SByte => (sbyte.MinValue, sbyte.MaxValue),
            PrimitiveType.Byte => (byte.MinValue, byte.MaxValue),
            PrimitiveType.Int16 => (short.MinValue, short.MaxValue),
            PrimitiveType.UInt16 => (ushort.MinValue, ushort.MaxValue),
            PrimitiveType.Int32 => (int.MinValue, int.MaxValue),
            PrimitiveType.UInt32 => (uint.MinValue, uint.MaxValue),
            PrimitiveType.Int64 => (long.MinValue, long.MaxValue),
            PrimitiveType.UInt64 => (ulong.MinValue, ulong.MaxValue),
            _ => throw Invalid(source)
        };
        if (value < bounds.Min || value > bounds.Max) throw Invalid(source);
        return value < 0 ? unchecked((ulong)(long)value) : (ulong)value;
    }

    internal static char CharacterValue(string source)
    {
        if (!IsCharacter(source)) throw Invalid(source);
        if (source.Length == 3) return source[1];
        return source[2] switch
        {
            '0' => '\0', 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b',
            'f' => '\f', 'v' => '\v', 'a' => '\a', '\\' => '\\', '\'' => '\'', '"' => '"',
            _ => throw Invalid(source)
        };
    }

    // Legacy byte-list PUSH retains the original byte representation of short
    // binary operands. All other consumers see the same mathematical integer.
    internal static ValueType Operand(string source)
    {
        var (value, radix, type) = Decode(source);
        if (type == PrimitiveType.UInt64) return (ulong)value;
        if (type == PrimitiveType.Int64) return (long)value;
        if (radix == 2 && value >= byte.MinValue && value <= byte.MaxValue) return (byte)value;
        if (radix == 10 && value >= short.MinValue && value <= short.MaxValue) return (short)value;
        if (value >= int.MinValue && value <= int.MaxValue) return (int)value;
        if (value >= long.MinValue && value <= long.MaxValue) return (long)value;
        if (value >= ulong.MinValue && value <= ulong.MaxValue) return (ulong)value;
        return value;
    }

    private static SyntaxException Invalid(string source) =>
        new(0xBAD062, $"Invalid or out-of-range scalar literal '{source}'.");
}
