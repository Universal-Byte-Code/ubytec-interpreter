using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class StaticPlaceResolverTests
{
    private static ScalarExpressionFragment Parse(string source) =>
        ScalarExpressions.Parse([new SyntaxToken(source, 1, 0, source.Length, [])]);

    private static StaticStorageLayout Layout(bool readOnly = false)
    {
        var tag = StaticStorageLayout.Scalar(new UType(PrimitiveType.Byte), 8);
        var value = StaticStorageLayout.Scalar(new UType(PrimitiveType.UInt64,
            readOnly ? TypeModifiers.ReadOnly : TypeModifiers.None), 8);
        var entry = StaticStorageLayout.Aggregate(
            new UType(PrimitiveType.CustomType, id: Guid.NewGuid(), name: "Entry"),
            [("tag", tag), ("value", value)]);
        return StaticStorageLayout.Aggregate(
            new UType(PrimitiveType.CustomType, id: Guid.NewGuid(), name: "Root"),
            [("header", tag), ("items", StaticStorageLayout.ArrayOf(entry, 3))]);
    }

    [Fact]
    public void NestedPathLowersThroughSharedExpressionEmitter()
    {
        var ops = new List<string>();
        var layout = Layout();
        void Push(ulong value) => ops.Add($"push:{value}");
        void Emit(byte opcode) => ops.Add($"op:{opcode}");
        var resolver = new StaticPlaceResolver(name =>
        {
            Assert.Equal("root", name);
            return new(layout, () => ops.Add("address"));
        }, Push, Emit, type => ops.Add($"load:{type}"), type => ops.Add($"store:{type}"));

        ScalarExpressions.EmitValue(Parse("@root.items[Next()].value++"), null,
            _ => throw new InvalidOperationException(), Push,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), Emit,
            resolveCall: _ => (0, new UType(PrimitiveType.Int64)),
            call: name => ops.Add($"call:{name}"), resolveAggregate: resolver.Resolve);

        string Op(byte code) => $"op:{code}";
        Assert.Equal(new[]
        {
            "address", "push:8", Op(ArithmeticOperations.ADD.OP),
            "call:Next", Op(StackOperations.DUP.OP), "push:3", Op(ComparisonOperations.UGE.OP),
            Op(IF.OP), Op(TRAP.OP), Op(ELSE.OP), Op(END.OP),
            "push:16", Op(ArithmeticOperations.MUL.OP), Op(ArithmeticOperations.ADD.OP),
            "push:8", Op(ArithmeticOperations.ADD.OP),
            Op(StackOperations.DUP.OP), "load:UInt64",
            Op(StackOperations.DUP.OP), Op(ArithmeticOperations.INC.OP),
            Op(StackOperations.ROT.OP), Op(StackOperations.SWAP.OP), "store:UInt64"
        }, ops.ToArray());
    }

    [Theory]
    [InlineData("@root.missing")]
    [InlineData("@root.header[1]")]
    [InlineData("@root.items")]
    public void InvalidPathsFailBeforeAddressEvaluation(string source)
    {
        var layout = Layout();
        var resolver = new StaticPlaceResolver(_ => new(layout, () => throw new InvalidOperationException()),
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        Assert.Throws<SyntaxException>(() => resolver.Resolve(Parse(source), _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ReadonlyPropagatesFromRootOrSelectedField(bool rootReadonly, bool fieldReadonly)
    {
        var layout = Layout(fieldReadonly);
        int writes = 0;
        var resolver = new StaticPlaceResolver(_ => new(layout, () => { }, rootReadonly),
            _ => { }, _ => { }, _ => { }, _ => writes++);
        var place = resolver.Resolve(Parse("@root.items[0].value"), _ => { });
        Assert.True(place.Type.Modifiers.HasFlag(TypeModifiers.ReadOnly));
        Assert.Throws<SyntaxException>(() => place.Write(false));
        Assert.Equal(0, writes);
    }
}
