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

    // A name denotes a nominal binder in the closed source batch profile.
    // The dynamic medium is admitted separately and never derived from it.
    internal static Guid SourceBinder(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 63 ||
            !(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
            name.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '_')))
            throw new ArgumentException("Invalid medium name.");
        return new Guid(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("ubytec:process-medium:" + name)).AsSpan(0, 16), bigEndian: true);
    }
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

    // An exact admitted aggregate content contract, not a declaration ID,
    // a storage address, or a dynamic individual. Nominal identity and shape
    // are both committed by the fingerprint.
    internal sealed record Aggregate : EntityType
    {
        internal string Fingerprint { get; }

        internal Aggregate(string fingerprint)
        {
            if (fingerprint is null || fingerprint.Length != 64 ||
                fingerprint.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')))
                throw new InvalidDataException("Invalid aggregate type fingerprint.");
            Fingerprint = fingerprint;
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

    // Only the finite built-in scalar descriptors. No custom types,
    // modifiers, domain binders or dynamic identities are interned here.
    private static class ScalarDescriptors
    {
        internal static readonly Ordinary[] Values = Enumerable.Range(1, (int)PrimitiveType.Float128)
            .Select(i => Of((PrimitiveType)i)).ToArray();
    }

    internal static Ordinary OfCached(PrimitiveType type)
    {
        int index = (int)type - 1;
        return (uint)index < (uint)ScalarDescriptors.Values.Length
            ? ScalarDescriptors.Values[index] : Of(type);
    }

    internal static EntityType FromDeclared(UType type)
    {
        EntityType result = new Ordinary(new UType(type.Type, type.Modifiers, type.ID,
            type.Name, checked((nuint)type.FixedArraySize)));
        if (type.DesignationDomains is null)
            for (int i = 0; i < type.DesignationDepth; i++)
                result = new Designation(result);
        else
        {
            var layers = new Stack<DesignationDomainLayer>();
            for (var layer = type.DesignationDomains; layer is not null; layer = layer.Inner) layers.Push(layer);
            foreach (var layer in layers)
                result = new Designation(result, layer.Binder is Guid binder ? new EntityDomain.CommonMedium(binder) : EntityDomain.Local);
        }
        return result;
    }
}
