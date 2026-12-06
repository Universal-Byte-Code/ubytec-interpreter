using Ubytec.Language.AST;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableDependencyLinkerTests
{
    private static byte[] Compile(string source)
    {
        var c = SourceCompiler.CompileSemantic(source, processImage: false, enableModuleCalls: true);
        return PortableModuleFormat.Encode(c.Module, includeIndexedExecutable: true,
            portableContracts: c.PortableContracts);
    }

    private static byte[] Client() => Compile("""
        import Remote from math.Twice (t_int64) -> t_int64
        module (name:"client", version:"0.1", author:"Ubytec")
        {
            func Main(t_int64 value) -> t_int64
            {
                load value;
                push 1000;
                push 16384;
                call Remote;
                return;
            }
        }
        """);

    private static byte[] Provider(string type = "t_int64", string symbol = "Twice") => Compile($$"""
        export Twice as {{symbol}} ({{type}}) -> {{type}}
        module (name:"math", version:"0.1", author:"Ubytec")
        {
            func Twice({{type}} value) -> {{type}}
            {
                load value;
                return;
            }
        }
        """);

    [Fact]
    public void ResolvesTwoIndependentSlotsWithoutRewritingMediatedCalls()
    {
        byte[] client = Client(), provider = Provider();
        PortableLinkInput[] inputs = [new("b", client), new("math", provider), new("a", client)];
        var result = PortableDependencyLinker.Link(inputs);
        var reverse = PortableDependencyLinker.Link(inputs.Reverse());
        Assert.Equal(result.Imports.ToArray(), reverse.Imports.ToArray());
        var linked = result.Imports.Where(x => x.Kind == PortableImportResolutionKind.LinkedProvider).ToArray();
        Assert.Equal(2, linked.Length);
        Assert.Equal(new[] {"a", "b"}, linked.Select(x => x.Import.Module).ToArray());
        Assert.NotEqual(linked[0].Import.LinkedImportIndex, linked[1].Import.LinkedImportIndex);
        Assert.Equal(linked[0].Provider, linked[1].Provider);
        Assert.Equal(result.Link.Maps.Single(x => x.Module == "math").SourceDigest, linked[0].Provider!.SourceDigest);
        Assert.Equal(result.Link.Maps.Single(x => x.Module == "math").Functions[0], linked[0].Provider!.LinkedFunctionIndex);
        var calls = result.Link.Executable.Functions.SelectMany(x => x.Instructions).OfType<PortableCallInstruction>().ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, x => Assert.Equal(PortableCallTargetKind.Import, x.TargetKind));
        Assert.Equal(linked.Select(x => x.Import.LinkedImportIndex).Order().ToArray(), calls.Select(x => x.TargetIndex).Order().ToArray());
    }

    [Fact]
    public void MissingModuleCanRemainExternalButPresentModuleMustMatch()
    {
        byte[] client = Client();
        var result = PortableDependencyLinker.Link([new("client", client)]);
        var unresolved = Assert.Single(result.Imports, x => x.RequestedModule == "math");
        Assert.Equal(PortableImportResolutionKind.External, unresolved.Kind);
        Assert.Null(unresolved.Provider);
        Assert.Throws<InvalidDataException>(() => PortableDependencyLinker.Link([new("client", client)], true));
        Assert.Throws<InvalidDataException>(() => PortableDependencyLinker.Link(
            [new("client", client), new("math", Provider("t_uint64"))]));
        Assert.Throws<InvalidDataException>(() => PortableDependencyLinker.Link(
            [new("client", client), new("math", Provider(symbol: "Other"))]));
    }

    [Fact]
    public void SupervisorCannotBeShadowedByLinkedLibrary()
    {
        Assert.Throws<InvalidDataException>(() => PortableDependencyLinker.Link(
            [new(PortableDependencyLinker.SupervisorModule, Provider())]));
    }
}
