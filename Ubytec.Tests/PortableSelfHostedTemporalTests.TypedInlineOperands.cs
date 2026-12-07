using System.Runtime.InteropServices;
using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.Model;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    // One independently identifiable case per admitted primitive/opcode pair.
    // The test data is also derived in conformance.py; that gate checks the
    // exact minimum number of cases. No timing or opt-in environment guard.
    public static IEnumerable<object[]> ScalarInlineTypedWidthCases()
    {
        yield return [PrimitiveType.Char8, "add", 2, PrimitiveType.Char8, 9UL];
        yield return [PrimitiveType.Char8, "sub", 2, PrimitiveType.Char8, 3UL];
        yield return [PrimitiveType.Char8, "mul", 2, PrimitiveType.Char8, 18UL];
        yield return [PrimitiveType.Char8, "div", 2, PrimitiveType.Char8, 2UL];
        yield return [PrimitiveType.Char8, "mod", 2, PrimitiveType.Char8, 0UL];
        yield return [PrimitiveType.Char8, "inc", 1, PrimitiveType.Char8, 7UL];
        yield return [PrimitiveType.Char8, "dec", 1, PrimitiveType.Char8, 5UL];
        yield return [PrimitiveType.Char8, "neg", 1, PrimitiveType.Char8, 250UL];
        yield return [PrimitiveType.Char8, "abs", 1, PrimitiveType.Char8, 6UL];
        yield return [PrimitiveType.Char8, "udiv", 2, PrimitiveType.Char8, 2UL];
        yield return [PrimitiveType.Char8, "umod", 2, PrimitiveType.Char8, 0UL];
        yield return [PrimitiveType.Char8, "and", 2, PrimitiveType.Char8, 2UL];
        yield return [PrimitiveType.Char8, "or", 2, PrimitiveType.Char8, 7UL];
        yield return [PrimitiveType.Char8, "xor", 2, PrimitiveType.Char8, 5UL];
        yield return [PrimitiveType.Char8, "not", 1, PrimitiveType.Char8, 249UL];
        yield return [PrimitiveType.Char8, "shl", 2, PrimitiveType.Char8, 48UL];
        yield return [PrimitiveType.Char8, "shr", 2, PrimitiveType.Char8, 0UL];
        yield return [PrimitiveType.Char8, "lshr", 2, PrimitiveType.Char8, 0UL];
        yield return [PrimitiveType.Char8, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char8, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char8, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char8, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char8, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char8, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char8, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char8, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char8, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char8, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char16, "add", 2, PrimitiveType.Char16, 9UL];
        yield return [PrimitiveType.Char16, "sub", 2, PrimitiveType.Char16, 3UL];
        yield return [PrimitiveType.Char16, "mul", 2, PrimitiveType.Char16, 18UL];
        yield return [PrimitiveType.Char16, "div", 2, PrimitiveType.Char16, 2UL];
        yield return [PrimitiveType.Char16, "mod", 2, PrimitiveType.Char16, 0UL];
        yield return [PrimitiveType.Char16, "inc", 1, PrimitiveType.Char16, 7UL];
        yield return [PrimitiveType.Char16, "dec", 1, PrimitiveType.Char16, 5UL];
        yield return [PrimitiveType.Char16, "neg", 1, PrimitiveType.Char16, 65530UL];
        yield return [PrimitiveType.Char16, "abs", 1, PrimitiveType.Char16, 6UL];
        yield return [PrimitiveType.Char16, "udiv", 2, PrimitiveType.Char16, 2UL];
        yield return [PrimitiveType.Char16, "umod", 2, PrimitiveType.Char16, 0UL];
        yield return [PrimitiveType.Char16, "and", 2, PrimitiveType.Char16, 2UL];
        yield return [PrimitiveType.Char16, "or", 2, PrimitiveType.Char16, 7UL];
        yield return [PrimitiveType.Char16, "xor", 2, PrimitiveType.Char16, 5UL];
        yield return [PrimitiveType.Char16, "not", 1, PrimitiveType.Char16, 65529UL];
        yield return [PrimitiveType.Char16, "shl", 2, PrimitiveType.Char16, 48UL];
        yield return [PrimitiveType.Char16, "shr", 2, PrimitiveType.Char16, 0UL];
        yield return [PrimitiveType.Char16, "lshr", 2, PrimitiveType.Char16, 0UL];
        yield return [PrimitiveType.Char16, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char16, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char16, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char16, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char16, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char16, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char16, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char16, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Char16, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Char16, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Byte, "add", 2, PrimitiveType.Byte, 9UL];
        yield return [PrimitiveType.Byte, "sub", 2, PrimitiveType.Byte, 3UL];
        yield return [PrimitiveType.Byte, "mul", 2, PrimitiveType.Byte, 18UL];
        yield return [PrimitiveType.Byte, "div", 2, PrimitiveType.Byte, 2UL];
        yield return [PrimitiveType.Byte, "mod", 2, PrimitiveType.Byte, 0UL];
        yield return [PrimitiveType.Byte, "inc", 1, PrimitiveType.Byte, 7UL];
        yield return [PrimitiveType.Byte, "dec", 1, PrimitiveType.Byte, 5UL];
        yield return [PrimitiveType.Byte, "neg", 1, PrimitiveType.Byte, 250UL];
        yield return [PrimitiveType.Byte, "abs", 1, PrimitiveType.Byte, 6UL];
        yield return [PrimitiveType.Byte, "udiv", 2, PrimitiveType.Byte, 2UL];
        yield return [PrimitiveType.Byte, "umod", 2, PrimitiveType.Byte, 0UL];
        yield return [PrimitiveType.Byte, "and", 2, PrimitiveType.Byte, 2UL];
        yield return [PrimitiveType.Byte, "or", 2, PrimitiveType.Byte, 7UL];
        yield return [PrimitiveType.Byte, "xor", 2, PrimitiveType.Byte, 5UL];
        yield return [PrimitiveType.Byte, "not", 1, PrimitiveType.Byte, 249UL];
        yield return [PrimitiveType.Byte, "shl", 2, PrimitiveType.Byte, 48UL];
        yield return [PrimitiveType.Byte, "shr", 2, PrimitiveType.Byte, 0UL];
        yield return [PrimitiveType.Byte, "lshr", 2, PrimitiveType.Byte, 0UL];
        yield return [PrimitiveType.Byte, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Byte, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Byte, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Byte, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Byte, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Byte, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Byte, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Byte, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Byte, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Byte, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.SByte, "add", 2, PrimitiveType.SByte, 9UL];
        yield return [PrimitiveType.SByte, "sub", 2, PrimitiveType.SByte, 3UL];
        yield return [PrimitiveType.SByte, "mul", 2, PrimitiveType.SByte, 18UL];
        yield return [PrimitiveType.SByte, "div", 2, PrimitiveType.SByte, 2UL];
        yield return [PrimitiveType.SByte, "mod", 2, PrimitiveType.SByte, 0UL];
        yield return [PrimitiveType.SByte, "inc", 1, PrimitiveType.SByte, 7UL];
        yield return [PrimitiveType.SByte, "dec", 1, PrimitiveType.SByte, 5UL];
        yield return [PrimitiveType.SByte, "neg", 1, PrimitiveType.SByte, 18446744073709551610UL];
        yield return [PrimitiveType.SByte, "abs", 1, PrimitiveType.SByte, 6UL];
        yield return [PrimitiveType.SByte, "udiv", 2, PrimitiveType.SByte, 2UL];
        yield return [PrimitiveType.SByte, "umod", 2, PrimitiveType.SByte, 0UL];
        yield return [PrimitiveType.SByte, "and", 2, PrimitiveType.SByte, 2UL];
        yield return [PrimitiveType.SByte, "or", 2, PrimitiveType.SByte, 7UL];
        yield return [PrimitiveType.SByte, "xor", 2, PrimitiveType.SByte, 5UL];
        yield return [PrimitiveType.SByte, "not", 1, PrimitiveType.SByte, 18446744073709551609UL];
        yield return [PrimitiveType.SByte, "shl", 2, PrimitiveType.SByte, 48UL];
        yield return [PrimitiveType.SByte, "shr", 2, PrimitiveType.SByte, 0UL];
        yield return [PrimitiveType.SByte, "lshr", 2, PrimitiveType.SByte, 0UL];
        yield return [PrimitiveType.SByte, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.SByte, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.SByte, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.SByte, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.SByte, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.SByte, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.SByte, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.SByte, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.SByte, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.SByte, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt16, "add", 2, PrimitiveType.UInt16, 9UL];
        yield return [PrimitiveType.UInt16, "sub", 2, PrimitiveType.UInt16, 3UL];
        yield return [PrimitiveType.UInt16, "mul", 2, PrimitiveType.UInt16, 18UL];
        yield return [PrimitiveType.UInt16, "div", 2, PrimitiveType.UInt16, 2UL];
        yield return [PrimitiveType.UInt16, "mod", 2, PrimitiveType.UInt16, 0UL];
        yield return [PrimitiveType.UInt16, "inc", 1, PrimitiveType.UInt16, 7UL];
        yield return [PrimitiveType.UInt16, "dec", 1, PrimitiveType.UInt16, 5UL];
        yield return [PrimitiveType.UInt16, "neg", 1, PrimitiveType.UInt16, 65530UL];
        yield return [PrimitiveType.UInt16, "abs", 1, PrimitiveType.UInt16, 6UL];
        yield return [PrimitiveType.UInt16, "udiv", 2, PrimitiveType.UInt16, 2UL];
        yield return [PrimitiveType.UInt16, "umod", 2, PrimitiveType.UInt16, 0UL];
        yield return [PrimitiveType.UInt16, "and", 2, PrimitiveType.UInt16, 2UL];
        yield return [PrimitiveType.UInt16, "or", 2, PrimitiveType.UInt16, 7UL];
        yield return [PrimitiveType.UInt16, "xor", 2, PrimitiveType.UInt16, 5UL];
        yield return [PrimitiveType.UInt16, "not", 1, PrimitiveType.UInt16, 65529UL];
        yield return [PrimitiveType.UInt16, "shl", 2, PrimitiveType.UInt16, 48UL];
        yield return [PrimitiveType.UInt16, "shr", 2, PrimitiveType.UInt16, 0UL];
        yield return [PrimitiveType.UInt16, "lshr", 2, PrimitiveType.UInt16, 0UL];
        yield return [PrimitiveType.UInt16, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt16, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt16, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt16, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt16, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt16, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt16, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt16, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt16, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt16, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int16, "add", 2, PrimitiveType.Int16, 9UL];
        yield return [PrimitiveType.Int16, "sub", 2, PrimitiveType.Int16, 3UL];
        yield return [PrimitiveType.Int16, "mul", 2, PrimitiveType.Int16, 18UL];
        yield return [PrimitiveType.Int16, "div", 2, PrimitiveType.Int16, 2UL];
        yield return [PrimitiveType.Int16, "mod", 2, PrimitiveType.Int16, 0UL];
        yield return [PrimitiveType.Int16, "inc", 1, PrimitiveType.Int16, 7UL];
        yield return [PrimitiveType.Int16, "dec", 1, PrimitiveType.Int16, 5UL];
        yield return [PrimitiveType.Int16, "neg", 1, PrimitiveType.Int16, 18446744073709551610UL];
        yield return [PrimitiveType.Int16, "abs", 1, PrimitiveType.Int16, 6UL];
        yield return [PrimitiveType.Int16, "udiv", 2, PrimitiveType.Int16, 2UL];
        yield return [PrimitiveType.Int16, "umod", 2, PrimitiveType.Int16, 0UL];
        yield return [PrimitiveType.Int16, "and", 2, PrimitiveType.Int16, 2UL];
        yield return [PrimitiveType.Int16, "or", 2, PrimitiveType.Int16, 7UL];
        yield return [PrimitiveType.Int16, "xor", 2, PrimitiveType.Int16, 5UL];
        yield return [PrimitiveType.Int16, "not", 1, PrimitiveType.Int16, 18446744073709551609UL];
        yield return [PrimitiveType.Int16, "shl", 2, PrimitiveType.Int16, 48UL];
        yield return [PrimitiveType.Int16, "shr", 2, PrimitiveType.Int16, 0UL];
        yield return [PrimitiveType.Int16, "lshr", 2, PrimitiveType.Int16, 0UL];
        yield return [PrimitiveType.Int16, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int16, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int16, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int16, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int16, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int16, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int16, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int16, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int16, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int16, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt32, "add", 2, PrimitiveType.UInt32, 9UL];
        yield return [PrimitiveType.UInt32, "sub", 2, PrimitiveType.UInt32, 3UL];
        yield return [PrimitiveType.UInt32, "mul", 2, PrimitiveType.UInt32, 18UL];
        yield return [PrimitiveType.UInt32, "div", 2, PrimitiveType.UInt32, 2UL];
        yield return [PrimitiveType.UInt32, "mod", 2, PrimitiveType.UInt32, 0UL];
        yield return [PrimitiveType.UInt32, "inc", 1, PrimitiveType.UInt32, 7UL];
        yield return [PrimitiveType.UInt32, "dec", 1, PrimitiveType.UInt32, 5UL];
        yield return [PrimitiveType.UInt32, "neg", 1, PrimitiveType.UInt32, 4294967290UL];
        yield return [PrimitiveType.UInt32, "abs", 1, PrimitiveType.UInt32, 6UL];
        yield return [PrimitiveType.UInt32, "udiv", 2, PrimitiveType.UInt32, 2UL];
        yield return [PrimitiveType.UInt32, "umod", 2, PrimitiveType.UInt32, 0UL];
        yield return [PrimitiveType.UInt32, "and", 2, PrimitiveType.UInt32, 2UL];
        yield return [PrimitiveType.UInt32, "or", 2, PrimitiveType.UInt32, 7UL];
        yield return [PrimitiveType.UInt32, "xor", 2, PrimitiveType.UInt32, 5UL];
        yield return [PrimitiveType.UInt32, "not", 1, PrimitiveType.UInt32, 4294967289UL];
        yield return [PrimitiveType.UInt32, "shl", 2, PrimitiveType.UInt32, 48UL];
        yield return [PrimitiveType.UInt32, "shr", 2, PrimitiveType.UInt32, 0UL];
        yield return [PrimitiveType.UInt32, "lshr", 2, PrimitiveType.UInt32, 0UL];
        yield return [PrimitiveType.UInt32, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt32, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt32, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt32, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt32, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt32, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt32, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt32, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt32, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt32, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int32, "add", 2, PrimitiveType.Int32, 9UL];
        yield return [PrimitiveType.Int32, "sub", 2, PrimitiveType.Int32, 3UL];
        yield return [PrimitiveType.Int32, "mul", 2, PrimitiveType.Int32, 18UL];
        yield return [PrimitiveType.Int32, "div", 2, PrimitiveType.Int32, 2UL];
        yield return [PrimitiveType.Int32, "mod", 2, PrimitiveType.Int32, 0UL];
        yield return [PrimitiveType.Int32, "inc", 1, PrimitiveType.Int32, 7UL];
        yield return [PrimitiveType.Int32, "dec", 1, PrimitiveType.Int32, 5UL];
        yield return [PrimitiveType.Int32, "neg", 1, PrimitiveType.Int32, 18446744073709551610UL];
        yield return [PrimitiveType.Int32, "abs", 1, PrimitiveType.Int32, 6UL];
        yield return [PrimitiveType.Int32, "udiv", 2, PrimitiveType.Int32, 2UL];
        yield return [PrimitiveType.Int32, "umod", 2, PrimitiveType.Int32, 0UL];
        yield return [PrimitiveType.Int32, "and", 2, PrimitiveType.Int32, 2UL];
        yield return [PrimitiveType.Int32, "or", 2, PrimitiveType.Int32, 7UL];
        yield return [PrimitiveType.Int32, "xor", 2, PrimitiveType.Int32, 5UL];
        yield return [PrimitiveType.Int32, "not", 1, PrimitiveType.Int32, 18446744073709551609UL];
        yield return [PrimitiveType.Int32, "shl", 2, PrimitiveType.Int32, 48UL];
        yield return [PrimitiveType.Int32, "shr", 2, PrimitiveType.Int32, 0UL];
        yield return [PrimitiveType.Int32, "lshr", 2, PrimitiveType.Int32, 0UL];
        yield return [PrimitiveType.Int32, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int32, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int32, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int32, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int32, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int32, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int32, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int32, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int32, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int32, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt64, "add", 2, PrimitiveType.UInt64, 9UL];
        yield return [PrimitiveType.UInt64, "sub", 2, PrimitiveType.UInt64, 3UL];
        yield return [PrimitiveType.UInt64, "mul", 2, PrimitiveType.UInt64, 18UL];
        yield return [PrimitiveType.UInt64, "div", 2, PrimitiveType.UInt64, 2UL];
        yield return [PrimitiveType.UInt64, "mod", 2, PrimitiveType.UInt64, 0UL];
        yield return [PrimitiveType.UInt64, "inc", 1, PrimitiveType.UInt64, 7UL];
        yield return [PrimitiveType.UInt64, "dec", 1, PrimitiveType.UInt64, 5UL];
        yield return [PrimitiveType.UInt64, "neg", 1, PrimitiveType.UInt64, 18446744073709551610UL];
        yield return [PrimitiveType.UInt64, "abs", 1, PrimitiveType.UInt64, 6UL];
        yield return [PrimitiveType.UInt64, "udiv", 2, PrimitiveType.UInt64, 2UL];
        yield return [PrimitiveType.UInt64, "umod", 2, PrimitiveType.UInt64, 0UL];
        yield return [PrimitiveType.UInt64, "and", 2, PrimitiveType.UInt64, 2UL];
        yield return [PrimitiveType.UInt64, "or", 2, PrimitiveType.UInt64, 7UL];
        yield return [PrimitiveType.UInt64, "xor", 2, PrimitiveType.UInt64, 5UL];
        yield return [PrimitiveType.UInt64, "not", 1, PrimitiveType.UInt64, 18446744073709551609UL];
        yield return [PrimitiveType.UInt64, "shl", 2, PrimitiveType.UInt64, 48UL];
        yield return [PrimitiveType.UInt64, "shr", 2, PrimitiveType.UInt64, 0UL];
        yield return [PrimitiveType.UInt64, "lshr", 2, PrimitiveType.UInt64, 0UL];
        yield return [PrimitiveType.UInt64, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt64, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt64, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt64, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt64, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt64, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt64, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt64, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.UInt64, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.UInt64, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int64, "add", 2, PrimitiveType.Int64, 9UL];
        yield return [PrimitiveType.Int64, "sub", 2, PrimitiveType.Int64, 3UL];
        yield return [PrimitiveType.Int64, "mul", 2, PrimitiveType.Int64, 18UL];
        yield return [PrimitiveType.Int64, "div", 2, PrimitiveType.Int64, 2UL];
        yield return [PrimitiveType.Int64, "mod", 2, PrimitiveType.Int64, 0UL];
        yield return [PrimitiveType.Int64, "inc", 1, PrimitiveType.Int64, 7UL];
        yield return [PrimitiveType.Int64, "dec", 1, PrimitiveType.Int64, 5UL];
        yield return [PrimitiveType.Int64, "neg", 1, PrimitiveType.Int64, 18446744073709551610UL];
        yield return [PrimitiveType.Int64, "abs", 1, PrimitiveType.Int64, 6UL];
        yield return [PrimitiveType.Int64, "udiv", 2, PrimitiveType.Int64, 2UL];
        yield return [PrimitiveType.Int64, "umod", 2, PrimitiveType.Int64, 0UL];
        yield return [PrimitiveType.Int64, "and", 2, PrimitiveType.Int64, 2UL];
        yield return [PrimitiveType.Int64, "or", 2, PrimitiveType.Int64, 7UL];
        yield return [PrimitiveType.Int64, "xor", 2, PrimitiveType.Int64, 5UL];
        yield return [PrimitiveType.Int64, "not", 1, PrimitiveType.Int64, 18446744073709551609UL];
        yield return [PrimitiveType.Int64, "shl", 2, PrimitiveType.Int64, 48UL];
        yield return [PrimitiveType.Int64, "shr", 2, PrimitiveType.Int64, 0UL];
        yield return [PrimitiveType.Int64, "lshr", 2, PrimitiveType.Int64, 0UL];
        yield return [PrimitiveType.Int64, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int64, "neq", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int64, "lt", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int64, "le", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int64, "gt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int64, "ge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int64, "ult", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int64, "ule", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Int64, "ugt", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Int64, "uge", 2, PrimitiveType.Bool, 1UL];
        yield return [PrimitiveType.Bool, "eq", 2, PrimitiveType.Bool, 0UL];
        yield return [PrimitiveType.Bool, "neq", 2, PrimitiveType.Bool, 1UL];
    }

    private static string TypedInlineSource(string body, PrimitiveType result, string helpers = "") =>
        $$"""
        module (name:"inline-typed",version:"0.1",author:"Ubytec")
        {
            func Main() -> t_{{result.ToString().ToLowerInvariant()}}
            {
                {{body}}
            }
            {{helpers}}
        }
        """;

    [Theory, MemberData(nameof(ScalarInlineTypedWidthCases))]
    public void ScalarInlineTypedWidthsMatchTemporalRuntime(PrimitiveType type, string mnemonic,
        int arity, PrimitiveType result, ulong expected)
    {
        string spelling = "t_" + type.ToString().ToLowerInvariant();
        string left = type == PrimitiveType.Bool ? "true" : "6";
        string right = type == PrimitiveType.Bool ? "false" : "3";
        string declarations = $"{spelling} lhs {left};\n" +
            (arity == 2 ? $"{spelling} rhs {right};\n" : "");
        string operands = arity == 1 ? "@lhs" : "@lhs, @rhs";
        string source = TypedInlineSource(declarations + $"{mnemonic} {operands};\nreturn;", result);
        string stackSource = TypedInlineSource(declarations +
            (arity == 1 ? "push @lhs;\n" : "push @lhs;\npush @rhs;\n") + mnemonic + ";\nreturn;", result);
        var full = ManagedReferenceProgram.Compile(source).RunTyped();
        var stack = ManagedReferenceProgram.Compile(stackSource).RunTyped();
        Assert.Equal(result, full.Value!.Value.Type);
        Assert.Equal(result, stack.Value!.Value.Type);
        Assert.Equal(expected, full.Value!.Value.UnsignedBits);
        Assert.Equal(expected, stack.Value!.Value.UnsignedBits);
        if (arity == 2)
        {
            var mixed = ManagedReferenceProgram.Compile(TypedInlineSource(declarations +
                $"push @lhs;\n{mnemonic} @rhs;\nreturn;", result)).RunTyped();
            Assert.Equal(result, mixed.Value!.Value.Type);
            Assert.Equal(expected, mixed.Value!.Value.UnsignedBits);
        }
        AssertNativeTypedInline(source, expected, result);
    }

    [Fact]
    public void ScalarInlineNestedCallsMatchTypedTemporalRuntime()
    {
        string source = TypedInlineSource("add Sum(10, Twice(5)), Sum(11, 11);\nreturn;",
            PrimitiveType.Int64, """
            func Twice(t_int64 n) -> t_int64 { return @n * 2; }
            func Sum(t_int64 a, t_int64 b) -> t_int64 { return @a + @b; }
            """);
        Assert.Equal(42L, ManagedReferenceProgram.Compile(source).RunTyped().Value!.Value.Bits);
        AssertNativeTypedInline(source, 42, PrimitiveType.Int64);
    }

    [Fact]
    public void ScalarInlineDeniesUnevaluatedDesignationAndImplicitConversion()
    {
        foreach (var (_, mnemonic, arity, result, _) in ScalarInlineTypedWidthCases()
            .Where(row => (PrimitiveType)row[0] == PrimitiveType.Int64)
            .Select(row => ((PrimitiveType)row[0], (string)row[1], (int)row[2], (PrimitiveType)row[3], (ulong)row[4])))
        {
            string body = arity == 1 ? $"{mnemonic} lhs;" : $"{mnemonic} lhs, @rhs;";
            Assert.ThrowsAny<Exception>(() => ManagedReferenceProgram.Compile(TypedInlineSource(
                "t_int64 lhs 6;\nt_int64 rhs 3;\n" + body + "\nreturn;", result)).RunTyped());
            if (arity == 2)
                Assert.ThrowsAny<Exception>(() => ManagedReferenceProgram.Compile(TypedInlineSource(
                    $"t_int64 lhs 6;\nt_uint64 rhs 3;\n{mnemonic} @lhs, @rhs;\nreturn;", result)).RunTyped());
        }
    }

    [Fact]
    public void ScalarInlineAuthorityListPreservesCategories()
    {
        // Only grammar evidence: neither a successful parse nor a typed value
        // confers release/loan authority. The legacy scalar backend must deny.
        const string text = "Child(@target)<a=x.read,b=y>, declassify @value using release";
        using var token = new SyntaxToken(text, 0, 0, text.Length, []);
        var parts = ScalarExpressions.ParseInlineOperands([token]);
        Assert.Equal(2, parts.Length);
        Assert.Equal("delegate-call", parts[0].Operator);
        Assert.Equal(5, parts[0].Operands.Length);
        Assert.Equal("authority-attenuation", parts[0].Operands[2].Operator);
        Assert.Equal("declassify", parts[1].Operator);
        Assert.Equal("release", parts[1].Operands[1].Value);
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(TypedInlineSource(
            "t_int64 value 20;\nadd declassify @value using release, 22;\nreturn;", PrimitiveType.Int64)));
    }

    // Exercise the same independently admitted typed-medium image in managed
    // serial/parallel and the native UBC scheduler. The unused medium is an
    // explicit harness requirement, not a guest grant or a different opcode.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeMediumAdmissionBindsExactGeometryAndSafeArenaBudget(bool recursive)
    {
        string source = recursive
            ? TypedInlineSource("return Recurse(2);", PrimitiveType.Int64,
                "func Recurse(t_int64 n) -> t_int64 { if @n == 0; return 42; end; return Recurse(@n - 1); }")
            : TypedInlineSource("add Sum(10, Twice(5)), Sum(11, 11); return;", PrimitiveType.Int64,
                "func Twice(t_int64 n) -> t_int64 { return @n * 2; } func Sum(t_int64 a, t_int64 b) -> t_int64 { return @a + @b; }");
        AssertNativeTypedInline(source, 42, PrimitiveType.Int64, verifyGeometry: true);
    }

    [Theory]
    [InlineData("stack")]
    [InlineData("block")]
    [InlineData("binding")]
    [InlineData("call")]
    public void NativeCompactLocalDispatcherUsesCertifiedPhysicalFrame(string shape)
    {
        string source = shape switch
        {
            "stack" => TypedInlineSource("push 21; dup; add; return;", PrimitiveType.Int64),
            "block" => TypedInlineSource("push 40; block (t_int64) -> t_int64; push 2; add; end; return;", PrimitiveType.Int64),
            "binding" => TypedInlineSource("t_int64 x 20; if @x == 20; x = @x + 22; end; return @x;", PrimitiveType.Int64),
            "call" => TypedInlineSource("return Twice(21);", PrimitiveType.Int64,
                "func Twice(t_int64 n) -> t_int64 { return @n * 2; }"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        // Full fixed execution and managed serial/parallel are the oracle.
        AssertNativeTypedInline(source, 42, PrimitiveType.Int64);
        AssertNativeTypedInline(source, 42, PrimitiveType.Int64, verifyGeometry: true,
            compactBoundary: shape == "call" ? 7 : 8);
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("recursive")]
    [InlineData("loan-void")]
    [InlineData("loan-return")]
    public void NativeCompactCallsPreserveResultsAndRetireActivationStorage(string shape)
    {
        string source = shape switch
        {
            "nested" => TypedInlineSource("add Sum(10, Twice(5)), Sum(11, 11); return;", PrimitiveType.Int64,
                "func Twice(t_int64 n) -> t_int64 { return @n * 2; } func Sum(t_int64 a, t_int64 b) -> t_int64 { return @a + @b; }"),
            "recursive" => TypedInlineSource("return Recurse(2);", PrimitiveType.Int64,
                "func Recurse(t_int64 n) -> t_int64 { if @n == 0; return 42; end; return Recurse(@n - 1); }"),
            "loan-void" => TypedInlineSource("t_int64 x 41; call Mutate(x); return @x;", PrimitiveType.Int64,
                "func Mutate(t_int64& target) -> t_void { ++@target; }"),
            "loan-return" => TypedInlineSource("t_int64 x 42; t_int64& ref = Identity(x); return @@ref;", PrimitiveType.Int64,
                "func Identity(t_int64& target) -> t_int64& { return @target; }"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        AssertNativeTypedInline(source, 42, PrimitiveType.Int64);
        AssertNativeTypedInline(source, 42, PrimitiveType.Int64, verifyGeometry: true, compactBoundary: 9);
    }

    private static void AssertNativeTypedInline(string source, ulong expected, PrimitiveType resultType,
        bool verifyGeometry = false, int compactBoundary = 0)
    {
        var batch = PortableTypedProcessSource.Compile("process Root = Main\n" + source);
        var original = PortableTypedBinary.DecodeModule(batch.Image);
        var export = Assert.Single(original.Exports ?? []);
        Assert.Equal(batch.Entries[0], export.Function);
        Assert.Empty(original.Imports ?? []);
        var plan = original with
        {
            Exports = [],
            Topology = original.Topology! with
            { Media = [new PortableTypedProcessMedium("M", [new("Unused", 0)], [])] }
        };
        byte[] bytes = PortableTypedBinary.EncodePayload(plan);
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] image = PortableTypedBinary.EncodeModule(ast, plan);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodeModule(image)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        const int fuel = 128, capacity = 256, frameCapacity = 4, individualCapacity = 16, loanCapacity = 4;
        const int frameCells = 5 + frameCapacity * 4, arenaCells = 4 + individualCapacity * 6;
        const int loanCells = 4 + loanCapacity * 7, operandCells = 514 * frameCapacity;
        int siteCells = 2 + plan.Functions.Count + plan.Functions.Sum(f => f.Code.Count);
        int flowCells = plan.Functions.Max(f => f.Code.Count * 69 + 65);
        int originCells = plan.Functions.Max(f => (f.Code.Count + 2) * (65 + f.Bindings.Count) + f.Code.Count * 2 + 4);
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint ptr = Marshal.AllocHGlobal(checked(cells * 8)); buffers.Add(ptr); return ptr; }
        ulong Addr(nint ptr) => unchecked((ulong)(nuint)ptr);
        ulong Read(nint ptr, int cell) => unchecked((ulong)Marshal.ReadInt64(ptr, cell * 8));
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(256),
                functions = Alloc(128), topology = Alloc(16), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(32), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(siteCells), pool = Alloc(4096), layers = Alloc(128), work = Alloc(16),
                flow = Alloc(flowCells), origins = Alloc(originCells), effects = Alloc(128),
                digest = Alloc(4), hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(frameCells), arena = Alloc(arenaCells), loans = Alloc(loanCells),
                operands = Alloc(operandCells), states = Alloc(11), scalarQueue = Alloc(12),
                effect = Alloc(24), events = Alloc(39 * capacity);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            Assert.Equal(1UL, Invoke("AdmitMediumBatch", Addr(input), (ulong)bytes.Length, Addr(digest),
                Addr(hashScratch), 352, Addr(types), 256, Addr(functions), 128, Addr(topology), 16,
                Addr(header), Addr(names), 2304, Addr(locations), 32, Addr(grants), 0, Addr(authorities), 0,
                Addr(relations), 0, Addr(designations), 0, Addr(trusted), (ulong)binding.Length,
                Addr(table), 11, Addr(dynamicTable), 20, Addr(queue), 1, 1, 1, 1,
                Addr(sites), (ulong)siteCells, Addr(pool), 4096, 256, Addr(layers), 128, Addr(work), 16,
                Addr(flow), (ulong)flowCells, Addr(origins), (ulong)originCells, Addr(effects), 128, Addr(receipt), 18));
            nint geometry = 0;
            int geometryCells = 14 + 6 * plan.Functions.Count;
            if (verifyGeometry)
            {
                geometry = Alloc(geometryCells + 1);
                int poolCells = checked((int)(5 + Read(pool, 3) + 9 * Read(pool, 1)));
                nint scratchPool = Alloc(poolCells);
                long[] beforePool = new long[poolCells], afterPool = new long[poolCells];
                long[] beforeReceipt = new long[18], afterReceipt = new long[18];
                Marshal.Copy(pool, beforePool, 0, poolCells);
                Marshal.Copy(receipt, beforeReceipt, 0, 18);
                Marshal.Copy(Enumerable.Repeat(123456L, geometryCells + 1).ToArray(), 0, geometry, geometryCells + 1);
                ulong Build(nint target, int targetCells, nint scratch, int scratchCells, int proofCells) =>
                    Invoke("MediumGeometryBuild", Addr(receipt), 18, Addr(flow), (ulong)proofCells,
                        Addr(scratch), (ulong)scratchCells, Addr(target), (ulong)targetCells);
                ulong Bound() => Invoke("MediumGeometryBound", Addr(receipt), 18, Addr(geometry), (ulong)geometryCells);
                Assert.Equal(0UL, Build(geometry, geometryCells - 1, scratchPool, poolCells, flowCells));
                Assert.Equal(123456UL, Read(geometry, 0));
                Assert.Equal(0UL, Build(geometry, geometryCells, pool, poolCells, flowCells));
                Assert.Equal(0UL, Build(receipt, geometryCells, scratchPool, poolCells, flowCells));
                Assert.Equal(1UL, Build(geometry, geometryCells, scratchPool, poolCells, flowCells));
                Assert.Equal(1UL, Bound());
                ulong maxCells = 0;
                for (int fn = 0; fn < plan.Functions.Count; ++fn)
                {
                    var function = plan.Functions[fn];
                    var managedFlow = PortableTypedFlow.Verify(plan.Functions, fn, maxStack: 64);
                    int height = managedFlow.Values.Max(state => state.Count);
                    int reachableDepth = managedFlow.Keys.Max(pc => (function.Lexical?.Paths[pc].Count ?? 1) - 1);
                    int structuralDepth = function.Lexical?.Paths.Max(path => path.Count - 1) ?? 0;
                    int row = 14 + fn * 6;
                    ulong frameSize = (ulong)(2 * height + 5 + 3 * structuralDepth);
                    Assert.Equal((ulong)height, Read(geometry, row));
                    Assert.Equal((ulong)reachableDepth, Read(geometry, row + 1));
                    Assert.Equal((ulong)structuralDepth, Read(geometry, row + 2));
                    Assert.Equal((ulong)function.Bindings.Count, Read(geometry, row + 3));
                    Assert.Equal((ulong)managedFlow.Count, Read(geometry, row + 4));
                    Assert.Equal(frameSize, Read(geometry, row + 5));
                    maxCells = Math.Max(maxCells, frameSize);
                }
                Assert.Equal(maxCells, Read(geometry, 9));
                Assert.Equal(6UL + 128 * (5UL + maxCells),
                    Invoke("MediumGeometryArenaCells", Addr(receipt), 18, Addr(geometry), (ulong)geometryCells, 128));
                Assert.Equal(0UL, Invoke("MediumGeometryArenaCells", Addr(receipt), 18, Addr(geometry), (ulong)geometryCells, 129));
                Marshal.WriteInt64(receipt, 3 * 8, beforeReceipt[3] ^ 1);
                Assert.Equal(0UL, Bound());
                Marshal.WriteInt64(receipt, 3 * 8, beforeReceipt[3]);
                Assert.Equal(0UL, Build(geometry, geometryCells, scratchPool, poolCells, 1));
                Assert.Equal(0UL, Bound());
                Assert.Equal(1UL, Build(geometry, geometryCells, scratchPool, poolCells, flowCells));
                Marshal.Copy(pool, afterPool, 0, poolCells);
                Marshal.Copy(receipt, afterReceipt, 0, 18);
                Assert.Equal(beforePool, afterPool);
                Assert.Equal(beforeReceipt, afterReceipt);
                Assert.Equal(123456UL, Read(geometry, geometryCells));
            }
            Assert.Equal(1UL, Invoke("PrepareMediumBatch", Addr(receipt), 18, Addr(run), 11,
                frameCapacity, individualCapacity, loanCapacity, Addr(frames), frameCells,
                Addr(arena), arenaCells, Addr(loans), loanCells, Addr(operands), operandCells));
            if (verifyGeometry)
                Assert.Equal(1UL, Invoke("MediumGeometryBound", Addr(receipt), 18, Addr(geometry), (ulong)geometryCells));
            if (compactBoundary != 0)
            {
                ulong compactCells = Invoke("MediumGeometryArenaCells", Addr(receipt), 18,
                    Addr(geometry), (ulong)geometryCells, frameCapacity);
                Assert.InRange(compactCells, 1UL, (ulong)operandCells - 1);
                nint compact = Alloc(checked((int)compactCells + 2)), result = Alloc(2);
                nint storage = compact + 8;
                Marshal.WriteInt64(compact, 123456);
                Marshal.WriteInt64(storage, checked((int)compactCells * 8), 123456);
                ulong fn = Read(frames, 6), activation = Read(frames, 5);
                int row = checked(14 + (int)fn * 6);
                ulong h = Read(geometry, row), d = Read(geometry, row + 2);
                Assert.Equal(1UL, Invoke("FrameArenaInit", Addr(storage), compactCells,
                    frameCapacity, Read(geometry, 9) * frameCapacity));
                Assert.Equal(1UL, Invoke("FrameArenaPush", Addr(storage), compactCells, activation, fn, h, d));
                // No reads or writes through the old frame payload are
                // necessary. Poison it after preparation to catch fallback.
                long[] poison = Enumerable.Repeat(123456L, operandCells).ToArray();
                Marshal.Copy(poison, 0, operands, operandCells);
                ulong Step() => Invoke("InternedDispatchLocalCompact", Addr(run), 1, Addr(result), 2,
                    Addr(storage), compactCells, Addr(geometry), (ulong)geometryCells);
                if (compactBoundary == 9)
                {
                    ulong lastIssued = activation;
                    int calls = 0, returns = 0, steps = 0;
                    while (Read(frames, 3) != 0 && steps++ < fuel)
                    {
                        ulong statusValue = Step();
                        ulong depthBefore = Read(frames, 3);
                        ulong liveBefore = Read(storage, 3);
                        if (statusValue == 7)
                        {
                            Assert.Equal(1UL, Invoke("InternedDispatchCallCompact", Addr(run), 1,
                                Addr(storage), compactCells, Addr(geometry), (ulong)geometryCells));
                            Assert.Equal(depthBefore + 1, Read(frames, 3));
                            Assert.True(Read(storage, 3) > liveBefore);
                            Assert.True(Read(frames, 4) > lastIssued);
                            lastIssued = Read(frames, 4);
                            ++calls;
                        }
                        else if (statusValue == 8)
                        {
                            Assert.Equal(depthBefore == 1 ? 2UL : 1UL,
                                Invoke("InternedDispatchReturnCompact", Addr(run), 1, Addr(result), 2,
                                    Addr(storage), compactCells, Addr(geometry), (ulong)geometryCells));
                            Assert.Equal(depthBefore - 1, Read(frames, 3));
                            ulong liveAfter = Read(storage, 3);
                            Assert.True(liveAfter < liveBefore);
                            for (ulong cell = liveAfter; cell < liveBefore; ++cell)
                                Assert.Equal(0UL, Read(storage, checked(6 + 5 * frameCapacity + (int)cell)));
                            ++returns;
                        }
                        else
                            Assert.Equal(1UL, statusValue);
                        Assert.Equal(Read(frames, 3), Read(storage, 2));
                    }
                    Assert.Equal(0UL, Read(frames, 3));
                    Assert.Equal(0UL, Read(storage, 3));
                    Assert.Equal(lastIssued, Read(storage, 5));
                    Assert.True(calls > 0);
                    Assert.Equal(calls + 1, returns);
                    Assert.Equal(expected, Read(result, 1));
                    for (int index = 0; index < individualCapacity; ++index)
                        Assert.Equal(0UL, Read(arena, 4 + 6 * index));
                    for (int index = 0; index < loanCapacity; ++index)
                        Assert.Equal(0UL, Read(loans, 4 + 7 * index));
                    long[] unchanged = new long[operandCells];
                    Marshal.Copy(operands, unchanged, 0, operandCells);
                    Assert.Equal(poison, unchanged);
                    Assert.Equal(123456L, Marshal.ReadInt64(compact));
                    Assert.Equal(123456L, Marshal.ReadInt64(storage, checked((int)compactCells * 8)));
                    return;
                }
                ulong status = 0;
                for (int step = 0; step < fuel; ++step)
                {
                    status = Step();
                    if (status != 1) break;
                }
                Assert.Equal((ulong)compactBoundary, status);
                ulong keys = Invoke("FrameArenaResolve", Addr(storage), compactCells, 1, activation, fn);
                Assert.NotEqual(0UL, keys);
                if (compactBoundary == 8)
                {
                    Assert.Equal(1UL, Read(frames, 8));
                    Assert.Equal(expected, Read((nint)keys, checked((int)h + 2)));
                }
                long[] beforeFrames = new long[frameCells], afterFrames = new long[frameCells];
                long[] beforeCompact = new long[checked((int)compactCells)], afterCompact = new long[checked((int)compactCells)];
                Marshal.Copy(frames, beforeFrames, 0, frameCells);
                Marshal.Copy(storage, beforeCompact, 0, beforeCompact.Length);
                Assert.Equal((ulong)compactBoundary, Step()); // pending boundary is nonmutating
                Marshal.Copy(frames, afterFrames, 0, frameCells);
                Marshal.Copy(storage, afterCompact, 0, afterCompact.Length);
                Assert.Equal(beforeFrames, afterFrames);
                Assert.Equal(beforeCompact, afterCompact);
                long[] legacy = new long[operandCells];
                Marshal.Copy(operands, legacy, 0, operandCells);
                Assert.Equal(poison, legacy);
                Assert.Equal(123456L, Marshal.ReadInt64(compact));
                Assert.Equal(123456L, Marshal.ReadInt64(storage, checked((int)compactCells * 8)));
                return;
            }
            ulong count = Invoke("ScheduleMedium", Addr(run), fuel, Addr(states), 11, Addr(scalarQueue), 12,
                1, Addr(effect), 24, Addr(events), 39 * capacity);
            Assert.InRange(count, 1UL, (ulong)capacity);
            Assert.Equal(2UL, Read(states, 0));
            Assert.Equal(expected, Read(states, 5));
            Assert.Equal(count, Read(events, checked((int)((count - 1) * 39 + 4))));
            foreach (bool parallel in new[] { false, true })
            {
                var managed = PortableTypedTemporal.RunProcessModule(image, fuel: fuel, maxDepth: frameCapacity,
                    maxStack: 64, parallel: parallel, maxMessages: 1, maxIndividuals: individualCapacity, maxLoans: loanCapacity);
                using var snapshot = managed.Snapshot;
                var outcome = Assert.Single(managed.Results);
                Assert.Null(outcome.Fault);
                Assert.Equal(resultType, outcome.Value!.Value.Type);
                Assert.Equal(expected, outcome.Value!.Value.UnsignedBits);
                Assert.Equal((ulong)outcome.RemainingFuel, Read(states, 1));
            }
        }
        finally { foreach (nint ptr in buffers) Marshal.FreeHGlobal(ptr); }
    }
}
