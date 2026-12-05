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
        Assert.Equal(type, PortableEntityTypeEntry.FromSemantic(type).ToEntityType());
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

    [Fact]
    public void LocalSubtreeStorageChecksTypeLifetimeAndSelectedRights()
    {
        var module = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations("""
            module (name:"subtree-storage",version:"1",author:"Ubytec")
            {
                struct Pair
                {
                    field t_Inner Left
                    field t_Inner Right
                }
                struct Inner
                {
                    field t_int64 Number
                }
            }
            """);
        var environment = PortableSourceNominalContracts.Bind(module, "origin");
        var root = environment.ByDeclaration[module.Structs[0].ID];
        var inner = environment.ByDeclaration[module.Structs[1].ID];
        var left = root.Select([new PortableAggregateContract.Step.Field("Left")]);
        var right = root.Select([new PortableAggregateContract.Step.Field("Right")]);
        var target = new EntityOperand<int, RuntimeCellValue>.SubtreeDesignation(1, left);
        var sibling = new EntityOperand<int, RuntimeCellValue>.SubtreeDesignation(1, right);
        var live = new HashSet<int> { 1, 2, 3 };
        var bank = new EntityBindingStorage<int, RuntimeCellValue>(live.Contains, value => EntityType.Of(value.Type));
        bank.Declare(1, new EntityType.Aggregate(root.Fingerprint));
        bank.Initialize(1, new EntityOperand<int, RuntimeCellValue>.AggregateValue(new(root,
            [new(PrimitiveType.Int64, 12), new(PrimitiveType.Int64, 42)])));
        bank.Declare(2, new EntityType.Designation(new EntityType.Aggregate(inner.Fingerprint)));
        bank.Initialize(2, target);
        Assert.Equal(EntityOperandKind.Designation, target.Kind);
        Assert.Equal(target, bank.Read(2, _ => EntityAccess.Read));
        EntityAccess Access(EntityOperand<int, RuntimeCellValue>.SubtreeDesignation d) =>
            d == target ? EntityAccess.Read | EntityAccess.Write : EntityAccess.None;
        var snapshot = Assert.IsType<EntityOperand<int, RuntimeCellValue>.AggregateValue>(bank.ReadSubtree(target, Access));
        Assert.Equal(12L, snapshot.Content.Read(0).Bits);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() => bank.ReadSubtree(sibling, Access));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() => bank.Read(1, _ => EntityAccess.None));
        var replacement = new EntityOperand<int, RuntimeCellValue>.AggregateValue(new(inner, [new(PrimitiveType.Int64, 73)]));
        var update = bank.PrepareUpdate();
        update.WriteSubtree(target, replacement, _ => EntityAccess.Write);
        Assert.Equal(12L, Assert.IsType<EntityOperand<int, RuntimeCellValue>.AggregateValue>(bank.ReadSubtree(target, Access)).Content.Read(0).Bits);
        update.Validate(bank);
        update.Commit(bank);
        Assert.Equal(73L, Assert.IsType<EntityOperand<int, RuntimeCellValue>.AggregateValue>(bank.ReadSubtree(target, Access)).Content.Read(0).Bits);
        Assert.Equal(42L, Assert.IsType<EntityOperand<int, RuntimeCellValue>.AggregateValue>(bank.ReadSubtree(sibling, _ => EntityAccess.Read)).Content.Read(0).Bits);
        Assert.Equal(12L, snapshot.Content.Read(0).Bits);
        bank.Declare(3, new EntityType.Aggregate(inner.Fingerprint), readOnly: true);
        bank.Initialize(3, replacement);
        var wrong = new EntityOperand<int, RuntimeCellValue>.SubtreeDesignation(3, left);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() => bank.ReadSubtree(wrong, _ => EntityAccess.Read));
        live.Remove(1);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() => bank.ReadSubtree(target, Access));
    }
}
