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
