using System.Buffers.Binary;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class PortableEntityTypeEntryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(128)]
    public void CanonicalRoundtripPreservesExactDesignationDepth(int depth)
    {
        var declared = new UType(PrimitiveType.Int64, TypeModifiers.ReadOnly, designationDepth: depth);
        var entry = PortableEntityTypeEntry.FromDeclared(declared);
        var encoded = entry.Encode();
        Assert.Equal(25, encoded.Length);
        Assert.Equal((uint)depth, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(17)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(21)));
        var decoded = PortableEntityTypeEntry.Decode(encoded);
        Assert.Equal(entry, decoded);
        Assert.Equal(encoded, decoded.Encode());
        Assert.Equal(EntityType.FromDeclared(declared), decoded.ToEntityType());
        Assert.Equal(depth == 0, decoded.IsScalarCell);
        Assert.Equal(depth != 0, decoded.IsDesignation);
        for (int i = depth; i > 0; i--)
            decoded = decoded.Evaluate();
        Assert.Equal(EntityType.Of(PrimitiveType.Int64), decoded.ToEntityType());
        Assert.Throws<InvalidDataException>(() => decoded.Evaluate());
    }

    [Fact]
    public void OrdinaryAndDesignationTypesAreDistinctAndInvariant()
    {
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 0);
        var first = scalar.Designate();
        var second = first.Designate();
        Assert.NotEqual(scalar.ToEntityType(), first.ToEntityType());
        Assert.NotEqual(first.ToEntityType(), second.ToEntityType());
        Assert.Equal(first, second.Evaluate());
        Assert.NotEqual(first.ToEntityType(),
            new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 1).ToEntityType());
        Assert.Throws<InvalidDataException>(() =>
            new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 128).Designate());
    }

    [Theory]
    [InlineData(0, 255)]
    [InlineData(1, 255)]
    [InlineData(5, 0)]
    [InlineData(13, 0)]
    [InlineData(17, 129)]
    [InlineData(21, 1)]
    public void RejectsMalformedOrUnsupportedWireEntries(int offset, byte value)
    {
        var bytes = new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 1).Encode();
        bytes[offset] = value;
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(bytes));
    }

    [Fact]
    public void RejectsVoidDesignationsAndUnsupportedAggregateShapes()
    {
        var empty = new PortableEntityTypeEntry(PrimitiveType.Void, TypeModifiers.None, 0);
        Assert.False(empty.IsScalarCell);
        Assert.Throws<InvalidDataException>(() => empty.ToEntityType());
        Assert.Throws<InvalidDataException>(() => empty.Designate());
        Assert.Throws<InvalidDataException>(() => new PortableEntityTypeEntry(PrimitiveType.Void, TypeModifiers.None, 1));
        Assert.Throws<InvalidDataException>(() => new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.IsArray, 1));
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(new byte[24]));
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(new byte[26]));
    }
}
