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
                t_uint64&[M] d M.Counter;
                @d = 73UL;
                return @@d;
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
    public void QualifiedIndividualUsesExistingLoadStoreAndIdentityOperations()
    {
        string source = Source.Replace("t_uint64&[M] d M.Counter", "M.Counter = 73UL")
            .Replace("@d = 73UL", "nop").Replace("return @@d", "return @M.Counter");
        var batch = PortableTypedProcessSource.Compile(source);
        var code = batch.Plan.Functions[batch.Entries[0]].Code;
        Assert.Contains(code, i => i.Operation == Op.SharedDesignate);
        Assert.Contains(code, i => i.Operation == Op.StoreResult);
        Assert.Contains(code, i => i.Operation == Op.Evaluate);
        var run = PortableTypedProcessSource.Run(batch);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(73L, run.Results[0].Value!.Value.Bits);
        Assert.ThrowsAny<Exception>(() => PortableTypedProcessSource.Compile(source.Replace("return @M.Counter", "return @M.Unknown")));
        Assert.ThrowsAny<Exception>(() => PortableTypedProcessSource.Compile(source.Replace("grant A M.Counter readwrite", "")));
        var identity = source.Replace("func Main() -> t_uint64", "func Main() -> t_bool")
            .Replace("M.Counter = 73UL", "nop").Replace("return @M.Counter", "return M.Counter == M.Counter")
            .Replace("readwrite", "identity");
        var compare = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(identity));
        using var compareSnapshot = compare.Snapshot;
        Assert.Null(compare.Results[0].Fault);
        Assert.Equal(1L, compare.Results[0].Value!.Value.Bits);
        Assert.DoesNotContain(compare.Events, e => e.Effect?.Shared is not null);
        // Lexical symbols shadow medium names; they cannot accidentally
        // redirect a member selection to the medium.
        Assert.ThrowsAny<Exception>(() => PortableTypedProcessSource.Compile(
            source.Replace("M.Counter = 73UL", "t_uint64 M 1UL")));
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
