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
                t_int64 x 42;
                t_int64& result = Change(x);
                return @@result;
            }
        }
        """;
    private const string Provider = """
        export Mutate as change
        module (name:"provider",version:"0.1",author:"Ubytec")
        {
            func Mutate(t_int64& target) -> t_int64&
            {
                @target = 73;
                return @target;
            }
        }
        """;

    [Fact]
    public void CompilesLinksAndRunsSeparateSourceModules()
    {
        var consumer = PortableTypedSourceContracts.Compile(Consumer);
        var provider = PortableTypedSourceContracts.Compile(Provider, entry: null);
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
    public void VoidImportCanonicalizesUnreachableReturnToSignatureOnlyStub()
    {
        const string consumer = """
            import Notify from provider.notify (t_uint64) -> t_void
            module (name:"consumer",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_uint64
                {
                    call Notify(73UL);
                    return 42UL;
                }
            }
            """;
        const string provider = """
            export Notify as notify
            module (name:"provider",version:"0.1",author:"Ubytec")
            {
                func Notify(t_uint64 value) -> t_void
                {
                    return;
                }
            }
            """;
        var image = PortableTypedSourceContracts.Compile(consumer);
        var plan = PortableTypedBinary.DecodeModule(image);
        var import = Assert.Single(plan.Imports!);
        Assert.Equal(PortableTypedOperation.Trap, Assert.Single(plan.Functions[import.Stub].Code).Operation);
        var linked = PortableTypedModuleLinker.Link([new("consumer", image),
            new("provider", PortableTypedSourceContracts.Compile(provider, entry: null))], "consumer");
        Assert.Equal(42L, PortableTypedReference.Run(linked.Plan.Functions, linked.Plan.Entry).Value!.Value.Bits);
    }

    [Fact]
    public void LibraryHasNoSyntheticEntryAndCannotBeRunOrSelectedAsRoot()
    {
        byte[] library = PortableTypedSourceContracts.Compile(Provider, entry: null);
        var plan = PortableTypedBinary.DecodeModule(library);
        Assert.Equal(PortableTypedBinary.NoEntry, plan.Entry);
        Assert.Single(plan.Functions);
        Assert.Equal(0, Assert.Single(plan.Exports!).Function);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(library));
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link([new("provider", library)], "provider"));
        var payload = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(payload)));
    }

    [Fact]
    public void DeclaredReadCannotBindWritingProvider()
    {
        var consumer = PortableTypedSourceContracts.Compile(Consumer.Replace("readwrite", "read"));
        var provider = PortableTypedSourceContracts.Compile(Provider, entry: null);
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
