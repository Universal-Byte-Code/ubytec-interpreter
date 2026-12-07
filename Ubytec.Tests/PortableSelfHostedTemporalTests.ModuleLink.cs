using System.Runtime.InteropServices;
using System.Text;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    [Fact]
    public void NativeTrustedAggregateSubtreeGeometryMatchesManagedPreorder()
    {
        var module = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations("""
            module (name:"subtree",version:"1",author:"Ubytec")
            {
                struct Root
                {
                    field t_Wrapper Left
                    field t_Wrapper Right
                }
                struct Wrapper
                {
                    field t_Inner Value
                }
                struct Inner
                {
                    field t_int64 Number
                }
            }
            """);
        var environment = PortableSourceNominalContracts.Bind(module, "origin");
        var nominal = environment.ByDeclaration[module.Structs[0].ID];
        var elementId = Guid.Parse("00112233-4455-8677-8899-aabbccddeeff");
        var elementIdentity = new NominalTypeIdentity("test", "array", "1", elementId);
        string digest = new('A', 64);
        var elementCatalog = new NominalTypeCatalog([new(elementIdentity, NominalDeclarationKind.Struct, "Item", digest)]);
        var elementType = new UType(PrimitiveType.CustomType, id: elementId, name: "Item");
        var elementClaims = new Dictionary<Guid, NominalTypeUse>
        {
            [elementId] = elementCatalog.Bind(elementType, elementIdentity, digest)
        };
        var elementLayout = StaticStorageLayout.Aggregate(elementType,
            [("Number", StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8))]);
        var nestedArray = PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(elementLayout, 3), elementCatalog, elementClaims);
        var runtime = NativeRuntime.Value;
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        void Case(PortableAggregateContract root, int count)
        {
            byte[] descriptor = root.EncodeDescriptor();
            nint input = Marshal.AllocHGlobal(descriptor.Length);
            nint trusted = Marshal.AllocHGlobal(descriptor.Length);
            nint output = Marshal.AllocHGlobal(7 * 8);
            try
            {
                Marshal.Copy(descriptor, 0, input, descriptor.Length);
                Marshal.Copy(descriptor, 0, trusted, descriptor.Length);
                ulong Get(int index) => unchecked((ulong)Marshal.ReadInt64(output, index * 8));
                void Reset()
                {
                    for (int i = 0; i < 7; i++) Marshal.WriteInt64(output, i * 8, 1234567);
                }
                ulong Select(ulong ordinal, ulong size, ulong extent = 6) =>
                    Invoke("TemporalTypedTrustedAggregateSubtree", Addr(input), size, Addr(trusted),
                        (ulong)descriptor.Length, ordinal, Addr(output), extent);
                var rows = new (ulong Ordinal, ulong Count)[count];
                for (int i = 0; i < count; i++)
                {
                    Reset();
                    var expected = root.SelectSubtree(i);
                    Assert.Equal(1UL, Select((ulong)i, (ulong)descriptor.Length));
                    Assert.Equal((ulong)expected.Offset, Get(0));
                    Assert.Equal((ulong)expected.CellCount, Get(1));
                    Assert.Equal(expected.Contract!.EncodeDescriptor(),
                        descriptor.AsSpan(checked((int)Get(2)), checked((int)Get(3))).ToArray());
                    Assert.Equal((ulong)i, Get(4));
                    rows[i] = (Get(4), Get(5));
                    Assert.Equal(1234567UL, Get(6));
                }
                for (int i = 0; i < count; i++)
                    for (int j = 0; j < count; j++)
                        Assert.Equal(root.SelectSubtree(i).Contains(root.SelectSubtree(j)) ? 1UL : 0UL,
                            Invoke("TemporalTypedAggregateSubtreeContains", rows[i].Ordinal, rows[i].Count,
                                rows[j].Ordinal, rows[j].Count));
                Reset();
                Assert.Equal(0UL, Select((ulong)count, (ulong)descriptor.Length));
                Assert.Equal(0UL, Select(0, (ulong)descriptor.Length, 5));
                Assert.Equal(0UL, Select(0, (ulong)descriptor.Length - 1));
                Marshal.WriteByte(input, descriptor.Length - 1, (byte)(descriptor[^1] ^ 1));
                Assert.Equal(0UL, Select(0, (ulong)descriptor.Length));
                for (int i = 0; i < 7; i++) Assert.Equal(1234567UL, Get(i));
            }
            finally
            {
                Marshal.FreeHGlobal(input);
                Marshal.FreeHGlobal(trusted);
                Marshal.FreeHGlobal(output);
            }
        }
        Case(nominal, 4);
        Case(nestedArray, 3);
        // Independent nominal declarations with equal leaf geometry retain
        // distinct catalogue keys. Two paths to the same declared type
        // resolve to the same key without collapsing their path ordinals.
        var contracts = new[] { nominal, nominal.SelectSubtree(0).Contract!, nominal.SelectSubtree(1).Contract! };
        nint directory = Marshal.AllocHGlobal(6 * 8);
        nint output = Marshal.AllocHGlobal(7 * 8);
        nint scratch = Marshal.AllocHGlobal(6 * 8);
        const int poolCells = 5 + 16 * 9;
        nint pool = Marshal.AllocHGlobal((poolCells + 1) * 8);
        var pointers = new List<nint>();
        try
        {
            for (int i = 0; i < contracts.Length; i++)
            {
                byte[] descriptor = contracts[i].EncodeDescriptor();
                nint pointer = Marshal.AllocHGlobal(descriptor.Length);
                pointers.Add(pointer);
                Marshal.Copy(descriptor, 0, pointer, descriptor.Length);
                Marshal.WriteInt64(directory, i * 16, pointer.ToInt64());
                Marshal.WriteInt64(directory, i * 16 + 8, descriptor.Length);
                Assert.Equal((ulong)i + 1, Invoke("TemporalTypedTrustedAggregateKey", Addr(directory),
                    (ulong)i + 1, ((ulong)i + 1) * 2, Addr(pointer), (ulong)descriptor.Length));
            }
            ulong Child(ulong ordinal, ulong count = 3) =>
                Invoke("TemporalTypedTrustedAggregateChildKey", Addr(directory), count, count * 2,
                    1, ordinal, Addr(scratch), 6, Addr(output), 6);
            Assert.Equal(2UL, Child(0));
            Assert.Equal(0L, Marshal.ReadInt64(output, 4 * 8));
            Assert.Equal(3UL, Child(1));
            Assert.Equal(1L, Marshal.ReadInt64(output, 4 * 8));
            Assert.Equal(2UL, Child(2));
            Assert.Equal(2L, Marshal.ReadInt64(output, 4 * 8));
            Assert.Equal(3UL, Child(3));
            Marshal.WriteInt64(pool, poolCells * 8, 1234567);
            Assert.Equal(1UL, Invoke("TemporalTypedInternEmpty", Addr(pool), poolCells, 16, 0));
            Assert.Equal(1UL, Invoke("TemporalTypedInternBindCatalogue", Addr(pool), Addr(directory), 3, 6));
            Assert.Equal(0UL, Invoke("TemporalTypedInternBindCatalogue", Addr(pool), Addr(directory), 3, 6));
            Assert.Equal(0UL, Invoke("TemporalTypedInternValid", Addr(pool), 1)); // anchor is not a type
            ulong Intern(int i) => Invoke("TemporalTypedInternTrustedAggregate", Addr(pool),
                Addr(pointers[i]), (ulong)contracts[i].EncodeDescriptor().Length);
            ulong rootKey = Intern(0), leftKey = Intern(1), innerKey = Intern(2);
            Assert.NotEqual(0UL, rootKey);
            Assert.NotEqual(0UL, leftKey);
            Assert.NotEqual(0UL, innerKey);
            Assert.NotEqual(leftKey, innerKey);
            Assert.Equal(leftKey, Intern(1));
            ulong Project(ulong ordinal) => Invoke("TemporalTypedInternNominalChild", Addr(pool), rootKey,
                ordinal, Addr(scratch), 6, Addr(output), 6);
            Assert.Equal(leftKey, Project(0));
            Assert.Equal(innerKey, Project(1));
            Assert.Equal(leftKey, Project(2));
            Assert.Equal(innerKey, Project(3));
            ulong designation = Invoke("TemporalTypedInternDesignate", Addr(pool), innerKey, 1, 0, 0);
            Assert.NotEqual(0UL, designation);
            Assert.Equal(innerKey, Invoke("TemporalTypedInternEvaluate", Addr(pool), designation));
            Assert.Equal(0UL, Invoke("TemporalTypedInternDesignate", Addr(pool), 1, 1, 0, 0));
            // The staged module table uses canonical fingerprints and
            // independently admitted exact nominal descriptors. Recursive
            // wire designation layers map to the same DAG nodes.
            var flat = PortableAggregateContract.Bind(
                StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), 2),
                new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
            byte[] raw = new PortableAggregateContractTable([.. contracts, flat]).Encode();
            byte[] unknown = new PortableAggregateContractTable([nestedArray]).Encode();
            nint rawTable = Marshal.AllocHGlobal(Math.Max(raw.Length, unknown.Length));
            nint map = Marshal.AllocHGlobal(14 * 8);
            nint hash = Marshal.AllocHGlobal(352);
            nint wire = Marshal.AllocHGlobal(128);
            try
            {
                ulong Admit(byte[] bytes, ulong mapExtent = 13)
                {
                    Marshal.Copy(bytes, 0, rawTable, bytes.Length);
                    return Invoke("TemporalTypedInternTrustedModuleTable", Addr(pool), Addr(rawTable),
                        (ulong)bytes.Length, Addr(map), mapExtent, Addr(hash), 352);
                }
                ulong Resolve(byte[] descriptor)
                {
                    Marshal.Copy(descriptor, 0, wire, descriptor.Length);
                    return Invoke("TemporalTypedInternTrustedWireType", Addr(pool), Addr(wire),
                        (ulong)descriptor.Length, Addr(map), 13, Addr(scratch), 6);
                }
                byte[] Wire(PortableAggregateContract contract, int depth = 0) =>
                    [.. Enumerable.Repeat((byte)1, depth), 3, .. Convert.FromHexString(contract.Fingerprint)];
                Marshal.WriteInt64(map, 13 * 8, 1234567);
                Assert.Equal(1UL, Admit(raw));
                Assert.Equal(rootKey, Resolve(Wire(nominal)));
                Assert.Equal(leftKey, Resolve(Wire(contracts[1])));
                Assert.Equal(designation, Resolve(Wire(contracts[2], 1)));
                ulong flatKey = Resolve(Wire(flat));
                Assert.NotEqual(0UL, flatKey);
                Assert.Equal(flatKey, Invoke("TemporalTypedInternArray", Addr(pool), 2, (ulong)PrimitiveType.Int32));
                Assert.Equal(0UL, Resolve(Wire(nestedArray)));
                Assert.Equal(0UL, Admit(unknown));
                Assert.Equal(0UL, Resolve(Wire(nominal)));
                Assert.Equal(0UL, Admit(raw, 12));
                byte[] tampered = raw.ToArray();
                tampered[^1] ^= 1;
                Assert.Equal(0UL, Admit(tampered));
                Assert.Equal(1UL, Admit(raw));
                Assert.Equal(innerKey, Resolve(Wire(contracts[2])));
                Assert.Equal(1234567L, Marshal.ReadInt64(map, 13 * 8));
            }
            finally
            {
                Marshal.FreeHGlobal(rawTable);
                Marshal.FreeHGlobal(map);
                Marshal.FreeHGlobal(hash);
                Marshal.FreeHGlobal(wire);
            }
            Assert.Equal(1234567L, Marshal.ReadInt64(pool, poolCells * 8));
            for (int i = 0; i < 7; i++) Marshal.WriteInt64(output, i * 8, 1234567);
            Assert.Equal(0UL, Child(1, 2)); // missing child contract
            for (int i = 0; i < 7; i++) Assert.Equal(1234567L, Marshal.ReadInt64(output, i * 8));
            Marshal.WriteInt64(directory, 4 * 8, pointers[1].ToInt64());
            Marshal.WriteInt64(directory, 5 * 8, contracts[1].EncodeDescriptor().Length);
            Assert.Equal(0UL, Child(0)); // duplicate exact type
        }
        finally
        {
            foreach (nint pointer in pointers) Marshal.FreeHGlobal(pointer);
            Marshal.FreeHGlobal(directory);
            Marshal.FreeHGlobal(output);
            Marshal.FreeHGlobal(scratch);
            Marshal.FreeHGlobal(pool);
        }

    }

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

        // Complete UBCM admission: project independently validated images,
        // select the managed root and preserve both local function indices.
        var imageAllocations = new List<nint>();
        nint Cells(int count)
        {
            nint p = Marshal.AllocHGlobal(checked(count * 8));
            imageAllocations.Add(p);
            return p;
        }
        ulong Address(nint p) => unchecked((ulong)(nuint)p);
        void Set(nint p, int index, ulong value) => Marshal.WriteInt64(p, index * 8, unchecked((long)value));
        ulong Get(nint p, int index) => unchecked((ulong)Marshal.ReadInt64(p, index * 8));
        nint Bytes(byte[] data)
        {
            nint p = Cells((data.Length + 7) / 8);
            Marshal.Copy(data, 0, p, data.Length);
            return p;
        }
        try
        {
            nint images = Cells(20), projected = Cells(21), bindings = Cells(7), proofs = Cells(8),
                flow = Cells(4096), work = Cells(4096), view = Cells(4), selected = Cells(3);
            var inputImages = new[] { Image(consumer), Image(provider) };
            var names = new[] { "consumer"u8.ToArray(), "provider"u8.ToArray() };
            for (int i = 0; i < 2; i++)
            {
                ulong[] row = [Address(Bytes(names[i])), (ulong)names[i].Length,
                    Address(Bytes(inputImages[i])), (ulong)inputImages[i].Length,
                    Address(Cells(64)), 64, Address(Cells(64)), 64, Address(Cells(64)), 64];
                for (int j = 0; j < row.Length; j++) Set(images, i * 10 + j, row[j]);
                ulong[] proofRow = [Address(Cells(128)), 128, Address(Cells(128)), 128];
                for (int j = 0; j < proofRow.Length; j++) Set(proofs, i * 4 + j, proofRow[j]);
            }
            nint trusted = Bytes(registry);
            int proveImages = runtime.AuthorityEntries["TemporalTypedProveConventionalImages"];
            ulong Prove(byte[] name, ulong projectionExtent = 20)
            {
                Set(selected, 0, 777);
                Set(selected, 1, 888);
                ulong[] args = [Address(images), 20, 2, Address(projected), projectionExtent,
                    Address(Bytes(name)), (ulong)name.Length, Address(selected), 2,
                    Address(bindings), 6, Address(trusted), (ulong)registry.Length,
                    Address(proofs), 8, Address(flow), 4096, Address(work), 4096, Address(view), 3];
                ulong result = runtime.Image.Invoke(proveImages, args.AsSpan());
                Assert.Equal(result == 1 ? 2UL : 0UL, Get(bindings, 0));
                if (result == 0)
                {
                    Assert.Equal(777UL, Get(selected, 0));
                    Assert.Equal(888UL, Get(selected, 1));
                }
                return result;
            }
            Set(projected, 20, 1234567);
            Set(bindings, 6, 1234567);
            Set(selected, 2, 1234567);
            Set(view, 3, 1234567);
            var managed = PortableTypedModuleLinker.Link(
                [new("consumer", inputImages[0]), new("provider", inputImages[1])], "consumer");
            Assert.Equal(1UL, Prove(names[0]));
            Assert.Equal((ulong)managed.Entry.Module, Get(selected, 0));
            Assert.Equal((ulong)managed.Entry.Function, Get(selected, 1));
            Assert.Equal(0UL, Prove(names[1])); // library is not an executable root
            Assert.Equal(0UL, Prove("missing"u8.ToArray()));
            Assert.Equal(0UL, Prove(names[0], 19));
            ulong original = Get(images, 12);
            byte[] malformed = inputImages[1].ToArray();
            malformed[24] = (byte)'['; // corrupt provider AST, not its typed payload
            Set(images, 12, Address(Bytes(malformed)));
            Assert.Equal(0UL, Prove(names[0]));
            Set(images, 12, original);
            Assert.Equal(1UL, Prove(names[0]));
            Assert.Equal(original, Get(images, 12));
            // Shared exact type identities across independently sorted
            // wire tables (provider contains an extra UInt64 scalar).
            nint pool = Cells(5 + 64 * 9 + 1), mapping = Cells(65), layers = Cells(128);
            Set(pool, 5 + 64 * 9, 1234567);
            Set(mapping, 64, 1234567);
            int mapEntry = runtime.AuthorityEntries["TemporalTypedResidentTypeMap"];
            int wireEntry = runtime.AuthorityEntries["TemporalTypedResidentWire"];
            ulong BuildMap(ulong capacity = 64, ulong mapExtent = 64)
            {
                ulong[] args = [Address(projected), 2, Address(bindings), Address(pool), 5 + 64 * 9,
                    capacity, Address(mapping), mapExtent, Address(layers), 128];
                return runtime.Image.Invoke(mapEntry, args.AsSpan());
            }
            ulong Key(ulong m, ulong index)
            {
                ulong[] args = [Address(mapping), m, index];
                return runtime.Image.Invoke(wireEntry, args.AsSpan());
            }
            Assert.Equal(0UL, BuildMap(mapExtent: 7));
            Assert.Equal(0UL, Key(0, 0));
            Assert.Equal(0UL, BuildMap(capacity: 1));
            Assert.Equal(0UL, Get(pool, 0));
            Assert.Equal(0UL, Key(0, 0));
            Assert.Equal(1UL, BuildMap());
            nint consumerTypes = unchecked((nint)(nuint)Get(projected, 4));
            nint providerTypes = unchecked((nint)(nuint)Get(projected, 14));
            int FindType(nint types, PrimitiveType primitive, int depth)
            {
                for (int i = 0; i < (int)Get(types, 3); i++)
                    if (Get(types, 5 + i * 4 + 2) == (ulong)primitive &&
                        Get(types, 5 + i * 4 + 3) == (ulong)depth)
                        return i;
                throw new InvalidOperationException("Type not present in the fixture.");
            }
            int left = FindType(consumerTypes, PrimitiveType.Int64, 1);
            int right = FindType(providerTypes, PrimitiveType.Int64, 1);
            ulong designationKey = Key(0, (ulong)left);
            Assert.NotEqual(0UL, designationKey);
            Assert.Equal(designationKey, Key(1, (ulong)right));
            Assert.NotEqual(designationKey, Key(0, (ulong)FindType(consumerTypes, PrimitiveType.Int64, 0)));
            Assert.NotEqual(designationKey, Key(1, (ulong)FindType(providerTypes, PrimitiveType.UInt64, 0)));
            Assert.Equal(0UL, Key(2, 0));
            Assert.Equal(0UL, Key(0, Get(consumerTypes, 3)));
            Assert.Equal(1234567UL, Get(pool, 5 + 64 * 9));
            Assert.Equal(1234567UL, Get(mapping, 64));
            // Execute through the actual shared interned dispatcher, not
            // a separate interpreter or a rewritten globally indexed plan.
            ulong Size(string name, ulong capacity)
            {
                ulong[] args = [capacity];
                return runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
            }
            const ulong frameCapacity = 8, individualCapacity = 32, loanCapacity = 32;
            ulong frameCells = Size("TemporalTypedActivationCells", frameCapacity);
            ulong arenaCells = Size("TemporalTypedIndividualCells", individualCapacity);
            ulong loanCells = Size("TemporalTypedLoanCells", loanCapacity);
            ulong operandCells = Size("TemporalTypedOperandCells", frameCapacity);
            nint run = Cells(17), frames = Cells((int)frameCells), arena = Cells((int)arenaCells),
                loans = Cells((int)loanCells), operands = Cells((int)operandCells),
                residences = Cells(17), output = Cells(3);
            Set(run, 16, 1234567);
            Set(residences, 16, 1234567);
            Set(output, 2, 1234567);
            ulong[] prepare = [Address(projected), Address(proofs), Address(bindings), Address(mapping),
                Address(selected), Address(run), 16, 1, frameCapacity, individualCapacity, loanCapacity,
                Address(frames), frameCells, Address(arena), arenaCells, Address(loans), loanCells,
                Address(operands), operandCells, Address(residences), 16];
            Assert.Equal(1UL, runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedPrepareResidentRun"], prepare.AsSpan()));
            ulong[] step = [Address(run), 1, Address(output), 2];
            int dispatch = runtime.AuthorityEntries["TemporalTypedInternedDispatch"];
            var entered = new List<(ulong Module, ulong Function)> { (0, 0) };
            for (int fuel = 0; fuel < 64 && Get(frames, 3) != 0; fuel++)
            {
                ulong status = runtime.Image.Invoke(dispatch, step.AsSpan());
                Assert.Contains(status, new ulong[] { 1, 3, 4 });
                if (status == 3)
                {
                    int depth = (int)Get(frames, 3);
                    entered.Add((Get(residences, (depth - 1) * 2 + 1) - 1,
                        Get(frames, 5 + (depth - 1) * 4 + 1)));
                }
            }
            Assert.Equal(0UL, Get(frames, 3));
            Assert.Equal(42UL, Get(output, 1));
            Assert.Equal(new (ulong, ulong)[] { (0, 0), (1, 1) }, entered.ToArray());
            Assert.Equal(0UL, Get(residences, 0));
            Assert.Equal(0UL, Get(residences, 2));
            Assert.Equal(1234567UL, Get(residences, 16));
            Assert.Equal(1234567UL, Get(run, 16));
            Assert.Equal(1234567UL, Get(output, 2));
            Assert.Equal(1234567UL, Get(projected, 20));
            Assert.Equal(1234567UL, Get(bindings, 6));
            Assert.Equal(1234567UL, Get(selected, 2));
            Assert.Equal(1234567UL, Get(view, 3));

            // The unrelated broken dependency must not contaminate the root closure.
            ulong InvokeSession(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
            const int slotBytes = 8192, stride = 4096 + slotBytes;
            nint session = Cells(22), owned = Cells(3 * stride / 8),
                closureImages = Cells(30), closureModules = Cells(30), closureProofs = Cells(12),
                ticket = Cells(8), closureScratch = Cells(7);
            Set(ticket, 7, 1234567);
            Set(closureScratch, 6, 1234567);
            Set(session, 21, 1234567);
            Assert.Equal(1UL, InvokeSession("TemporalTypedResidentSessionInit", Address(session), 21,
                91, 3, Address(owned), 3 * stride, slotBytes));
            for (int i = 0; i < 3; i++)
            {
                ulong[] row = [0, 0, 0, 0, Address(Cells(64)), 64,
                    Address(Cells(64)), 64, Address(Cells(64)), 64];
                for (int j = 0; j < row.Length; j++) Set(closureImages, i * 10 + j, row[j]);
                ulong[] proofRow = [Address(Cells(128)), 128, Address(Cells(128)), 128];
                for (int j = 0; j < proofRow.Length; j++) Set(closureProofs, i * 4 + j, proofRow[j]);
            }
            ulong Load(string name, PortableTypedBinaryPlan plan)
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(name), imageBytes = Image(plan);
                return InvokeSession("TemporalTypedResidentSessionLoad", Address(session),
                    Address(Bytes(nameBytes)), (ulong)nameBytes.Length, Address(Bytes(imageBytes)),
                    (ulong)imageBytes.Length, Address(view), 3, Get(closureImages, 4), 64,
                    Get(closureImages, 6), 64, Get(closureImages, 8), 64, Address(trusted), (ulong)registry.Length);
            }
            ulong LinkSession(ulong ticketExtent = 7) =>
                InvokeSession("TemporalTypedResidentSessionLink", Address(session),
                    Address(Bytes(names[0])), (ulong)names[0].Length, Address(closureImages), 30,
                    Address(closureModules), 30, Address(ticket), ticketExtent, Address(closureScratch), 6,
                    Address(selected), 2, Address(bindings), 6, Address(trusted), (ulong)registry.Length,
                    Address(closureProofs), 12, Address(flow), 4096, Address(work), 4096, Address(view), 3);
            ulong Current() => InvokeSession("TemporalTypedResidentSessionLinkCurrent", Address(session), Address(ticket), 7);
            ulong Unload(ulong id) => InvokeSession("TemporalTypedResidentSessionUnload", Address(session), 91, id);
            var unrelated = consumer with
            {
                Imports = [new(1, "missing", "change", new([PortableLoanAccess.Read], [0]))]
            };
            Assert.Equal(1UL, Load("unrelated", unrelated));
            Assert.Equal(2UL, Load("consumer", consumer));
            Assert.Equal(0UL, LinkSession());
            Assert.Equal(0UL, Current());
            Assert.Equal(3UL, Load("provider", provider));
            Assert.Equal(0UL, LinkSession(5));
            Assert.Equal(0UL, Get(bindings, 0));
            Assert.Equal(2UL, LinkSession());
            Assert.Equal(1UL, Current());
            Assert.Equal(2UL, Get(ticket, 4));
            Assert.Equal(3UL, Get(ticket, 5));
            Assert.Equal(0UL, Get(selected, 0));
            Assert.Equal(0UL, Get(selected, 1));
            Assert.Equal(1UL, Unload(3));
            Assert.Equal(0UL, Current());
            Assert.Equal(0UL, LinkSession());
            Assert.Equal(0UL, Get(bindings, 0));
            Assert.Equal(4UL, Load("provider", writer));
            Assert.Equal(0UL, LinkSession());
            Assert.Equal(0UL, Current());
            Assert.Equal(1UL, Unload(4));
            Assert.Equal(5UL, Load("provider", provider));
            Assert.Equal(2UL, LinkSession());
            Assert.Equal(1UL, Current());
            Assert.Equal(2UL, Get(ticket, 4));
            Assert.Equal(5UL, Get(ticket, 5));
            nint digest = Cells(5), hashScratch = Cells(44);
            Set(digest, 4, 1234567);
            ulong Digest(ulong ordinal) => InvokeSession("TemporalTypedResidentSessionDigest",
                Address(session), 91, ordinal, Address(hashScratch), 352, Address(digest), 32);
            Assert.Equal(0UL, Digest(3));
            Assert.Equal(1UL, Digest(5));
            var digestBytes = new byte[32];
            Marshal.Copy(digest, digestBytes, 0, 32);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(Image(provider)), digestBytes);
            Assert.Equal(1234567UL, Get(digest, 4));

            ulong PrepareSession() => InvokeSession("TemporalTypedResidentSessionPrepare",
                Address(session), Address(ticket), 7, Address(closureModules), Address(closureProofs),
                Address(bindings), Address(selected), Address(pool), 5 + 64 * 9, 64,
                Address(mapping), 64, Address(layers), 128, Address(run), 16, 1,
                frameCapacity, individualCapacity, loanCapacity, Address(frames), frameCells,
                Address(arena), arenaCells, Address(loans), loanCells, Address(operands), operandCells,
                Address(residences), 16);
            ulong Finish(ulong abandon = 0) =>
                InvokeSession("TemporalTypedResidentSessionFinish", Address(session), Address(run), abandon);
            ulong ContextId() => InvokeSession("TemporalTypedResidentSessionContext", Address(session), Address(run), 1);
            ulong ResidenceId(ulong depth) => InvokeSession("TemporalTypedResidentSessionFrameIdentity",
                Address(session), Address(run), 1, depth);
            Assert.Equal(1UL, PrepareSession());
            Assert.Equal(1UL, ContextId());
            Assert.Equal(2UL, ResidenceId(1));
            Assert.Equal(0UL, Unload(5));
            Assert.Equal(0UL, Load("extra", provider));
            Assert.Equal(0UL, LinkSession());
            Assert.Equal(1UL, Get(ticket, 0));
            Assert.Equal(2UL, Get(bindings, 0));
            Assert.Equal(0UL, PrepareSession());
            Assert.Equal(0UL, Finish());
            for (int fuel = 0; fuel < 64 && Get(frames, 3) != 0; fuel++)
            {
                ulong status = runtime.Image.Invoke(dispatch, step.AsSpan());
                Assert.Contains(status, new ulong[] { 1, 3, 4 });
                if (status == 3)
                    Assert.Equal(5UL, ResidenceId(2));
            }
            Assert.Equal(0UL, Get(frames, 3));
            Assert.Equal(42UL, Get(output, 1));
            Assert.Equal(1UL, Finish());
            Assert.Equal(0UL, ContextId());
            Assert.Equal(0UL, runtime.Image.Invoke(dispatch, step.AsSpan()));
            Assert.Equal(1UL, Current());
            Assert.Equal(1UL, PrepareSession());
            Assert.Equal(2UL, ContextId());
            Assert.Equal(1UL, Finish(1)); // abort does not recycle the context
            Assert.Equal(1UL, PrepareSession());
            Assert.Equal(3UL, ContextId());
            Assert.Equal(1UL, Finish(1));
            Assert.Equal(1UL, Unload(5));
            Assert.Equal(0UL, PrepareSession());

            Assert.Equal(1234567UL, Get(ticket, 7));
            Assert.Equal(1234567UL, Get(closureScratch, 6));
            Assert.Equal(1234567UL, Get(session, 21));
        }
        finally { foreach (nint p in imageAllocations) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeResidentNestedContextualLoansPreserveExactOuterIdentity()
    {
        PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
        var consumer = new PortableTypedBinaryPlan(0,
            [new([I(), I(1)], 0, I(),
                [new(Op.Push, LiteralType: I(), LiteralBits: 42), new(Op.Initialize, 0),
                 new(Op.Designate, 0), new(Op.Initialize, 1), new(Op.Designate, 1),
                 new(Op.Call, 1), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]),
             new([I(2)], 1, I(2), [new(Op.Trap)])],
            [new(1, "provider", "forward", new([PortableLoanAccess.Read], [0]))], []);
        var provider = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            [new([I(2)], 1, I(2), [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)])],
            [], [new("forward", 0)]);
        byte[] Image(PortableTypedBinaryPlan plan)
        {
            byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
            return PortableTypedBinary.EncodeModule(ast, plan);
        }
        var runtime = NativeRuntime.Value;
        var allocations = new List<nint>();
        nint Cells(int count)
        {
            nint p = Marshal.AllocHGlobal(checked(count * 8));
            allocations.Add(p);
            return p;
        }
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        void Set(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        ulong Get(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        nint Copy(byte[] bytes)
        {
            nint p = Cells((bytes.Length + 7) / 8);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            return p;
        }
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        try
        {
            var supplied = new PortableLinkInput[] { new("consumer", Image(consumer)), new("provider", Image(provider)) };
            var reference = PortableTypedReference.RunModules(supplied, "consumer");
            Assert.Equal(42L, reference.Value!.Value.Bits);
            nint images = Cells(20), modules = Cells(20), bindings = Cells(6), proofs = Cells(8),
                selected = Cells(2), view = Cells(3), flow = Cells(8192), work = Cells(8192);
            for (int i = 0; i < supplied.Length; i++)
            {
                byte[] name = Encoding.UTF8.GetBytes(supplied[i].Module);
                byte[] image = supplied[i].Image;
                ulong[] row = [Addr(Copy(name)), (ulong)name.Length, Addr(Copy(image)), (ulong)image.Length,
                    Addr(Cells(64)), 64, Addr(Cells(64)), 64, Addr(Cells(64)), 64];
                for (int j = 0; j < row.Length; j++) Set(images, i * 10 + j, row[j]);
                ulong[] proofRow = [Addr(Cells(128)), 128, Addr(Cells(128)), 128];
                for (int j = 0; j < proofRow.Length; j++) Set(proofs, i * 4 + j, proofRow[j]);
            }
            byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
            Assert.Equal(1UL, Invoke("TemporalTypedProveConventionalImages", Addr(images), 20, 2,
                Addr(modules), 20, Addr(Copy("consumer"u8.ToArray())), 8, Addr(selected), 2,
                Addr(bindings), 6, Addr(Copy(registry)), (ulong)registry.Length, Addr(proofs), 8,
                Addr(flow), 8192, Addr(work), 8192, Addr(view), 3));
            nint pool = Cells(5 + 64 * 9), mapping = Cells(64), layers = Cells(128);
            Assert.Equal(1UL, Invoke("TemporalTypedResidentTypeMap", Addr(modules), 2, Addr(bindings),
                Addr(pool), 5 + 64 * 9, 64, Addr(mapping), 64, Addr(layers), 128));
            const ulong fc = 8, ic = 32, lc = 32;
            ulong fs = Invoke("TemporalTypedActivationCells", fc), ars = Invoke("TemporalTypedIndividualCells", ic),
                ls = Invoke("TemporalTypedLoanCells", lc), os = Invoke("TemporalTypedOperandCells", fc);
            nint run = Cells(16), frames = Cells((int)fs), arena = Cells((int)ars),
                ledger = Cells((int)ls), operands = Cells((int)os), sidecar = Cells(16), output = Cells(2);
            Assert.Equal(1UL, Invoke("TemporalTypedPrepareResidentRun", Addr(modules), Addr(proofs),
                Addr(bindings), Addr(mapping), Addr(selected), Addr(run), 16, 1, fc, ic, lc,
                Addr(frames), fs, Addr(arena), ars, Addr(ledger), ls, Addr(operands), os, Addr(sidecar), 16));
            for (int fuel = 0; fuel < 64 && Get(frames, 3) != 0; fuel++)
            {
                ulong status = Invoke("TemporalTypedInternedDispatch", Addr(run), 1, Addr(output), 2);
                Assert.Contains(status, new ulong[] { 1, 3, 4 });
            }
            Assert.Equal(0UL, Get(frames, 3));
            Assert.Equal(42UL, Get(output, 1));
        }
        finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(0)] // by value
    [InlineData(1)] // whole-individual read loan
    [InlineData(2)] // whole-individual write loan
    [InlineData(3)] // provider exceeds import limit
    public void NativeResidentAggregateValuesCrossModuleCallsAndReturns(int mode)
    {
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int32, TypeModifiers.None, 0);
        var contract = PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), 2),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
        var arrayType = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: scalar, LiteralBits: value);
        PortableTypedInstruction Pack() => new(Op.Pack, LiteralType: arrayType, AggregateContract: contract);
        PortableTypedInstruction Project(int index) => new(Op.Project, index, LiteralType: arrayType, AggregateContract: contract);
        bool borrowed = mode != 0, writes = mode >= 2, accepted = mode != 3;
        var designation = arrayType.Designate();
        var signature = borrowed ? designation : arrayType;
        var limit = borrowed ? (writes && accepted ? PortableLoanAccess.Read | PortableLoanAccess.Write : PortableLoanAccess.Read)
            : PortableLoanAccess.None;
        PortableTypedInstruction[] main = borrowed
            ? [Push(17), Push(42), Pack(), new(Op.Initialize, 0), new(Op.Designate, 0),
                new(Op.Call, 1), new(Op.Evaluate), Project(writes ? 0 : 1), new(Op.Return)]
            : [Push(17), Push(42), Pack(), new(Op.Call, 1), new(Op.Initialize, 0),
                new(Op.Designate, 0), new(Op.Evaluate), Project(0), new(Op.Return)];
        var consumer = new PortableTypedBinaryPlan(0,
            [new([arrayType], 0, scalar, main),
             new([signature], 1, signature, [new(Op.Trap)])],
            [new(1, "provider", "forward", new([limit], borrowed ? [0] : []))], []);
        PortableTypedInstruction[] providerCode = mode switch
        {
            0 => [new(Op.Designate, 0), new(Op.Evaluate), Project(1), Push(17), Pack(), new(Op.Return)],
            1 => [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), Project(1),
                new(Op.Initialize, 1), new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)],
            _ => [new(Op.Designate, 0), new(Op.Evaluate), Push(42), Push(17), Pack(), new(Op.Store),
                new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]
        };
        var provider = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            [new(mode == 1 ? [signature, scalar] : [signature], 1, signature, providerCode)],
            [], [new("forward", 0)]);
        byte[] Image(PortableTypedBinaryPlan plan)
        {
            byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
            return PortableTypedBinary.EncodeModule(ast, plan);
        }
        var runtime = NativeRuntime.Value;
        var allocations = new List<nint>();
        nint Cells(int count)
        {
            nint p = Marshal.AllocHGlobal(checked(count * 8));
            allocations.Add(p);
            return p;
        }
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        void Set(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        ulong Get(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        nint Copy(byte[] bytes)
        {
            nint p = Cells((bytes.Length + 7) / 8);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            return p;
        }
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        try
        {
            var supplied = new PortableLinkInput[] { new("consumer", Image(consumer)), new("provider", Image(provider)) };
            if (accepted)
            {
                var reference = PortableTypedReference.RunModules(supplied, "consumer");
                Assert.Equal(42L, reference.Value!.Value.Bits);
            }
            else Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(supplied, "consumer"));
            nint images = Cells(20), modules = Cells(20), bindings = Cells(6), proofs = Cells(8),
                selected = Cells(2), view = Cells(3), flow = Cells(8192), work = Cells(8192);
            for (int i = 0; i < supplied.Length; i++)
            {
                byte[] name = Encoding.UTF8.GetBytes(supplied[i].Module);
                byte[] image = supplied[i].Image;
                ulong[] row = [Addr(Copy(name)), (ulong)name.Length, Addr(Copy(image)), (ulong)image.Length,
                    Addr(Cells(64)), 64, Addr(Cells(64)), 64, Addr(Cells(64)), 64];
                for (int j = 0; j < row.Length; j++) Set(images, i * 10 + j, row[j]);
                ulong[] proofRow = [Addr(Cells(128)), 128, Addr(Cells(128)), 128];
                for (int j = 0; j < proofRow.Length; j++) Set(proofs, i * 4 + j, proofRow[j]);
            }
            byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
            Assert.Equal(accepted ? 1UL : 0UL, Invoke("TemporalTypedProveConventionalImages", Addr(images), 20, 2,
                Addr(modules), 20, Addr(Copy("consumer"u8.ToArray())), 8, Addr(selected), 2,
                Addr(bindings), 6, Addr(Copy(registry)), (ulong)registry.Length, Addr(proofs), 8,
                Addr(flow), 8192, Addr(work), 8192, Addr(view), 3));
            if (!accepted)
            {
                Assert.Equal(0UL, Get(bindings, 0));
                return;
            }
            nint pool = Cells(5 + 64 * 9), mapping = Cells(64), layers = Cells(128);
            Assert.Equal(1UL, Invoke("TemporalTypedResidentTypeMap", Addr(modules), 2, Addr(bindings),
                Addr(pool), 5 + 64 * 9, 64, Addr(mapping), 64, Addr(layers), 128));
            const ulong fc = 8, ic = 32, lc = 32;
            ulong fs = Invoke("TemporalTypedActivationCells", fc), ars = Invoke("TemporalTypedIndividualCells", ic),
                ls = Invoke("TemporalTypedLoanCells", lc), os = Invoke("TemporalTypedOperandCells", fc);
            nint run = Cells(16), frames = Cells((int)fs), arena = Cells((int)ars),
                ledger = Cells((int)ls), operands = Cells((int)os), sidecar = Cells(19), output = Cells(2), values = Cells(6 + 8 * 2 + 16 + 1),
                componentTable = Cells(3 + 2 * 3 + 1);
            Set(sidecar, 18, 1234567);
            Set(componentTable, 9, 1234567);
            Set(values, 38, 1234567);
            Assert.Equal(0UL, Invoke("TemporalTypedPrepareResidentRun", Addr(modules), Addr(proofs),
                Addr(bindings), Addr(mapping), Addr(selected), Addr(run), 16, 1, fc, ic, lc,
                Addr(frames), fs, Addr(arena), ars, Addr(ledger), ls, Addr(operands), os, Addr(sidecar), 16));
            Assert.Equal(1UL, Invoke("TemporalTypedPrepareResidentComponentRun", Addr(modules), Addr(proofs),
                Addr(bindings), Addr(mapping), Addr(selected), Addr(run), 16, 1, fc, ic, lc,
                Addr(frames), fs, Addr(arena), ars, Addr(ledger), ls, Addr(operands), os, Addr(sidecar), 18,
                Addr(values), 38, 8, 16, Addr(componentTable), 9, 2));
            ulong callerIdentity = 0, parentKey = 0, leafKey = 0;
            nint component = Cells(3), componentValue = Cells(2);
            Set(component, 2, 1234567);
            Set(componentValue, 1, 1234567);
            ulong Select(ulong activation, ulong index, ulong extent = 2) =>
                Invoke("TemporalTypedResidentComponentSelect", Addr(run), 1, activation,
                    callerIdentity, parentKey, index, leafKey, Addr(component), extent);
            ulong ReadComponent(ulong activation, ulong index) =>
                Invoke("TemporalTypedResidentComponentRead", Addr(run), 1, activation,
                    callerIdentity, parentKey, index, leafKey, Addr(componentValue), 1);
            ulong WriteComponent(ulong activation, ulong index, ulong bits) =>
                Invoke("TemporalTypedResidentComponentWrite", Addr(run), 1, activation,
                    callerIdentity, parentKey, index, leafKey, bits);
            for (int fuel = 0; fuel < 64 && Get(frames, 3) != 0; fuel++)
            {
                ulong status = Invoke("TemporalTypedInternedDispatch", Addr(run), 1, Addr(output), 2);
                Assert.Contains(status, new ulong[] { 1, 3, 4 });
                if (borrowed && status == 3)
                {
                    callerIdentity = Get(arena, 4); // first initialized root individual
                    Assert.NotEqual(0UL, callerIdentity);
                    parentKey = Get(arena, 8);
                    leafKey = Invoke("TemporalTypedInternScalar", Addr(pool), (ulong)PrimitiveType.Int32, 0);
                    ulong child = Get(frames, 9);
                    Assert.Equal(0UL, Select(child, 1, 1));
                    Assert.Equal(0UL, Select(child, 2));
                    ulong Handle(ulong index) => Invoke("TemporalTypedResidentComponentHandle", Addr(run), 1,
                        child, callerIdentity, parentKey, index, leafKey);
                    ulong handle = Handle(1);
                    Assert.NotEqual(0UL, handle);
                    Assert.Equal(handle, Handle(1));
                    Assert.NotEqual(handle, Handle(0));
                    Assert.Equal(2UL, Get(componentTable, 2));
                    Assert.Equal(0UL, Handle(2));
                    Assert.Equal(mode == 1 ? 1UL : 6UL, Invoke("TemporalTypedInternedAccessReadStatus",
                        Addr(run), 1, child, handle, leafKey, Addr(componentValue)));
                    Assert.Equal(1UL, Select(child, 1));
                    Assert.Equal(callerIdentity, Get(component, 0));
                    Assert.Equal(1UL, Get(component, 1));
                    Assert.Equal(1UL, Select(child, 0));
                    Assert.Equal(0UL, Get(component, 1));
                    Assert.Equal(1UL, Select(child, 1));
                    Assert.Equal(1UL, Get(component, 1));
                    Assert.Equal(1UL, ReadComponent(1, 1));
                    Assert.Equal(42UL, Get(componentValue, 0));
                    // The actual inferred child rights, not the import
                    // ceiling, govern each access to the selected path.
                    if (mode == 1)
                    {
                        Assert.Equal(1UL, ReadComponent(child, 1));
                        Assert.Equal(42UL, Get(componentValue, 0));
                        Assert.Equal(6UL, WriteComponent(child, 1, 99));
                    }
                    else
                    {
                        Assert.Equal(6UL, ReadComponent(child, 1));
                        ulong oldValue = Get(arena, 9);
                        Assert.Equal(1UL, WriteComponent(child, 1, 99));
                        Assert.Equal(callerIdentity, Get(arena, 4));
                        Assert.Equal(1UL, ReadComponent(1, 1));
                        Assert.Equal(99UL, Get(componentValue, 0));
                        Assert.Equal(1UL, Invoke("TemporalTypedAggregateProject", Addr(values),
                            parentKey, oldValue, 1, Addr(componentValue), 1));
                        Assert.Equal(42UL, Get(componentValue, 0)); // immutable old alias
                        Assert.Equal(1UL, Select(child, 1));
                        Assert.Equal(callerIdentity, Get(component, 0));
                        Assert.Equal(1UL, Get(component, 1));
                    }
                }
                if (borrowed && status == 4 && Get(frames, 3) == 1)
                    Assert.Equal(callerIdentity, Get(output, 1));
            }
            Assert.Equal(0UL, Get(frames, 3));
            Assert.Equal(42UL, Get(output, 1));
            Assert.Equal(mode == 1 ? 1UL : mode == 2 ? 3UL : 2UL, Get(values, 3));
            Assert.Equal(mode == 1 ? 2UL : mode == 2 ? 6UL : 4UL, Get(values, 5));
            if (borrowed)
            {
                Assert.Equal(0UL, ReadComponent(1, 1)); // parent retired
                Assert.Equal(0UL, Select(1, 1));
                Assert.Equal(1234567UL, Get(component, 2));
                Assert.Equal(1234567UL, Get(componentValue, 1));
            }
            Assert.Equal(borrowed ? 1UL : 0UL, Get(ledger, 3));
            // No loan row remains live after returning to the root.
            for (int i = 0; i < (int)lc; i++) Assert.Equal(0UL, Get(ledger, 4 + i * 7));
            Assert.Equal(1234567UL, Get(sidecar, 18));
            Assert.Equal(1234567UL, Get(componentTable, 9));
            Assert.Equal(1234567UL, Get(values, 38));
        }
        finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void NativeResidentComponentInstructionsPreserveParentAndPath(bool useDynamic, bool componentOnly)
    {
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int32, TypeModifiers.None, 0);
        var contract = PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), 2),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
        var arrayType = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: scalar, LiteralBits: value);
        PortableTypedInstruction Pack() => new(Op.Pack, LiteralType: arrayType, AggregateContract: contract);
        PortableTypedInstruction Project(int index) => new(Op.Project, index, LiteralType: arrayType, AggregateContract: contract);
        var designation = arrayType.Designate();
        var voidType = new PortableEntityTypeEntry(PrimitiveType.Void, TypeModifiers.None, 0);
        PortableTypedInstruction Select(int index) => new(Op.SelectElement, index, LiteralType: arrayType, AggregateContract: contract);
        PortableTypedInstruction Dynamic() => new(Op.SelectElementDynamic, LiteralType: arrayType, AggregateContract: contract);
        PortableTypedInstruction[] selection = useDynamic ? [Push(1), Dynamic()] : [Select(1)];
        var signature = componentOnly ? scalar.Designate() : designation;
        PortableTypedInstruction[] main = [Push(17), Push(42), Pack(), new(Op.Initialize, 0),
            new(Op.Designate, 0), .. (componentOnly ? selection : Array.Empty<PortableTypedInstruction>()),
            new(Op.Call, 1), .. (componentOnly ? new PortableTypedInstruction[] { new(Op.Evaluate), new(Op.Initialize, 1) }
                : Array.Empty<PortableTypedInstruction>()),
            new(Op.Designate, 0), Select(1), new(Op.Evaluate), new(Op.Return)];
        var resultType = componentOnly ? signature : voidType;
        var consumer = new PortableTypedBinaryPlan(0,
            [new(componentOnly ? [arrayType, scalar] : [arrayType], 0, scalar, main),
             new([signature], 1, resultType, [new(Op.Trap)])],
            [new(1, "provider", "change", new([PortableLoanAccess.Read | PortableLoanAccess.Write],
                componentOnly ? [0] : []))], []);
        PortableTypedInstruction[] providerCode = componentOnly
            ? [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Initialize, 1),
                new(Op.Designate, 0), new(Op.Evaluate), Push(73), new(Op.Store),
                new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]
            : [new(Op.Designate, 0), new(Op.Evaluate), Select(1), new(Op.Evaluate), new(Op.Initialize, 1),
                new(Op.Designate, 0), new(Op.Evaluate), .. selection, Push(73), new(Op.Store), new(Op.Return)];
        var provider = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            [new([signature, scalar], 1, resultType, providerCode)], [], [new("change", 0)]);
        byte[] Image(PortableTypedBinaryPlan plan)
        {
            byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
            return PortableTypedBinary.EncodeModule(ast, plan);
        }
        var runtime = NativeRuntime.Value;
        var allocations = new List<nint>();
        nint Cells(int count)
        {
            nint p = Marshal.AllocHGlobal(checked(count * 8));
            allocations.Add(p);
            return p;
        }
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        void Set(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        ulong Get(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        nint Copy(byte[] bytes)
        {
            nint p = Cells((bytes.Length + 7) / 8);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            return p;
        }
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        try
        {
            var supplied = new PortableLinkInput[] { new("consumer", Image(consumer)), new("provider", Image(provider)) };
            var reference = PortableTypedReference.RunModules(supplied, "consumer");
            Assert.Equal(73L, reference.Value!.Value.Bits);
            nint images = Cells(20), modules = Cells(20), bindings = Cells(6), proofs = Cells(8),
                selected = Cells(2), view = Cells(3), flow = Cells(8192), work = Cells(8192);
            for (int i = 0; i < supplied.Length; i++)
            {
                byte[] name = Encoding.UTF8.GetBytes(supplied[i].Module);
                byte[] image = supplied[i].Image;
                ulong[] row = [Addr(Copy(name)), (ulong)name.Length, Addr(Copy(image)), (ulong)image.Length,
                    Addr(Cells(128)), 128, Addr(Cells(64)), 64, Addr(Cells(64)), 64];
                for (int j = 0; j < row.Length; j++) Set(images, i * 10 + j, row[j]);
                ulong[] proofRow = [Addr(Cells(128)), 128, Addr(Cells(128)), 128];
                for (int j = 0; j < proofRow.Length; j++) Set(proofs, i * 4 + j, proofRow[j]);
            }
            byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
            Assert.Equal(1UL, Invoke("TemporalTypedProveConventionalImages", Addr(images), 20, 2,
                Addr(modules), 20, Addr(Copy("consumer"u8.ToArray())), 8, Addr(selected), 2,
                Addr(bindings), 6, Addr(Copy(registry)), (ulong)registry.Length, Addr(proofs), 8,
                Addr(flow), 8192, Addr(work), 8192, Addr(view), 3));
            nint pool = Cells(5 + 64 * 9), mapping = Cells(64), layers = Cells(128);
            Assert.Equal(1UL, Invoke("TemporalTypedResidentTypeMap", Addr(modules), 2, Addr(bindings),
                Addr(pool), 5 + 64 * 9, 64, Addr(mapping), 64, Addr(layers), 128));
            const ulong fc = 8, ic = 32, lc = 32;
            ulong fs = Invoke("TemporalTypedActivationCells", fc), ars = Invoke("TemporalTypedIndividualCells", ic),
                ls = Invoke("TemporalTypedLoanCells", lc), os = Invoke("TemporalTypedOperandCells", fc);
            nint run = Cells(16), frames = Cells((int)fs), arena = Cells((int)ars),
                ledger = Cells((int)ls), operands = Cells((int)os), sidecar = Cells(19),
                output = Cells(2), values = Cells(39), componentTable = Cells(3 + 8 * 3 + 1);
            Set(sidecar, 18, 1234567);
            Set(values, 38, 1234567);
            Set(componentTable, 27, 1234567);
            Assert.Equal(1UL, Invoke("TemporalTypedPrepareResidentComponentRun", Addr(modules), Addr(proofs),
                Addr(bindings), Addr(mapping), Addr(selected), Addr(run), 16, 1, fc, ic, lc,
                Addr(frames), fs, Addr(arena), ars, Addr(ledger), ls, Addr(operands), os, Addr(sidecar), 18,
                Addr(values), 38, 8, 16, Addr(componentTable), 27, 8));
            ulong delegatedHandle = 0;
            for (int fuel = 0; fuel < 96 && Get(frames, 3) != 0; fuel++)
            {
                ulong status = Invoke("TemporalTypedInternedDispatch", Addr(run), 1, Addr(output), 2);
                Assert.Contains(status, new ulong[] { 1, 3, 4 });
                if (componentOnly && status == 3)
                {
                    ulong parent = Get(arena, 4), parentKey = Get(arena, 8), child = Get(frames, 9);
                    ulong leafKey = Invoke("TemporalTypedInternScalar", Addr(pool), (ulong)PrimitiveType.Int32, 0);
                    delegatedHandle = Get(ledger, 7);
                    Assert.NotEqual(0UL, delegatedHandle);
                    Assert.Equal(1UL, Invoke("TemporalTypedResidentComponentHandleStatus", Addr(run), 1,
                        child, delegatedHandle, leafKey, 3));
                    Assert.Equal(0UL, Invoke("TemporalTypedInternedAccessReadStatus", Addr(run), 1,
                        child, parent, parentKey, Addr(output)));
                    Assert.Equal(0UL, Invoke("TemporalTypedResidentComponentRead", Addr(run), 1,
                        child, parent, parentKey, 0, leafKey, Addr(output), 1));
                    Assert.Equal(0UL, Invoke("TemporalTypedResidentComponentWrite", Addr(run), 1,
                        child, parent, parentKey, 0, leafKey, 99));
                }
                if (componentOnly && status == 4 && Get(frames, 3) == 1)
                    Assert.Equal(delegatedHandle, Get(output, 1));
            }
            Assert.Equal(0UL, Get(frames, 3));
            Assert.Equal(73UL, Get(output, 1));
            Assert.Equal(1UL, Get(componentTable, 2));
            Assert.Equal(2UL, Get(values, 3));
            Assert.Equal(1234567UL, Get(sidecar, 18));
            Assert.Equal(1234567UL, Get(values, 38));
            Assert.Equal(1234567UL, Get(componentTable, 27));
        }
        finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, true, true)]
    public void NativeResidentDerivedComponentReturnAcrossModules(bool useDynamic, bool declared, bool mixed, bool direct)
    {
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int32, TypeModifiers.None, 0);
        var contract = PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), 2),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
        var arrayType = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: scalar, LiteralBits: value);
        PortableTypedInstruction Pack() => new(Op.Pack, LiteralType: arrayType, AggregateContract: contract);
        PortableTypedInstruction Project(int index) => new(Op.Project, index, LiteralType: arrayType, AggregateContract: contract);
        var designation = arrayType.Designate();
        var resultType = scalar.Designate();
        PortableTypedInstruction Select(int index) => new(Op.SelectElement, index, LiteralType: arrayType, AggregateContract: contract);
        PortableTypedInstruction[] selection = useDynamic
            ? [Push(1), new(Op.SelectElementDynamic, LiteralType: arrayType, AggregateContract: contract)] : [Select(1)];
        var boolean = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        PortableEntityTypeEntry[] formals = mixed ? [designation, resultType, boolean] : [designation];
        PortableTypedInstruction[] prepare = mixed
            ? [Push(11), new(Op.Initialize, 1)] : [];
        PortableTypedInstruction[] actuals = mixed
            ? [new(Op.Designate, 1), new(Op.Push, LiteralType: boolean, LiteralBits: direct ? 1UL : 0UL)] : [];
        PortableTypedInstruction[] readResult = direct
            ? [new(Op.Designate, 1), new(Op.Evaluate)]
            : [new(Op.Designate, 0), Select(1), new(Op.Evaluate)];
        PortableTypedInstruction[] providerCode = mixed
            ? [new(Op.Designate, 2), new(Op.Evaluate), new(Op.BranchFalse, 6),
               new(Op.Designate, 1), new(Op.Evaluate), new(Op.Jump, 8 + selection.Length),
               new(Op.Designate, 0), new(Op.Evaluate), .. selection, new(Op.Return)]
            : [new(Op.Designate, 0), new(Op.Evaluate), .. selection, new(Op.Return)];
        var consumer = new PortableTypedBinaryPlan(0,
            [new(mixed ? [arrayType, scalar] : [arrayType], 0, scalar,
                [Push(17), Push(42), Pack(), new(Op.Initialize, 0), .. prepare, new(Op.Designate, 0),
                 .. actuals, new(Op.Call, 1), Push(73), new(Op.Store), .. readResult, new(Op.Return)]),
             new(formals, formals.Length, resultType, [new(Op.Trap)])],
            [new(1, "provider", "select", new(new PortableLoanAccess[formals.Length],
                mixed ? [1] : [], declared ? [0] : []))], []);
        var provider = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            [new(formals, formals.Length, resultType, providerCode)],
            [], [new("select", 0)]);
        byte[] Image(PortableTypedBinaryPlan plan)
        {
            byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
            return PortableTypedBinary.EncodeModule(ast, plan);
        }
        var runtime = NativeRuntime.Value;
        var allocations = new List<nint>();
        nint Cells(int count)
        {
            nint p = Marshal.AllocHGlobal(checked(count * 8));
            allocations.Add(p);
            return p;
        }
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        void Set(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
        ulong Get(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
        nint Copy(byte[] bytes)
        {
            nint p = Cells((bytes.Length + 7) / 8);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            return p;
        }
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        try
        {
            var supplied = new PortableLinkInput[] { new("consumer", Image(consumer)), new("provider", Image(provider)) };
            var decoded = PortableTypedBinary.DecodeModule(supplied[0].Image);
            Assert.Equal(declared ? new[] { 0 } : Array.Empty<int>(), decoded.Imports![0].Limit.DerivedReturns.ToArray());
            if (declared)
            {
                var reference = PortableTypedReference.RunModules(supplied, "consumer");
                Assert.Equal(73L, reference.Value!.Value.Bits);
            }
            else Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(supplied, "consumer"));
            nint images = Cells(20), modules = Cells(20), bindings = Cells(6), proofs = Cells(8),
                selected = Cells(2), view = Cells(3), flow = Cells(8192), work = Cells(8192);
            for (int i = 0; i < supplied.Length; i++)
            {
                byte[] name = Encoding.UTF8.GetBytes(supplied[i].Module);
                byte[] image = supplied[i].Image;
                ulong[] row = [Addr(Copy(name)), (ulong)name.Length, Addr(Copy(image)), (ulong)image.Length,
                    Addr(Cells(128)), 128, Addr(Cells(64)), 64, Addr(Cells(64)), 64];
                for (int j = 0; j < row.Length; j++) Set(images, i * 10 + j, row[j]);
                ulong[] proofRow = [Addr(Cells(128)), 128, Addr(Cells(128)), 128];
                for (int j = 0; j < proofRow.Length; j++) Set(proofs, i * 4 + j, proofRow[j]);
            }
            byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
            Assert.Equal(declared ? 1UL : 0UL, Invoke("TemporalTypedProveConventionalImages", Addr(images), 20, 2,
                Addr(modules), 20, Addr(Copy("consumer"u8.ToArray())), 8, Addr(selected), 2,
                Addr(bindings), 6, Addr(Copy(registry)), (ulong)registry.Length, Addr(proofs), 8,
                Addr(flow), 8192, Addr(work), 8192, Addr(view), 3));
            if (!declared)
            {
                Assert.Equal(0UL, Get(bindings, 0));
                return;
            }
            nint pool = Cells(5 + 64 * 9), mapping = Cells(64), layers = Cells(128);
            Assert.Equal(1UL, Invoke("TemporalTypedResidentTypeMap", Addr(modules), 2, Addr(bindings),
                Addr(pool), 5 + 64 * 9, 64, Addr(mapping), 64, Addr(layers), 128));
            const ulong fc = 8, ic = 32, lc = 32;
            ulong fs = Invoke("TemporalTypedActivationCells", fc), ars = Invoke("TemporalTypedIndividualCells", ic),
                ls = Invoke("TemporalTypedLoanCells", lc), os = Invoke("TemporalTypedOperandCells", fc);
            nint run = Cells(16), frames = Cells((int)fs), arena = Cells((int)ars),
                ledger = Cells((int)ls), operands = Cells((int)os), sidecar = Cells(19),
                output = Cells(2), values = Cells(39), componentTable = Cells(3 + 8 * 3 + 1);
            Set(sidecar, 18, 1234567);
            Set(values, 38, 1234567);
            Set(componentTable, 27, 1234567);
            Assert.Equal(1UL, Invoke("TemporalTypedPrepareResidentComponentRun", Addr(modules), Addr(proofs),
                Addr(bindings), Addr(mapping), Addr(selected), Addr(run), 16, 1, fc, ic, lc,
                Addr(frames), fs, Addr(arena), ars, Addr(ledger), ls, Addr(operands), os, Addr(sidecar), 18,
                Addr(values), 38, 8, 16, Addr(componentTable), 27, 8));
            ulong returnedHandle = 0;
            for (int fuel = 0; fuel < 96 && Get(frames, 3) != 0; fuel++)
            {
                ulong status = Invoke("TemporalTypedInternedDispatch", Addr(run), 1, Addr(output), 2);
                Assert.Contains(status, new ulong[] { 1, 3, 4 });
                if (status == 4 && Get(frames, 3) == 1)
                    returnedHandle = Get(output, 1);
            }
            Assert.NotEqual(0UL, returnedHandle);
            if (direct) Assert.Equal(0UL, returnedHandle >> 63);
            else Assert.Equal(0x8000_0000_0000_0001UL, returnedHandle);
            Assert.Equal(0UL, Get(frames, 3));
            Assert.Equal(73UL, Get(output, 1));
            Assert.Equal(direct ? 0UL : 1UL, Get(componentTable, 2));
            Assert.Equal(direct ? 1UL : 2UL, Get(values, 3));
            Assert.Equal(1234567UL, Get(sidecar, 18));
            Assert.Equal(1234567UL, Get(values, 38));
            Assert.Equal(1234567UL, Get(componentTable, 27));
        }
        finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeResidentSessionOwnsSnapshotsAndNeverReusesOrdinals()
    {
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 0);
        var plan = new PortableTypedBinaryPlan(0,
            [new([], 0, scalar, [new(Op.Push, LiteralType: scalar, LiteralBits: 42), new(Op.Return)])]);
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] image = PortableTypedBinary.EncodeModule(ast, plan);
        byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var allocations = new List<nint>();
        nint Alloc(int bytes)
        {
            nint p = Marshal.AllocHGlobal(bytes);
            allocations.Add(p);
            return p;
        }
        nint Copy(byte[] bytes)
        {
            nint p = Alloc(bytes.Length);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            return p;
        }
        ulong Addr(nint p) => unchecked((ulong)(nuint)p);
        ulong Get(nint p, int index) => unchecked((ulong)Marshal.ReadInt64(p, index * 8));
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        try
        {
            const int slotBytes = 4096, stride = 4096 + slotBytes;
            nint session = Alloc(19 * 8), storage = Alloc(2 * stride + 1),
                view = Alloc(3 * 8), types = Alloc(64 * 8), functions = Alloc(64 * 8),
                contracts = Alloc(64 * 8), trusted = Copy(registry);
            Marshal.WriteInt64(session, 18 * 8, 1234567);
            Marshal.WriteByte(storage, 2 * stride, 0xA5);
            Assert.Equal(18UL, Invoke("TemporalTypedResidentSessionCells", 2));
            Assert.Equal(1UL, Invoke("TemporalTypedResidentSessionInit", Addr(session), 18,
                91, 2, Addr(storage), 2 * stride, slotBytes));
            ulong Load(string name, nint input) => Invoke("TemporalTypedResidentSessionLoad",
                Addr(session), Addr(Copy(Encoding.UTF8.GetBytes(name))), (ulong)Encoding.UTF8.GetByteCount(name),
                Addr(input), (ulong)image.Length, Addr(view), 3, Addr(types), 64,
                Addr(functions), 64, Addr(contracts), 64, Addr(trusted), (ulong)registry.Length);
            ulong Unload(ulong sessionId, ulong ordinal) =>
                Invoke("TemporalTypedResidentSessionUnload", Addr(session), sessionId, ordinal);
            nint source = Copy(image);
            Assert.Equal(1UL, Load("first", source));
            Assert.Equal(0UL, Load("first", source));
            Assert.Equal(1UL, Get(session, 3));
            Assert.Equal(1UL, Get(session, 5));
            Marshal.WriteByte(source, 0, 0);
            var owned = new byte[image.Length];
            Marshal.Copy(storage + 4096, owned, 0, owned.Length);
            Assert.Equal(image, owned);
            Assert.Equal(0UL, Load("invalid", source));
            Assert.Equal(1UL, Get(session, 3));
            Assert.Equal(1UL, Get(session, 6));
            Assert.Equal(0UL, Unload(92, 1));
            Assert.Equal(1UL, Unload(91, 1));
            Assert.Equal(0UL, Get(session, 4));
            Assert.Equal(2UL, Load("first", Copy(image)));
            Assert.Equal(0UL, Unload(91, 1));
            Assert.Equal(2UL, Get(session, 9));
            Assert.Equal(3UL, Load("second", Copy(image)));
            Assert.Equal(0UL, Load("third", Copy(image)));
            Assert.Equal(3UL, Get(session, 3));
            Assert.Equal(4UL, Get(session, 5));
            Assert.Equal(2UL * (ulong)image.Length, Get(session, 4));
            Assert.Equal(2UL, Get(session, 6));
            Assert.Equal(1234567UL, Get(session, 18));
            Assert.Equal((byte)0xA5, Marshal.ReadByte(storage, 2 * stride));
        }
        finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeConventionalRecursiveModulesInferActualTransitiveEffects()
    {
        PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
        var boolean = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: I(), LiteralBits: value);
        PortableTypedInstruction Flag(bool value) => new(Op.Push, LiteralType: boolean, LiteralBits: value ? 1UL : 0UL);
        var read = PortableLoanAccess.Read;
        var write = PortableLoanAccess.Read | PortableLoanAccess.Write;
        byte[] Image(PortableTypedBinaryPlan plan)
        {
            byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
            return PortableTypedBinary.EncodeModule(ast, plan);
        }
        // A(true) -> B() -> A(false). Both branches participate in
        // static inference; at execution the boolean makes recursion finite.
        PortableTypedBinaryPlan A(bool mutates, PortableLoanAccess limit)
        {
            var code = new List<PortableTypedInstruction>
            {
                new(Op.Designate, 1), new(Op.Evaluate), new(Op.BranchFalse, 7),
                new(Op.Designate, 0), new(Op.Evaluate), new(Op.Call, 2), new(Op.Return)
            };
            if (mutates)
                code.AddRange([new(Op.Designate, 0), new(Op.Evaluate), Push(73), new(Op.Store)]);
            code.AddRange([new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
            return new(0,
                [new([I()], 0, I(), [Push(42), new(Op.Initialize, 0), new(Op.Designate, 0),
                    Flag(true), new(Op.Call, 1), new(Op.Evaluate), new(Op.Return)]),
                 new([I(1), boolean], 2, I(1), code.ToArray()),
                 new([I(1)], 1, I(1), [new(Op.Trap)])],
                [new(2, "b", "bounce", new([limit], [0]))], [new("recur", 1)]);
        }
        var b = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            [new([I(1)], 1, I(1), [new(Op.Designate, 0), new(Op.Evaluate), Flag(false),
                new(Op.Call, 1), new(Op.Return)]),
             new([I(1), boolean], 2, I(1), [new(Op.Trap)])],
            [new(1, "a", "recur", new([write, PortableLoanAccess.None], [0]))], [new("bounce", 0)]);
        byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        int prove = runtime.AuthorityEntries["TemporalTypedProveConventionalImages"];
        int effect = runtime.AuthorityEntries["TemporalTypedEffectGet"];
        int resolve = runtime.AuthorityEntries["TemporalTypedResolveResidentCall"];
        void Case(bool mutates, PortableLoanAccess limit, bool expected)
        {
            var supplied = new PortableLinkInput[] { new("a", Image(A(mutates, limit))), new("b", Image(b)) };
            var allocations = new List<nint>();
            nint Alloc(int cells)
            {
                nint p = Marshal.AllocHGlobal(checked(cells * 8));
                allocations.Add(p);
                return p;
            }
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            void Set(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
            ulong Get(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            nint Copy(byte[] data)
            {
                nint p = Alloc((data.Length + 7) / 8);
                Marshal.Copy(data, 0, p, data.Length);
                return p;
            }
            try
            {
                nint images = Alloc(20), modules = Alloc(20), bindings = Alloc(11), proofs = Alloc(8),
                    flow = Alloc(8192), work = Alloc(8192), view = Alloc(3), selected = Alloc(2),
                    destination = Alloc(3);
                nint[] effects = [Alloc(128), Alloc(128)];
                for (int i = 0; i < supplied.Length; i++)
                {
                    byte[] name = Encoding.UTF8.GetBytes(supplied[i].Module);
                    byte[] image = supplied[i].Image;
                    ulong[] row = [Addr(Copy(name)), (ulong)name.Length, Addr(Copy(image)), (ulong)image.Length,
                        Addr(Alloc(64)), 64, Addr(Alloc(64)), 64, Addr(Alloc(64)), 64];
                    for (int j = 0; j < row.Length; j++) Set(images, i * 10 + j, row[j]);
                    ulong[] proofRow = [Addr(Alloc(128)), 128, Addr(effects[i]), 128];
                    for (int j = 0; j < proofRow.Length; j++) Set(proofs, i * 4 + j, proofRow[j]);
                }
                Set(bindings, 10, 1234567);
                Set(destination, 2, 1234567);
                ulong[] args = [Addr(images), 20, 2, Addr(modules), 20, Addr(Copy("a"u8.ToArray())), 1,
                    Addr(selected), 2, Addr(bindings), 10, Addr(Copy(registry)), (ulong)registry.Length,
                    Addr(proofs), 8, Addr(flow), 8192, Addr(work), 8192, Addr(view), 3];
                Assert.Equal(expected ? 1UL : 0UL, runtime.Image.Invoke(prove, args.AsSpan()));
                Assert.Equal(expected ? 2UL : 0UL, Get(bindings, 0));
                Assert.Equal(1234567UL, Get(bindings, 10));
                if (!expected)
                {
                    Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(supplied, "a"));
                    return;
                }
                var managed = PortableTypedModuleLinker.Link(supplied, "a");
                Assert.Equal(2UL, Get(bindings, 1));
                Assert.Equal(new ulong[] { 0, 2, 1, 0, 1, 1, 0, 1 },
                    Enumerable.Range(2, 8).Select(i => Get(bindings, i)).ToArray());
                var summaries = PortableDesignationProvenance.InferModule(managed.Plan.Functions);
                for (int m = 0; m < managed.Modules.Count; m++)
                {
                    var residence = managed.Modules[m];
                    for (int f = 0; f < residence.Functions.Count; f++)
                    {
                        int actual = residence.Imports.TryGetValue(f, out var provider)
                            ? managed.Modules[provider.Module].Map.Functions[provider.Function]
                            : residence.Map.Functions[f];
                        for (int i = 0; i < residence.Functions[f].ArgumentCount; i++)
                        {
                            var summary = summaries[actual];
                            ulong mask = (ulong)summary.Access[i] | (summary.ReturnArguments.Contains(i) ? 4UL : 0UL);
                            ulong[] readArgs = [Addr(effects[m]), (ulong)f, (ulong)i];
                            Assert.Equal(mask, runtime.Image.Invoke(effect, readArgs.AsSpan()));
                        }
                    }
                }
                void Resolve(ulong module, ulong function, ulong pc, ulong targetModule, ulong targetFunction)
                {
                    ulong[] call = [Addr(modules), 2, Addr(bindings), Addr(proofs), module, function, pc, Addr(destination), 2];
                    Assert.Equal(1UL, runtime.Image.Invoke(resolve, call.AsSpan()));
                    Assert.Equal(targetModule, Get(destination, 0));
                    Assert.Equal(targetFunction, Get(destination, 1));
                }
                Resolve(0, 0, 4, 0, 1);
                Resolve(0, 1, 5, 1, 0);
                Resolve(1, 0, 3, 0, 1);
                Assert.Equal(1234567UL, Get(destination, 2));
                var execution = PortableTypedReference.RunModules(supplied, "a");
                Assert.Equal(mutates ? 73L : 42L, execution.Value!.Value.Bits);
                Assert.Equal(new uint[] { 0, 1, 0, 1 },
                    execution.Activations.Where(x => x.Kind == PortableLifecycleKind.Enter).Select(x => x.FunctionIndex));
                // Execute both native contexts using the real dispatcher.
                // Each context has its own arena/loans and sidecar, while
                // module maps, semantic proof and type DAG are shared.
                ulong Invoke(string name, params ulong[] values) =>
                    runtime.Image.Invoke(runtime.AuthorityEntries[name], values.AsSpan());
                nint pool = Alloc(5 + 64 * 9), mapping = Alloc(64), layers = Alloc(128);
                Assert.Equal(1UL, Invoke("TemporalTypedResidentTypeMap", Addr(modules), 2,
                    Addr(bindings), Addr(pool), 5 + 64 * 9, 64, Addr(mapping), 64, Addr(layers), 128));
                const ulong contexts = 2, frameCapacity = 8, individualCapacity = 32, loanCapacity = 32;
                ulong frameCells = Invoke("TemporalTypedActivationCells", frameCapacity);
                ulong arenaCells = Invoke("TemporalTypedIndividualCells", individualCapacity);
                ulong loanCells = Invoke("TemporalTypedLoanCells", loanCapacity);
                ulong operandCells = Invoke("TemporalTypedOperandCells", frameCapacity);
                ulong residenceCells = frameCapacity * 2;
                nint run = Alloc(16), frames = Alloc((int)(frameCells * contexts)),
                    arenas = Alloc((int)(arenaCells * contexts)), loans = Alloc((int)(loanCells * contexts)),
                    operands = Alloc((int)(operandCells * contexts)),
                    residences = Alloc((int)(residenceCells * contexts + 1)), output = Alloc(3);
                Set(residences, (int)(residenceCells * contexts), 1234567);
                Set(output, 2, 1234567);
                Assert.Equal(contexts, Invoke("TemporalTypedPrepareResidentRun", Addr(modules), Addr(proofs),
                    Addr(bindings), Addr(mapping), Addr(selected), Addr(run), 16, contexts,
                    frameCapacity, individualCapacity, loanCapacity, Addr(frames), frameCells * contexts,
                    Addr(arenas), arenaCells * contexts, Addr(loans), loanCells * contexts,
                    Addr(operands), operandCells * contexts, Addr(residences), residenceCells * contexts));
                var calls = Enumerable.Range(0, (int)contexts)
                    .Select(_ => new List<(ulong Module, ulong Function)> { (0, 0) }).ToArray();
                var results = new ulong[(int)contexts];
                var finished = new bool[(int)contexts];
                for (int fuel = 0; fuel < 128 && finished.Any(x => !x); fuel++)
                {
                    for (int c = 0; c < (int)contexts; c++)
                    {
                        if (finished[c]) continue;
                        int frameBase = checked((int)(frameCells * (ulong)c));
                        int sideBase = checked((int)(residenceCells * (ulong)c));
                        ulong status = Invoke("TemporalTypedInternedDispatch", Addr(run), (ulong)c + 1,
                            Addr(output), 2);
                        Assert.Contains(status, new ulong[] { 1, 3, 4 });
                        int depth = (int)Get(frames, frameBase + 3);
                        if (status == 3)
                        {
                            int side = sideBase + (depth - 1) * 2;
                            int frame = frameBase + 5 + (depth - 1) * 4;
                            Assert.Equal(Get(frames, frame), Get(residences, side));
                            calls[c].Add((Get(residences, side + 1) - 1, Get(frames, frame + 1)));
                        }
                        if (status == 4 && depth == 0)
                        {
                            finished[c] = true;
                            results[c] = Get(output, 1);
                        }
                    }
                }
                Assert.All(finished, item => Assert.True(item));
                Assert.All(results, result => Assert.Equal(unchecked((ulong)execution.Value!.Value.Bits), result));
                Assert.All(calls, trace => Assert.Equal(
                    new (ulong, ulong)[] { (0, 0), (0, 1), (1, 0), (0, 1) }, trace.ToArray()));
                for (int c = 0; c < (int)contexts; c++)
                {
                    int frameBase = checked((int)(frameCells * (ulong)c));
                    int arenaBase = checked((int)(arenaCells * (ulong)c));
                    int loanBase = checked((int)(loanCells * (ulong)c));
                    int sideBase = checked((int)(residenceCells * (ulong)c));
                    Assert.Equal(0UL, Get(frames, frameBase + 3));
                    Assert.Equal(4UL, Get(frames, frameBase + 4));
                    for (int i = 0; i < (int)individualCapacity; i++)
                        Assert.Equal(0UL, Get(arenas, arenaBase + 4 + i * 6));
                    for (int i = 0; i < (int)loanCapacity; i++)
                        Assert.Equal(0UL, Get(loans, loanBase + 4 + i * 7));
                    for (int i = 0; i < (int)residenceCells; i++)
                        Assert.Equal(0UL, Get(residences, sideBase + i));
                }
                Assert.Equal(1234567UL, Get(residences, (int)(residenceCells * contexts)));
                Assert.Equal(1234567UL, Get(output, 2));

            }
            finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
        }
        Case(false, read, true);
        Case(true, write, true);
        // Only A has a direct STORE. B's inferred write is propagated
        // through its import of A; A's read-only import of B must fail.
        Case(true, read, false);
    }
}
