using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class RuntimeOperandTypesTests
{
    private static EntityType Wire(PrimitiveType type, int depth) =>
        PortableEntityTypeEntry.Decode(new PortableEntityTypeEntry(type, TypeModifiers.None, depth).Encode()).ToEntityType();

    [Fact]
    public void DecodedDesignationsShareRecursiveEvaluationAndInvariantAssignment()
    {
        var scalar = Wire(PrimitiveType.Int64, 0);
        var first = Wire(PrimitiveType.Int64, 1);
        var second = Wire(PrimitiveType.Int64, 2);
        Assert.Equal(first, RuntimeOperandTypes.Designate(scalar));
        Assert.Equal(first, RuntimeOperandTypes.Evaluate(second));
        Assert.Equal(scalar, RuntimeOperandTypes.Evaluate(first));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.Evaluate(scalar));
        RuntimeOperandTypes.RequireAssignable(first, Wire(PrimitiveType.Int64, 1));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireAssignable(first, scalar, (_, _) => true));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireAssignable(first, Wire(PrimitiveType.UInt64, 1), (_, _) => true));
    }

    [Fact]
    public void DomainIsInvariantAtEachDesignationLayer()
    {
        var value = Wire(PrimitiveType.Int64, 0);
        var a = new EntityDomain.CommonMedium(Guid.NewGuid());
        var b = new EntityDomain.CommonMedium(Guid.NewGuid());
        var local = RuntimeOperandTypes.Designate(value);
        var shared = RuntimeOperandTypes.Designate(value, a);
        var other = RuntimeOperandTypes.Designate(value, b);
        Assert.NotEqual(local, shared);
        Assert.NotEqual(shared, other);
        Assert.Equal(value, RuntimeOperandTypes.Evaluate(shared));
        var localOuter = RuntimeOperandTypes.Designate(shared);
        var sharedOuter = RuntimeOperandTypes.Designate(local, a);
        Assert.NotEqual(localOuter, sharedOuter);
        Assert.Equal(shared, RuntimeOperandTypes.Evaluate(localOuter));
        Assert.Equal(local, RuntimeOperandTypes.Evaluate(sharedOuter));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireAssignable(shared, local));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireAssignable(shared, other));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireJoin([localOuter], [sharedOuter]));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireIdentityComparable(local, shared));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireIdentityComparable(shared, other));
        RuntimeOperandTypes.RequireIdentityComparable(shared,
            RuntimeOperandTypes.Designate(Wire(PrimitiveType.UInt64, 0), a));
    }

    [Fact]
    public void CommunicationRequiresCommonMediumInstantiationNotJustMatchingTypeNames()
    {
        var value = Wire(PrimitiveType.Int64, 0);
        var a = new EntityDomain.CommonMedium(Guid.NewGuid());
        var b = new EntityDomain.CommonMedium(Guid.NewGuid());
        Guid medium = Guid.NewGuid();
        var source = new EntityDomainEnvironment([(a, medium)]);
        var destination = new EntityDomainEnvironment([(b, medium)]);
        var isolated = new EntityDomainEnvironment([(a, Guid.NewGuid())]);
        var origin = RuntimeOperandTypes.Designate(value, a);
        var target = RuntimeOperandTypes.Designate(value, b);
        EntityDomainTransfer.RequireCompatible(target, origin, source, destination);
        EntityDomainTransfer.RequireCompatible(value, value, EntityDomainEnvironment.Empty, EntityDomainEnvironment.Empty);
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(origin, origin, source, isolated));
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(origin, origin, source, EntityDomainEnvironment.Empty));
        var local = RuntimeOperandTypes.Designate(value);
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(local, local, source, destination));
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(target, local, source, destination));
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(value, origin, source, destination));
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(
            RuntimeOperandTypes.Designate(Wire(PrimitiveType.UInt64, 0), b), origin, source, destination));
    }

    [Fact]
    public void NestedDesignationTransferRequiresACommonMediumAtEveryLayer()
    {
        var value = Wire(PrimitiveType.Int64, 0);
        var a = new EntityDomain.CommonMedium(Guid.NewGuid());
        var b = new EntityDomain.CommonMedium(Guid.NewGuid());
        var c = new EntityDomain.CommonMedium(Guid.NewGuid());
        var d = new EntityDomain.CommonMedium(Guid.NewGuid());
        Guid outer = Guid.NewGuid(), inner = Guid.NewGuid();
        var source = new EntityDomainEnvironment([(a, outer), (c, inner)]);
        var destination = new EntityDomainEnvironment([(b, outer), (d, inner)]);
        var origin = RuntimeOperandTypes.Designate(RuntimeOperandTypes.Designate(value, c), a);
        var target = RuntimeOperandTypes.Designate(RuntimeOperandTypes.Designate(value, d), b);
        EntityDomainTransfer.RequireCompatible(target, origin, source, destination);
        var localInside = RuntimeOperandTypes.Designate(RuntimeOperandTypes.Designate(value), a);
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(target, localInside, source, destination));
        var wrongInner = new EntityDomainEnvironment([(b, outer), (d, Guid.NewGuid())]);
        Assert.Throws<InvalidDataException>(() => EntityDomainTransfer.RequireCompatible(target, origin, source, wrongInner));
        Assert.Throws<InvalidDataException>(() => new EntityDomainEnvironment([(a, outer), (a, inner)]));
        Assert.Throws<ArgumentException>(() => new EntityDomain.CommonMedium(Guid.Empty));
    }

    [Fact]
    public void DesignationCannotBecomeArithmeticPredicateOrScalarComparison()
    {
        var scalar = Wire(PrimitiveType.Int64, 0);
        var reference = Wire(PrimitiveType.Int64, 1);
        var values = new List<EntityType> { scalar, reference };
        foreach (byte opcode in new byte[] { 0x20, 0x25, 0x40 })
        {
            Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.ApplyScalar(values, opcode));
            Assert.Equal(new[] { scalar, reference }, values);
        }
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequirePredicate(reference));
        RuntimeOperandTypes.RequirePredicate(scalar);
        values[1] = RuntimeOperandTypes.Evaluate(reference);
        RuntimeOperandTypes.ApplyScalar(values, 0x20);
        Assert.Equal(scalar, Assert.Single(values));
    }

    [Fact]
    public void StackMovesPreserveTypesAndProtectedPrefixes()
    {
        var scalar = Wire(PrimitiveType.Int64, 0);
        var reference = Wire(PrimitiveType.Int64, 1);
        var nested = Wire(PrimitiveType.Int64, 2);
        var values = new List<EntityType> { scalar, reference, nested };
        RuntimeOperandTypes.ApplyStack(values, 0x1D, 1, floor: 1);
        Assert.Equal(new[] { scalar, reference, nested, reference }, values);
        RuntimeOperandTypes.ApplyStack(values, 0x14, floor: 1);
        Assert.Equal(new[] { scalar, reference, reference, nested }, values);
        var prior = values.ToArray();
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.ApplyStack(values, 0x1D, 3, floor: 1));
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.ApplyStack(values, 0x0D, floor: 1));
        Assert.Equal(prior, values);
        RuntimeOperandTypes.RequireJoin(prior, values);
        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.RequireJoin(prior, new[] { scalar, reference, reference, scalar }));
    }
}
