using System.Runtime.InteropServices;
using System.Text;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    [Fact]
    public void NativeModuleSymbolBindingsPreserveLocalIndicesAndExactTypes()
    {
        PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
        PortableEntityTypeEntry U() => new(PrimitiveType.UInt64, TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: I(), LiteralBits: value);
        var consumer = new PortableTypedBinaryPlan(0,
            [new([I()], 0, I(), [Push(42), new(Op.Initialize, 0), new(Op.Designate, 0),
                new(Op.Call, 1), new(Op.Evaluate), new(Op.Return)]),
             new([I(1)], 1, I(1), [new(Op.Trap)])],
            [new(1, "provider", "change", new([PortableLoanAccess.Read], [0]))], []);
        var provider = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            [new([], 0, U(), [new(Op.Push, LiteralType: U(), LiteralBits: 0), new(Op.Return)]),
             new([I(1)], 1, I(1), [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)])],
            [], [new("change", 1)]);
        // The extra unsigned helper changes the provider's canonical type
        // directory. The import must match descriptors, not type indices.
        byte[] Image(PortableTypedBinaryPlan plan)
        {
            byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
            return PortableTypedBinary.EncodeModule(ast, plan);
        }
        var runtime = NativeRuntime.Value;
        int entry = runtime.AuthorityEntries["TemporalTypedResolveModuleBindings"];
        byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        void Case(string providerName, PortableTypedBinaryPlan supplied, bool expected, ulong extent = 6, bool reverse = false, bool semantic = true, bool localCall = false)
        {
            var allocations = new List<nint>();
            nint Alloc(int cells)
            {
                nint p = Marshal.AllocHGlobal(checked(cells * 8));
                allocations.Add(p);
                return p;
            }
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            void Write(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            nint Copy(byte[] bytes)
            {
                nint p = Alloc(bytes.Length);
                Marshal.Copy(bytes, 0, p, bytes.Length);
                return p;
            }
            try
            {
                nint modules = Alloc(20), bindings = Alloc(7), trusted = Copy(registry);
                nint proofs = Alloc(8), flow = Alloc(4096), work = Alloc(4096), destination = Alloc(3);
                var inputs = new[] { (Name: "consumer", Plan: consumer), (Name: providerName, Plan: supplied) };
                if (reverse) Array.Reverse(inputs);
                for (int i = 0; i < inputs.Length; i++)
                {
                    byte[] name = Encoding.ASCII.GetBytes(inputs[i].Name);
                    byte[] bytes = PortableTypedBinary.EncodePayload(inputs[i].Plan);
                    ulong[] row = [Addr(Copy(name)), (ulong)name.Length, Addr(Copy(bytes)), (ulong)bytes.Length,
                        Addr(Alloc(64)), 64, Addr(Alloc(64)), 64, Addr(Alloc(64)), 64];
                    for (int j = 0; j < row.Length; j++) Write(modules, i * 10 + j, row[j]);
                    ulong[] proofRow = [Addr(Alloc(128)), 128, Addr(Alloc(128)), 128];
                    for (int j = 0; j < proofRow.Length; j++) Write(proofs, i * 4 + j, proofRow[j]);
                }
                Write(bindings, 6, 1234567);
                ulong[] args = [Addr(modules), 20, 2, Addr(bindings), extent, Addr(trusted), (ulong)registry.Length];
                Assert.Equal(expected ? 1UL : 0UL, runtime.Image.Invoke(entry, args.AsSpan()));
                Assert.Equal(expected ? 1UL : 0UL, Read(bindings, 0));
                Assert.Equal(1234567UL, Read(bindings, 6));
                int prove = runtime.AuthorityEntries["TemporalTypedProveModuleBindings"];
                ulong[] proofArgs = [.. args, Addr(proofs), 8, Addr(flow), 4096, Addr(work), 4096];
                int resolve = runtime.AuthorityEntries["TemporalTypedResolveResidentCall"];
                ulong Resolve(ulong module, ulong function, ulong pc, ulong outputExtent = 2)
                {
                    ulong[] call = [Addr(modules), 2, Addr(bindings), Addr(proofs), module, function, pc, Addr(destination), outputExtent];
                    return runtime.Image.Invoke(resolve, call.AsSpan());
                }
                Write(destination, 0, 777);
                Write(destination, 1, 888);
                Write(destination, 2, 999);
                Assert.Equal(0UL, Resolve(0, 0, 3)); // structural map is not executable evidence
                Assert.Equal(expected && semantic ? 1UL : 0UL, runtime.Image.Invoke(prove, proofArgs.AsSpan()));
                Assert.Equal(expected && semantic ? 2UL : 0UL, Read(bindings, 0));
                if (!expected || !semantic)
                {
                    Assert.Equal(0UL, Resolve(0, 0, 3));
                    Assert.Equal(777UL, Read(destination, 0));
                    Assert.Equal(888UL, Read(destination, 1));
                }
                if (!expected) return;
                if (!semantic)
                {
                    Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(
                        inputs.Select(x => new PortableLinkInput(x.Name, Image(x.Plan))), "consumer"));
                    return;
                }
                var managed = PortableTypedModuleLinker.Link(
                    inputs.Select(x => new PortableLinkInput(x.Name, Image(x.Plan))), "consumer");
                Assert.Equal(1UL, Read(bindings, 1));
                var target = managed.Modules[0].Imports[1];
                Assert.Equal(new ulong[] { 0, 1, (ulong)target.Module, (ulong)target.Function },
                    Enumerable.Range(2, 4).Select(i => Read(bindings, i)).ToArray());
                Assert.Equal(1UL, Read(bindings, 5)); // provider-local, not global function index
                Assert.Equal(0UL, Resolve(0, 0, 3, 1)); // insufficient output extent
                Assert.Equal(0UL, Resolve(0, 0, 2)); // designation, not CALL
                Assert.Equal(0UL, Resolve(0, 1, 0)); // import stub cannot be active
                Assert.Equal(0UL, Resolve(2, 0, 0)); // unknown caller module
                Assert.Equal(777UL, Read(destination, 0));
                Assert.Equal(1UL, Resolve(0, 0, 3));
                Assert.Equal((ulong)target.Module, Read(destination, 0));
                Assert.Equal((ulong)target.Function, Read(destination, 1));
                if (localCall)
                {
                    Assert.Equal(1UL, Resolve(1, 1, 2));
                    Assert.Equal(1UL, Read(destination, 0));
                    Assert.Equal(0UL, Read(destination, 1));
                }
                Assert.Equal(999UL, Read(destination, 2));
            }
            finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
        }
        Case("provider", provider, true);
        var localReader = provider with
        {
            Functions = [provider.Functions[1], new([I(1)], 1, I(1),
                [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Call, 0), new(Op.Return)])]
        };
        Case("provider", localReader, true, localCall: true);
        Case("wrong", provider, false); // unresolved module
        Case("consumer", provider, false); // duplicate identity
        Case("provider", provider, false, reverse: true); // noncanonical directory
        Case("provider", provider, false, extent: 5);
        Case("provider", provider with { Exports = [] }, false); // private function
        Case("provider", provider with { Exports = [new("other", 1)] }, false);
        Case("provider", provider with { Exports = [new("change", 0)] }, false); // wrong signature
        var wrongType = provider with
        {
            Functions = [provider.Functions[0], new([new(PrimitiveType.UInt64, TypeModifiers.None, 1)], 1,
                new(PrimitiveType.UInt64, TypeModifiers.None, 1), [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)])]
        };
        Case("provider", wrongType, false); // same arity, different canonical type
        var writer = provider with
        {
            Functions = [provider.Functions[0], new([I(1)], 1, I(1),
                [new(Op.Designate, 0), new(Op.Evaluate), Push(73), new(Op.Store),
                 new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)])]
        };
        Case("provider", writer, true, semantic: false); // structural match but exceeds read-only import
        var transitiveWriter = provider with
        {
            Functions = [writer.Functions[1], new([I(1)], 1, I(1),
                [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Call, 0), new(Op.Return)])]
        };
        Case("provider", transitiveWriter, true, semantic: false); // effect propagated through local call
    }
}
