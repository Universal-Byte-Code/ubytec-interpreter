using System.Runtime.InteropServices;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    [Theory]
    [InlineData("root", 1, 0)]
    [InlineData("wide", 64, 0)]
    [InlineData("block", 1, 1)]
    [InlineData("dead", 0, 0)]
    [InlineData("branch", 2, 0)]
    [InlineData("loop", 1, 0)]
    public void NativeActivationGeometryMatchesManagedFlow(string shape, int expectedHeight, int expectedDepth)
    {
        var integer = new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 0);
        var boolean = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong bits = 42) => new(Op.Push, LiteralType: integer, LiteralBits: bits);
        PortableTypedInstruction Predicate() => new(Op.Push, LiteralType: boolean, LiteralBits: 1);
        PortableTypedInstruction[] code = shape switch
        {
            "root" => [Push(), new(Op.Return)],
            "wide" => Enumerable.Range(0, 64).Select(i => Push((ulong)i))
                .Concat([new(Op.Stack, Opcode: 13), Push(), new(Op.Return)]).ToArray(),
            "block" => [Push(), new(Op.EnterBlock, Block: new RuntimeBlockContract([], PrimitiveType.Void, false)),
                new(Op.Nop), new(Op.Jump, 4, CompleteBlock: 1), new(Op.Return)],
            "dead" => [new(Op.Trap), Push(), Push(), new(Op.Trap)],
            "branch" => [Predicate(), new(Op.BranchFalse, 5), Push(), Push(),
                new(Op.Scalar, Opcode: 32), new(Op.Jump, 7), new(Op.Trap), new(Op.Return)],
            "loop" => [Predicate(), new(Op.BranchFalse, 3), new(Op.Jump, 0), Push(), new(Op.Return)],
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        // Branch target 6 traps with an empty stack; the other path returns
        // its arithmetic result. Both paths are explored by the proof.
        if (shape == "branch") code[1] = new(Op.BranchFalse, 6);
        PortableTypedLexicalLayout? lexical = shape == "block"
            ? new(new int[][] { [-1], [-1], [-1, 2], [-1, 2], [-1] }, [], [])
            : shape == "dead"
                ? new(new int[][] { [-1], [-1, 1], [-1, 1], [-1] }, [], [])
                : null;
        var function = new PortableTypedFunction([], 0, integer, code, lexical, RequiresOwnedAuthority: true);
        var managed = PortableTypedFlow.Verify([function], 0, maxStack: 64);
        Assert.Equal(expectedHeight, managed.Values.Max(state => state.Count));
        Assert.Equal(expectedDepth, managed.Keys.Max(pc => (lexical?.Paths[pc].Count ?? 1) - 1));
        int allDepth = lexical?.Paths.Max(path => path.Count - 1) ?? 0;
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(0, [function],
            AuthorityDigest: new string('0', 64)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(21).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(checked(cells * 8)); buffers.Add(p); return p; }
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Invoke(string name, params ulong[] args) => runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        try
        {
            int workCells = code.Length * 69 + 65;
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128),
                functions = Alloc(128), sites = Alloc(code.Length + 3), work = Alloc(workCells + 1), output = Alloc(6);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Assert.Equal(1UL, Invoke("TemporalTypedReadFunctions", Addr(input), (ulong)bytes.Length, Addr(types), 128,
                Addr(functions), 128, Addr(trusted), (ulong)binding.Length));
            Assert.Equal(1UL, Invoke("TemporalTypedBuildSites", Addr(input), (ulong)bytes.Length, Addr(types),
                Addr(functions), Addr(sites), (ulong)(code.Length + 3)));
            ulong Geometry(ulong fn = 0, ulong extent = 5, int? scratch = null) =>
                Invoke("TemporalTypedFlowGeometry", Addr(input), (ulong)bytes.Length, Addr(types),
                    Addr(functions), Addr(sites), fn, Addr(work), (ulong)(scratch ?? workCells), 0, Addr(output), extent);
            long[] Read() { long[] values = new long[6]; Marshal.Copy(output, values, 0, 6); return values; }
            long[] sentinel = Enumerable.Repeat(123456L, 6).ToArray();
            Marshal.Copy(sentinel, 0, output, 6);
            Marshal.WriteInt64(work, workCells * 8, 123456);
            Assert.Equal(0UL, Geometry(extent: 4));
            Assert.Equal(sentinel, Read());
            Assert.Equal(0UL, Geometry(fn: 1));
            Assert.Equal(sentinel, Read());
            Assert.Equal(0UL, Geometry(scratch: workCells - 1));
            Assert.Equal(sentinel, Read());
            Assert.Equal(1UL, Geometry());
            Assert.Equal(new long[] { expectedHeight, expectedDepth, allDepth, function.Bindings.Count, managed.Count, 123456 }, Read());
            Assert.Equal(123456L, Marshal.ReadInt64(work, workCells * 8));

            // Failed flow after an otherwise valid structural scan must not
            // publish any new geometry, including partially accumulated bounds.
            if (shape == "block")
            {
                Marshal.Copy(sentinel, 0, output, 6);
                int body = checked((int)Marshal.ReadInt64(sites, 5 * 8));
                Marshal.WriteByte(input, body, 0x12); // consumes protected prefix
                Assert.Equal(0UL, Geometry());
                Assert.Equal(sentinel, Read());
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }
}
