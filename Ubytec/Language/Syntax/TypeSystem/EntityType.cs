using Ubytec.Language.Exceptions;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Syntax.TypeSystem;

/// <summary>Nominal domain binder in the semantic type environment.
/// Contextual denotes the current context, not a universal shared namespace.
/// CommonMedium denotes a binder for a shared resolution contract, not a
/// dynamic location, residence or permission. A binder still needs a
/// compatible admitted medium instance at a context boundary.</summary>
internal abstract record EntityDomain
{
    private EntityDomain() { }

    internal sealed record Contextual : EntityDomain;
    internal sealed record CommonMedium : EntityDomain
    {
        internal Guid Binder { get; }

        internal CommonMedium(Guid binder)
        {
            if (binder == Guid.Empty) throw new ArgumentException("Common-medium binder must be nominal.");
            Binder = binder;
        }
    }

    internal static Contextual Local { get; } = new();
}

/// <summary>
/// Semantic operand type, independent of storage width and ABI. Every
/// designation has its own domain and recursively typed content. Access
/// authority and dynamic lifetime are deliberately not type identity.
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
        internal EntityDomain Domain { get; }

        internal Designation(EntityType content, EntityDomain? domain = null)
        {
            Content = content ?? throw new ArgumentNullException(nameof(content));
            Domain = domain ?? EntityDomain.Local;
        }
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
