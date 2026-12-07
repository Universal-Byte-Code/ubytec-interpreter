using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class StaticStorageLayoutTests
{
    private static UType Custom(string name) =>
        new(PrimitiveType.CustomType, id: Guid.NewGuid(), name: name);
    private static StaticStorageLayout Scalar(PrimitiveType type, ulong alignment = 8) =>
        StaticStorageLayout.Scalar(new UType(type), alignment);

    [Theory]
    [InlineData(PrimitiveType.Byte, 1, 1)]
    [InlineData(PrimitiveType.Bool, 1, 1)]
    [InlineData(PrimitiveType.UInt16, 2, 2)]
    [InlineData(PrimitiveType.Float32, 4, 4)]
    [InlineData(PrimitiveType.UInt64, 8, 8)]
    [InlineData(PrimitiveType.Int128, 16, 8)]
    public void ScalarWidthIsIndependentOfEvaluationCell(PrimitiveType type, int size, int alignment)
    {
        var layout = Scalar(type);
        Assert.Equal((ulong)size, layout.Size);
        Assert.Equal((ulong)alignment, layout.Alignment);
    }

    [Fact]
    public void NestedAggregatesAndArraysPreserveOffsetsAndTailPadding()
    {
        var entry = StaticStorageLayout.Aggregate(Custom("Entry"),
            [("tag", Scalar(PrimitiveType.Byte)), ("value", Scalar(PrimitiveType.UInt64)),
             ("flag", Scalar(PrimitiveType.Bool))]);
        Assert.Equal(24UL, entry.Size);
        Assert.Equal(8UL, entry.Field("value").Offset);
        Assert.Equal(16UL, entry.Field("flag").Offset);

        var entries = StaticStorageLayout.ArrayOf(entry, 3);
        var root = StaticStorageLayout.Aggregate(Custom("Root"),
            [("header", Scalar(PrimitiveType.UInt16)), ("items", entries)]);
        Assert.Equal(8UL, root.Field("items").Offset);
        Assert.Equal(80UL, root.Size);
        Assert.Equal(24UL, entries.ElementStride);
        Assert.Equal(3UL, entries.Type.FixedArraySize);
        Assert.Equal(64UL, root.Field("items").Offset + entries.ElementOffset(2) + entry.Field("value").Offset);
        Assert.Throws<SyntaxException>(() => entries.ElementOffset(3));
        Assert.Throws<SyntaxException>(() => entries.ElementOffset(ulong.MaxValue));
        Assert.Throws<SyntaxException>(() => root.Field("missing"));
    }

    [Fact]
    public void UnsupportedShapesAndArithmeticOverflowFailClosed()
    {
        Assert.Throws<SyntaxException>(() => StaticStorageLayout.Scalar(
            new UType(PrimitiveType.UInt64, TypeModifiers.Nullable), 8));
        Assert.Throws<SyntaxException>(() => Scalar(PrimitiveType.Void));
        Assert.Throws<SyntaxException>(() => Scalar(PrimitiveType.Byte, 3));
        Assert.Throws<SyntaxException>(() => StaticStorageLayout.ArrayOf(Scalar(PrimitiveType.Byte), 0));
        Assert.Throws<SyntaxException>(() => StaticStorageLayout.Aggregate(Custom("Duplicate"),
            [("x", Scalar(PrimitiveType.Byte)), ("x", Scalar(PrimitiveType.Byte))]));
        if (nuint.Size == 8)
            Assert.Throws<OverflowException>(() => StaticStorageLayout.ArrayOf(Scalar(PrimitiveType.UInt64), ulong.MaxValue));
    }
}
