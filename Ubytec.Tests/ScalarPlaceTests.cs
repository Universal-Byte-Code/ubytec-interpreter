using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class ScalarPlaceTests
{
    private static Ubytec.Language.Syntax.ExpressionFragments.ScalarExpressionFragment Parse(string text) =>
        ScalarExpressions.Parse([new SyntaxToken(text, 1, 0, text.Length, [])]);

    [Fact]
    public void SelectorsComposeWithCallsAndExpressions()
    {
        var expression = Parse("@entity.items[Foo(@i + 1)].value = 42");
        Assert.Equal("=", expression.Operator);
        var member = expression.Operands[0];
        Assert.Equal("member", member.Operator);
        Assert.Equal("value", member.Value);
        var index = member.Operands[0];
        Assert.Equal("index", index.Operator);
        Assert.Equal("items", index.Operands[0].Value);
        Assert.Equal("call", index.Operands[1].Operator);
        Assert.Equal("+", index.Operands[1].Operands[0].Operator);
        Assert.Equal(new[] { "entity", "i" }, ScalarExpressions.References(expression).ToArray());
    }

    [Theory]
    [InlineData("@entity.field")]
    [InlineData("@entity.field = 42")]
    [InlineData("++@entity.field")]
    [InlineData("@array[2]++")]
    public void AggregateAccessFailsClosedUntilLayoutIsAvailable(string source)
    {
        var expression = Parse(source);
        var error = Assert.Throws<SyntaxException>(() => ScalarExpressions.EmitValue(
            expression, null, _ => PrimitiveType.Int64, _ => { }, _ => { }, _ => { }, _ => { }));
        Assert.Contains("aggregate layout", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@entity.")]
    [InlineData("@entity.@field")]
    [InlineData("@array[]")]
    [InlineData("@array[2")]
    public void MalformedAccessPathsAreRejected(string source) =>
        Assert.Throws<SyntaxException>(() => Parse(source));

    [Fact]
    public void FrameAssignmentReturnsCanonicalStoredValue()
    {
        var operations = new List<string>();
        ScalarExpressions.EmitValue(Parse("@x = 42"), null, _ => PrimitiveType.Int64,
            value => operations.Add($"push:{value}"), name => operations.Add($"load:{name}"),
            name => operations.Add($"store:{name}"), _ => throw new InvalidOperationException());
        Assert.Equal(new[] { "push:42", "store:x", "load:x" }, operations);
    }

    [Theory]
    [InlineData("@array[Next()]", 255, 255)]
    [InlineData("@array[Next()] = 258", 2, 2)]
    [InlineData("++@array[Next()]", 0, 0)]
    [InlineData("@array[Next()]++", 255, 0)]
    [InlineData("--@array[Next()]", 254, 254)]
    [InlineData("@array[Next()]--", 255, 254)]
    [InlineData("@array[Next()] / 2", 127, 255)]
    public void AddressPlaceEvaluatesIndexOnceAndPreservesCallerStack(string source,
        int expectedResult, int expectedStored)
    {
        var stack = new List<ulong> { 999 };
        byte stored = 255;
        int calls = 0;
        ulong Pop()
        {
            ulong value = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return value;
        }
        void Emit(byte opcode)
        {
            switch (opcode)
            {
                case StackOperations.DUP.OP: stack.Add(stack[^1]); break;
                case StackOperations.OVER.OP: stack.Add(stack[^2]); break;
                case StackOperations.SWAP.OP:
                {
                    ulong c = Pop(), b = Pop();
                    stack.Add(c); stack.Add(b); break;
                }
                case StackOperations.ROT.OP:
                {
                    ulong c = Pop(), b = Pop(), a = Pop();
                    stack.Add(b); stack.Add(c); stack.Add(a); break;
                }
                case ArithmeticOperations.INC.OP: stack.Add(Pop() + 1); break;
                case ArithmeticOperations.DEC.OP: stack.Add(Pop() - 1); break;
                case ArithmeticOperations.UDIV.OP:
                {
                    ulong divisor = Pop(), dividend = Pop();
                    stack.Add(dividend / divisor); break;
                }
                default: throw new InvalidOperationException($"Unexpected opcode {opcode}");
            }
        }
        ScalarExpressions.EmitValue(Parse(source), null,
            _ => throw new InvalidOperationException("Aggregate root is not a scalar binding."),
            stack.Add, _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            Emit, resolveCall: _ => (0, new UType(PrimitiveType.Int64)),
            call: _ => { calls++; stack.Add(7); },
            resolveAggregate: (node, evaluate) => ScalarPlace.Address(new UType(PrimitiveType.Byte),
                () => evaluate(node.Operands[1]),
                () => { Assert.Equal(7UL, Pop()); stack.Add(stored); },
                () => { byte value = unchecked((byte)Pop()); Assert.Equal(7UL, Pop()); stored = value; },
                Emit));
        Assert.Equal(1, calls);
        Assert.Equal((byte)expectedStored, stored);
        Assert.Equal(new[] { 999UL, (ulong)expectedResult }, stack.ToArray());
    }
}
