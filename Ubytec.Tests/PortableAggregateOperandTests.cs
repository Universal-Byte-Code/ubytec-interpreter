using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class PortableAggregateOperandTests
{
    private static readonly string Fingerprint = new('A', 64);
    private static readonly EntityDomain.CommonMedium A = new(EntityDomain.SourceBinder("A"));
    private static readonly EntityDomain.CommonMedium B = new(EntityDomain.SourceBinder("B"));

    [Fact]
    public void AggregateDesignationUsesExistingRecursiveOperandTypeAndInvariantContract()
    {
        var type = new EntityType.Aggregate(Fingerprint);
        var designation = RuntimeOperandTypes.Designate(type, A);
        Assert.Equal(type, RuntimeOperandTypes.Evaluate(designation));
        Assert.Equal(designation, RuntimeOperandTypes.Evaluate(RuntimeOperandTypes.Designate(designation)));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireAssignable(type, new EntityType.Aggregate(new string('B', 64))));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireAssignable(type, EntityType.Of(PrimitiveType.UInt64)));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequirePredicate(type));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.ScalarResult(0x20, type, type));
        Assert.Throws<InvalidDataException>(() => new EntityType.Aggregate(new string('a', 64)));
        Assert.Throws<InvalidDataException>(() => PortableEntityTypeEntry.FromSemantic(type));
    }

    [Fact]
    public void TransferChecksBothExactContentAndActualMedium()
    {
        Guid medium = Guid.NewGuid();
        var type = new EntityType.Aggregate(Fingerprint);
        var from = new EntityType.Designation(type, A);
        var to = new EntityType.Designation(type, B);
        var source = new EntityDomainEnvironment([(A, medium)]);
        var destination = new EntityDomainEnvironment([(B, medium)]);
        EntityDomainTransfer.RequireCompatible(to, from, source, destination);
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(to, from, source,
            new EntityDomainEnvironment([(B, Guid.NewGuid())])));
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(
            new EntityType.Designation(new EntityType.Aggregate(new string('B', 64)), B), from, source, destination));
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(
            new EntityType.Designation(EntityType.Of(PrimitiveType.UInt64), B), from, source, destination));
    }

    [Fact]
    public void BindingStorageUsesSameMediumOperandWithoutScalarCoercion()
    {
        var identity = new PortableAggregateDesignation(Guid.NewGuid(), new(Guid.NewGuid(), 1), A, Fingerprint);
        var operand = new EntityOperand<int, RuntimeCellValue>.MediumDesignation(identity);
        var storage = new EntityBindingStorage<int, RuntimeCellValue>(_ => true, value => EntityType.Of(value.Type),
            admitted => admitted == identity ? admitted.DescribeType() : throw new InvalidDataException("Unadmitted identity."));
        storage.Declare(1, identity.DescribeType());
        storage.Initialize(1, operand);
        Assert.Equal(operand, storage.Read(1, _ => EntityAccess.Read));
        Assert.False(identity.IsScalar);
        Assert.Equal(identity.DescribeType(), ((PortableMediumDesignation)identity).DescribeType());
        var scalar = new PortableMediumDesignation(identity.Medium, identity.Location, A);
        Assert.True(scalar.IsScalar);
        Assert.NotEqual<PortableMediumDesignation>(identity, scalar);
        storage.Declare(2, scalar.DescribeType());
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() => storage.Initialize(2, operand));
    }
}
