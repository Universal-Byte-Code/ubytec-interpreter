using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class ActivationRegionBindingTests
{
    private static StaticStorageLayout Region()
    {
        var cell = StaticStorageLayout.Scalar(new UType(PrimitiveType.UInt16), 8);
        return StaticStorageLayout.Aggregate(
            new UType(PrimitiveType.CustomType, id: Guid.NewGuid(), name: "Buffer"),
            [("items", StaticStorageLayout.ArrayOf(cell, 3))]);
    }

    private static string Compile(string source, CompilationScopes scopes) =>
        ScalarExpressions.CompileNative(
            ScalarExpressions.Parse([new SyntaxToken(source, 1, 0, source.Length, [])]),
            null, scopes);

    [Fact]
    public void FrameOwnedRegionUsesOrdinarySymbolResolutionAndDiesWithActivation()
    {
        var storage = new ActivationStorageLayout();
        var scalar = storage.ReserveBinding("sentinel", new UType(PrimitiveType.Int64));
        var buffer = storage.ReserveBinding("buffer", Region());
        var frame = new ScopeContext
        {
            StartLabel = "region_activation",
            DeclaredByKeyword = "func",
            FrameSize = storage.FrameSize
        };
        frame.Symbols.Add(scalar.Name, scalar);
        frame.Symbols.Add(buffer.Name, buffer);
        var scopes = new CompilationScopes();
        scopes.Push(frame);

        string body = $"region_activation:\n  push rbp\n  mov rbp, rsp\n  sub rsp, {frame.FrameSize}\n" +
            $"  mov qword {scalar.Address}, 999\n" +
            Compile("@buffer.items[1] = 41", scopes) + "  pop rax\n" +
            Compile("++@buffer.items[1]", scopes) + "  pop rax\n" +
            Compile("@buffer.items[1] + @sentinel", scopes) +
            "  pop rax\n  mov rsp, rbp\n  pop rbp\n  ret\n";
        Assert.Equal(new long[] { 1041, 1041 },
            NativeStack.Run("call region_activation\n  push rax\n  call region_activation\n  push rax", 2, body));

        scopes.Pop();
        Assert.Throws<SyntaxException>(() => Compile("@buffer.items[1]", scopes));
    }

    [Fact]
    public void RegionCannotBeReadOrWrittenAsAWholeCell()
    {
        var storage = new ActivationStorageLayout();
        var binding = storage.ReserveBinding("buffer", Region());
        var scopes = new CompilationScopes();
        var frame = new ScopeContext { DeclaredByKeyword = "func" };
        frame.Symbols.Add(binding.Name, binding);
        scopes.Push(frame);

        Assert.Throws<SyntaxException>(() => Compile("@buffer", scopes));
        Assert.Throws<SyntaxException>(() => Compile("@buffer = 1", scopes));
        Assert.Throws<SyntaxException>(() => new MemoryOperations.LOAD("buffer").Compile(scopes));
        Assert.Throws<SyntaxException>(() => new MemoryOperations.STORE("buffer").Compile(scopes));
    }

    [Fact]
    public void StrongerAlignmentIsRejectedBeforeReservation()
    {
        var storage = new ActivationStorageLayout();
        var wide = StaticStorageLayout.Scalar(new UType(PrimitiveType.UInt128), 16);
        Assert.Throws<ArgumentOutOfRangeException>(() => storage.ReserveBinding("wide", wide));
        Assert.Equal(0, storage.UsedBytes);
    }
}
