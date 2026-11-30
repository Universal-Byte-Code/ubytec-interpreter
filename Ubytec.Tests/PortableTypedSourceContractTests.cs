using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableTypedSourceContractTests
{
    private const string Consumer = """
        import Change from provider.change (t_int64& readwrite) -> t_int64& returns (0)
        module (name:"consumer",version:"0.1",author:"Ubytec")
        {
            func Main() -> t_int64
            {
                t_int64 x 42
                t_int64& result = Change(x)
                return @@result
            }
        }
        """;
    private const string Provider = """
        export Mutate as change
        module (name:"provider",version:"0.1",author:"Ubytec")
        {
            func Main() -> t_int64
            {
                return 0
            }
            func Mutate(t_int64& target) -> t_int64&
            {
                @target = 73
                return @target
            }
        }
        """;

    [Fact]
    public void CompilesLinksAndRunsSeparateSourceModules()
    {
        var consumer = PortableTypedSourceContracts.Compile(Consumer);
        var provider = PortableTypedSourceContracts.Compile(Provider);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(consumer));
        var plan = PortableTypedBinary.DecodeModule(consumer);
        Assert.Single(plan.Imports!);
        Assert.Equal("provider", plan.Imports![0].Module);
        Assert.Equal(PortableLoanAccess.Read | PortableLoanAccess.Write, plan.Imports[0].Limit.Access[0]);
        Assert.Equal(new[] { 0 }, plan.Imports[0].Limit.ReturnArguments);
        var linked = PortableTypedModuleLinker.Link([new("provider", provider), new("consumer", consumer)], "consumer");
        Assert.Equal(73L, PortableTypedReference.Run(linked.Plan.Functions, linked.Plan.Entry).Value!.Value.Bits);
        Assert.Equal(consumer, PortableTypedSourceContracts.Compile(Consumer));
    }

    [Fact]
    public void DeclaredReadCannotBindWritingProvider()
    {
        var consumer = PortableTypedSourceContracts.Compile(Consumer.Replace("readwrite", "read"));
        var provider = PortableTypedSourceContracts.Compile(Provider);
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(
            [new("consumer", consumer), new("provider", provider)], "consumer"));
    }

    [Theory]
    [InlineData("t_int64& readwrite", "t_int64&")]
    [InlineData("t_int64& readwrite", "t_int64 read")]
    [InlineData("returns (0)", "")]
    [InlineData("returns (0)", "returns (1)")]
    public void RejectsMalformedOrImplicitLoanContracts(string oldValue, string newValue)
    {
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.Compile(Consumer.Replace(oldValue, newValue)));
    }

    [Fact]
    public void RejectsExportOfAnImportAlias()
    {
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.Compile(
            "export Change as bad\n" + Consumer));
    }
}
