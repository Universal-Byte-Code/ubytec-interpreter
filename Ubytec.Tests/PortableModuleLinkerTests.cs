using Ubytec.Language.AST;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableModuleLinkerTests
{
    private static byte[] Library(string name, string type) {
        string text = $$"""
            module (name:"{{name}}", version:"0.1", author:"Ubytec")
            {
                func Helper({{type}} n) -> {{type}}
                {
                    load n;
                    return;
                }
                func Main({{type}} n) -> {{type}}
                {
                    load n;
                    call Helper;
                    return;
                }
            }
            """;
        var compilation = SourceCompiler.CompileSemantic(text, processImage: false);
        return PortableModuleFormat.Encode(compilation.Module, includeIndexedExecutable: true,
            portableContracts: compilation.PortableContracts);
    }

    [Fact]
    public void RebaseLocalCallsAndTypesIndependentlyOfDiscoveryOrder()
    {
        byte[] a = Library("a", "t_int32");
        byte[] b = Library("b", "t_int64");
        var result = PortableModuleLinker.Link([new("b", b), new("a", a)]);
        var reversed = PortableModuleLinker.Link([new("a", a), new("b", b)]);
        Assert.Equal(new[] {"a", "b"}, result.Maps.Select(x => x.Module).ToArray());
        Assert.Equal(new uint[] { 2, 3 }, result.Maps[1].Functions.ToArray());
        var call = Assert.Single(result.Executable.Functions[3].Instructions.OfType<PortableCallInstruction>());
        Assert.Equal(2u, call.TargetIndex);
        Assert.Equal(result.Executable.Types.ToArray(), reversed.Executable.Types.ToArray());
        // Test harness only: reuse an AST container to exercise the raw executable verifier.
        // The linker itself does not claim to generate a merged AST.
        var envelope = PortableBinaryCodec.Decode(a);
        byte[] linked = PortableBinaryCodec.Encode(envelope with { Executable = result.Executable });
        PortableBinaryVerifier.Verify(linked);
        Assert.Equal(linked, PortableBinaryCodec.Encode(envelope with { Executable = reversed.Executable }));
        Assert.Throws<InvalidDataException>(() => PortableModuleLinker.Link([new("a", a), new("a", b)]));
    }

    [Fact]
    public void MediatedImportsRemainDistinctEvenWhenRowsAreEqual()
    {
        const string source = """
            import Remote from math.Twice (t_int64) -> t_int64
            export Main as Execute (t_int64) -> t_int64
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
            """;
        var compilation = SourceCompiler.CompileSemantic(source, processImage: false, enableModuleCalls: true);
        byte[] image = PortableModuleFormat.Encode(compilation.Module, includeIndexedExecutable: true,
            portableContracts: compilation.PortableContracts);
        var result = PortableModuleLinker.Link([new("z", image), new("a", image)]);
        Assert.Equal(2, result.Executable.Imports.Count);
        Assert.Equal(new uint[] { 0 }, result.Maps[0].Imports.ToArray());
        Assert.Equal(new uint[] { 1 }, result.Maps[1].Imports.ToArray());
        var calls = result.Executable.Functions.SelectMany(x => x.Instructions).OfType<PortableCallInstruction>().ToArray();
        Assert.All(calls, x => Assert.Equal(PortableCallTargetKind.Import, x.TargetKind));
        Assert.Equal(new uint[] { 0, 1 }, calls.Select(x => x.TargetIndex).ToArray());
        Assert.Equal(new[] { "a::Execute", "z::Execute" },
            result.Executable.Exports.Select(x => result.Executable.Strings[(int)x.SymbolStringIndex]).ToArray());
        var envelope = PortableBinaryCodec.Decode(image);
        PortableBinaryVerifier.Verify(PortableBinaryCodec.Encode(envelope with { Executable = result.Executable }));
    }
}
