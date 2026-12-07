using System.Buffers.Binary;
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
    public void NativeConventionalModuleContractProjectionMatchesManagedWire()
    {
        PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
        PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: I(), LiteralBits: value);
        var consumer = new PortableTypedBinaryPlan(0,
            [new([I()], 0, I(), [Push(42), new(Op.Initialize, 0), new(Op.Designate, 0),
                new(Op.Call, 1), new(Op.Evaluate), new(Op.Return)]),
             new([I(1)], 1, I(1), [new(Op.Trap)])],
            [new(1, "provider", "change", new([PortableLoanAccess.Read | PortableLoanAccess.Write], [0]))],
            [new("main", 0)]);
        var provider = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            [new([I(1)], 1, I(1), [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)])],
            [], [new("change", 0)]);
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        int entry = runtime.AuthorityEntries["TemporalTypedReadModuleContracts"];
        var unicodeProvider = provider with
        {
            Exports = [new("\uE000", 0), new("😀", 0), new("bibliothèque α", 0),
                new(new string('x', 1024), 0)]
        };
        var nestedProvider = provider with
        {
            Functions = [new([I(2)], 1, I(2), [new(Op.Trap)])]
        };
        foreach (var plan in new[] { consumer, provider, unicodeProvider, nestedProvider })
        {
            byte[] bytes = PortableTypedBinary.EncodePayload(plan);
            var decoded = PortableTypedBinary.DecodePayload(bytes);
            var allocations = new List<nint>();
            nint Alloc(int cells)
            {
                nint p = Marshal.AllocHGlobal(checked(cells * 8));
                allocations.Add(p);
                return p;
            }
            try
            {
                nint wire = Alloc(bytes.Length), registry = Alloc(binding.Length),
                    types = Alloc(64), functions = Alloc(64), contracts = Alloc(65);
                Marshal.Copy(binding, 0, registry, binding.Length);
                ulong Addr(nint p) => unchecked((ulong)(nuint)p);
                ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
                ulong Parse(byte[] payload, ulong extent = 64)
                {
                    Marshal.Copy(payload, 0, wire, payload.Length);
                    ulong[] args = [Addr(wire), (ulong)payload.Length, Addr(types), 64,
                        Addr(functions), 64, Addr(contracts), extent, Addr(registry), (ulong)binding.Length];
                    return runtime.Image.Invoke(entry, args.AsSpan());
                }
                string Name(int offsetCell, int sizeCell) => Encoding.UTF8.GetString(bytes,
                    checked((int)Read(contracts, offsetCell)), checked((int)Read(contracts, sizeCell)));
                Marshal.WriteInt64(contracts, 64 * 8, 7654321);
                Assert.Equal(1UL, Parse(bytes));
                Assert.Equal(1UL, Read(contracts, 0));
                Assert.Equal((ulong)decoded.Functions.Count, Read(functions, 0));
                Assert.Equal(unchecked((ulong)(uint)decoded.Entry), Read(types, 1));
                var imports = decoded.Imports ?? [];
                var exports = decoded.Exports ?? [];
                Assert.Equal((ulong)imports.Count, Read(contracts, 1));
                Assert.Equal((ulong)exports.Count, Read(contracts, 2));
                int accessOffset = 0, originOffset = 0;
                for (int i = 0; i < imports.Count; i++)
                {
                    int row = 3 + i * 7;
                    Assert.Equal((ulong)imports[i].Stub, Read(contracts, row));
                    Assert.Equal(imports[i].Module, Name(row + 1, row + 2));
                    Assert.Equal(imports[i].Symbol, Name(row + 3, row + 4));
                    accessOffset = checked((int)Read(contracts, row + 5));
                    originOffset = checked((int)Read(contracts, row + 6));
                    Assert.Equal((byte)imports[i].Limit.Access[0], bytes[accessOffset]);
                    Assert.Equal(imports[i].Limit.ReturnArguments.Count, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(originOffset)));
                    Assert.Equal(imports[i].Limit.ReturnArguments[0], BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(originOffset + 4)));
                }
                int exportRow = 3 + imports.Count * 7;
                for (int i = 0; i < exports.Count; i++)
                {
                    Assert.Equal(exports[i].Symbol, Name(exportRow + i * 3, exportRow + i * 3 + 1));
                    Assert.Equal((ulong)exports[i].Function, Read(contracts, exportRow + i * 3 + 2));
                }
                byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                    [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
                byte[] image = PortableTypedBinary.EncodeModule(ast, plan);
                nint imageBuffer = Alloc(image.Length), view = Alloc(4);
                int imageEntry = runtime.AuthorityEntries["TemporalTypedReadConventionalModule"];
                ulong ParseImage(byte[] candidate)
                {
                    Marshal.Copy(candidate, 0, imageBuffer, candidate.Length);
                    ulong[] args = [Addr(imageBuffer), (ulong)candidate.Length, Addr(view), 3,
                        Addr(types), 64, Addr(functions), 64, Addr(contracts), 64, Addr(registry), (ulong)binding.Length];
                    return runtime.Image.Invoke(imageEntry, args.AsSpan());
                }
                Marshal.WriteInt64(view, 24, 1234567);
                Assert.Equal(1UL, ParseImage(image));
                Assert.Equal(1UL, Read(view, 0));
                Assert.Equal((ulong)bytes.Length, Read(view, 2));
                Assert.Equal(bytes, image.AsSpan((int)Read(view, 1), bytes.Length).ToArray());
                Assert.Equal(0UL, ParseImage(image[..^1]));
                Assert.Equal(0UL, Read(view, 0));
                Assert.Equal(0UL, Read(contracts, 0));
                var badImage = image.ToArray();
                badImage[0] ^= 1;
                Assert.Equal(0UL, ParseImage(badImage));
                badImage = image.ToArray();
                badImage[^1] ^= 1;
                Assert.Equal(0UL, ParseImage(badImage));
                Assert.Equal(0UL, Read(view, 0));
                Assert.Equal(1234567UL, Read(view, 3));
                Assert.Equal(1UL, Parse(bytes));
                var badName = bytes.ToArray();
                badName[checked((int)Read(contracts, exportRow))] = 0xFF;
                Assert.Equal(0UL, Parse(badName));
                Assert.Equal(0UL, Read(contracts, 0));
                Assert.Equal(1UL, Parse(bytes));
                int exportOffset = checked((int)(Read(contracts, exportRow) + Read(contracts, exportRow + 1)));
                void Reject(byte[] payload, ulong extent = 64)
                {
                    Assert.Equal(0UL, Parse(payload, extent));
                    Assert.Equal(0UL, Read(contracts, 0));
                    Assert.Equal(7654321L, Marshal.ReadInt64(contracts, 64 * 8));
                }
                Reject(bytes, (ulong)(3 + imports.Count * 7 + exports.Count * 3 - 1));
                var mutation = bytes.ToArray();
                mutation[^1] ^= 1;
                Reject(mutation);
                Reject(bytes[..^1]);
                if (imports.Count != 0)
                {
                    mutation = bytes.ToArray(); mutation[accessOffset] = 4;
                    Reject(mutation);
                    mutation = bytes.ToArray(); BinaryPrimitives.WriteInt32LittleEndian(mutation.AsSpan(originOffset + 4), 1);
                    Reject(mutation);
                    mutation = bytes.ToArray(); BinaryPrimitives.WriteInt32LittleEndian(mutation.AsSpan(exportOffset), 1);
                    Reject(mutation); // a stub cannot be exported
                }
                Assert.Equal(1UL, Parse(bytes));
                Assert.Equal(7654321L, Marshal.ReadInt64(contracts, 64 * 8));
            }
            finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
        }
    }

    [Fact]
    public void NativeAggregateTableRawPreflightMatchesManagedDigestAndFraming()
    {
        PortableAggregateContract Bind(int count) => PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), (ulong)count),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
        byte[] valid = new PortableAggregateContractTable([Bind(2), Bind(3)]).Encode();
        var runtime = NativeRuntime.Value;
        int entry = runtime.AuthorityEntries["TemporalTypedVerifyAggregateTable"];
        nint buffer = Marshal.AllocHGlobal(valid.Length + 1), scratch = Marshal.AllocHGlobal(360);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Check(byte[] payload, ulong extent = 352)
            {
                Marshal.Copy(payload, 0, buffer, payload.Length);
                ulong[] args = [Addr(buffer), (ulong)payload.Length, Addr(scratch), extent];
                return runtime.Image.Invoke(entry, args.AsSpan());
            }
            Marshal.WriteInt64(scratch, 352, 1234567);
            PortableAggregateContractTable.VerifyRaw(valid);
            Assert.Equal(1UL, Check(valid));
            Assert.Equal(1UL, Check(new byte[4]));
            Assert.Equal(0UL, Check(valid, 351));
            foreach (var invalid in new[] { valid[..^1], valid.Concat(new byte[] { 0 }).ToArray(),
                valid.Select((b, i) => i == valid.Length - 1 ? (byte)(b ^ 1) : b).ToArray() })
            {
                Assert.Throws<InvalidDataException>(() => PortableAggregateContractTable.VerifyRaw(invalid));
                Assert.Equal(0UL, Check(invalid));
            }
            var wrongFingerprint = valid.ToArray();
            wrongFingerprint[4] ^= 1;
            Assert.Throws<InvalidDataException>(() => PortableAggregateContractTable.VerifyRaw(wrongFingerprint));
            Assert.Equal(0UL, Check(wrongFingerprint));
            Assert.Equal(1UL, Check(valid));
            Assert.Equal(1234567L, Marshal.ReadInt64(scratch, 352));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(scratch);
        }
    }

    [Fact]
    public void NativeConventionalModuleProjectsAggregateTypesAndOpcodes()
    {
        var contract = PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), 2),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
        var aggregate = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int32, TypeModifiers.None, 0);
        var plan = new PortableTypedBinaryPlan(0, [new([], 0, scalar,
            [new(Op.Push, LiteralType: scalar, LiteralBits: 17),
             new(Op.Push, LiteralType: scalar, LiteralBits: 42),
             new(Op.Pack, LiteralType: aggregate, AggregateContract: contract),
             new(Op.Project, 1, LiteralType: aggregate, AggregateContract: contract),
             new(Op.Return)])]);
        byte[] valid = PortableTypedBinary.EncodePayload(plan);
        PortableTypedRawVerifier.Verify(valid);
        byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        int entry = runtime.AuthorityEntries["TemporalTypedReadModuleContracts"];
        var allocations = new List<nint>();
        nint Allocate(int bytes)
        {
            nint p = Marshal.AllocHGlobal(bytes);
            allocations.Add(p);
            return p;
        }
        try
        {
            nint bytes = Allocate(valid.Length), types = Allocate(128 * 8), functions = Allocate(64 * 8),
                contracts = Allocate(64 * 8), binding = Allocate(registry.Length);
            Marshal.Copy(registry, 0, binding, registry.Length);
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Check(byte[] payload, ulong typeExtent = 127)
            {
                Marshal.Copy(payload, 0, bytes, payload.Length);
                ulong[] args = [Addr(bytes), (ulong)payload.Length, Addr(types), typeExtent,
                    Addr(functions), 64, Addr(contracts), 64, Addr(binding), (ulong)registry.Length];
                return runtime.Image.Invoke(entry, args.AsSpan());
            }
            Marshal.WriteInt64(types, 127 * 8, 7654321);
            Assert.Equal(1UL, Check(valid));
            Assert.Equal(1L, Marshal.ReadInt64(contracts));
            Assert.Equal(5L, Marshal.ReadInt64(functions, 8));
            Assert.Equal(0UL, Check(valid, 16)); // no aggregate proof scratch
            int table = 16;
            int typeCount = BinaryPrimitives.ReadInt32LittleEndian(valid.AsSpan(12));
            int fingerprint = -1;
            for (int i = 0; i < typeCount; i++)
            {
                int size = BinaryPrimitives.ReadInt32LittleEndian(valid.AsSpan(table));
                if (valid[table + 4] == 3) fingerprint = table + 5;
                table += size + 4;
            }
            Assert.True(fingerprint >= 0);
            var unknown = valid.ToArray();
            unknown[fingerprint] ^= 1;
            Assert.Equal(0UL, Check(unknown)); // exact reference missing
            var tampered = valid.ToArray();
            tampered[table + 4 + 4 + 32 + 4] ^= 1;
            Assert.Equal(0UL, Check(tampered));
            // A correctly rehashed but semantically invalid descriptor
            // must not acquire an executable structural contract.
            byte[] InvalidShape(int field, int value)
            {
                var invalid = valid.ToArray();
                int descriptor = table + 44;
                BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(descriptor + field), value);
                byte[] digest = System.Security.Cryptography.SHA256.HashData(
                    [.. "UBYTEC-AGGREGATE-CONTENT-V0\0"u8, .. invalid.AsSpan(descriptor, 16)]);
                digest.CopyTo(invalid, table + 8);
                digest.CopyTo(invalid, fingerprint);
                return invalid;
            }
            foreach (var invalid in new[] { InvalidShape(0, 2), InvalidShape(4, 0),
                InvalidShape(4, 4097), InvalidShape(8, 1), InvalidShape(12, 0),
                InvalidShape(12, 255) })
            {
                Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(invalid));
                Assert.Equal(0UL, Check(invalid));
            }
            Assert.Equal(1UL, Check(valid));
            int firstCode = checked((int)Marshal.ReadInt64(functions, (3 + 5) * 8));
            // Two PUSH records (13 each), then PACK (7), then PROJECT.
            int project = firstCode + 26 + 7;
            Assert.Equal(new byte[] { 255, 240, 9 }, valid.AsSpan(project, 3).ToArray());
            var invalidProject = valid.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(invalidProject.AsSpan(project + 7), 2);
            Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(invalidProject));
            Assert.Equal(0UL, Check(invalidProject));
            var invalidSubtree = valid.ToArray();
            invalidSubtree[project + 2] = 12;
            BinaryPrimitives.WriteInt32LittleEndian(invalidSubtree.AsSpan(project + 7), 0);
            Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(invalidSubtree));
            Assert.Equal(0UL, Check(invalidSubtree));
            Assert.Equal(0UL, Check(valid[..^1]));
            Assert.Equal(1UL, Check(valid));
            Assert.Equal(7654321L, Marshal.ReadInt64(types, 127 * 8));
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
            nint pool = Allocate((5 + 32 * 9 + 1) * 8), scratch = Allocate(128 * 8);
            Marshal.WriteInt64(pool, (5 + 32 * 9) * 8, 7654321);
            Assert.Equal(1UL, Invoke("TemporalTypedInternEmpty", Addr(pool), 5 + 32 * 9, 32, 0));
            int aggregateIndex = Enumerable.Range(0, typeCount).Single(i =>
                Marshal.ReadInt64(types, (5 + i * 4 + 2) * 8) == 256);
            ulong key = Invoke("TemporalTypedInternModuleType", Addr(pool), Addr(bytes), Addr(types),
                (ulong)aggregateIndex, Addr(scratch), 128);
            Assert.NotEqual(0UL, key);
            ulong primitive = (ulong)PrimitiveType.Int32;
            Assert.Equal(512UL + primitive, Invoke("TemporalTypedInternArrayShape", Addr(pool), key));
            Assert.Equal(key, Invoke("TemporalTypedInternArray", Addr(pool), 2, primitive));
            ulong wrong = Invoke("TemporalTypedInternArray", Addr(pool), 3, primitive);
            Assert.NotEqual(key, wrong);
            Assert.NotEqual(key, Invoke("TemporalTypedInternArray", Addr(pool), 2, (ulong)PrimitiveType.UInt32));
            ulong designation = Invoke("TemporalTypedInternDesignate", Addr(pool), key, 1, 0, 0);
            Assert.NotEqual(0UL, designation);
            Assert.Equal(key, Invoke("TemporalTypedInternEvaluate", Addr(pool), designation));
            Assert.Equal(0UL, Invoke("TemporalTypedInternArrayShape", Addr(pool), designation));
            Assert.Equal(0UL, Invoke("TemporalTypedInternArray", Addr(pool), 4097, primitive));
            Assert.Equal(7654321L, Marshal.ReadInt64(pool, (5 + 32 * 9) * 8));

            nint arena = Allocate(15 * 8), source = Allocate(2 * 8), output = Allocate(2 * 8);
            Marshal.WriteInt64(arena, 14 * 8, 7654321);
            Marshal.WriteInt64(output, 8, 7654321);
            Marshal.WriteInt64(source, 0, 17);
            Marshal.WriteInt64(source, 8, 42);
            Assert.Equal(14UL, Invoke("TemporalTypedAggregateArenaCells", 2, 4));
            Assert.Equal(1UL, Invoke("TemporalTypedAggregateArenaInit", Addr(arena), 14, Addr(pool), 2, 4));
            ulong Pack(ulong type, ulong count) =>
                Invoke("TemporalTypedAggregatePack", Addr(arena), type, Addr(source), count);
            ulong Project(ulong type, ulong id, ulong index) =>
                Invoke("TemporalTypedAggregateProject", Addr(arena), type, id, index, Addr(output), 1);
            Assert.Equal(0UL, Pack(key, 1));
            Assert.Equal(0UL, Pack(wrong, 2));
            Assert.Equal(1UL, Pack(key, 2));
            Marshal.WriteInt64(source, 8, 99);
            Assert.Equal(1UL, Project(key, 1, 1));
            Assert.Equal(42L, Marshal.ReadInt64(output));
            Assert.Equal(0UL, Project(wrong, 1, 1));
            Assert.Equal(0UL, Project(key, 1, 2));
            Assert.Equal(0UL, Project(key, 2, 0));
            Assert.Equal(2UL, Invoke("TemporalTypedAggregateReplace", Addr(arena), key, 1, 1, 73));
            Assert.Equal(1UL, Project(key, 2, 1));
            Assert.Equal(73L, Marshal.ReadInt64(output));
            Assert.Equal(1UL, Project(key, 1, 1));
            Assert.Equal(42L, Marshal.ReadInt64(output));
            Assert.Equal(0UL, Pack(key, 2)); // cumulative lifetime quota
            Assert.Equal(0UL, Invoke("TemporalTypedAggregateReplace", Addr(arena), key, 2, 0, 1));
            Assert.Equal(2L, Marshal.ReadInt64(arena, 3 * 8));
            Assert.Equal(4L, Marshal.ReadInt64(arena, 5 * 8));
            Assert.Equal(7654321L, Marshal.ReadInt64(arena, 14 * 8));
            Assert.Equal(7654321L, Marshal.ReadInt64(output, 8));

        }
        finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeConventionalEnvelopeChecksJsonStructureAndOrdinalProperties()
    {
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int32, TypeModifiers.None, 0);
        byte[] typed = PortableTypedBinary.EncodePayload(new(0, [new([], 0, scalar,
            [new(Op.Push, LiteralType: scalar, LiteralBits: 42), new(Op.Return)])]));
        var runtime = NativeRuntime.Value;
        int entry = runtime.AuthorityEntries["TemporalTypedLocateConventionalModule"];
        byte[] Image(string ast)
        {
            byte[] json = Encoding.UTF8.GetBytes(ast);
            byte[] image = new byte[36 + json.Length + typed.Length];
            "UBCM"u8.CopyTo(image);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(8), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(14), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(16), (ulong)json.Length);
            json.CopyTo(image, 24);
            int next = 24 + json.Length;
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(next), 27);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(next + 2), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(next + 4), (ulong)typed.Length);
            typed.CopyTo(image, next + 12);
            return image;
        }
        void Check(string ast, bool expected)
        {
            byte[] image = Image(ast);
            nint input = Marshal.AllocHGlobal(image.Length), view = Marshal.AllocHGlobal(32);
            try
            {
                Marshal.Copy(image, 0, input, image.Length);
                Marshal.WriteInt64(view, 24, 1234567);
                ulong[] args = [unchecked((ulong)(nuint)input), (ulong)image.Length,
                    unchecked((ulong)(nuint)view), 3];
                Assert.Equal(expected ? 1UL : 0UL, runtime.Image.Invoke(entry, args.AsSpan()));
                Assert.Equal(expected ? 1L : 0L, Marshal.ReadInt64(view));
                Assert.Equal(1234567L, Marshal.ReadInt64(view, 24));
                if (expected) _ = PortableTypedBinary.DecodeModule(image);
                else Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodeModule(image));
            }
            finally { Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(view); }
        }
        Check("{}", true);
        Check("""{"a":[true,false,null,-12,1.25,1e+2],"b":{"c":"hello"}}""", true);
        Check("""{"\uD83D\uDE00":0,"\uE000":1}""", true);
        Check(System.Text.Json.JsonSerializer.Serialize(new { a = new string(Enumerable.Range(0, 128).Select(x => (char)x).ToArray()) }), true);
        Check("""{"Metadata":{"other":1},"guid":0,"modifiers":"Public, ReadOnly"}""", true);
        Check("""{"Modifiers":"Secret, Unknown"}""", true);
        Check("""{"Modifiers":2147483648}""", true);
        Check("""{"Modifiers":256.0}""", true);
        foreach (string secret in new[] { """{"Modifiers":256}""", """{"modifiers":-1}""",
            """{"Modifiers":"sEcReT"}""", """{"Modifiers":"Public, Secret, Const"}""",
            """{"Modifiers":"256"}""", """{"Modifiers":"\u002B256"}""",
            """{"a":[{"modifiers":"\u00A0Secret\u00A0"}]}""" })
            Check(secret, false);
        foreach (string noncanonical in new[] { """{"Metadata":{"guid":"x"}}""",
            """{"a":"\u0041"}""", """{"a":"\u00e9"}""", """{"a":"\u000A"}""",
            """{"a":"\""}""", """{"a":"\/"}""", """{"a":"+"}""", """{"a":"<"}""" })
            Check(noncanonical, false);
        foreach (string invalid in new[] { "[]", "{", "{} ", "{ }", """{"b":0,"a":1}""",
            """{"a":0,"a":1}""", """{"a":01}""", """{"a":1.}""", """{"a":1e}""",
            """{"a":[1,]}""", """{"a":1,}""", """{"a":tru}""",
            """{"a":"\uD800"}""", """{"a":"\x41"}""", """{"\uE000":0,"\uD83D\uDE00":1}""" })
            Check(invalid, false);
    }

    [Fact]
    public void NativeConventionalWireUsesManagedFunctionBound()
    {
        var scalar = new PortableEntityTypeEntry(PrimitiveType.Int32, TypeModifiers.None, 0);
        var library = new PortableTypedFunction([], 0, scalar, [new(Op.Trap)]);
        var plan = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry,
            Enumerable.Repeat(library, 4097).ToArray(), Exports: [new("last", 4096)]);
        byte[] payload = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(4097, PortableTypedBinary.DecodePayload(payload).Functions.Count);
        byte[] registry = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        int entry = runtime.AuthorityEntries["TemporalTypedReadModuleContracts"];
        var allocations = new List<nint>();
        nint Allocate(int bytes)
        {
            nint p = Marshal.AllocHGlobal(bytes);
            allocations.Add(p);
            return p;
        }
        try
        {
            const int functionCells = 3 + 4097 * 8;
            nint wire = Allocate(payload.Length), types = Allocate(64 * 8),
                functions = Allocate((functionCells + 1) * 8), contracts = Allocate(64 * 8),
                binding = Allocate(registry.Length);
            Marshal.Copy(payload, 0, wire, payload.Length);
            Marshal.Copy(registry, 0, binding, registry.Length);
            Marshal.WriteInt64(functions, functionCells * 8, 7654321);
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Check(ulong extent)
            {
                ulong[] args = [Addr(wire), (ulong)payload.Length, Addr(types), 64,
                    Addr(functions), extent, Addr(contracts), 64, Addr(binding), (ulong)registry.Length];
                return runtime.Image.Invoke(entry, args.AsSpan());
            }
            Assert.Equal(1UL, Check(functionCells));
            Assert.Equal(4097L, Marshal.ReadInt64(functions));
            Assert.Equal(4097L, Marshal.ReadInt64(functions, 8));
            Assert.Equal(0UL, Check(functionCells - 1));
            Assert.Equal(0L, Marshal.ReadInt64(contracts));
            Assert.Equal(7654321L, Marshal.ReadInt64(functions, functionCells * 8));
        }
        finally { foreach (nint p in allocations) Marshal.FreeHGlobal(p); }
    }
}
