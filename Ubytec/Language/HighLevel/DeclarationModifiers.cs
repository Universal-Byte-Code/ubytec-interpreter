using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.HighLevel;

/// <summary>Common declaration modifier axes. Context ownership is independent
/// of visibility, storage/linkage flags, and mutability.</summary>
internal static class DeclarationModifiers
{
    internal const TypeModifiers Visibility = TypeModifiers.Public | TypeModifiers.Private |
        TypeModifiers.Protected | TypeModifiers.Internal;
    internal const TypeModifiers Confidentiality = TypeModifiers.Secret;
    internal const TypeModifiers Storage = TypeModifiers.Local | TypeModifiers.Global;
    internal const TypeModifiers Mutability = TypeModifiers.Const | TypeModifiers.ReadOnly;
    internal const TypeModifiers Dispatch = TypeModifiers.Abstract | TypeModifiers.Virtual |
        TypeModifiers.Override | TypeModifiers.Sealed;

    private static bool Multiple(TypeModifiers flags)
    {
        uint bits = unchecked((uint)flags);
        return (bits & (bits - 1)) != 0;
    }

    internal static void ValidateExclusive(TypeModifiers flags, string declaration)
    {
        if (Multiple(flags & Visibility)) throw new Exception($"{declaration} cannot have more than one access modifier.");
        if (Multiple(flags & Storage)) throw new Exception($"{declaration} cannot be both global and local.");
    }

    internal static void ValidateMutability(TypeModifiers flags, string declaration)
    {
        if (Multiple(flags & Mutability)) throw new Exception($"{declaration} cannot be both const and readonly.");
    }

    internal static void ValidateFrameBinding(TypeModifiers flags, string declaration, bool argument)
    {
        var invalid = flags & (Visibility | Confidentiality | Storage | Dispatch | (argument ? TypeModifiers.Const : TypeModifiers.None));
        if (invalid != 0) throw new Exception($"{declaration} has invalid modifiers: {invalid}");
        ValidateMutability(flags, declaration);
    }
}
