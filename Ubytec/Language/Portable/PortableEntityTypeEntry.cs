using System.Buffers.Binary;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Candidate scalar/designation type entry for a future explicitly
/// reference-capable portable profile. Identical 25-byte layout to the current
/// indexed type entry, with the first four reserved bytes carrying the exact
/// outer designation depth and the remaining four reserved bytes zero.
/// This codec does NOT admit such entries into existing executable profiles.
/// A designation describes a semantic operand, not an address or storage width.
/// </summary>
internal sealed record PortableEntityTypeEntry
{
    internal const int EncodedSize = 25;
    internal const int MaxDesignationDepth = 128;
    internal PrimitiveType Primitive { get; }
    internal TypeModifiers Modifiers { get; }
    internal int DesignationDepth { get; }
    internal bool IsDesignation => DesignationDepth != 0;
    internal bool IsScalarCell => DesignationDepth == 0 && Primitive != PrimitiveType.Void;

    internal PortableEntityTypeEntry(PrimitiveType primitive, TypeModifiers modifiers, int designationDepth)
    {
        if (designationDepth is < 0 or > MaxDesignationDepth ||
            !PortableCallableTable.IsScalarSignatureType(primitive, (uint)modifiers, 1, result: designationDepth == 0))
            throw new InvalidDataException("Unsupported portable entity type.");
        Primitive = primitive;
        Modifiers = modifiers;
        DesignationDepth = designationDepth;
    }

    internal static PortableEntityTypeEntry FromDeclared(UType type)
    {
        if (type.FixedArraySize != 1)
            throw new InvalidDataException("Aggregate layout is not admitted by the scalar entity type codec.");
        return new(type.Type, type.Modifiers, type.DesignationDepth);
    }

    internal UType ToDeclared() => new(Primitive, Modifiers, designationDepth: DesignationDepth);
    internal EntityType ToEntityType() => Primitive == PrimitiveType.Void
        ? throw new InvalidDataException("Void is a result contract, not an operand type.")
        : EntityType.FromDeclared(ToDeclared());

    // Declaration modifiers do not affect identity of the designated content.
    // They remain in the wire declaration so storage policy can enforce them.
    internal PortableEntityTypeEntry Designate()
    {
        if (Primitive == PrimitiveType.Void || DesignationDepth == MaxDesignationDepth)
            throw new InvalidDataException("Cannot designate this type.");
        return new(Primitive, Modifiers, DesignationDepth + 1);
    }

    internal PortableEntityTypeEntry Evaluate()
    {
        if (!IsDesignation) throw new InvalidDataException("Evaluation requires a designation.");
        return new(Primitive, Modifiers, DesignationDepth - 1);
    }

    internal byte[] Encode()
    {
        var data = new byte[EncodedSize];
        data[0] = (byte)Primitive;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1), (uint)Modifiers);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(5), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(13), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(17), (uint)DesignationDepth);
        return data;
    }

    internal static PortableEntityTypeEntry Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length != EncodedSize ||
            BinaryPrimitives.ReadUInt64LittleEndian(data[5..]) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[13..]) != uint.MaxValue ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[21..]) != 0)
            throw new InvalidDataException("Noncanonical portable entity type entry.");
        uint depth = BinaryPrimitives.ReadUInt32LittleEndian(data[17..]);
        if (depth > MaxDesignationDepth)
            throw new InvalidDataException("Portable designation depth exceeds limit.");
        return new((PrimitiveType)data[0],
            (TypeModifiers)BinaryPrimitives.ReadUInt32LittleEndian(data[1..]), (int)depth);
    }
}
