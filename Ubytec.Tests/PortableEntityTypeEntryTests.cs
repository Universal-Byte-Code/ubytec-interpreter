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
        Assert.Equal(depth + 6, encoded.Length);
        Assert.All(encoded.Take(depth), tag => Assert.Equal((byte)1, tag));
        Assert.Equal((byte)0, encoded[depth]);
        Assert.Equal((uint)TypeModifiers.ReadOnly, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(depth + 2)));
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

    [Fact]
    public void RecursiveDomainCodecPreservesEachLayerAndNominalBinder()
    {
        var a = new EntityDomain.CommonMedium(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        var b = new EntityDomain.CommonMedium(Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f"));
        var scalar = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.ReadOnly, 0);
        var mixed = scalar.Designate(a).Designate().Designate(b);
        byte[] bytes = mixed.Encode();
        Assert.Equal(41, bytes.Length);
        Assert.Equal((byte)2, bytes[0]);
        Assert.Equal(Convert.FromHexString("102132435465768798A9BACBDCEDFE0F"), bytes.AsSpan(1, 16).ToArray());
        Assert.Equal((byte)1, bytes[17]);
        Assert.Equal((byte)2, bytes[18]);
        Assert.Equal(Convert.FromHexString("00112233445566778899AABBCCDDEEFF"), bytes.AsSpan(19, 16).ToArray());
        var decoded = PortableEntityTypeEntry.Decode(bytes);
        Assert.Equal(mixed, decoded);
        Assert.Equal(mixed.GetHashCode(), decoded.GetHashCode());
        Assert.Equal(bytes, decoded.Encode());
        Assert.Equal(new EntityType.Designation(new EntityType.Designation(
            new EntityType.Designation(EntityType.Of(PrimitiveType.UInt64), a)), b), decoded.ToEntityType());
        Assert.Equal(scalar.Designate(a).Designate(), decoded.Evaluate());
        Assert.NotEqual(mixed, scalar.Designate(b).Designate().Designate(a));
        Assert.True(decoded.HasCommonDomains);
        var declared = decoded.ToDeclared();
        Assert.Equal(decoded, PortableEntityTypeEntry.FromDeclared(declared));
        Assert.Equal(decoded.ToEntityType(), EntityType.FromDeclared(declared));
        for (int i = 0; i < bytes.Length; i++)
            Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(bytes.AsSpan(0, i)));
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode([.. bytes, 0]));
        var emptyBinder = (byte[])bytes.Clone();
        Array.Clear(emptyBinder, 1, 16);
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(emptyBinder));
        var max = scalar;
        for (int i = 0; i < 128; i++) max = max.Designate(a);
        Assert.Equal(PortableEntityTypeEntry.ScalarMaxEncodedSize, max.Encode().Length);
        Assert.Equal(max, PortableEntityTypeEntry.Decode(max.Encode()));
        Assert.Throws<InvalidDataException>(() => max.Designate());
    }

    [Theory]
    [InlineData(0, 255)]
    [InlineData(1, 255)]
    [InlineData(2, 255)]
    [InlineData(3, 255)]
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
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(new byte[5]));
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(new byte[7]));
    }
}
