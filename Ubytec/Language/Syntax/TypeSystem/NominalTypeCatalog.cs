using System.Security.Cryptography;
using Ubytec.Language.HighLevel.Interfaces;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Syntax.TypeSystem;

/// <summary>Identity of a declaration, not its spelling, layout or runtime instance.
/// DeclarationId is the normalized semantic declaration UUID within the selected origin.</summary>
public sealed record NominalTypeIdentity(string Authority, string Module, string Version, Guid DeclarationId);

/// <summary>Portable declaration categories, distinct from representation and usage qualifiers.</summary>
public enum NominalDeclarationKind
{
    /// <summary>Interface declaration.</summary>
    Interface,
    /// <summary>Class declaration.</summary>
    Class,
    /// <summary>Structure declaration.</summary>
    Struct,
    /// <summary>Record declaration.</summary>
    Record,
    /// <summary>Enumeration declaration.</summary>
    Enum
}

/// <summary>A trusted declaration claim and exact definition-contract digest.</summary>
public sealed record NominalTypeDeclaration(NominalTypeIdentity Identity, NominalDeclarationKind Kind,
    string DisplayName, string DefinitionDigest)
{
    /// <summary>Construct a claim from a normalized declaration and caller-selected exact
    /// definition contract bytes. Does not authenticate the origin or validate the layout.</summary>
    public static NominalTypeDeclaration FromNormalized(string authority, string module, string version,
        IUbytecContextEntity declaration, ReadOnlySpan<byte> definitionContract)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        NominalDeclarationKind kind = declaration switch
        {
            Ubytec.Language.HighLevel.Interface => NominalDeclarationKind.Interface,
            Ubytec.Language.HighLevel.Class => NominalDeclarationKind.Class,
            Ubytec.Language.HighLevel.Struct => NominalDeclarationKind.Struct,
            Ubytec.Language.HighLevel.Record => NominalDeclarationKind.Record,
            Ubytec.Language.HighLevel.Enum => NominalDeclarationKind.Enum,
            _ => throw new InvalidDataException("Entity is not a nominal type declaration.")
        };
        if (definitionContract.IsEmpty) throw new InvalidDataException("Empty nominal definition contract.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-NOMINAL-DEFINITION-V0\0"u8);
        hash.AppendData(definitionContract);
        return new(new(authority, module, version, declaration.ID), kind, declaration.Name,
            Convert.ToHexString(hash.GetHashAndReset()));
    }
}

/// <summary>One resolved use of a nominal declaration. Constructors/qualifiers are separate
/// from the base declaration identity; neither implies structural compatibility.</summary>
[CLSCompliant(false)]
public sealed record NominalTypeUse(NominalTypeIdentity Identity, string DefinitionDigest,
    TypeModifiers Modifiers, ulong FixedArraySize, int DesignationDepth);

/// <summary>Immutable, host-selected nominal type catalog. No name-based fallback or global state.</summary>
public sealed class NominalTypeCatalog
{
    private readonly Dictionary<NominalTypeIdentity, NominalTypeDeclaration> declarations = new();

    /// <summary>Build a catalog from trusted nominal declarations, validating their identities.</summary>
    public NominalTypeCatalog(IEnumerable<NominalTypeDeclaration> trustedDeclarations)
    {
        ArgumentNullException.ThrowIfNull(trustedDeclarations);
        foreach (var entry in trustedDeclarations)
        {
            Validate(entry);
            if (declarations.TryGetValue(entry.Identity, out var previous))
            {
                if (previous != entry)
                    throw new InvalidDataException("Conflicting claims for the same nominal declaration identity.");
                continue;
            }
            declarations.Add(entry.Identity, entry);
        }
        Declarations = Array.AsReadOnly(declarations.Values
            .OrderBy(x => x.Identity.Authority, StringComparer.Ordinal)
            .ThenBy(x => x.Identity.Module, StringComparer.Ordinal)
            .ThenBy(x => x.Identity.Version, StringComparer.Ordinal)
            .ThenBy(x => x.Identity.DeclarationId.ToString("N"), StringComparer.Ordinal).ToArray());
    }

    /// <summary>Admitted nominal declarations.</summary>
    public IReadOnlyList<NominalTypeDeclaration> Declarations { get; }

    /// <summary>Resolve by complete identity and pinned definition digest, never by name.</summary>
    public NominalTypeDeclaration Resolve(NominalTypeIdentity identity, string expectedDigest)
    {
        if (!declarations.TryGetValue(identity, out var declaration))
            throw new InvalidDataException("Unknown nominal declaration identity.");
        if (!string.Equals(declaration.DefinitionDigest, expectedDigest, StringComparison.Ordinal))
            throw new InvalidDataException("Nominal definition digest mismatch.");
        return declaration;
    }

    /// <summary>Bind an already resolved semantic custom type to an independently selected origin.
    /// Parser-local or missing IDs are not repaired by display-name matching.</summary>
    [CLSCompliant(false)]
    public NominalTypeUse Bind(UType type, NominalTypeIdentity identity, string expectedDigest)
    {
        if (type.Type != PrimitiveType.CustomType || type.ID != identity.DeclarationId)
            throw new InvalidDataException("Custom type must reference the normalized declaration identity.");
        var declaration = Resolve(identity, expectedDigest);
        return new(declaration.Identity, declaration.DefinitionDigest,
            type.Modifiers, type.FixedArraySize, type.DesignationDepth);
    }

    private static void Validate(NominalTypeDeclaration entry)
    {
        if (entry is null || entry.Identity is null ||
            string.IsNullOrWhiteSpace(entry.Identity.Authority) ||
            string.IsNullOrWhiteSpace(entry.Identity.Module) ||
            string.IsNullOrWhiteSpace(entry.Identity.Version) ||
            entry.Identity.DeclarationId == Guid.Empty ||
            entry.Identity.DeclarationId.ToString("N")[12] != '8' ||
            !"89ab".Contains(entry.Identity.DeclarationId.ToString("N")[16]) ||
            !Enum.IsDefined(entry.Kind) ||
            string.IsNullOrWhiteSpace(entry.DisplayName) ||
            entry.DefinitionDigest is null || entry.DefinitionDigest.Length != 64 ||
            entry.DefinitionDigest.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid nominal type declaration claim.");
    }
}
