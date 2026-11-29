using Ubytec.Language.Exceptions;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Syntax.TypeSystem;

/// <summary>
/// Explicit inline storage layout, independent of evaluation cells and the
/// callable ABI. Only nonnullable, fixed-size values are supported here.
/// Reference-bearing and dynamically sized layouts require another contract.
/// </summary>
internal sealed class StaticStorageLayout
{
    internal sealed record Member(string Name, StaticStorageLayout Layout, ulong Offset);
    internal UType Type { get; }
    internal ulong Size { get; }
    internal ulong Alignment { get; }
    internal IReadOnlyList<Member> Members { get; }
    internal StaticStorageLayout? Element { get; }
    internal ulong? Length { get; }

    private StaticStorageLayout(UType type, ulong size, ulong alignment,
        Member[]? members = null, StaticStorageLayout? element = null, ulong? length = null)
    {
        Type = type;
        Size = size;
        Alignment = alignment;
        Members = Array.AsReadOnly(members ?? []);
        Element = element;
        Length = length;
    }

    private const TypeModifiers Shape = TypeModifiers.Nullable | TypeModifiers.IsArray |
        TypeModifiers.NullableArray | TypeModifiers.NullableItems;

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);

    internal static StaticStorageLayout Scalar(UType type, ulong alignmentLimit)
    {
        if (type.DesignationDepth != 0 || (type.Modifiers & Shape) != 0)
            throw Invalid("Scalar storage requires a nonnullable, non-array type.");
        if (alignmentLimit == 0 || (alignmentLimit & (alignmentLimit - 1)) != 0)
            throw Invalid("Storage alignment limit must be a positive power of two.");
        ulong width = type.Type switch
        {
            PrimitiveType.Bool or PrimitiveType.Char8 or PrimitiveType.Byte or PrimitiveType.SByte => 1,
            PrimitiveType.Char16 or PrimitiveType.Int16 or PrimitiveType.UInt16 or PrimitiveType.Half => 2,
            PrimitiveType.Int32 or PrimitiveType.UInt32 or PrimitiveType.Float32 => 4,
            PrimitiveType.Int64 or PrimitiveType.UInt64 or PrimitiveType.Float64 => 8,
            PrimitiveType.Int128 or PrimitiveType.UInt128 or PrimitiveType.Float128 => 16,
            _ => throw Invalid($"Type '{type}' has no fixed scalar storage layout.")
        };
        return new(type, width, Math.Min(width, alignmentLimit));
    }

    internal static StaticStorageLayout ArrayOf(StaticStorageLayout element, ulong length)
    {
        if (length == 0) throw Invalid("Fixed inline array length must be positive.");
        if (element.Type.IsArray)
            throw Invalid("Nested array type shape is not yet representable in UType.");
        if (length > (ulong)nuint.MaxValue)
            throw Invalid("Fixed array length cannot be represented by UType.");
        var type = new UType(element.Type.Type, element.Type.Modifiers | TypeModifiers.IsArray,
            element.Type.ID, element.Type.Name, (nuint)length);
        return new(type, checked(Align(element.Size, element.Alignment) * length),
            element.Alignment, element: element, length: length);
    }

    /// <summary>Layout in declaration order with explicit member padding and tail padding.
    /// The caller must resolve the custom identity and provide instance fields only.</summary>
    internal static StaticStorageLayout Aggregate(UType type,
        IEnumerable<(string Name, StaticStorageLayout Layout)> fields)
    {
        if (type.DesignationDepth != 0 || type.Type != PrimitiveType.CustomType || type.ID is null || (type.Modifiers & Shape) != 0)
            throw Invalid("Inline aggregate requires a resolved, nonnullable custom type.");
        ulong end = 0, alignment = 1;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<Member>();
        foreach (var (name, layout) in fields)
        {
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name))
                throw Invalid($"Invalid or duplicate aggregate field '{name}'.");
            ulong offset = Align(end, layout.Alignment);
            members.Add(new(name, layout, offset));
            end = checked(offset + layout.Size);
            alignment = Math.Max(alignment, layout.Alignment);
        }
        if (members.Count == 0) throw Invalid("Empty aggregate layout is not defined.");
        return new(type, Align(end, alignment), alignment, members.ToArray());
    }

    internal Member Field(string name) =>
        Members.FirstOrDefault(member => StringComparer.Ordinal.Equals(member.Name, name))
        ?? throw Invalid($"Type '{Type.Name}' has no inline field '{name}'.");

    internal ulong ElementStride => Element is { } element
        ? Align(element.Size, element.Alignment) : throw Invalid("Layout is not an array.");

    internal ulong ElementOffset(ulong index)
    {
        if (Length is not { } length || index >= length)
            throw Invalid("Index is outside the fixed array layout.");
        return checked(index * ElementStride);
    }

    private static ulong Align(ulong value, ulong alignment)
    {
        ulong remainder = value & (alignment - 1);
        return remainder == 0 ? value : checked(value + alignment - remainder);
    }
}
