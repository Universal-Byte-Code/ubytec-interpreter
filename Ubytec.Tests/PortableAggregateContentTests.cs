using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Step = Ubytec.Language.Portable.PortableAggregateContract.Step;

namespace Ubytec.Tests;

public sealed class PortableAggregateContentTests
{
    private static readonly Guid Id = Guid.Parse("00112233-4455-8677-8899-aabbccddeeff");
    private static readonly NominalTypeIdentity Identity = new("test", "sample", "1", Id);
    private static readonly string Digest = new('A', 64);
    private static readonly NominalTypeCatalog Catalog = new([new(Identity, NominalDeclarationKind.Struct, "Sample", Digest)]);
    private static readonly UType Aggregate = new(PrimitiveType.CustomType, id: Id, name: "Sample");
    private static readonly IReadOnlyDictionary<Guid, NominalTypeUse> Claims =
        new Dictionary<Guid, NominalTypeUse> { [Id] = Catalog.Bind(Aggregate, Identity, Digest) };
    private static StaticStorageLayout Layout(ulong alignment, bool reversed = false)
    {
        var flag = StaticStorageLayout.Scalar(new(PrimitiveType.Bool), alignment);
        var numbers = StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), alignment), 2);
        return StaticStorageLayout.Aggregate(Aggregate, reversed
            ? new[] { ("Numbers", numbers), ("Flag", flag) }
            : new[] { ("Flag", flag), ("Numbers", numbers) });
    }

    [Fact]
    public void LogicalContentDoesNotDependOnNativePaddingAndProjectionDoesNotMutateSnapshot()
    {
        var narrow = Layout(1); var wide = Layout(8);
        Assert.NotEqual(narrow.Size, wide.Size);
        var a = PortableAggregateContract.Bind(narrow, Catalog, Claims);
        var b = PortableAggregateContract.Bind(wide, Catalog, Claims);
        Assert.Equal(a.Fingerprint, b.Fingerprint);
        Assert.Equal(3, a.CellCount);
        var bytes = a.Encode([new(PrimitiveType.Bool, 1), new(PrimitiveType.Int32, -73), new(PrimitiveType.Int32, 42)]);
        Assert.Equal(24, bytes.Length);
        Step[] path = [new Step.Field("Numbers"), new Step.Index(1)];
        Assert.Equal(42L, b.Read(bytes, path).Bits);
        var changed = b.Replace(bytes, path, new(PrimitiveType.Int32, -9));
        Assert.Equal(42L, a.Read(bytes, path).Bits);
        Assert.Equal(-9L, a.Read(changed, path).Bits);
        Assert.Equal(1L, b.Read(changed, [new Step.Field("Flag")]).Bits);
        Assert.NotEqual(a.Fingerprint, PortableAggregateContract.Bind(Layout(8, true), Catalog, Claims).Fingerprint);
    }

    [Fact]
    public void RejectsWrongTypeNoncanonicalContentBadPathAndUnadmittedNominalIdentity()
    {
        var contract = PortableAggregateContract.Bind(Layout(8), Catalog, Claims);
        var bytes = contract.Encode([new(PrimitiveType.Bool, 1), new(PrimitiveType.Int32, -1), new(PrimitiveType.Int32, 2)]);
        Step[] flag = [new Step.Field("Flag")];
        Assert.Throws<InvalidDataException>(() => contract.Replace(bytes, flag, new(PrimitiveType.Int32, 1)));
        Assert.Throws<InvalidDataException>(() => contract.Read(bytes, [new Step.Field("Numbers"), new Step.Index(2)]));
        Assert.Throws<InvalidDataException>(() => contract.Read(bytes, [new Step.Field("Numbers")]));
        Assert.Throws<InvalidDataException>(() => contract.Validate(bytes.AsSpan(1)));
        bytes[0] = 2;
        Assert.Throws<InvalidDataException>(() => contract.Validate(bytes));
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(Layout(8), Catalog,
            new Dictionary<Guid, NominalTypeUse>()));
        var wrong = Claims[Id] with { DefinitionDigest = new string('B', 64) };
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(Layout(8), Catalog,
            new Dictionary<Guid, NominalTypeUse> { [Id] = wrong }));
    }

    [Fact]
    public void RejectsOversizedAndUnsupportedLeafLayouts()
    {
        var scalar = StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8);
        var oversized = StaticStorageLayout.ArrayOf(scalar, PortableAggregateContract.MaxLeaves + 1);
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(oversized, Catalog, Claims));
        var unsupported = StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Float64), 8), 2);
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(unsupported, Catalog, Claims));
    }
}
