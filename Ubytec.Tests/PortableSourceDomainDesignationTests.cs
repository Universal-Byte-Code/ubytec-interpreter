using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableSourceDomainDesignationTests
{
    private const string Source = """
        process A = Main
        medium M
        shared M.Counter : t_uint64 = 10UL
        grant A M.Counter readwrite
        module (name:"domain",version:"0.1",author:"Ubytec")
        {
            func Main() -> t_uint64
            {
                t_uint64&[M] d designate_M_Counter()
                @d = 73UL
                return @@d
            }
        }
        """;

    [Fact]
    public void CommonDesignationBindingUsesOrdinaryEvaluationAndAssignment()
    {
        var batch = PortableTypedProcessSource.Compile(Source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        var main = plan.Functions[batch.Entries[0]];
        var type = Assert.Single(main.Bindings);
        Assert.True(type.HasCommonDomains);
        Assert.Equal(new EntityDomain.CommonMedium(EntityDomain.SourceBinder("M")), type.Domains!.Domain);
        Assert.Contains(main.Code, i => i.Operation == Op.SharedDesignate);
        Assert.Contains(main.Code, i => i.Operation == Op.StoreResult);
        Assert.Contains(main.Code, i => i.Operation == Op.Evaluate);
        var result = PortableTypedTemporal.RunProcessModule(batch.Image);
        using var snapshot = result.Snapshot;
        Assert.Null(result.Results[0].Fault);
        Assert.Equal(73L, result.Results[0].Value!.Value.Bits);
    }

    [Fact]
    public void LocalAndDifferentNominalDomainAreNotAssignmentCompatible()
    {
        Assert.ThrowsAny<Exception>(() => PortableTypedProcessSource.Compile(Source.Replace("t_uint64&[M] d", "t_uint64& d")));
        Assert.ThrowsAny<Exception>(() => PortableTypedProcessSource.Compile(Source.Replace("t_uint64&[M] d", "t_uint64&[Other] d")));
        var batch = PortableTypedProcessSource.Compile(Source.Replace("readwrite", "identity"));
        var result = PortableTypedTemporal.RunProcessModule(batch.Image);
        using var snapshot = result.Snapshot;
        Assert.IsType<InvalidDataException>(result.Results[0].Fault);
    }

    [Fact]
    public void DeclarationLayersRetainStructuralEqualityAndInnerOuterOrder()
    {
        var a = EntityDomain.SourceBinder("A");
        var b = EntityDomain.SourceBinder("B");
        var declared = new UType(PrimitiveType.UInt64, designationDepth: 3,
            designationDomains: new(b, new(null, new(a, null))));
        var expected = new EntityType.Designation(new EntityType.Designation(
            new EntityType.Designation(EntityType.Of(PrimitiveType.UInt64), new EntityDomain.CommonMedium(a))),
            new EntityDomain.CommonMedium(b));
        Assert.Equal(expected, EntityType.FromDeclared(declared));
        Assert.Equal(expected, PortableEntityTypeEntry.FromDeclared(declared).ToEntityType());
        Assert.NotEqual(declared, new UType(PrimitiveType.UInt64, designationDepth: 3));
        Assert.Throws<ArgumentException>(() => new UType(PrimitiveType.UInt64, designationDepth: 2,
            designationDomains: new(a, null)));
    }
}
