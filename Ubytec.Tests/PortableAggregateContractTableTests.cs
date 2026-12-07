using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class PortableAggregateContractTableTests
{
    private static PortableAggregateContract Bind(int count) => PortableAggregateContract.Bind(
        StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), (ulong)count),
        new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());

    [Fact]
    public void TableCanonicalizesOrderAndRequiresExactTrustedReferences()
    {
        var a = Bind(2); var b = Bind(3);
        var table = new PortableAggregateContractTable([a, b]);
        var bytes = table.Encode();
        Assert.Equal(bytes, new PortableAggregateContractTable([b, a]).Encode());
        var trusted = new Dictionary<string, PortableAggregateContract> { [a.Fingerprint] = a, [b.Fingerprint] = b };
        PortableAggregateContractTable.VerifyRaw(bytes);
        var decoded = PortableAggregateContractTable.Decode(bytes, trusted);
        Assert.Equal(bytes, decoded.Encode());
        var typeA = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(a.Fingerprint));
        var typeB = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(b.Fingerprint)).Designate();
        Assert.Same(a, decoded.Resolve(typeA));
        Assert.Same(b, decoded.Resolve(typeB));
        decoded.RequireExactReferences([typeA, typeB, typeA]);
        Assert.Throws<InvalidDataException>(() => decoded.RequireExactReferences([typeA]));
        Assert.Throws<InvalidDataException>(() => decoded.Resolve(PortableEntityTypeEntry.FromSemantic(
            new EntityType.Aggregate(Bind(4).Fingerprint))));
        Assert.Throws<InvalidDataException>(() => new PortableAggregateContractTable([a, a]));
        Assert.Throws<InvalidDataException>(() => PortableAggregateContractTable.Decode(bytes,
            new Dictionary<string, PortableAggregateContract> { [a.Fingerprint] = a }));
    }

    [Fact]
    public void RawPreflightRejectsTruncationTamperingAndTrailingData()
    {
        var bytes = new PortableAggregateContractTable([Bind(2), Bind(3)]).Encode();
        for (int i = 0; i < bytes.Length; i++)
            Assert.Throws<InvalidDataException>(() => PortableAggregateContractTable.VerifyRaw(bytes.AsSpan(0, i)));
        Assert.Throws<InvalidDataException>(() => PortableAggregateContractTable.VerifyRaw([.. bytes, 0]));
        bytes[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => PortableAggregateContractTable.VerifyRaw(bytes));
    }
}
