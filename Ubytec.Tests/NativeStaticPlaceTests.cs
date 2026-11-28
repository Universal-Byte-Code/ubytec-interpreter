using System.Runtime.InteropServices;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class NativeStaticPlaceTests
{
    private static StaticStorageLayout Layout()
    {
        var item = StaticStorageLayout.Aggregate(new UType(PrimitiveType.CustomType,
            id: Guid.NewGuid(), name: "Item"),
            [("tag", StaticStorageLayout.Scalar(new UType(PrimitiveType.Byte), 8)),
             ("value", StaticStorageLayout.Scalar(new UType(PrimitiveType.UInt16), 8))]);
        return StaticStorageLayout.Aggregate(new UType(PrimitiveType.CustomType,
            id: Guid.NewGuid(), name: "Root"),
            [("header", StaticStorageLayout.Scalar(new UType(PrimitiveType.UInt64), 8)),
             ("items", StaticStorageLayout.ArrayOf(item, 3))]);
    }

    [Theory]
    [InlineData("@root.items[Next()].value", 65535, 65535)]
    [InlineData("@root.items[Next()].value = 65538", 2, 2)]
    [InlineData("++@root.items[Next()].value", 0, 0)]
    [InlineData("@root.items[Next()].value++", 65535, 0)]
    [InlineData("@root.items[Next()].value--", 65535, 65534)]
    public void NativeAccessPreservesRegionAndEvaluatesIndexOnce(string source, int result, int stored)
    {
        var layout = Layout();
        int size = checked((int)layout.Size);
        int offset = checked((int)(layout.Field("items").Offset +
            layout.Field("items").Layout.ElementOffset(1) +
            layout.Field("items").Layout.Element!.Field("value").Offset));
        nint memory = Marshal.AllocHGlobal(size);
        nint counter = Marshal.AllocHGlobal(8);
        try
        {
            byte[] expected = Enumerable.Repeat((byte)0xA5, size).ToArray();
            expected[offset] = expected[offset + 1] = 255;
            Marshal.Copy(expected, 0, memory, size);
            Marshal.WriteInt64(counter, 0);
            var scopes = new CompilationScopes();
            var context = new ScopeContext { StartLabel = "native_static_test" };
            context.Callables.Add("Next", new CallableBinding("Next", "next_index", 0,
                new UType(PrimitiveType.Int64)));
            scopes.Push(context);
            var expression = ScalarExpressions.Parse([new SyntaxToken(source, 1, 0, source.Length, [])]);
            string body = ScalarExpressions.CompileNative(expression, null, scopes,
                resolveStorage: name =>
                {
                    Assert.Equal("root", name);
                    return new(layout, $"mov rax, 0x{unchecked((ulong)memory):X16}\n  push rax");
                });
            string next = $"next_index:\n  mov rax, 0x{unchecked((ulong)counter):X16}\n  inc qword [rax]\n  mov eax, 1\n  ret";
            Assert.Equal(new long[] { 999, result }, NativeStack.Run("push 999\n" + body, 2, next));
            Assert.Equal(1L, Marshal.ReadInt64(counter));
            expected[offset] = unchecked((byte)stored);
            expected[offset + 1] = unchecked((byte)(stored >> 8));
            byte[] actual = new byte[size];
            Marshal.Copy(memory, actual, 0, size);
            Assert.Equal(expected, actual);
        }
        finally
        {
            Marshal.FreeHGlobal(counter);
            Marshal.FreeHGlobal(memory);
        }
    }

    [Fact]
    public void ReadonlyRootCannotBeWritten()
    {
        const string source = "@root.header = 42";
        var expression = ScalarExpressions.Parse([new SyntaxToken(source, 1, 0, source.Length, [])]);
        Assert.Throws<SyntaxException>(() => ScalarExpressions.CompileNative(expression, null,
            new CompilationScopes(), resolveStorage: _ => new(Layout(), "push 0", true)));
    }
}
