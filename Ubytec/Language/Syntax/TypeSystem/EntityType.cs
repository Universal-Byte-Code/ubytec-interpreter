using Ubytec.Language.Exceptions;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Syntax.TypeSystem;

/// <summary>
/// Semantic operand type, independent of storage width and ABI. A designation
/// carries the type of the entity's content; that content can itself be a
/// designation. Access authority and lifetime are deliberately not type identity.
/// </summary>
internal abstract record EntityType
{
    private EntityType() { }

    internal sealed record Ordinary : EntityType
    {
        internal UType Type { get; }

        internal Ordinary(UType type)
        {
            if (type.DesignationDepth != 0 || type.Type is PrimitiveType.Void or PrimitiveType.Default or PrimitiveType.Unknown ||
                type.Type == PrimitiveType.CustomType && type.ID is null)
                throw new SyntaxException(0xBAD08C, "Ordinary operand requires a resolved value type.");
            const TypeModifiers shape = TypeModifiers.IsArray | TypeModifiers.Nullable |
                TypeModifiers.NullableArray | TypeModifiers.NullableItems;
            // Names, declaration scope and mutability do not identify a value type.
            Type = new UType(type.Type, type.Modifiers & shape,
                type.Type == PrimitiveType.CustomType ? type.ID : null, null,
                type.IsArray ? checked((nuint)type.FixedArraySize) : 1);
        }
    }

    internal sealed record Designation : EntityType
    {
        internal EntityType Content { get; }
        internal Designation(EntityType content) =>
            Content = content ?? throw new ArgumentNullException(nameof(content));
    }

    internal static Ordinary Of(PrimitiveType type) => new(new UType(type));

    internal static EntityType FromDeclared(UType type)
    {
        EntityType result = new Ordinary(new UType(type.Type, type.Modifiers, type.ID,
            type.Name, checked((nuint)type.FixedArraySize)));
        for (int i = 0; i < type.DesignationDepth; i++)
            result = new Designation(result);
        return result;
    }
}
