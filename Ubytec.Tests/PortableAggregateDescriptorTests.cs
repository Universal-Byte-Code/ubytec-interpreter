using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class PortableAggregateDescriptorTests
{
    private static PortableAggregateContract Bind(int count) => PortableAggregateContract.Bind(
        StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), (ulong)count),
        new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());

    [Fact]
    public void AggregateTerminalPreservesRecursiveDomainsAndCanonicalFingerprint()
    {
        var contract = Bind(2);
        var domain = new EntityDomain.CommonMedium(EntityDomain.SourceBinder("M"));
        var ordinary = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        var entry = ordinary.Designate(domain).Designate();
        byte[] bytes = entry.Encode();
        Assert.Equal(51, bytes.Length);
        Assert.Equal((byte)1, bytes[0]);
        Assert.Equal((byte)2, bytes[1]);
        Assert.Equal((byte)3, bytes[18]);
        Assert.Equal(Convert.FromHexString(contract.Fingerprint), bytes[19..]);
        Assert.Equal(entry, PortableEntityTypeEntry.Decode(bytes));
        Assert.Equal(entry.ToEntityType(), PortableEntityTypeEntry.Decode(bytes).ToEntityType());
        Assert.False(ordinary.IsScalarCell);
        Assert.Equal(ordinary, entry.Evaluate().Evaluate());
        Assert.Throws<InvalidDataException>(() => ordinary.ToDeclared());
        for (int i = 0; i < bytes.Length; i++)
            Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode(bytes.AsSpan(0, i)));
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.Decode([.. bytes, 0]));
    }

    [Fact]
    public void CanonicalDescriptorRequiresExactTrustedContract()
    {
        var contract = Bind(2); var other = Bind(3);
        byte[] bytes = contract.EncodeDescriptor();
        Assert.Equal(16, bytes.Length);
        var table = new Dictionary<string, PortableAggregateContract> { [contract.Fingerprint] = contract };
        Assert.Same(contract, PortableAggregateContract.ResolveDescriptor(bytes, table));
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.ResolveDescriptor(other.EncodeDescriptor(), table));
        for (int i = 0; i < bytes.Length; i++)
            Assert.Throws<InvalidDataException>(() => PortableAggregateContract.ResolveDescriptor(bytes.AsSpan(0, i), table));
        bytes[4] ^= 1;
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.ResolveDescriptor(bytes, table));
        Assert.Same(contract, PortableAggregateContract.ResolveDescriptor(contract.EncodeDescriptor(), table));
    }
}
