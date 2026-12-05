using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class NominalTypeCatalogTests
{
    private static readonly Guid Id = Guid.Parse("11111111-1111-8111-8111-111111111111");
    private static readonly Guid OtherId = Guid.Parse("22222222-2222-8222-8222-222222222222");
    private static readonly string Digest = new('A', 64);
    private static NominalTypeDeclaration Claim(string authority = "vendor", string module = "math",
        string version = "1", Guid? id = null, string? digest = null) =>
        new(new(authority, module, version, id ?? Id), NominalDeclarationKind.Struct, "Vector", digest ?? Digest);

    [Fact]
    public void SameNameAndDefinitionDoNotCollapseDifferentOriginsOrDeclarations()
    {
        var a = Claim();
        var b = Claim(authority: "other");
        var c = Claim(module: "graphics");
        var d = Claim(id: OtherId);
        var e = Claim(version: "2");
        var catalog = new NominalTypeCatalog([e, c, a, d, b, a]);
        Assert.Equal(5, catalog.Declarations.Count);
        Assert.Equal(catalog.Declarations.ToArray(), new NominalTypeCatalog([a, b, c, d, e]).Declarations.ToArray());
        foreach (var claim in new[] {a, b, c, d, e})
            Assert.Equal(claim, catalog.Resolve(claim.Identity, Digest));
    }

    [Fact]
    public void SameIdentityCannotClaimIncompatibleDefinitions()
    {
        var a = Claim();
        Assert.Throws<InvalidDataException>(() => new NominalTypeCatalog([a, Claim(digest: new string('B', 64))]));
        Assert.Throws<InvalidDataException>(() => new NominalTypeCatalog([a, a with { Kind = NominalDeclarationKind.Class }]));
        var catalog = new NominalTypeCatalog([a]);
        Assert.Throws<InvalidDataException>(() => catalog.Resolve(a.Identity, new string('B', 64)));
        Assert.Throws<InvalidDataException>(() => catalog.Resolve(Claim(module: "missing").Identity, Digest));
    }

    [Fact]
    public void UsageQualifiersAndDisplayAliasesDoNotChangeDeclarationIdentity()
    {
        var claim = Claim();
        var catalog = new NominalTypeCatalog([claim]);
        var plain = catalog.Bind(new UType(PrimitiveType.CustomType, id: Id, name: "Vector"), claim.Identity, Digest);
        var alias = catalog.Bind(new UType(PrimitiveType.CustomType, id: Id, name: "Vec"), claim.Identity, Digest);
        var array = catalog.Bind(new UType(PrimitiveType.CustomType, TypeModifiers.IsArray, Id, "Vector", 4, 1),
            claim.Identity, Digest);
        Assert.Equal(plain, alias);
        Assert.Equal(plain.Identity, array.Identity);
        Assert.NotEqual(plain, array);
        Assert.Equal(4UL, array.FixedArraySize);
        Assert.Equal(1, array.DesignationDepth);
        Assert.Throws<InvalidDataException>(() => catalog.Bind(new UType(PrimitiveType.CustomType, name: "Vector"), claim.Identity, Digest));
        Assert.Throws<InvalidDataException>(() => catalog.Bind(new UType(PrimitiveType.CustomType, id: OtherId, name: "Vector"), claim.Identity, Digest));
        Assert.Throws<InvalidDataException>(() => catalog.Bind(new UType(PrimitiveType.Int64, id: Id), claim.Identity, Digest));
    }

    [Fact]
    public void RejectsUnnormalizedIdentifiersAndMalformedDigests()
    {
        Assert.Throws<InvalidDataException>(() => new NominalTypeCatalog([Claim(id: Guid.Empty)]));
        Assert.Throws<InvalidDataException>(() => new NominalTypeCatalog([Claim(id: Guid.NewGuid())]));
        Assert.Throws<InvalidDataException>(() => new NominalTypeCatalog([Claim(digest: "abc")]));
    }
}
