using System.Runtime.InteropServices;
using System.Buffers.Binary;
using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Tools;
using Xunit;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    private static byte[] Image(string body)
    {
        var source = SourceCompiler.Compile($$"""
            module (name:"temporal-guest",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    {{body}}
                }
            }
            """, emitProcessEntryPoint: false);
        var binary = PortableBinaryCodec.Decode(PortableModuleFormat.Encode(source.Module,
            contractManifest: null, includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly));
        var executable = binary.Executable!;
        var function = executable.Functions[0];
        // Explicitly exercise the inferred return wire form.
        var code = function.Instructions.Select(i => i is PortableReturnInstruction ? new PortableReturnInstruction(null) : i).ToArray();
        return PortableBinaryCodec.Encode(binary with { Executable = executable with
        {
            Functions = new[] { function with { Instructions = code } }
        } });
    }

    private static string DifferentialSource(string body) => $$"""
        module (name:"differential", version:"0.1", author:"Ubytec")
        {
            func Main() -> t_int64
            {
                {{body}}
            }
        }
        """;

    private static byte[] DifferentialImage(string sourceText)
    {
        var source = SourceCompiler.Compile(sourceText, emitProcessEntryPoint: false);
        return PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
    }

    [Theory]
    [InlineData("push 20;\npush 22;\nadd;\nreturn;", 42L)]
    [InlineData("push 20;\npush 3;\ndiv;\npush 7;\nmul;\nreturn;", 42L)]
    [InlineData("push 1;\npush 63;\nshl;\npush 63;\nshr;\nreturn;", -1L)]
    [InlineData("push 1;\npush 2;\npush 3;\nrot;\nadd;\nadd;\nreturn;", 6L)]
    [InlineData("t_int64 x 6;\nt_int64 y 7;\nreturn @x * @y;", 42L)]
    [InlineData("t_int64 x 40;\n++x;\nx++;\nreturn @x;", 42L)]
    [InlineData("if !(0 == 1 && (1 / 0) == 1);\npush 42;\nelse;\npush 7;\nend;\nreturn;", 42L)]
    [InlineData("push 3;\ndup;\nwhile;\ndec;\ndup;\nend;\nreturn;", 0L)]
    [InlineData("push 2;\nswitch;\nbranch 1;\npush 7;\nend;\nbranch 2;\npush 42;\nend;\ndefault;\npush 9;\nend;\nreturn;", 42L)]
    [InlineData("push 42;\npush 1;\nswitch;\nbranch 1;\nbreak;\nend;\nend;\nreturn;", 42L)]
    [InlineData("push 100;\npush 2;\npush 40;\nblock checked 9 (t_int64,t_int64) -> t_int16;\nadd;\nloop;\nbreak 9;\nend;\nend;\nblock (t_int16) -> t_int64;\nend;\nadd;\nreturn;", 142L)]
    [InlineData("t_int16 x 65535;\nload x;\nblock (t_int16) -> t_int64;\nend;\npush 43;\nadd;\nreturn;", 42L)]
    [InlineData("t_sbyte x 127;\n++x;\nload x;\nblock (t_sbyte) -> t_int64;\nend;\nreturn;", -128L)]
    public void CommonScalarProgramsAgreeAcrossFourExecutionPaths(string body, long value)
    {
        string source = DifferentialSource(body);
        byte[] image = DifferentialImage(source);
        var managed = ManagedReferenceProgram.Compile(source);
        var native = PortableX64Backend.Compile(image);
        Assert.Equal(value, Assert.Single(NativeStack.Run(
            $"call {native.GetFunctionLabel(0)}\npush rax", 1, native.Assembly)));
        foreach (int quantum in new[] { 1, 4 })
        {
            var serial = managed.RunContexts(["Main", "Main"], quantum: quantum);
            var parallel = managed.RunContexts(["Main", "Main"], quantum: quantum, parallelPreparation: true);
            Assert.All(serial.Results.Concat(parallel.Results), result =>
            {
                Assert.Null(result.Fault);
                Assert.Equal(value, result.Result!.Value.Bits);
            });
            Assert.Equal(serial.Snapshot.Trace, parallel.Snapshot.Trace);
            var wire = PortableTemporalScalarReference.Run(image, [0, 0], quantum: quantum);
            var wireParallel = PortableTemporalScalarReference.Run(image, [0, 0], quantum: quantum, parallel: true);
            Assert.All(wire.Results.Concat(wireParallel.Results), result => Assert.Equal(unchecked((ulong)value), result));
            ulong[] ledger = RunNative(image, 2, quantum, 512, module: true, capacity: 64);
            AssertTemporalLedger(wire, ledger, 2, 9);
            AssertTemporalLedger(wireParallel, ledger, 2, 9);
        }
    }

    [Fact]
    public void ExplicitLoopScopesHaveFreshBalancedIdentitiesInBothManagedProfiles()
    {
        string source = DifferentialSource("""
            t_int64 count 3;
            load count;
            while;
                t_int64 individual 42;
                load count;
                dec;
                dup;
                store count;
            end;
            return @count;
            """);
        var managed = ManagedReferenceProgram.Compile(source).RunContexts(["Main"]);
        byte[] image = DifferentialImage(source);
        var wire = PortableTemporalScalarReference.Run(image, [0], quantum: 2);
        Assert.Equal(0L, Assert.Single(managed.Results).Result!.Value.Bits);
        Assert.Equal(0UL, Assert.Single(wire.Results));
        void Check(IEnumerable<PortablePublishedEvent> events)
        {
            var live = new Stack<ulong>();
            var admitted = new HashSet<ulong>();
            foreach (var e in events)
            {
                if (e.Effect?.Kind == PortableTemporalEffectKind.ScopeEnter)
                {
                    Assert.True(admitted.Add(e.Effect.Value));
                    live.Push(e.Effect.Value);
                }
                else if (e.Effect?.Kind == PortableTemporalEffectKind.ScopeLeave)
                    Assert.Equal(live.Pop(), e.Effect.Value);
            }
            Assert.Empty(live);
            Assert.Equal(4, admitted.Count);
        }
        Check(managed.Events);
        Check(wire.Trace.Select(e => e.Event));
        AssertTemporalLedger(wire, RunNative(image, 1, 2, 128, module: true), 1, 9);
    }

    // Used by the native fault observer too. Source statements and wire
    // instructions have different fuel/trace granularity, but both must
    // abort, return no value, retire scopes and terminate their context.
    internal static void AssertCommonFault(string sourceText, byte[] image, string sourceMessage)
    {
        var source = ManagedReferenceProgram.Compile(sourceText).RunContexts(["Main"]);
        var result = Assert.Single(source.Results);
        Assert.Null(result.Result);
        Assert.Contains(sourceMessage, result.Fault!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(source.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.ScopeLeave);
        Assert.Contains(source.Events, e => e.Effect?.Kind.ToString() == "SourceActivationAbort");
        foreach (int quantum in new[] { 1, 4 })
        {
            var wire = PortableTemporalScalarReference.Run(image, [0], quantum: quantum);
            Assert.Null(Assert.Single(wire.Results));
            Assert.Single(wire.Trace, e => e.Kind == PortableScalarBoundaryKind.Trap);
            Assert.Single(wire.Trace, e => e.Kind == PortableScalarBoundaryKind.Abort);
            Assert.Equal(PortableScalarBoundaryKind.Terminate, wire.Trace[^1].Kind);
            AssertTemporalLedger(wire, RunNative(image, 1, quantum, 128, module: true), 1, 9);
        }
    }

    [Theory]
    [InlineData("push 1;\npush 0;\ndiv;\nreturn;")]
    [InlineData("push 1;\npush 0;\nmod;\nreturn;")]
    [InlineData("push 1;\npush 63;\nshl;\npush 1;\nneg;\ndiv;\nreturn;")]
    public void ArithmeticFaultsAgreeAcrossTemporalExecutors(string body)
    {
        string source = DifferentialSource(body);
        AssertCommonFault(source, DifferentialImage(source), "arithmetic trap");
    }

    [Theory]
    [InlineData("push 20;\npush 22;\nadd;\nreturn;", 2, 2)]
    [InlineData("nop;\npush 42;\nreturn;", 3, 1)]
    [InlineData("push 1;\ntrap;", 1, 3)]
    [InlineData("push 20;\npush 3;\nsub;\npush 2;\nmul;\ninc;\ndec;\nneg;\nabs;\nreturn;", 2, 2)]
    [InlineData("push 20;\npush 3;\ndiv;\npush 7;\npush 4;\nmod;\nadd;\npush 2;\nudiv;\npush 2;\numod;\nreturn;", 3, 1)]
    [InlineData("push 1;\npush 63;\nshl;\npush 65;\nshr;\npush 2;\nlshr;\nnot;\npush 15;\nand;\npush 2;\nor;\npush 3;\nxor;\nreturn;", 4, 1)]
    [InlineData("push 1;\nneg;\npush 1;\nlt;\npush 1;\nle;\npush 0;\ngt;\npush 1;\nge;\npush 1;\neq;\npush 0;\nneq;\nreturn;", 3, 1)]
    [InlineData("push 1;\nneg;\npush 1;\nugt;\npush 2;\nult;\npush 1;\nule;\npush 1;\nuge;\nreturn;", 2, 2)]
    [InlineData("push 1;\npush 2;\npush 3;\nrot;\nswap;\nover;\nnip;\ndup;\npop;\npick 1;\nroll 2;\ndrop 1;\nadd;\nadd;\nreturn;", 3, 1)]
    [InlineData("push 1;\npush 2;\npush 3;\npush 4;\npush 5;\npush 6;\n2rot;\n2swap;\n2dup;\n2over;\nclear;\nnull;\nreturn;", 4, 2)]
    [InlineData("push 18;\npush 1;\npush 56;\nshl;\npush16 7;\npick16 2;\nroll16 1;\ndrop16 2;\nadd;\nreturn;", 2, 1)]
    [InlineData("push 1;\npush 0;\ndiv;\nreturn;", 3, 2)]
    [InlineData("push 1;\npush 0;\nmod;\nreturn;", 2, 1)]
    [InlineData("push 1;\npush 0;\nudiv;\nreturn;", 3, 1)]
    [InlineData("push 1;\npush 0;\numod;\nreturn;", 3, 1)]
    [InlineData("push 1;\npush 63;\nshl;\npush 1;\nneg;\ndiv;\nreturn;", 3, 1)]
    [InlineData("push 1;\npush 63;\nshl;\npush 1;\nneg;\nmod;\nreturn;", 3, 1)]
    [InlineData("loop;\nnop;\nbreak;\nend;\npush 42;\nreturn;", 2, 2)]
    [InlineData("push 3;\nloop;\ndec;\ndup;\nif;\ncontinue;\nend;\nbreak;\nend;\nreturn;", 1, 2)]
    [InlineData("push 3;\ndup;\nwhile;\ndec;\ndup;\nend;\nreturn;", 2, 2)]
    [InlineData("push 0;\nif;\npush 7;\nelse;\npush 42;\nend;\nreturn;", 1, 1)]
    [InlineData("push 1;\nif;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 2, 2)]
    [InlineData("block;\npush 42;\nend;\nreturn;", 1, 1)]
    [InlineData("loop;\nloop;\nbreak;\nend;\nbreak;\nend;\npush 42;\nreturn;", 2, 2)]
    [InlineData("push 0;\nwhile;\nnop;\npush 0;\nend;\npush 42;\nreturn;", 3, 1)]
    [InlineData("push 2;\nswitch;\nbranch 1;\npush 7;\nend;\nbranch 2;\npush 42;\nend;\ndefault;\npush 9;\nend;\nreturn;", 1, 2)]
    [InlineData("push 3;\nswitch;\nbranch 1;\npush 7;\nend;\ndefault;\npush 42;\nend;\nreturn;", 1, 2)]
    [InlineData("push 42;\npush 3;\nswitch;\nbranch 1;\nnop;\nend;\nend;\nreturn;", 1, 2)]
    [InlineData("push 42;\npush 1;\nswitch;\nbranch 1;\nbreak;\nend;\nend;\nreturn;", 1, 2)]
    [InlineData("default;\nreturn;", 1, 2)]
    public void NativeUbytecSchedulerMatchesManagedLedger(string body, int quantum, int contexts)
    {
        byte[] image = Image(body);
        var expected = PortableTemporalScalarReference.Run(image,
            Enumerable.Repeat(0U, contexts).ToArray(), quantum: quantum);
        byte[] code = PortableModuleFormat.Decode(image).Sections.Single(s => s.Kind == 0x0016).Payload.ToArray();
        var result = RunNative(image, contexts, quantum, 128, module: true);
        Assert.Equal(RunNative(code, contexts, quantum, 128), result);
        AssertTemporalLedger(expected, result, contexts, 9);
    }

    [Theory]
    [InlineData("push 100;\npush 2;\npush 40;\nblock checked (t_int64,t_int64) -> t_int16;\nadd;\nend;\nadd;\nreturn;", 142)]
    [InlineData("push 100;\npush 2;\npush 40;\nblock checked (t_int64,t_int64) -> t_int16;\nadd;\nbreak;\nend;\nadd;\nreturn;", 142)]
    [InlineData("push 100;\npush 2;\npush 40;\nblock checked 9 (t_int64,t_int64) -> t_int16;\nadd;\nloop;\nbreak 9;\nend;\nend;\nadd;\nreturn;", 142)]
    [InlineData("push 100;\npush 65535;\nblock (t_int16) -> t_int16;\nend;\nadd;\nreturn;", 99)]
    [InlineData("push 100;\nblock () -> t_int16;\npush 65535;\nend;\nadd;\nreturn;", 99)]
    [InlineData("push 100;\nblock t_int16;\npush 65535;\nend;\nadd;\nreturn;", 99)]
    [InlineData("push 100;\npush 42;\nblock (t_int64) -> t_void;\npop;\nend;\nreturn;", 100)]
    [InlineData("push 100;\npush 2;\nblock (t_int64) -> t_int64;\nblock (t_int64) -> t_int64;\npush 40;\nadd;\nend;\nend;\nadd;\nreturn;", 142)]
    [InlineData("push 65535;\nblock checked (t_int16) -> t_int16;\nend;\nreturn;", null)]
    [InlineData("block checked () -> t_int16;\npush 65535;\nend;\nreturn;", null)]
    [InlineData("block checked () -> t_int16;\npush 65535;\nbreak;\nend;\nreturn;", null)]
    public void TypedBlocksPreservePrefixAndMatchManagedLedger(string body, int? expectedResult)
    {
        byte[] image = Image(body);
        byte[] code = PortableModuleFormat.Decode(image).Sections.Single(s => s.Kind == 0x0016).Payload.ToArray();
        var instructions = PortableBinaryCodec.Decode(image).Executable!.Functions[0].Instructions;
        if (instructions.Any(i => i is PortableVariableInstruction or PortableContractBlockInstruction ||
            i is PortableMemoryInstruction { Mode: PortableMemoryAccessMode.Binding } ||
            i is PortableBlockInstruction { ResultTypeIndex: not null }))
            Assert.Empty(RunNative(code, 1, 1, 128, untouched: true)); // bindings/types need PMF.
        foreach (int quantum in new[] { 1, 3 })
        {
            var expected = PortableTemporalScalarReference.Run(image, [0, 0], quantum: quantum);
            Assert.All(expected.Results, actual => Assert.Equal(expectedResult is int result ? (ulong?)result : null, actual));
            ulong[] rows = RunNative(image, 2, quantum, 512, module: true);
            AssertTemporalLedger(expected, rows, 2, 9);
        }
        if (expectedResult is int nativeResult)
        {
            var native = PortableX64Backend.Compile(image);
            Assert.Equal((long)nativeResult, Assert.Single(NativeStack.Run($"call {native.GetFunctionLabel(0)}\npush rax", 1, native.Assembly)));
        }
    }

    [Theory]
    [InlineData("local { t_int64 count 2 }\nload count;\ninc;\nstore count;\nclear;\nload count;\nreturn;", 3)]
    [InlineData("local { t_int16 x 1 }\npush 65535;\nstore x;\nload x;\npush 43;\nadd;\nreturn;", 42)]
    [InlineData("local { t_int64 x 20 t_int64 y 22 }\nload x;\nload y;\nadd;\nreturn;", 42)]
    [InlineData("local { t_int64 x 40 }\npush 100;\nblock () -> t_int64;\nload x;\npush 2;\nadd;\nend;\nadd;\nreturn;", 142)]
    public void RootBindingsPersistAcrossTurnsAndRemainPrivate(string body, int expected)
    {
        TypedBlocksPreservePrefixAndMatchManagedLedger(body, expected);
    }

    [Theory]
    [InlineData("t_uint64 a 0;\nt_uint64 b 1;\nif @a == 0 && @b != 0;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 42)]
    [InlineData("t_uint64 a 1;\nt_uint64 b 1;\nif @a == 0 && @b != 0;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 7)]
    [InlineData("t_uint64 i 0;\nwhile @i < 5 && @i != 3;\nload i;\ninc;\nstore i;\nend;\nload i;\nreturn;", 3)]
    public void NamedConjunctionMatchesNativeAndPortableLedger(string body, int expected)
    {
        TypedBlocksPreservePrefixAndMatchManagedLedger(body, expected);
    }

    [Theory]
    [InlineData("t_int64 a 0;\nt_int64 b 0;\nt_int64 c 0;\nif @a == 0 || @b != 0 && @c == 1;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 42)]
    [InlineData("t_int64 a 0;\nt_int64 b 0;\nt_int64 c 0;\nif (@a == 0 || @b != 0) && @c == 1;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 7)]
    [InlineData("t_uint64 i 0;\nwhile @i < 2 || (@i >= 2 && @i < 4);\nload i;\ninc;\nstore i;\nend;\nload i;\nreturn;", 4)]
    public void NamedLogicalConditionsMatchNativeAndPortableLedger(string body, int expected)
    {
        TypedBlocksPreservePrefixAndMatchManagedLedger(body, expected);
    }

    [Theory]
    [InlineData("&&", 1, false, 7)]
    [InlineData("&&", 0, true, 42)]
    [InlineData("||", 0, false, 42)]
    [InlineData("||", 1, true, 42)]
    public void PortableLogicalConditionSkipsUnneededBindingReads(string op, int a, bool readsB, int result)
    {
        byte[] image = Image($"t_int64 a {a};\nt_int64 b 1;\nif @a == 0 {op} @b != 0;\npush 42;\nelse;\npush 7;\nend;\nreturn;");
        var code = PortableBinaryCodec.Decode(image).Executable!.Functions[0].Instructions;
        var sites = PortableBinaryVerifier.IdentifyInstructions(image, 4096, PortableExecutionProfile.DirectOnly)
            .Where(site => site.FunctionIndex == 0).ToArray();
        Assert.Equal(code.Count, sites.Length);
        uint offset = Assert.Single(code.Select((instruction, index) => (instruction, index))
            .Where(pair => pair.instruction is PortableMemoryInstruction { OpCode: 0x50, BindingIndex: 1 })
            .Select(pair => sites[pair.index].InstructionOffset));
        var outcome = PortableTemporalScalarReference.Run(image, [0], quantum: 1);
        Assert.Equal((ulong)result, Assert.Single(outcome.Results));
        Assert.Equal(readsB, outcome.Trace.Any(boundary => boundary.Occurrence?.InstructionOffset == offset));
    }

    [Theory]
    [InlineData("if 0;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 7)]
    [InlineData("t_int64 a 4;\nt_int64 b 3;\nt_bool finished false;\nif (@a + @b * 2) >= 10 && !@finished;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 42)]
    [InlineData("if !(0 == 1 && (1 / 0) == 1);\npush 42;\nelse;\npush 7;\nend;\nreturn;", 42)]
    [InlineData("t_uint64 a 18446744073709551615;\nif @a / 3 == 6148914691236517205 && (@a >>> 63) == 1;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 42)]
    [InlineData("t_int64 i 0;\nwhile @i + 1 < 4;\nload i;\ninc;\nstore i;\nend;\nload i;\nreturn;", 3)]
    [InlineData("t_uint64 stride 1028;\nt_uint64 contexts 2;\nif @stride > 0xFFFF_FFFF_FFFF_FFFFUL / 8 / @contexts;\npush 7;\nelse;\npush 42;\nend;\nreturn;", 42)]
    [InlineData("t_uint64 stride 1152921504606846976;\nt_uint64 contexts 2;\nif @stride > 0x1FFF_FFFF_FFFF_FFFFUL / @contexts;\npush 42;\nelse;\npush 7;\nend;\nreturn;", 42)]
    [InlineData("t_uint64 stride 1152921504606846975;\nt_uint64 contexts 2;\nif @stride > 0x1FFF_FFFF_FFFF_FFFFUL / @contexts;\npush 7;\nelse;\npush 42;\nend;\nreturn;", 42)]
    public void ScalarConditionsMatchNativeAndPortableLedger(string body, int expected) =>
        TypedBlocksPreservePrefixAndMatchManagedLedger(body, expected);

    [Theory]
    [InlineData("t_int64 a 6;\nt_int64 b 7;\nt_int64 c = @a * @b;\nreturn @c;", 42)]
    [InlineData("t_int64 a 6;\nt_int64 b 7;\npush (@a * @b);\nreturn;", 42)]
    [InlineData("t_int64 a 1;\na = 40;\n++a;\na++;\nreturn @a;", 42)]
    [InlineData("t_int64 a 3;\npush a++;\npush ++a;\nadd;\nreturn;", 8)]
    [InlineData("t_int64 a 2;\nt_int64 b 3;\nreturn (@a ^ @b ^ 2);", 512)]
    [InlineData("t_int64 a 0;\nif true || ++a;\nnop;\nend;\nreturn @a;", 0)]
    [InlineData("t_int64 a 42;\nt_int64 b 42;\nreturn a == b;", 0)]
    [InlineData("t_int64 a 42;\nt_int64 b 42;\nreturn @a == @b;", 1)]
    [InlineData("t_int64 a 42;\nreturn a == a;", 1)]
    [InlineData("t_int64 a 42;\nt_int64 b 42;\nreturn a != b;", 1)]
    public void ScalarValueExpressionsMatchTemporalLedger(string body, int expected) =>
        TypedBlocksPreservePrefixAndMatchManagedLedger(body, expected);

    [Fact]
    public void JournalStorageReferenceUsesExactValueIdentityAfterReconstruction()
    {
        string digest = new('A', 64);
        var original = new JournalStorageReference(JournalStorageKind.Confidential, 128, digest);
        var reopened = new JournalStorageReference(JournalStorageKind.Confidential, 128, new string('A', 64));
        Assert.NotSame(original, reopened);
        Assert.Equal(original, reopened);
        Assert.Equal(original.GetHashCode(), reopened.GetHashCode());
        Assert.Equal(new JournalHeadCheckpoint(1, 2, original, digest),
            new JournalHeadCheckpoint(1, 2, reopened, digest));
        Assert.NotEqual(original, new JournalStorageReference(JournalStorageKind.Public, 128, digest));
        Assert.NotEqual(original, new JournalStorageReference(JournalStorageKind.Confidential, 129, digest));
        Assert.NotEqual(original, new JournalStorageReference(JournalStorageKind.Confidential, 128, new string('B', 64)));
        Assert.Throws<InvalidDataException>(() => new JournalStorageReference(JournalStorageKind.Confidential, 128, new string('a', 64)));
    }

    [Fact]
    public void ContractDescriptorSupportsMoreThanOneMachineWordOfTypes()
    {
        string inputs = string.Join(",", Enumerable.Repeat("t_int64", 16));
        string body = "push 42;\n" + string.Concat(Enumerable.Repeat("push 1;\n", 16))
            + $"block ({inputs}) -> t_void;\n" + string.Concat(Enumerable.Repeat("pop;\n", 16))
            + "end;\nreturn;";
        TypedBlocksPreservePrefixAndMatchManagedLedger(body, 42);
    }

    [Fact]
    public void NativeUbytecSchedulerRejectsTruncatedUnsupportedAndExhaustedGuest()
    {
        Assert.Empty(RunNative([0x11, 8, 1], 1, 2, 16));
        Assert.Empty(RunNative([0x62], 1, 2, 16));
        Assert.Empty(RunNative([0x01, 0x01, 0x00], 1, 1, 2));
    }

    [Fact]
    public void LexicalBindingEscapeIsRejectedByBothIndependentAdmissions()
    {
        byte[] valid = Image("t_int64 root 42;\npush 1;\nif;\nt_int64 nested 7;\nload nested;\npop;\nend;\nload root;\nreturn;");
        var code = SectionOffset(valid, 0x0016);
        var loads = PortableBinaryVerifier.IdentifyInstructions(valid, 4096)
            .Where(site => valid[code + (int)site.InstructionOffset] == 0x50).ToArray();
        Assert.Equal(2, loads.Length);
        byte[] escaped = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(
            escaped.AsSpan(code + (int)loads[1].InstructionOffset + 2), 1);
        Assert.Contains("lexical lifetime", Assert.Throws<InvalidDataException>(() =>
            PortableBinaryVerifier.Verify(escaped)).Message);
        Assert.Throws<InvalidDataException>(() => PortableX64Backend.Compile(escaped));
        Assert.Empty(RunNative(escaped, 1, 2, 32, module: true, untouched: true));
        Assert.Equal(42UL, Assert.Single(PortableTemporalScalarReference.Run(valid, [0]).Results));
    }

    [Fact]
    public void ModuleAdmissionRejectsMalformedFramingAndUnsupportedCodeBeforePublishing()
    {
        byte[] valid = Image("push 20;\npush 22;\nadd;\nreturn;");
        void Reject(byte[] image) => Assert.Empty(RunNative(image, 1, 2, 32, module: true, untouched: true));
        Reject(valid[..^1]);
        Reject([0x55, 0x42, 0x43, 0x4d]);
        Reject([.. valid, 0]);
        byte[] changed = valid.ToArray();
        changed[0] = 0; Reject(changed);
        changed = valid.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(8), 33); Reject(changed);
        changed = valid.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(changed.AsSpan(16), ulong.MaxValue); Reject(changed);
        changed = valid.ToArray();
        changed[Find(changed, 0x0018) + 4] = 0; Reject(changed); // wrong profile
        changed = valid.ToArray();
        changed[Find(changed, 0x0012) + 16] = 1; Reject(changed); // nonzero CodeOffset
        changed = valid.ToArray();
        changed[Find(changed, 0x0016)] = 0x62; Reject(changed); // unsupported opcode
        changed = valid.ToArray();
        changed[Find(changed, 0x0016) + 1] = 0xff; Reject(changed); // invalid immediate length
        // Mutate a verified typed BLOCK's result index and policy independently.
        byte[] typed = Image("block checked () -> t_int16;\npush 1;\nend;\nreturn;");
        changed = typed.ToArray();
        changed[Find(changed, 0x0016) + 2] = 2; Reject(changed);
        changed = typed.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(Find(changed, 0x0016) + 7), uint.MaxValue); Reject(changed);
        uint resultIndex = BinaryPrimitives.ReadUInt32LittleEndian(typed.AsSpan(Find(typed, 0x0016) + 7));
        int resultRecord = checked(Find(typed, 0x0011) + 4 + 25 * (int)resultIndex);
        changed = typed.ToArray();
        changed[resultRecord] = 12; Reject(changed); // UInt128 is not a scalar cell.
        changed = typed.ToArray();
        changed[resultRecord + 1] = 1; Reject(changed); // nullable modifier
        changed = typed.ToArray();
        changed[resultRecord + 5] = 2; Reject(changed); // array extent

        // The prefix is nonempty, but the contracted evaluation window is empty.
        // All mutations preserve code length, so framing alone cannot reject them.
        byte[] floor = Image("push 100;\nblock () -> t_void;\nnop;\nend;\nreturn;");
        var sites = PortableBinaryVerifier.IdentifyInstructions(floor, 16);
        int inside = checked(Find(floor, 0x0016) + (int)sites[2].InstructionOffset);
        Assert.Equal((byte)0x01, floor[inside]);
        foreach (byte invalid in new byte[] { 0x12, 0x13, 0x0d, 0x0f })
        {
            changed = floor.ToArray();
            changed[inside] = invalid; // POP/DUP cross floor; CLEAR forbidden; NULL violates void result.
            Reject(changed);
        }

        byte[] bindings = Image("local { t_int16 x 1 t_int16 y 2 }\nload x;\nload y;\nadd;\nstore x;\nload x;\nreturn;");
        int start = Find(bindings, 0x0016);
        var bindingSites = PortableBinaryVerifier.IdentifyInstructions(bindings, 32);
        int[] varSites = bindingSites.Select(s => checked(start + (int)s.InstructionOffset))
            .Where(offset => bindings[offset] == 0x10).ToArray();
        Assert.Equal(2, varSites.Length);
        int loadSite = bindingSites.Select(s => checked(start + (int)s.InstructionOffset))
            .First(offset => bindings[offset] == 0x50);
        int storeSite = bindingSites.Select(s => checked(start + (int)s.InstructionOffset))
            .First(offset => bindings[offset] == 0x51);
        changed = bindings.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(varSites[0] + 1), uint.MaxValue); Reject(changed);
        changed = bindings.ToArray();
        changed.AsSpan(varSites[0] + 1, 4).CopyTo(changed.AsSpan(varSites[1] + 1, 4)); Reject(changed);
        changed = bindings.ToArray();
        changed.AsSpan(varSites[0], 13).Fill(0x01); Reject(changed); // no declaration for x
        changed = bindings.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(loadSite + 2), 2); Reject(changed);
        changed = bindings.ToArray();
        changed[storeSite + 1] = 1; Reject(changed); // raw typed memory is not a binding
        changed = bindings.ToArray();
        uint localType = BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(Find(changed, 0x0012) + 28));
        int typeFlags = checked(Find(changed, 0x0011) + 4 + 25 * (int)localType + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(typeFlags), 1536); Reject(changed);

        static int Find(byte[] image, ushort kind)
        {
            int cursor = 12;
            while (cursor < image.Length)
            {
                if (BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(cursor)) == kind) return cursor + 12;
                cursor += checked(12 + (int)BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(cursor + 4)));
            }
            throw new InvalidDataException();
        }
    }

    [Fact]
    public void StructuredAdmissionRejectsBadScopesTransfersAndStackJoins()
    {
        // Raw Code is now independently planned as well. No event can be
        // published for a malformed scope or inconsistent reachable join.
        byte[][] invalid =
        [
            [0x0a, 0,0,0,0,0,0,0,0, 0x00], // BRANCH outside SWITCH
            [0x11, 1, 1, 0x0b, 0x01, 0x06, 0x00], // body before case
            [0x11, 1, 1, 0x0b, 0x0e, 0x0e, 0x06, 0x00], // duplicate DEFAULT
            [0x11, 1, 1, 0x0b, 0x0a, 1, 2], // truncated case literal
            [0x06],                                  // unmatched END
            [0x03, 0x00],                            // unterminated LOOP
            [0x05, 0x00],                            // ELSE outside IF
            [0x07, 0, 0, 0, 0, 0x00],              // BREAK outside LOOP
            [0x03, 0x08, 1, 0, 0, 0, 0x06],        // missing outer target
            [0x11, 1, 1, 0x04, 0x11, 1, 2, 0x06, 0x00], // IF join differs
            [0x03, 0x11, 1, 1, 0x06],               // LOOP grows stack
            [0x03, 0x11, 1, 1, 0x07, 0, 0, 0, 0, 0x06, 0x00], // BREAK wrong depth
            [0x11, 1, 1, 0x04, 0x05, 0x05, 0x06, 0x00] // duplicate ELSE
        ];
        foreach (byte[] code in invalid)
            Assert.Empty(RunNative(code, 1, 2, 32, untouched: true));
        // A valid infinite loop is admitted, but is subject to event limits.
        Assert.Empty(RunNative([0x03, 0x01, 0x06], 2, 2, 8));
    }

    [Fact]
    public void ModuleSectionPolicyIsIndependentOfScheduler()
    {
        byte[] image = Image("push 42;\nreturn;");
        ulong[] expected = RunNative(image, 1, 2, 32, module: true);
        Assert.NotEmpty(expected);
        // Unknown optional section after the last indexed section: no semantic effect.
        Assert.Equal(expected, RunNative(AppendSection(image, 0x8000, 0, [1, 2, 3]), 1, 2, 32, module: true));
        // Critical unknown, reserved flags and duplicate/out-of-order known section.
        Reject(AppendSection(image, 0x8000, 1, []));
        Reject(AppendSection(image, 0x8000, 2, []));
        Reject(AppendSection(image, 0x0018, 1, []));
        // Every required indexed section is checked, independently of its content.
        foreach (ushort kind in new ushort[] { 1, 16, 17, 18, 19, 20, 21, 22, 24 })
            Reject(RemoveSection(image, kind));

        void Reject(byte[] bytes) =>
            Assert.Empty(RunNative(bytes, 1, 2, 32, module: true, untouched: true));

        static byte[] AppendSection(byte[] bytes, ushort kind, ushort flags, byte[] payload)
        {
            byte[] result = new byte[checked(bytes.Length + 12 + payload.Length)];
            bytes.CopyTo(result, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8),
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) + 1);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(bytes.Length), kind);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(bytes.Length + 2), flags);
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(bytes.Length + 4), (ulong)payload.Length);
            payload.CopyTo(result, bytes.Length + 12);
            return result;
        }

        static byte[] RemoveSection(byte[] bytes, ushort kind)
        {
            int offset = 12;
            while (offset < bytes.Length)
            {
                int extent = checked(12 + (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 4)));
                if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset)) == kind)
                {
                    byte[] result = [.. bytes[..offset], .. bytes[(offset + extent)..]];
                    BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8),
                        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)) - 1);
                    return result;
                }
                offset += extent;
            }
            throw new InvalidDataException("Expected required section.");
        }
    }

    [Fact]
    public void StackWindowContractsRejectUnderflowAndCapacityBeforePublishing()
    {
        // Each test is raw Code, not a C# pre-verified image.
        byte[][] invalid =
        [
            [0x12, 0x00],                            // POP with empty stack
            [0x11, 1, 1, 0x15, 0x00],               // ROT needs three cells
            [0x11, 1, 1, 0x1d, 1, 0x00],            // PICK index outside stack
            [0x11, 1, 1, 0xff, 0x10, 0x18, 0xff, 0xff, 0x00], // DROP16 max index
            [0x11, 1, 1, 0xff, 0x10, 0x11, 7, 0, 0x00],       // PUSH16 word crosses absent cell
            [0x11, 1, 1, 0x20, 0x00],               // binary op needs two cells
            [.. Enumerable.Repeat((byte)0x0f, 33), 0x00]       // capacity is 32 cells
        ];
        foreach (byte[] code in invalid)
            Assert.Empty(RunNative(code, 1, 2, 32, untouched: true));
    }

    [Fact]
    public void LoopBindingStorageRetiresBeforeReinitializingNextIteration()
    {
        byte[] image = Image("t_int64 count 3;\nloop;\nt_int64 x 42;\nload x;\npop;\nload count;\ndec;\ndup;\nstore count;\nif;\ncontinue;\nelse;\nbreak;\nend;\nend;\nload count;\nreturn;");
        var expected = PortableTemporalScalarReference.Run(image, [0], quantum: 2);
        Assert.Equal(0UL, Assert.Single(expected.Results));
        var rows = RunNative(image, 1, 2, 128, module: true, inspectPlan: plan =>
        {
            int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(plan));
            var declarations = Enumerable.Range(0, count)
                .Select(i => 8 + 32 * i)
                .Where(offset => BinaryPrimitives.ReadUInt16LittleEndian(plan.AsSpan(offset)) == 16).ToArray();
            Assert.Equal(2, declarations.Length);
            Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(plan.AsSpan(declarations[0] + 28)));
            Assert.NotEqual((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(plan.AsSpan(declarations[1] + 28)));
        });
        AssertTemporalLedger(expected, rows, 1, 9);
    }

    [Fact]
    public void CompactPlanPreservesWireOffsetsAndFullWidthImmediate()
    {
        byte[] code = [0x11, 8, 1, 2, 3, 4, 5, 6, 7, 8, 0x01, 0x09, 0];
        ulong[] rows = RunNative(code, 1, 1, 16, inspectPlan: plan =>
        {
            Assert.Equal(3UL, BinaryPrimitives.ReadUInt64LittleEndian(plan));
            Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(plan.AsSpan(8 + 14)));
            Assert.Equal((ushort)10, BinaryPrimitives.ReadUInt16LittleEndian(plan.AsSpan(8 + 32 + 14)));
            Assert.Equal((ushort)11, BinaryPrimitives.ReadUInt16LittleEndian(plan.AsSpan(8 + 64 + 14)));
            Assert.Equal(0x0807060504030201UL, BinaryPrimitives.ReadUInt64LittleEndian(plan.AsSpan(8 + 16)));
        });
        Assert.Equal(9 * 9, rows.Length);
        Assert.Equal(new ulong[] { 0, 10, 11 }, new[] { rows[3 * 9 + 7], rows[4 * 9 + 7], rows[5 * 9 + 7] });
        Assert.Equal(0x0807060504030201UL, rows[7 * 9 + 8]);
    }

    [Fact]
    public void CompactPlanHandlesMaximumCodeAndRejectsLargerInput()
    {
        byte[] code = [.. Enumerable.Repeat((byte)0x01, 4095), 0x00];
        ulong[] rows = RunNative(code, 1, 4096, 8, inspectPlan: plan =>
        {
            Assert.Equal(4096UL, BinaryPrimitives.ReadUInt64LittleEndian(plan));
            Assert.Equal((ushort)4095, BinaryPrimitives.ReadUInt16LittleEndian(plan.AsSpan(8 + 4095 * 32 + 14)));
        });
        Assert.NotEmpty(rows);
        Assert.Equal(4095UL, rows[3 * 9 + 7]); // attempted TRAP retains original offset
        Assert.Equal(4096UL, rows[3 * 9 + 6]); // one fuel per instruction
        Assert.Empty(RunNative([.. code, 0x01], 1, 4096, 8, untouched: true));
    }

    private static ulong[] RunNative(byte[] code, int contexts, int quantum, int limit, bool module = false, bool untouched = false, Action<byte[]>? inspectPlan = null, int capacity = 32)
    {
        var runtime = NativeRuntime.Value;
        nint input = Marshal.AllocHGlobal(code.Length);
        nint states = Marshal.AllocHGlobal(checked(contexts * (112 + capacity * 24)));
        nint stacks = Marshal.AllocHGlobal(contexts * capacity * 8);
        int ledgerCapacity = checked(limit * (module ? 88 : 72));
        nint ledger = Marshal.AllocHGlobal(ledgerCapacity);
        nint view = Marshal.AllocHGlobal(16);
        int planCapacity = checked(8 + (module ? 59 : 35) * Math.Min(code.Length, 4096));
        byte[] planSentinel = Enumerable.Repeat((byte)0xA5, planCapacity + 16).ToArray();
        nint plan = Marshal.AllocHGlobal(planSentinel.Length);
        try
        {
            Marshal.Copy(code, 0, input, code.Length);
            Marshal.Copy(planSentinel, 0, plan, planSentinel.Length);
            byte[] sentinel = Enumerable.Repeat((byte)0xA5, ledgerCapacity).ToArray();
            Marshal.Copy(sentinel, 0, ledger, sentinel.Length);
            string[] args = [Address(input), code.Length.ToString(), Address(states), Address(stacks),
                contexts.ToString(), capacity.ToString(), quantum.ToString(), Address(ledger), limit.ToString(), Address(plan)];
            if (module) args = [.. args, Address(view)];
            long count = unchecked((long)runtime.Image.Invoke(module ? runtime.ModuleEntry : runtime.RawEntry, args));
            Assert.InRange(count, 0, limit);
            byte[] planBytes = new byte[planSentinel.Length];
            Marshal.Copy(plan, planBytes, 0, planBytes.Length);
            Assert.Equal(planSentinel[planCapacity..], planBytes[planCapacity..]);
            bool bundle = count > 0 && BinaryPrimitives.ReadUInt32LittleEndian(planBytes) == 0;
            if (count > 0 && !bundle)
            {
                ulong instructions = BinaryPrimitives.ReadUInt32LittleEndian(planBytes);
                Assert.InRange(instructions, 1UL, (ulong)Math.Min(code.Length, 4096));
                int used = checked(8 + 34 * (int)instructions);
                for (int i = 0; i < (int)instructions; i++)
                {
                    int row = 8 + 32 * i;
                    ushort op = BinaryPrimitives.ReadUInt16LittleEndian(planBytes.AsSpan(row));
                    if (op is 258 or 514)
                        used = checked(used + 2 + BinaryPrimitives.ReadUInt16LittleEndian(planBytes.AsSpan(row + 26)));
                }
                Assert.Equal(planSentinel[used..], planBytes[used..]);
            }
            inspectPlan?.Invoke(planBytes[..planCapacity]);
            if (untouched)
            {
                byte[] actual = new byte[sentinel.Length];
                Marshal.Copy(ledger, actual, 0, actual.Length);
                Assert.Equal(sentinel, actual);
            }
            var values = new long[checked((int)count * (bundle ? 11 : 9))];
            Marshal.Copy(ledger, values, 0, values.Length);
            return values.Select(x => unchecked((ulong)x)).ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(states);
            Marshal.FreeHGlobal(stacks); Marshal.FreeHGlobal(ledger); Marshal.FreeHGlobal(view); Marshal.FreeHGlobal(plan);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ModuleAdmissionBuildsSeparatePlansAndResolvesForwardAndRecursiveCalls(bool fault)
    {
        string leaf = fault ? "trap;" : "push 42;\nreturn;";
        string sourceText = """
            module (name:"temporal-calls",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_int64 {
                    push 2;
                    call Recur;
                    push 1;
                    call Recur;
                    add;
                    return;
                }
                func Recur(t_int64 n) -> t_int64 {
                    if @n <= 0;
                        LEAF_BODY
                    end;
                    load n;
                    dec;
                    call Recur;
                    return;
                }
            }
            """.Replace("LEAF_BODY", leaf, StringComparison.Ordinal);
        var managedSource = ManagedReferenceProgram.Compile(sourceText);
        var compiled = SourceCompiler.Compile(sourceText, emitProcessEntryPoint: false);
        byte[] image = PortableModuleFormat.Encode(compiled.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: compiled.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
        if (!fault)
        {
            var nativeGuest = PortableX64Backend.Compile(image);
            Assert.Equal(84L, Assert.Single(NativeStack.Run(
                $"call {nativeGuest.GetFunctionLabel(0)}\npush rax", 1, nativeGuest.Assembly)));
        }
        var runtime = NativeRuntime.Value;
        int extent = checked(8 + 59 * Math.Min(image.Length, 4096));
        nint input = Marshal.AllocHGlobal(image.Length);
        nint plan = Marshal.AllocHGlobal(extent + 16);
        nint view = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.Copy(image, 0, input, image.Length);
            var bytes = Enumerable.Repeat((byte)0xA5, extent + 16).ToArray();
            Marshal.Copy(bytes, 0, plan, bytes.Length);
            string[] args = [Address(input), image.Length.ToString(), "32", Address(view), Address(plan)];
            Assert.Equal(1L, unchecked((long)runtime.Image.Invoke(runtime.AdmissionEntry, args)));
            Marshal.Copy(plan, bytes, 0, bytes.Length);
            Assert.Equal(0U, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            Assert.Equal(2U, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
            int root = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)));
            int callee = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24)));
            Assert.Equal(40, root);
            Assert.True(callee > root);
            Assert.Equal(1U, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(callee + 4)));
            Assert.Equal((ushort)96, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(root + 8 + 32)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(root + 8 + 32 + 26)));
            Assert.All(bytes[extent..], b => Assert.Equal((byte)0xA5, b));
        }
        finally
        {
            Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(plan); Marshal.FreeHGlobal(view);
        }
        foreach (int quantum in new[] { 1, 3, 20 })
        {
            var source = managedSource.RunContexts(["Main", "Main"], quantum: quantum, parallelPreparation: true);
            Assert.All(source.Results, result =>
            {
                if (fault)
                {
                    Assert.Null(result.Result);
                    Assert.Contains("Explicit trap", result.Fault!.Message);
                }
                else
                {
                    Assert.Null(result.Fault);
                    Assert.Equal(84L, result.Result!.Value.Bits);
                }
            });
            var expected = PortableTemporalScalarReference.Run(image, [0, 0], quantum: quantum);
            Assert.All(expected.Results, r => Assert.Equal(fault ? (ulong?)null : 84UL, r));
            ulong[] rows = RunNative(image, 2, quantum, 256, module: true, capacity: 128);
            for (int i = 0; i < 2; i++)
                Assert.Equal(new ulong[] { 0, 0, (ulong)i + 1, (ulong)i + 1, (ulong)i + 1, 7, 0, uint.MaxValue, (ulong)i + 1, 0, uint.MaxValue },
                    rows.Skip(i * 11).Take(11).ToArray());
            AssertTemporalLedger(expected, rows, 2, 11);
        }
        // A bounded arena cannot grow unboundedly on recursive CALLs.
        Assert.Empty(RunNative(image, 1, 1, 128, module: true, capacity: 24));
    }

    private static byte[] CallableImage(bool empty, bool recursive)
    {
        var source = SourceCompiler.CompileSemantic("""
            module (name:"temporal-capabilities",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_int64 => 0;
                func First() -> t_int64 => 7;
                func Second() -> t_int64 => 11;
                func Recur(t_int64 n) -> t_int64 => 0;
            }
            """, processImage: false);
        var binary = PortableBinaryCodec.Decode(PortableModuleFormat.Encode(source.Module,
            contractManifest: null, includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly));
        var executable = binary.Executable!;
        var functions = executable.Functions.ToArray();
        var signature = new PortableCallableSignature(functions[1].ReturnTypeIndex, functions[1].ArgumentTypeIndices);
        PortableInstruction[] root = empty
            ? [new PortableCallableInstruction(0, 0, 1), new PortableCallableInstruction(2, 0),
                new PortableCallableInstruction(3, 0), new PortableReturnInstruction(null)]
            : recursive
            ? [new PortablePushInstruction([2]), new PortableCallInstruction(PortableCallTargetKind.LocalFunction, 3),
                new PortableReturnInstruction(null)]
            : [new PortableCallableInstruction(0, 0, 1), new PortableCallableInstruction(1, 1, 0),
                new PortableCallableInstruction(2, 0), new PortableCallableInstruction(3, 1),
                new PortableCallableInstruction(0, 0, 2), new PortableCallableInstruction(3, 0),
                new PortableOperandFreeInstruction(0x20), new PortableReturnInstruction(null)];
        functions[0] = functions[0] with { Instructions = root };
        if (recursive)
            functions[3] = functions[3] with
            {
                Instructions =
                [
                    new PortableMemoryInstruction(0x50, PortableMemoryAccessMode.Binding, null, 0),
                    new PortableOperandFreeInstruction(0x04),
                    new PortableCallableInstruction(0, 0, 1),
                    new PortableMemoryInstruction(0x50, PortableMemoryAccessMode.Binding, null, 0),
                    new PortableOperandFreeInstruction(0x26),
                    new PortableCallInstruction(PortableCallTargetKind.LocalFunction, 3),
                    new PortableOperandFreeInstruction(0x12),
                    new PortableCallableInstruction(3, 0),
                    new PortableReturnInstruction(null),
                    new PortableOperandFreeInstruction(0x05),
                    new PortableCallableInstruction(0, 0, 2),
                    new PortableCallableInstruction(3, 0),
                    new PortableReturnInstruction(null),
                    new PortableOperandFreeInstruction(0x06)
                ]
            };
        return PortableBinaryCodec.Encode(binary with { Executable = executable with
        {
            Functions = functions,
            Contexts = new PortableContextTable(PortableExecutionProfile.CallableLocal,
                Enumerable.Repeat(uint.MaxValue, functions.Length).ToArray()),
            CallableSlots = new PortableCallableTable([[signature, signature], [], [], [signature]])
        } });
    }

    [Theory]
    [InlineData(false, false, 18)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 7)]
    public void NativeCallableLocalMatchesManagedActivationLedger(bool empty, bool recursive, int result)
    {
        byte[] image = CallableImage(empty, recursive);
        foreach (int quantum in new[] { 1, 3, 20 })
        {
            var expected = PortableTemporalScalarReference.Run(image, [0, 0], quantum: quantum,
                profile: PortableExecutionProfile.CallableLocal);
            Assert.All(expected.Results, value => Assert.Equal(empty ? (ulong?)null : (ulong)result, value));
            ulong[] rows = RunNative(image, 2, quantum, 256, module: true, capacity: 128);
            AssertTemporalLedger(expected, rows, 2, 11);
        }
    }

    // All primary boundaries, including scope identity and ordering, must
    // match the managed reference. GUIDs are outside this numeric projection.
    private static void AssertTemporalLedger(PortableScalarOutcome expected, ulong[] rows, int contexts, int width)
    {
        Assert.Equal(0, rows.Length % width);
        var records = rows.Chunk(width).ToArray();
        Assert.Equal(contexts + expected.Trace.Count, records.Length);
        for (int i = 0; i < contexts; i++)
        {
            var creation = new List<ulong> { 0, 0, (ulong)i + 1, (ulong)i + 1, (ulong)i + 1, 7, 0, uint.MaxValue, (ulong)i + 1 };
            if (width == 11) { creation.Add(0); creation.Add(uint.MaxValue); }
            Assert.Equal(creation.ToArray(), records[i]);
        }
        var functions = new Dictionary<(ulong Context, ulong Activation), uint>();
        for (int i = 0; i < expected.Trace.Count; i++)
        {
            var e = expected.Trace[i];
            ulong context = e.Event.Id.Context.Ordinal;
            if (e.Event.Lifecycle is { Kind: PortableLifecycleKind.Enter } entry)
                functions.Add((context, entry.Activation.Ordinal), entry.FunctionIndex);
            bool scope = e.Kind is PortableScalarBoundaryKind.ScopeEnter or PortableScalarBoundaryKind.ScopeLeave;
            ulong activation = scope ? e.Event.Effect!.Auxiliary :
                e.Event.Lifecycle?.Activation.Ordinal ?? e.Event.Instruction?.Activation.Ordinal ?? 0;
            uint function = scope ? functions[(context, activation)] :
                e.Event.Lifecycle?.FunctionIndex ?? e.Event.Instruction?.Occurrence.FunctionIndex ?? uint.MaxValue;
            var row = new List<ulong> { e.Round, context, e.Event.Id.Sequence, e.Event.LogicalTime,
                e.Event.CommitSequence, (ulong)e.Kind, e.Fuel, e.Occurrence?.InstructionOffset ?? uint.MaxValue,
                scope ? e.Event.Effect!.Value : e.Kind == PortableScalarBoundaryKind.Return ? e.Result ?? 0 : 0 };
            if (width == 11) { row.Add(activation); row.Add(function); }
            Assert.Equal(row.ToArray(), records[contexts + i]);
        }
    }

    private static int SectionOffset(byte[] image, ushort kind)
    {
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(8));
        int cursor = 12;
        for (int i = 0; i < count; i++)
        {
            ushort current = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(cursor));
            int size = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(cursor + 4)));
            if (current == kind) return cursor + 12;
            cursor += 12 + size;
        }
        throw new InvalidDataException("Missing section.");
    }

    [Fact]
    public void NativeCallableAdmissionRejectsBadIndicesSignatureAndProfileBeforePublishing()
    {
        byte[] valid = CallableImage(false, false);
        int code = SectionOffset(valid, 0x16);
        int slots = SectionOffset(valid, 0x19);
        int contexts = SectionOffset(valid, 0x18);
        var corrupt = new List<byte[]>();
        void Add(int offset, uint value)
        {
            var image = valid.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);
            corrupt.Add(image);
        }
        Add(code + 3, 99); // CAP_BIND slot out of bounds.
        Add(code + 7, 99); // CAP_BIND target out of bounds.
        Add(code + 7, 3);  // CAP_BIND exact signature mismatch.
        Add(slots + 8, uint.MaxValue); // malformed bank count.
        Add(slots + 16, uint.MaxValue); // malformed signature arity.
        Add(contexts + 4, 1); // downgrade while retaining callable table.
        foreach (byte[] image in corrupt)
        {
            Assert.ThrowsAny<Exception>(() => PortableBinaryVerifier.Verify(image));
            Assert.Empty(RunNative(image, 1, 1, 128, module: true, untouched: true, capacity: 128));
        }
        Assert.Empty(RunNative(valid[code..], 1, 1, 128, untouched: true));
    }

    [Fact]
    public void NativeAuthorityBankRetiresExactLeaseLineageWithoutReusingIdentity()
    {
        var runtime = NativeRuntime.Value;
        const int slots = 2, leases = 4, cells = 4 + slots * 2 + leases * 6;
        nint bank = Marshal.AllocHGlobal((cells + 2) * 8);
        nint modes = Marshal.AllocHGlobal(slots * 8);
        try
        {
            Marshal.Copy(Enumerable.Repeat((byte)0xA5, (cells + 2) * 8).ToArray(), 0, bank, (cells + 2) * 8);
            Marshal.WriteInt64(modes, 0, 1);
            Marshal.WriteInt64(modes, 8, 2);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalAuthority" + name], args));
            }
            string b = Address(bank);
            string N(long n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            long Enter(long context, long activation, long slot, long caller = 0, long parent = 0) =>
                Invoke("Enter", b, N(context), N(activation), N(slot), N(caller), N(parent));
            long Active(long context, long activation, long token) =>
                Invoke("Active", b, N(context), N(activation), N(token));
            Assert.Equal(0L, Invoke("Init", b, N(cells - 1), Address(modes), N(slots), N(leases)));
            Assert.Equal(unchecked((long)0xA5A5A5A5A5A5A5A5UL), Marshal.ReadInt64(bank));
            Assert.Equal(1L, Invoke("Init", b, N(cells), Address(modes), N(slots), N(leases)));
            long root = Enter(1, 1, 0);
            long sibling = Enter(2, 1, 0);
            Assert.Equal(1L, root);
            Assert.Equal(2L, sibling);
            Assert.Equal(0L, Enter(2, 2, 1, 1, root)); // foreign context
            long child = Enter(1, 2, 1, 1, root);
            long grandchild = Enter(1, 3, 1, 2, child);
            Assert.Equal(3L, child);
            Assert.Equal(4L, grandchild);
            Assert.Equal(0L, Enter(1, 4, 0)); // exhausted
            // Batch admission rejects a late invalid row without consuming
            // a token or writing a partial activation.
            nint edges = Marshal.AllocHGlobal(12 * 8);
            try
            {
                long[] rows = [0, 7, 1, 0, 4294967295L, 0, 0, 7, 1, 1, 99, 0];
                Marshal.Copy(rows, 0, edges, rows.Length);
                Assert.Equal(0L, Invoke("BindActivation", b, Address(edges), "2", "1", "4", "1", "0", "7", "1"));
                Assert.Equal(4L, Marshal.ReadInt64(bank, 16));
                Assert.Equal(0L, Invoke("Token", b, "1", "4", "0"));
            }
            finally { Marshal.FreeHGlobal(edges); }
            Assert.Equal(1L, Active(1, 3, grandchild));
            Assert.Equal(1L, Invoke("Surrender", b, "1", "2", N(child)));
            Assert.Equal(2L, Invoke("Surrender", b, "1", "2", N(child)));
            Assert.Equal(0L, Active(1, 3, grandchild));
            Assert.Equal(1L, Active(1, 1, root));
            Assert.Equal(1L, Active(2, 1, sibling));
            Assert.Equal(1L, Invoke("Close", b, "1", "2"));
            long fresh = Enter(1, 4, 1, 1, root);
            Assert.Equal(5L, fresh);
            Assert.Equal(0L, Active(1, 2, child));
            Assert.Equal(0L, Active(1, 3, grandchild));
            Assert.Equal(1L, Active(1, 4, fresh));
            Assert.Equal(1L, Invoke("Revoke", b, "0"));
            Assert.Equal(0L, Active(1, 4, fresh));
            Assert.Equal(0L, Active(2, 1, sibling));
            Assert.Equal(unchecked((long)0xA5A5A5A5A5A5A5A5UL), Marshal.ReadInt64(bank, cells * 8));
        }
        finally { Marshal.FreeHGlobal(modes); Marshal.FreeHGlobal(bank); }
    }

    [Fact]
    public void NativeAuthorityProjectionRejectsWideningWrongSubjectAndWrongCallSite()
    {
        var runtime = NativeRuntime.Value;
        nint bank = Marshal.AllocHGlobal(32 * 8);
        nint modes = Marshal.AllocHGlobal(16);
        nint contracts = Marshal.AllocHGlobal(16 * 8);
        nint edges = Marshal.AllocHGlobal(12 * 8);
        nint plan = Marshal.AllocHGlobal(88);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalAuthority" + name], args));
            }
            Marshal.Copy(new long[] { 1, 2 }, 0, modes, 2);
            Assert.Equal(1L, Invoke("Init", Address(bank), "32", Address(modes), "2", "4"));
            // Synthetic already-decoded direct bundle: two function rows,
            // function zero has a single CALL at wire offset seven to one.
            byte[] bundle = new byte[88];
            BinaryPrimitives.WriteUInt16LittleEndian(bundle.AsSpan(4), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(bundle.AsSpan(8), 40);
            BinaryPrimitives.WriteUInt32LittleEndian(bundle.AsSpan(24), 80);
            BinaryPrimitives.WriteUInt32LittleEndian(bundle.AsSpan(40), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bundle.AsSpan(48), 96);
            BinaryPrimitives.WriteUInt16LittleEndian(bundle.AsSpan(62), 7);
            BinaryPrimitives.WriteUInt64LittleEndian(bundle.AsSpan(64), 1);
            Marshal.Copy(bundle, 0, plan, bundle.Length);
            long[] policy = [0, 1, 11, 22, 33, 44, 1, 3, 1, 1, 11, 22, 33, 44, 1, 1];
            long[] projection = [4294967295L, 4294967295L, 0, 0, 4294967295L, 0, 0, 7, 1, 1, 0, 1];
            Marshal.Copy(policy, 0, contracts, policy.Length);
            Marshal.Copy(projection, 0, edges, projection.Length);
            long Verify() => Invoke("VerifyProjection", Address(bank), Address(plan), Address(contracts), "2", Address(edges), "2");
            Assert.Equal(1L, Verify());
            Marshal.WriteInt64(contracts, 15 * 8, 3); // target union widens source intersection
            Assert.Equal(0L, Verify());
            Marshal.WriteInt64(contracts, 15 * 8, 1);
            Marshal.WriteInt64(contracts, 13 * 8, 45); // final digest limb differs
            Assert.Equal(0L, Verify());
            Marshal.WriteInt64(contracts, 13 * 8, 44);
            Marshal.WriteInt64(edges, 11 * 8, 3); // explicit ceiling widens source
            Assert.Equal(0L, Verify());
            Marshal.WriteInt64(edges, 11 * 8, 1);
            Marshal.WriteInt64(edges, 7 * 8, 8); // wrong instruction occurrence
            Assert.Equal(0L, Verify());
            Marshal.WriteInt64(edges, 7 * 8, 7);
            Assert.Equal(1L, Verify());
            Assert.Equal(0L, Marshal.ReadInt64(bank, 16)); // admission has not issued a token
        }
        finally
        {
            Marshal.FreeHGlobal(plan); Marshal.FreeHGlobal(edges); Marshal.FreeHGlobal(contracts);
            Marshal.FreeHGlobal(modes); Marshal.FreeHGlobal(bank);
        }
    }

    [Fact]
    public void NativeAuthorityDescriptorFramingMatchesManagedCodecAndRejectsTruncation()
    {
        var runtime = NativeRuntime.Value;
        var subject = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
        var descriptor = new PortableNominalAuthorityDescriptor(
            [new(0, 1, 0, "original", PortableNominalCapabilityKind.Loan, subject),
             new(1, 2, 0, "borrowed", PortableNominalCapabilityKind.Loan, subject)],
            [new(0, 3, "original", 1, "borrowed", PortableLoanAccess.Read)]);
        byte[] bytes = descriptor.Encode();
        nint input = Marshal.AllocHGlobal(bytes.Length + 1);
        try
        {
            long Validate(byte[] candidate, int length)
            {
                Marshal.Copy(candidate, 0, input, candidate.Length);
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalAuthorityValidateDescriptor"], new string[] { Address(input), length.ToString() }));
            }
            Assert.Equal(1L, Validate(bytes, bytes.Length));
            foreach (int length in new[] { 0, 11, 12, 24, 25, bytes.Length - 1 })
                Assert.Equal(0L, Validate(bytes, length));
            Assert.Equal(0L, Validate([.. bytes, 0], bytes.Length + 1));
            byte[] bad = bytes.ToArray();
            bad[0] = 1;
            Assert.Equal(0L, Validate(bad, bad.Length));
            bad = bytes.ToArray();
            bad[26] = (byte)'9';
            Assert.Equal(0L, Validate(bad, bad.Length));
            bad = bytes.ToArray();
            bad[^1] = 4;
            Assert.Equal(0L, Validate(bad, bad.Length));
            bad = bytes.ToArray();
            int subjectOffset = 12 + 12 + 2 + "original".Length + 1 + 2;
            bad[subjectOffset] = 2;
            Assert.Equal(0L, Validate(bad, bad.Length));
        }
        finally { Marshal.FreeHGlobal(input); }
    }

    [Fact]
    public void NativeAuthorityDescriptorResolvesCanonicalSlotsAndExactSubjectContracts()
    {
        var runtime = NativeRuntime.Value;
        var subject = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
        var other = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
        var descriptor = new PortableNominalAuthorityDescriptor(
            [new(0, 1, 0, "z", PortableNominalCapabilityKind.Loan, subject),
             new(0, 2, 0, "a", PortableNominalCapabilityKind.Loan, subject),
             new(0, 3, 0, "z", PortableNominalCapabilityKind.Loan, subject),
             new(1, 0, 0, "b", PortableNominalCapabilityKind.Loan, subject)],
            [new(0, 4, "z", 1, "b", PortableLoanAccess.Read)]);
        const int cells = 2 + 4 * 5 + 6;
        nint directory = Marshal.AllocHGlobal((cells + 1) * 8);
        nint input = Marshal.AllocHGlobal(4096);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalAuthority" + name], args));
            }
            long Resolve(PortableNominalAuthorityDescriptor value, int extent = cells)
            {
                byte[] bytes = value.Encode();
                Marshal.Copy(bytes, 0, input, bytes.Length);
                return Invoke("ResolveDescriptor", Address(input), bytes.Length.ToString(), Address(directory), extent.ToString());
            }
            Marshal.WriteInt64(directory, cells * 8, 123456);
            Assert.Equal(0L, Resolve(descriptor, cells - 1));
            Assert.Equal(1L, Resolve(descriptor));
            Assert.Equal(3L, Marshal.ReadInt64(directory));
            Assert.Equal(1L, Marshal.ReadInt64(directory, 8));
            // Global slot order: (0,a), (0,z), (1,b).
            Assert.Equal(1L, Invoke("DescriptorLocalSlot", Address(directory), "0", "0"));
            Assert.Equal(2L, Invoke("DescriptorLocalSlot", Address(directory), "0", "1"));
            Assert.Equal(3L, Invoke("DescriptorLocalSlot", Address(directory), "1", "0"));
            Assert.Equal(0L, Invoke("DescriptorLocalSlot", Address(directory), "0", "2"));
            Assert.Equal(0L, Invoke("DescriptorLocalSlot", Address(directory), "2", "0"));
            Assert.Equal(1L, Marshal.ReadInt64(directory, (22 + 3) * 8));
            Assert.Equal(2L, Marshal.ReadInt64(directory, (22 + 4) * 8));
            Assert.Equal(1L, Marshal.ReadInt64(directory, (22 + 5) * 8));
            Assert.Equal(0L, Resolve(descriptor with { Uses = [.. descriptor.Uses.Take(2), descriptor.Uses[2] with { Subject = other }, descriptor.Uses[3]] }));
            Assert.Equal(0L, Marshal.ReadInt64(directory));
            Assert.Equal(0L, Resolve(descriptor with { Uses = [.. descriptor.Uses.Take(3), descriptor.Uses[3] with { Subject = other }] }));
            Assert.Equal(0L, Resolve(descriptor with { Edges = [descriptor.Edges[0] with { ParentName = "missing" }] }));
            Assert.Equal(0L, Resolve(descriptor with { Edges = [descriptor.Edges[0] with { ChildName = "missing" }] }));
            Assert.Equal(1L, Resolve(descriptor));
            Assert.Equal(123456L, Marshal.ReadInt64(directory, cells * 8));
        }
        finally { Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(directory); }
    }

    [Fact]
    public void NativeSha256MatchesPlatformAcrossPaddingBoundariesAndBindsDescriptor()
    {
        var runtime = NativeRuntime.Value;
        nint input = Marshal.AllocHGlobal(256);
        nint scratch = Marshal.AllocHGlobal(352 + 8);
        nint typed = Marshal.AllocHGlobal(36);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(352L, Invoke("Sha256ScratchBytes"));
            Marshal.WriteInt64(scratch, 352, 123456);
            foreach (int length in new[] { 0, 3, 55, 56, 63, 64, 65, 119, 120, 128, 255 })
            {
                byte[] bytes = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
                Marshal.Copy(bytes, 0, input, bytes.Length);
                Assert.Equal(1L, Invoke("Sha256", Address(input), length.ToString(), Address(scratch), "352"));
                byte[] digest = new byte[32];
                for (int i = 0; i < 8; i++)
                    BinaryPrimitives.WriteUInt32BigEndian(digest.AsSpan(i * 4), unchecked((uint)Marshal.ReadInt32(scratch, i * 4)));
                Assert.Equal(System.Security.Cryptography.SHA256.HashData(bytes), digest);
            }
            var subject = new PortableEntityTypeEntry(
                Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
                Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
            byte[] descriptor = new PortableNominalAuthorityDescriptor(
                [new(0, 1, 0, "original", PortableNominalCapabilityKind.Loan, subject)], []).Encode();
            Marshal.Copy(descriptor, 0, input, descriptor.Length);
            byte[] payload = new byte[36];
            BinaryPrimitives.WriteUInt32LittleEndian(payload, 23);
            System.Security.Cryptography.SHA256.HashData(descriptor).CopyTo(payload, 4);
            Marshal.Copy(payload, 0, typed, payload.Length);
            long Verify(string extent = "352") => Invoke("TemporalAuthorityVerifyDigest", Address(input),
                descriptor.Length.ToString(), Address(typed), "36", Address(scratch), extent);
            Assert.Equal(1L, Verify());
            Assert.Equal(0L, Verify("351"));
            Marshal.WriteByte(typed, 35, (byte)(payload[35] ^ 1));
            Assert.Equal(0L, Verify());
            Marshal.WriteByte(typed, 35, payload[35]);
            Marshal.WriteByte(input, 26, (byte)'x');
            Assert.Equal(0L, Verify());
            Assert.Equal(123456L, Marshal.ReadInt64(scratch, 352));
        }
        finally { Marshal.FreeHGlobal(typed); Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(input); }
    }

    [Fact]
    public void NativeTypedOwnedPrefixReadsRealV23AndRejectsTamperedEnvelopeAndTypeTable()
    {
        const string source = """
            module (name:"native-owned-prefix",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Main() -> t_bool
                {
                    capability original loan t_int64;
                    t_int64 n = 12;
                    t_int64 seen = Observe(n<original>);
                    return capability_active(original);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read);
        byte[] image = compiled.Image.ToArray();
        var managed = PortableTypedBinary.DecodeModule(image, compiled.Nominal.Trusted);
        var runtime = NativeRuntime.Value;
        nint input = Marshal.AllocHGlobal(image.Length + 1);
        nint view = Marshal.AllocHGlobal(5 * 8);
        nint directory = Marshal.AllocHGlobal(128 * 8);
        nint scratch = Marshal.AllocHGlobal(352);
        try
        {
            long Run(byte[] candidate, int extent = 128)
            {
                Marshal.Copy(candidate, 0, input, candidate.Length);
                string[] args = [Address(input), candidate.Length.ToString(), Address(view), "4",
                    Address(directory), extent.ToString(), Address(scratch), "352"];
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedOwnedPrefix"], args));
            }
            Marshal.WriteInt64(view, 32, 123456);
            Assert.Equal(1L, Run(image));
            int typedOffset = checked((int)Marshal.ReadInt64(view));
            int descriptorOffset = checked((int)Marshal.ReadInt64(view, 16));
            Assert.Equal(23L, Marshal.ReadInt64(directory));
            Assert.Equal((long)managed.Entry, Marshal.ReadInt64(directory, 8));
            Assert.Equal((long)managed.Functions.Count, Marshal.ReadInt64(directory, 16));
            Assert.Equal(123456L, Marshal.ReadInt64(view, 32));
            Assert.Equal(0L, Run(image, 5));
            Assert.Equal(0L, Run([.. image, 0]));
            byte[] bad = image.ToArray();
            bad[typedOffset + 4] ^= 1;
            Assert.Equal(0L, Run(bad));
            bad = image.ToArray();
            bad[descriptorOffset + 4] ^= 1;
            Assert.Equal(0L, Run(bad));
            bad = image.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(typedOffset + 44), uint.MaxValue);
            Assert.Equal(0L, Run(bad));
            bad = image.ToArray();
            bad[typedOffset + 52] = 2;
            Assert.Equal(0L, Run(bad));
            Assert.Equal(1L, Run(image));
        }
        finally
        {
            Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(directory);
            Marshal.FreeHGlobal(view); Marshal.FreeHGlobal(input);
        }
    }

    [Fact]
    public void NativeTypedFunctionReaderMatchesManagedV23FunctionDirectory()
    {
        const string source = """
            module (name:"native-function-reader",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Main() -> t_bool
                {
                    capability original loan t_int64;
                    t_int64 n = 12;
                    t_int64 seen = Observe(n<original>);
                    t_bool before = capability_active(original);
                    surrender original;
                    return @before && !capability_active(original);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read);
        var managed = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        byte[] payload = PortableModuleFormat.Decode(compiled.Image, compiled.Nominal.Trusted)
            .GetRequiredSection(PortableModuleSectionKind.TypedDesignationExecutable).Payload.ToArray();
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(23).ToArray();
        Assert.Equal(new byte[] { 255, 240, 14 },
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.CapabilityActive).Encode());
        nint input = Marshal.AllocHGlobal(payload.Length + 1);
        nint directory = Marshal.AllocHGlobal(128 * 8);
        nint functions = Marshal.AllocHGlobal(129 * 8);
        nint trusted = Marshal.AllocHGlobal(binding.Length);
        try
        {
            Marshal.Copy(binding, 0, trusted, binding.Length);
            var runtime = NativeRuntime.Value;
            long Run(byte[] candidate, int extent = 128)
            {
                Marshal.Copy(candidate, 0, input, candidate.Length);
                string[] args = [Address(input), candidate.Length.ToString(), Address(directory), "128",
                    Address(functions), extent.ToString(), Address(trusted), binding.Length.ToString()];
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedReadFunctions"], args));
            }
            Marshal.WriteInt64(functions, 128 * 8, 123456);
            Assert.Equal(1L, Run(payload));
            Assert.Equal((long)managed.Functions.Count, Marshal.ReadInt64(functions));
            Assert.Equal((long)managed.Functions.Sum(f => f.Code.Count), Marshal.ReadInt64(functions, 8));
            for (int i = 0; i < managed.Functions.Count; i++)
            {
                int row = (3 + i * 8) * 8;
                Assert.Equal((long)managed.Functions[i].ArgumentCount, Marshal.ReadInt64(functions, row));
                Assert.Equal((long)managed.Functions[i].Bindings.Count, Marshal.ReadInt64(functions, row + 8));
                Assert.Equal((long)managed.Functions[i].Code.Count, Marshal.ReadInt64(functions, row + 32));
            }
            int codeOffset = checked((int)Marshal.ReadInt64(functions, 8 * 8));
            int bindingOffset = checked((int)Marshal.ReadInt64(functions, 16));
            byte[] bad = payload.ToArray();
            bad[codeOffset] = 254;
            Assert.Equal(0L, Run(bad));
            bad = payload.ToArray();
            bad[bindingOffset] ^= 1;
            Assert.Equal(0L, Run(bad));
            Assert.Equal(0L, Run(payload[..^1]));
            Assert.Equal(0L, Run([.. payload, 0]));
            Assert.Equal(0L, Run(payload, 3));
            Assert.Equal(1L, Run(payload));
            Assert.Equal(123456L, Marshal.ReadInt64(functions, 128 * 8));
        }
        finally
        {
            Marshal.FreeHGlobal(trusted); Marshal.FreeHGlobal(functions);
            Marshal.FreeHGlobal(directory); Marshal.FreeHGlobal(input);
        }
    }

    [Fact]
    public void NativeTypedAuthorityChecksExactUseSitesTypesAndLocalOrdinals()
    {
        const string source = """
            module (name:"native-authority-sites",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Main() -> t_bool
                {
                    capability original loan t_int64;
                    t_int64 n = 12;
                    t_int64 seen = Observe(n<original>);
                    return capability_active(original);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read);
        var image = PortableModuleFormat.Decode(compiled.Image, compiled.Nominal.Trusted);
        byte[] typed = image.GetRequiredSection(PortableModuleSectionKind.TypedDesignationExecutable).Payload.ToArray();
        byte[] descriptor = image.GetRequiredSection(PortableModuleSectionKind.NominalAuthorityDescriptor).Payload.ToArray();
        var request = PortableNominalAuthorityDescriptor.Decode(descriptor);
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(23).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Allocate(int length) { nint p = Marshal.AllocHGlobal(length); buffers.Add(p); return p; }
        try
        {
            nint input = Allocate(typed.Length), requests = Allocate(descriptor.Length + 128), trusted = Allocate(binding.Length);
            nint types = Allocate(128 * 8), functions = Allocate(128 * 8), sites = Allocate(1025 * 8);
            nint authority = Allocate(128 * 8), scratch = Allocate(352);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Run(byte[] candidate, byte[] section, int siteExtent = 1024)
            {
                Marshal.Copy(candidate, 0, input, candidate.Length);
                Marshal.Copy(section, 0, requests, section.Length);
                string[] args = [Address(input), candidate.Length.ToString(), Address(requests), section.Length.ToString(),
                    Address(types), "128", Address(functions), "128", Address(sites), siteExtent.ToString(),
                    Address(authority), "128", Address(trusted), binding.Length.ToString(), Address(scratch), "352"];
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedVerifyOwnedContracts"], args));
            }
            long Rebind(PortableNominalAuthorityDescriptor changed)
            {
                byte[] section = changed.Encode(), candidate = typed.ToArray();
                System.Security.Cryptography.SHA256.HashData(section).CopyTo(candidate, 4);
                return Run(candidate, section);
            }
            Marshal.WriteInt64(sites, 1024 * 8, 123456);
            Assert.Equal(1L, Run(typed, descriptor));
            Assert.Equal(0L, Run(typed, descriptor, 2));
            nint flow = Allocate(270401 * 8);
            long VerifyFlow()
            {
                string[] args = [Address(input), typed.Length.ToString(), Address(types), Address(functions),
                    Address(sites), Address(flow), "270400"];
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedVerifyFlow"], args));
            }
            Assert.Equal(1L, Run(typed, descriptor));
            Marshal.WriteInt64(flow, 270400 * 8, 123456);
            Assert.Equal(1L, VerifyFlow());
            var flowPlan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
            int observe = Enumerable.Range(0, flowPlan.Functions.Count).Single(i => flowPlan.Functions[i].ArgumentCount == 1);
            int evalPc = Enumerable.Range(0, flowPlan.Functions[observe].Code.Count)
                .First(i => flowPlan.Functions[observe].Code[i].Operation == PortableTypedOperation.Evaluate);
            long observeBase = Marshal.ReadInt64(sites, (2 + observe) * 8);
            int evalOffset = checked((int)Marshal.ReadInt64(sites, checked((int)((2 + flowPlan.Functions.Count + observeBase + evalPc) * 8))));
            byte[] wrongFlow = typed.ToArray();
            wrongFlow[evalOffset] = 1; // NOP instead of EVALUATE: structural scan still succeeds.
            Assert.Equal(1L, Run(wrongFlow, descriptor));
            Assert.Equal(0L, VerifyFlow());
            Assert.Equal(123456L, Marshal.ReadInt64(flow, 270400 * 8));
            nint origins = Allocate(1000001 * 8);
            long VerifyProvenance()
            {
                string[] args = [Address(input), typed.Length.ToString(), Address(types), Address(functions),
                    Address(sites), Address(flow), "270400", Address(origins), "1000000"];
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedVerifyProvenance"], args));
            }
            Assert.Equal(1L, Run(typed, descriptor));
            Marshal.WriteInt64(origins, 1000000 * 8, 123456);
            Assert.Equal(1L, VerifyProvenance());
            Assert.Equal(123456L, Marshal.ReadInt64(origins, 1000000 * 8));
            nint grants = Allocate(8), policy = Allocate(12 * 8), modes = Allocate(8), bank = Allocate(32 * 8);
            long PolicyInvoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long effectCells = PolicyInvoke("TemporalTypedEffectCells", Address(functions));
            nint inferred = origins + checked((int)((1000000 - effectCells) * 8));
            long Project(long mask)
            {
                Marshal.WriteInt64(grants, mask);
                return PolicyInvoke("TemporalTypedProjectPolicy", Address(input), Address(functions),
                    Address(sites), Address(requests), descriptor.Length.ToString(), Address(authority),
                    Address(inferred), Address(grants), "1", "0", "0", Address(policy), "11");
            }
            Marshal.WriteInt64(policy, 11 * 8, 123456);
            Assert.Equal(0L, Project(0));
            Assert.Equal(0L, Project(2)); // write alone does not permit the inferred read
            Assert.Equal(0L, Project(4)); // a return-origin flag is not an access grant
            Assert.Equal(1L, Project(1));
            Assert.Equal(1L, Marshal.ReadInt64(policy));
            Assert.Equal(1L, Marshal.ReadInt64(policy, 2 * 8)); // root mode
            Assert.Equal(1L, Marshal.ReadInt64(policy, 3 * 8)); // intersection
            Assert.Equal(1L, Marshal.ReadInt64(policy, 4 * 8)); // union
            Assert.Equal(1L, Marshal.ReadInt64(policy, 10 * 8)); // required mask
            Assert.Equal(123456L, Marshal.ReadInt64(policy, 11 * 8));
            Assert.Equal(1L, PolicyInvoke("TemporalTypedPolicyInitBank", Address(policy), Address(bank), "32",
                Address(modes), "1", "4"));
            Assert.Equal(1L, Marshal.ReadInt64(bank));
            Assert.Equal(1L, Marshal.ReadInt64(bank, 4 * 8));
            nint digest = Allocate(32), receipt = Allocate(8), freshBank = Allocate(32 * 8);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(typed), 0, digest, 32);
            long Admit(long mask, string bankExtent = "32")
            {
                Marshal.WriteInt64(grants, mask);
                return PolicyInvoke("TemporalTypedAdmitOwned", Address(input), typed.Length.ToString(), Address(digest),
                    Address(requests), descriptor.Length.ToString(), Address(types), "128", Address(functions), "128",
                    Address(sites), "1024", Address(authority), "128", Address(trusted), binding.Length.ToString(),
                    Address(scratch), "352", Address(flow), "270400", Address(origins), (1000000 - effectCells).ToString(),
                    Address(inferred), effectCells.ToString(), Address(grants), "1", "0", "0", Address(policy), "11",
                    Address(freshBank), bankExtent, Address(modes), "1", "4", Address(receipt));
            }
            Marshal.WriteInt64(freshBank, 123456);
            Marshal.WriteInt64(receipt, 1);
            Assert.Equal(0L, Admit(2));
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(123456L, Marshal.ReadInt64(freshBank));
            Assert.Equal(0L, Admit(1, "1"));
            Assert.Equal(123456L, Marshal.ReadInt64(freshBank));
            Marshal.WriteByte(input, evalOffset, wrongFlow[evalOffset]);
            Assert.Equal(0L, Admit(1));
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Marshal.WriteByte(input, evalOffset, typed[evalOffset]);
            Assert.Equal(1L, Admit(1));
            Assert.Equal(1L, Marshal.ReadInt64(receipt));
            Assert.Equal(1L, Marshal.ReadInt64(freshBank));
            // Drive the real admitted v23 image through its direct CALL
            // and back to the original activation; no host turn callback.
            nint dispatchFrames = Allocate(13 * 8), dispatchArena = Allocate(28 * 8),
                dispatchLoans = Allocate(32 * 8), dispatchOperands = Allocate(1028 * 8), dispatchOutput = Allocate(16),
                dispatchArguments = Allocate(320 * 8), dispatchEdges = Allocate(6 * 8);
            void ResetDispatch()
            {
                Assert.Equal(1L, PolicyInvoke("TemporalTypedActivationInit", Address(dispatchFrames), "13", "1", "2"));
                Assert.Equal(1L, PolicyInvoke("TemporalTypedIndividualInit", Address(dispatchArena), "28", "1", "4"));
                Assert.Equal(1L, PolicyInvoke("TemporalTypedLoanInit", Address(dispatchLoans), "32", "1", "4"));
            }
            ResetDispatch();
            Assert.Equal(1L, PolicyInvoke("TemporalTypedStartRoot", Address(receipt), Address(input), Address(types),
                Address(functions), Address(authority), Address(policy), Address(dispatchFrames), Address(dispatchArena),
                Address(dispatchLoans), Address(freshBank), Address(dispatchEdges), "6", Address(dispatchOperands), "1028"));
            long Step() => PolicyInvoke("TemporalTypedDispatchRoot", Address(receipt), Address(input), typed.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(authority), Address(dispatchFrames),
                Address(dispatchArena), Address(dispatchLoans), Address(freshBank), Address(dispatchOperands), "1028", Address(dispatchOutput));
            long status = 1;
            for (int step = 0; step < 32 && status == 1; step++) status = Step();
            Assert.Equal(3L, status);
            long pendingPc = Marshal.ReadInt64(dispatchFrames, 7 * 8);
            Assert.Equal(PortableTypedOperation.Call, flowPlan.Functions[flowPlan.Entry].Code[(int)pendingPc].Operation);
            Assert.Equal(3L, Step());
            Assert.Equal(pendingPc, Marshal.ReadInt64(dispatchFrames, 7 * 8));
            long live = PolicyInvoke("TemporalTypedIndividualBinding", Address(dispatchArena), "1", "1", "0", "0");
            Assert.NotEqual(0L, live);
            Assert.Equal(1L, PolicyInvoke("TemporalTypedIndividualRead", Address(dispatchArena), "1", "1", live.ToString(), "11", Address(dispatchOutput)));
            Assert.Equal(12L, Marshal.ReadInt64(dispatchOutput));
            long Call() => PolicyInvoke("TemporalTypedDispatchCall", Address(receipt), Address(input), typed.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(authority), Address(policy), Address(inferred),
                Address(dispatchFrames), Address(dispatchArena), Address(dispatchLoans), Address(freshBank),
                Address(dispatchOperands), "1028", Address(dispatchArguments), "320", Address(dispatchEdges), "6");
            // Exact CALL at its admitted depth limit: trap without
            // allocating a child or modifying the caller continuation.
            Marshal.WriteInt64(dispatchFrames, 2 * 8, 1);
            long limited = PolicyInvoke("TemporalTypedCommitStep", Address(receipt), Address(input), typed.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(authority), Address(policy), Address(inferred),
                Address(dispatchFrames), Address(dispatchArena), Address(dispatchLoans), Address(freshBank),
                Address(dispatchOperands), "1028", Address(dispatchArguments), "320", Address(dispatchEdges), "6", Address(dispatchOutput));
            Assert.Equal(2L, limited);
            Assert.Equal(1L, Marshal.ReadInt64(dispatchFrames, 3 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(dispatchFrames, 4 * 8));
            Assert.Equal(pendingPc, Marshal.ReadInt64(dispatchFrames, 7 * 8));
            Marshal.WriteInt64(dispatchFrames, 2 * 8, 2);
            Assert.Equal(2L, Call());
            Assert.Equal(2L, Marshal.ReadInt64(dispatchFrames, 3 * 8));
            Assert.Equal(pendingPc + 1, Marshal.ReadInt64(dispatchFrames, 7 * 8));
            status = 1;
            for (int step = 0; step < 32 && status == 1; step++) status = Step();
            Assert.Equal(4L, status);
            Assert.Equal(11L, Marshal.ReadInt64(dispatchOutput));
            Assert.Equal(12L, Marshal.ReadInt64(dispatchOutput, 8));
            Assert.Equal(1L, Marshal.ReadInt64(dispatchFrames, 3 * 8));
            status = 1;
            for (int step = 0; step < 32 && status == 1; step++) status = Step();
            Assert.Equal(4L, status);
            Assert.Equal(1L, Marshal.ReadInt64(dispatchOutput));
            Assert.Equal(1L, Marshal.ReadInt64(dispatchOutput, 8));
            Assert.Equal(0L, Marshal.ReadInt64(dispatchFrames, 3 * 8));
            Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(freshBank)));
            // A second independent bank/run exercises the autonomous loop.
            nint serialBank = Allocate(32 * 8);
            Assert.Equal(1L, PolicyInvoke("TemporalTypedPolicyInitBank", Address(policy), Address(serialBank), "32", Address(modes), "1", "4"));
            ResetDispatch();
            Assert.Equal(1L, PolicyInvoke("TemporalTypedRunRoot", Address(receipt), Address(input), typed.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(authority), Address(policy), Address(inferred),
                Address(dispatchFrames), Address(dispatchArena), Address(dispatchLoans), Address(serialBank),
                Address(dispatchOperands), "1028", Address(dispatchArguments), "320", Address(dispatchEdges), "6", "64", Address(dispatchOutput)));
            Assert.Equal(1L, Marshal.ReadInt64(dispatchOutput, 8));
            Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(serialBank)));
            // Two independent contexts, one deterministic commit order.
            nint scheduledBank = Allocate(32 * 8), scheduledStates = Allocate(12 * 8),
                scheduledFrames = Allocate(26 * 8), scheduledArenas = Allocate(56 * 8),
                scheduledLoans = Allocate(64 * 8), scheduledOperands = Allocate(2056 * 8),
                scheduledEvents = Allocate((128 * 12 + 1) * 8);
            long Schedule(string fuel, string eventExtent) =>
                PolicyInvoke("TemporalTypedSchedule", Address(receipt), Address(input), typed.Length.ToString(),
                    Address(types), Address(functions), Address(sites), Address(authority), Address(policy), Address(inferred),
                    Address(scheduledBank), "2", fuel, "2", "4", "4", Address(scheduledStates), "12",
                    Address(scheduledFrames), "26", Address(scheduledArenas), "56", Address(scheduledLoans), "64",
                    Address(scheduledOperands), "2056", Address(dispatchArguments), "320", Address(dispatchEdges), "6",
                    Address(scheduledEvents), eventExtent);
            Assert.Equal(1L, PolicyInvoke("TemporalTypedPolicyInitBank", Address(policy), Address(scheduledBank), "32", Address(modes), "1", "4"));
            Marshal.WriteInt64(scheduledEvents, 128 * 12 * 8, 123456);
            long eventCount = Schedule("64", "1536");
            Assert.InRange(eventCount, 4L, 128L);
            Assert.Equal(2L, Marshal.ReadInt64(scheduledStates));
            Assert.Equal(2L, Marshal.ReadInt64(scheduledStates, 6 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(scheduledStates, 5 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(scheduledStates, 11 * 8));
            long[] projection = new long[checked((int)eventCount * 12)];
            Marshal.Copy(scheduledEvents, projection, 0, projection.Length);
            for (int i = 0; i < eventCount; i++)
            {
                Assert.Equal(i + 1L, projection[i * 12 + 4]);
                Assert.Equal(i % 2 + 1L, projection[i * 12 + 1]);
                Assert.Equal(i / 2L, projection[i * 12]);
            }
            Assert.Equal(2, Enumerable.Range(0, (int)eventCount).Count(i => projection[i * 12 + 5] == 2));
            Assert.Equal(2, Enumerable.Range(0, (int)eventCount).Count(i => projection[i * 12 + 5] == 4));
            Assert.Equal(123456L, Marshal.ReadInt64(scheduledEvents, 128 * 12 * 8));
            Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(scheduledBank)));
            Assert.Equal(eventCount, Schedule("64", "1536"));
            long[] repeated = new long[projection.Length];
            Marshal.Copy(scheduledEvents, repeated, 0, repeated.Length);
            Assert.Equal(projection, repeated);
            // Exercise the autonomous replay boundary, not just host comparison.
            nint expectedEvents = Allocate(projection.Length * 8);
            Marshal.Copy(projection, 0, expectedEvents, projection.Length);
            long Replay(string fuel, string count, string expectedExtent, nint expected) =>
                PolicyInvoke("TemporalTypedScheduleReplay", Address(receipt), Address(input), typed.Length.ToString(),
                    Address(types), Address(functions), Address(sites), Address(authority), Address(policy), Address(inferred),
                    Address(scheduledBank), "2", fuel, "2", "4", "4", Address(scheduledStates), "12",
                    Address(scheduledFrames), "26", Address(scheduledArenas), "56", Address(scheduledLoans), "64",
                    Address(scheduledOperands), "2056", Address(dispatchArguments), "320", Address(dispatchEdges), "6",
                    Address(scheduledEvents), "1536", Address(expected), expectedExtent, count);
            string countText = eventCount.ToString(), extentText = projection.Length.ToString();
            Assert.Equal(eventCount, Replay("64", countText, extentText, expectedEvents));
            // Divergence during first root admission must not execute a
            // subsequent root or instruction, and cannot retain live leases.
            Marshal.WriteInt64(expectedEvents, 0, projection[0] ^ 1L);
            Marshal.WriteInt64(scheduledEvents, 12 * 8, 123456);
            Assert.Equal(0L, Replay("64", countText, extentText, expectedEvents));
            Assert.Equal(123456L, Marshal.ReadInt64(scheduledEvents, 12 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(scheduledFrames, 3 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(scheduledFrames, (13 + 3) * 8));
            Assert.Equal(0L, Marshal.ReadInt64(scheduledStates));
            Assert.Equal(0L, Marshal.ReadInt64(scheduledStates, 6 * 8));
            Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(scheduledBank)));
            Marshal.WriteInt64(expectedEvents, 0, projection[0]);
            Assert.Equal(eventCount, Replay("64", countText, extentText, expectedEvents));
            // Also stop at the first CALL mismatch, not just at admission.
            int firstCall = Enumerable.Range(0, (int)eventCount).First(i => projection[i * 12 + 5] == 2);
            int callKindOffset = (firstCall * 12 + 5) * 8;
            Marshal.WriteInt64(expectedEvents, callKindOffset, projection[firstCall * 12 + 5] ^ 1L);
            int nextRowOffset = (firstCall + 1) * 12 * 8;
            Marshal.WriteInt64(scheduledEvents, nextRowOffset, 123456);
            Assert.Equal(0L, Replay("64", countText, extentText, expectedEvents));
            Assert.Equal(123456L, Marshal.ReadInt64(scheduledEvents, nextRowOffset));
            Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(scheduledBank)));
            Marshal.WriteInt64(expectedEvents, callKindOffset, projection[firstCall * 12 + 5]);
            Assert.Equal(eventCount, Replay("64", countText, extentText, expectedEvents));
            // Every field participates in equality, including identities and final value.
            for (int field = 0; field < 12; field++)
            {
                int index = (checked((int)eventCount) - 1) * 12 + field;
                Marshal.WriteInt64(expectedEvents, index * 8, projection[index] ^ 1L);
                Assert.Equal(0L, Replay("64", countText, extentText, expectedEvents));
                Marshal.WriteInt64(expectedEvents, index * 8, projection[index]);
                Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(scheduledBank)));
            }
            Assert.Equal(0L, Replay("1", countText, extentText, expectedEvents));
            Assert.Equal(0L, Replay("64", (eventCount - 1).ToString(), extentText, expectedEvents));
            Assert.Equal(0L, Replay("64", countText, (projection.Length - 1).ToString(), expectedEvents));
            Assert.Equal(0L, Replay("64", countText, extentText, scheduledEvents));
            Assert.Equal(0L, Replay("64", countText, extentText, scheduledEvents + 8));
            Assert.Equal(0L, Replay("64", "0", extentText, expectedEvents));
            Assert.Equal(eventCount, Replay("64", countText, extentText, expectedEvents));
            Assert.Equal(123456L, Marshal.ReadInt64(scheduledEvents, 128 * 12 * 8));
            Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(scheduledBank)));
            Assert.Equal(6L, Schedule("1", "1536")); // admission, one instruction, fuel event
            Assert.Equal(5L, Marshal.ReadInt64(scheduledStates));
            Assert.Equal(5L, Marshal.ReadInt64(scheduledStates, 6 * 8));
            Assert.Equal(0L, Schedule("64", "24")); // no room after root admission
            Assert.Equal(1L, PolicyInvoke("TemporalAuthorityEmpty", Address(scheduledBank)));
            var use = Assert.Single(request.Uses);
            Assert.Equal(0L, Rebind(request with { Uses = [use with { Pc = int.MaxValue }] }));
            Assert.Equal(0L, Rebind(request with { Uses = [use with { Argument = 1 }] }));
            var wrongType = new PortableEntityTypeEntry(
                Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
                Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
            Assert.Equal(0L, Rebind(request with { Uses = [use with { Subject = wrongType }] }));
            Assert.Equal(1L, Run(typed, descriptor));
            var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
            int fn = plan.Entry;
            int pc = Enumerable.Range(0, plan.Functions[fn].Code.Count)
                .Single(i => plan.Functions[fn].Code[i].Operation == PortableTypedOperation.CapabilityActive);
            long baseIndex = Marshal.ReadInt64(sites, (2 + fn) * 8);
            int offset = checked((int)Marshal.ReadInt64(sites, checked((int)((2 + plan.Functions.Count + baseIndex + pc) * 8))));
            byte[] bad = typed.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(offset + 3), 1);
            Assert.Equal(0L, Run(bad, descriptor));
            Assert.Equal(123456L, Marshal.ReadInt64(sites, 1024 * 8));
        }
        finally { foreach (nint buffer in buffers) Marshal.FreeHGlobal(buffer); }
    }

    [Fact]
    public void NativeTypedStackTransitionsMatchManagedKernelIncludingProtectedPrefix()
    {
        var runtime = NativeRuntime.Value;
        nint row = Marshal.AllocHGlobal(66 * 8);
        try
        {
            foreach (byte op in Enumerable.Range(18, 13).Select(i => (byte)i).Prepend((byte)13))
            foreach (int depth in new[] { 0, 1, 2, 3, 4, 6, 63, 64 })
            foreach (int floor in new[] { 0, Math.Min(depth, 2) }.Distinct())
            foreach (int index in op is 24 or 29 or 30 ? new[] { 0, 1, depth, int.MaxValue } : new[] { 0 })
            {
                long[] original = Enumerable.Range(1, depth).Select(i => (long)i * 65536 + 11).ToArray();
                var suffix = original.Skip(floor).ToList();
                bool valid = true;
                try
                {
                    if (op == 13 && floor != 0) throw new InvalidOperationException();
                    new CoreInstruction(CoreInstructionKind.Stack, index, op).Apply(suffix, 0, 64 - floor);
                }
                catch (InvalidOperationException) { valid = false; }
                Marshal.WriteInt64(row, depth + 1);
                Marshal.Copy(original, 0, row + 8, original.Length);
                Marshal.WriteInt64(row, 65 * 8, 123456);
                string[] args = [Address(row), (depth + 1).ToString(), floor.ToString(), op.ToString(), index.ToString()];
                long height = unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedFlowStack"], args));
                if (!valid)
                {
                    Assert.Equal(0L, height);
                    long[] unchanged = new long[depth];
                    Marshal.Copy(row + 8, unchanged, 0, depth);
                    Assert.Equal(original, unchanged);
                }
                else
                {
                    long[] expected = [.. original.Take(floor), .. suffix];
                    Assert.Equal(expected.Length + 1L, height);
                    long[] actual = new long[expected.Length];
                    Marshal.Copy(row + 8, actual, 0, actual.Length);
                    Assert.Equal(expected, actual);
                }
                Assert.Equal(123456L, Marshal.ReadInt64(row, 65 * 8));
            }
        }
        finally { Marshal.FreeHGlobal(row); }
    }

    [Fact]
    public void NativeTypedBlockFlowProtectsPrefixAndRejectsBypass()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var function = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 42),
             new(PortableTypedOperation.EnterBlock, Block: new RuntimeBlockContract([], Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Void, false)),
             new(PortableTypedOperation.Nop), new(PortableTypedOperation.Jump, 4, CompleteBlock: 1), new(PortableTypedOperation.Return)],
            new PortableTypedLexicalLayout(new int[][] { [-1], [-1], [-1,2], [-1,2], [-1] }, [], []),
            RequiresOwnedAuthority: true);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(0, [function],
            AuthorityDigest: new string('0', 64)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(21).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int size) { nint p = Marshal.AllocHGlobal(size); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128 * 8),
                functions = Alloc(128 * 8), sites = Alloc(128 * 8), work = Alloc(1025 * 8);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Run(byte[] candidate)
            {
                Marshal.Copy(candidate, 0, input, candidate.Length);
                Assert.Equal(1L, Invoke("TemporalTypedReadFunctions", Address(input), candidate.Length.ToString(), Address(types), "128", Address(functions), "128", Address(trusted), binding.Length.ToString()));
                Assert.Equal(1L, Invoke("TemporalTypedBuildSites", Address(input), candidate.Length.ToString(), Address(types), Address(functions), Address(sites), "128"));
                return Invoke("TemporalTypedVerifyFlow", Address(input), candidate.Length.ToString(), Address(types), Address(functions), Address(sites), Address(work), "1024");
            }
            Assert.Equal(1L, Run(bytes));
            int bodyOffset = checked((int)Marshal.ReadInt64(sites, 5 * 8));
            int jumpOffset = checked((int)Marshal.ReadInt64(sites, 6 * 8));
            byte[] bad = bytes.ToArray();
            bad[bodyOffset] = 0x12;
            Assert.Equal(0L, Run(bad));
            bad = bytes.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(jumpOffset + 7), uint.MaxValue);
            Assert.Equal(0L, Run(bad));
            bad = bytes.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(jumpOffset + 3), 2);
            Assert.Equal(0L, Run(bad));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeOriginRetirementRejectsSurvivingTemplatesOnExitAndIterationReentry()
    {
        var runtime = NativeRuntime.Value;
        nint bytes = Marshal.AllocHGlobal(16), lexical = Marshal.AllocHGlobal(9 * 8),
            state = Marshal.AllocHGlobal(68 * 8);
        try
        {
            // Path of PC 1: region 1; path of PC 2: activation root.
            byte[] evidence = new byte[16];
            evidence[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(1), 1);
            // Two binding owners: region 1 and activation root.
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(12), uint.MaxValue);
            Marshal.Copy(evidence, 0, bytes, evidence.Length);
            Marshal.Copy(new long[] { 5,0,0, 0,2,1, 5,0,0 }, 0, lexical, 9);
            long Retire(int to, long stackOrigin, long survivingOrigin)
            {
                Marshal.WriteInt64(state, 2);
                Marshal.WriteInt64(state, 8, stackOrigin);
                Marshal.WriteInt64(state, 65 * 8, 1);
                Marshal.WriteInt64(state, 66 * 8, survivingOrigin);
                Marshal.WriteInt64(state, 67 * 8, 123456);
                string[] args = [Address(bytes), Address(lexical), "8", "1", to.ToString(), Address(state), "2"];
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedOriginRetire"], args));
            }
            Assert.Equal(0L, Retire(2, 2, 1)); // old local survives on stack
            Assert.Equal(0L, Retire(2, 1, 2)); // old local survives in root binding
            Assert.Equal(0L, Retire(1, 2, 1)); // iteration reentry
            Assert.Equal(1L, Retire(2, 1, 4098)); // incoming loan is not this local
            Assert.Equal(0L, Marshal.ReadInt64(state, 65 * 8));
            Assert.Equal(4098L, Marshal.ReadInt64(state, 66 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(state, 67 * 8));
        }
        finally { Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(lexical); Marshal.FreeHGlobal(bytes); }
    }

    [Fact]
    public void NativeTypedEffectsReachTransitiveFixedPointAcrossFunctionOrder()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var loan = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
        var none = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Void,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        PortableTypedInstruction Designate() => new(PortableTypedOperation.Designate, 0);
        PortableTypedInstruction Eval() => new(PortableTypedOperation.Evaluate);
        PortableTypedInstruction Ret() => new(PortableTypedOperation.Return);
        PortableTypedInstruction Call(int target) => new(PortableTypedOperation.Call, target);
        PortableTypedFunction[] plan =
        [
            new([], 0, integer, [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 0), Ret()], RequiresOwnedAuthority: true),
            new([loan], 1, none, [Designate(), Eval(), Call(2), Ret()], RequiresOwnedAuthority: true),
            new([loan], 1, none, [Designate(), Eval(), Call(3), Ret()], RequiresOwnedAuthority: true),
            new([loan], 1, none, [Designate(), Eval(), new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 7), new(PortableTypedOperation.Store), Ret()], RequiresOwnedAuthority: true),
            new([loan], 1, integer, [Designate(), Eval(), Eval(), Ret()], RequiresOwnedAuthority: true)
        ];
        var expected = PortableDesignationProvenance.InferModule(plan);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(0, plan, AuthorityDigest: new string('0', 64)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(21).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int size) { nint p = Marshal.AllocHGlobal(size); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128 * 8),
                functions = Alloc(128 * 8), sites = Alloc(128 * 8), flow = Alloc(1024 * 8),
                origins = Alloc(1024 * 8), effects = Alloc(12 * 8);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedReadFunctions", Address(input), bytes.Length.ToString(), Address(types), "128", Address(functions), "128", Address(trusted), binding.Length.ToString()));
            Assert.Equal(1L, Invoke("TemporalTypedBuildSites", Address(input), bytes.Length.ToString(), Address(types), Address(functions), Address(sites), "128"));
            Marshal.WriteInt64(effects, 11 * 8, 123456);
            long Infer(string extent) => Invoke("TemporalTypedInferEffects", Address(input), bytes.Length.ToString(), Address(types), Address(functions), Address(sites), Address(flow), "1024", Address(origins), "1024", Address(effects), extent);
            Assert.Equal(0L, Infer("10"));
            Assert.Equal(1L, Infer("11"));
            for (int fn = 1; fn < plan.Length; fn++)
                Assert.Equal((long)expected[fn].Access[0], Invoke("TemporalTypedEffectGet", Address(effects), fn.ToString(), "0"));
            Assert.Equal(2L, Invoke("TemporalTypedEffectGet", Address(effects), "1", "0"));
            Assert.Equal(1L, Invoke("TemporalTypedEffectGet", Address(effects), "4", "0"));
            Assert.Equal(123456L, Marshal.ReadInt64(effects, 11 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedEffectsInferAll64ConvergentReturnOrigins()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var boolean = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Bool,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var loan = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
        const int alternatives = 64;
        int returnPc = (alternatives - 1) * 5 + 2;
        var body = new List<PortableTypedInstruction>();
        for (int i = 0; i < alternatives - 1; i++)
        {
            int start = body.Count;
            body.Add(new(PortableTypedOperation.Push, LiteralType: boolean, LiteralBits: 1));
            body.Add(new(PortableTypedOperation.BranchFalse, start + 5));
            body.Add(new(PortableTypedOperation.Designate, i));
            body.Add(new(PortableTypedOperation.Evaluate));
            body.Add(new(PortableTypedOperation.Jump, returnPc));
        }
        body.Add(new(PortableTypedOperation.Designate, alternatives - 1));
        body.Add(new(PortableTypedOperation.Evaluate));
        body.Add(new(PortableTypedOperation.Return));
        PortableTypedFunction[] plan =
        [
            new([], 0, integer,
                [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 0),
                 new(PortableTypedOperation.Return)], RequiresOwnedAuthority: true),
            new(Enumerable.Repeat(loan, alternatives).ToArray(), alternatives, loan,
                body.ToArray(), RequiresOwnedAuthority: true)
        ];
        var expected = PortableDesignationProvenance.InferModule(plan);
        Assert.Equal(Enumerable.Range(0, alternatives), expected[1].ReturnArguments);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(0, plan, AuthorityDigest: new string('0', 64)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(21).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int size) { nint p = Marshal.AllocHGlobal(size); buffers.Add(p); return p; }
        try
        {
            const int flowCells = 65536, workCells = 131072, directoryCells = 2048;
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length),
                types = Alloc(directoryCells * 8), functions = Alloc(directoryCells * 8),
                sites = Alloc(directoryCells * 8), flow = Alloc(flowCells * 8),
                origins = Alloc((workCells + 1) * 8), effects = Alloc(128 * 8);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.WriteInt64(origins, workCells * 8, 1234567);
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
            Assert.Equal(1UL, Invoke("TemporalTypedReadFunctions", Addr(input), (ulong)bytes.Length,
                Addr(types), directoryCells, Addr(functions), directoryCells, Addr(trusted), (ulong)binding.Length));
            Assert.Equal(1UL, Invoke("TemporalTypedBuildSites", Addr(input), (ulong)bytes.Length,
                Addr(types), Addr(functions), Addr(sites), directoryCells));
            Assert.Equal(1UL, Invoke("TemporalTypedInferEffects", Addr(input), (ulong)bytes.Length,
                Addr(types), Addr(functions), Addr(sites), Addr(flow), flowCells, Addr(origins), workCells, Addr(effects), 128));
            for (ulong i = 0; i < alternatives; i++)
                Assert.Equal(4UL, Invoke("TemporalTypedEffectGet", Addr(effects), 1, i));
            Assert.Equal(1234567L, Marshal.ReadInt64(origins, workCells * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeWideOriginSetsReachManagedLimitAndRemainCanonical()
    {
        var runtime = NativeRuntime.Value;
        ulong Invoke(string name, params ulong[] args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[name], args.AsSpan());
        const int extent = 8192;
        nint arena = Marshal.AllocHGlobal((extent + 1) * 8);
        try
        {
            ulong address = unchecked((ulong)(nuint)arena);
            Marshal.WriteInt64(arena, extent * 8, 1234567);
            Assert.Equal(1UL, Invoke("TemporalTypedOriginArenaInit", address, extent));
            ulong Union(ulong a, ulong b) => Invoke("TemporalTypedOriginJoinWide", address, a, b);
            ulong set = 4098;
            for (ulong i = 1; i < 64; i++)
            {
                set = Union(set, 4098 + i);
                Assert.NotEqual(0UL, set);
            }
            ulong forward = set;
            Assert.Equal(0UL, Union(set, 4162));
            Assert.Equal(set, Union(set, 4129));
            Assert.Equal(set, Union(4129, set));
            ulong cursor = set;
            for (ulong i = 0; i < 64; i++)
            {
                Assert.Equal(4098 + i, Invoke("TemporalTypedOriginToken", cursor));
                cursor = Invoke("TemporalTypedOriginNext", cursor);
            }
            Assert.Equal(0UL, cursor);
            // Derive an entire wide set; a mixed join retains per-token
            // derivation and reuses the canonical record on repetition.
            ulong derived = Invoke("TemporalTypedOriginDeriveWide", address, set);
            Assert.NotEqual(0UL, derived);
            Assert.Equal(1UL, Invoke("TemporalTypedOriginComponent", derived));
            Assert.Equal(0UL, Invoke("TemporalTypedOriginDeriveWide", address, derived));
            Assert.Equal(0UL, Union(set, derived));
            Assert.Equal(forward, Union(forward, 4098));
            ulong mixed = 4098;
            for (ulong i = 1; i < 8; i++) mixed = Union(mixed, 4098 + i + 16384);
            Assert.NotEqual(0UL, mixed);
            Assert.Equal(1UL, Invoke("TemporalTypedOriginComponent", mixed));
            Assert.Equal(mixed, Union(4098 + 16384 + 7, mixed));
            Assert.Equal(1234567L, Marshal.ReadInt64(arena, extent * 8));
        }
        finally { Marshal.FreeHGlobal(arena); }
    }

    [Fact]
    public void NativeOriginSetsUnionCanonicalAndRetireEveryPossibleLocal()
    {
        var runtime = NativeRuntime.Value;
        long Invoke(string name, params string[] args)
        {
            return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
        }
        long Union(long a, long b) => Invoke("TemporalTypedOriginJoin", a.ToString(), b.ToString());
        long first = Union(4098, 2);
        Assert.Equal(2L + 4098L * 32768, first);
        Assert.Equal(first, Union(2, 4098));
        Assert.Equal(first, Union(first, 4098));
        long four = Union(Union(first, 3), 4099);
        Assert.Equal(2L + (3L << 15) + (4098L << 30) + (4099L << 45), four);
        long derived = 4098L + 16384;
        long mixed = Union(4098, derived);
        Assert.Equal(4098L + (derived << 15), mixed);
        Assert.Equal(mixed, Union(derived, 4098));
        Assert.Equal(mixed, Union(mixed, derived));
        Assert.Equal(0L, Union(four, derived));
        Assert.Equal(0L, Union(four, 4));
        Assert.Equal(0L, Union(1, first));
        Assert.Equal(0L, Union(0, first));
        nint bytes = Marshal.AllocHGlobal(16), lexical = Marshal.AllocHGlobal(9 * 8),
            state = Marshal.AllocHGlobal(67 * 8);
        try
        {
            byte[] evidence = new byte[16];
            evidence[0] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(1), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(12), uint.MaxValue);
            Marshal.Copy(evidence, 0, bytes, evidence.Length);
            Marshal.Copy(new long[] { 5,0,0, 0,2,1, 5,0,0 }, 0, lexical, 9);
            Marshal.Copy(new long[67], 0, state, 67);
            Marshal.WriteInt64(state, 2);
            Marshal.WriteInt64(state, 8, Union(4098, 2 + 16384));
            Marshal.WriteInt64(state, 65 * 8, 1);
            Assert.Equal(0L, Invoke("TemporalTypedOriginRetire", Address(bytes), Address(lexical), "8", "1", "2", Address(state), "2"));
        }
        finally { Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(lexical); Marshal.FreeHGlobal(bytes); }
    }

    [Fact]
    public void NativeTypedReturnOriginsSubstituteAndPropagateAcrossCalls()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var loan = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 1);
        PortableTypedInstruction Designate(int index) => new(PortableTypedOperation.Designate, index);
        PortableTypedInstruction Eval() => new(PortableTypedOperation.Evaluate);
        PortableTypedInstruction Ret() => new(PortableTypedOperation.Return);
        PortableTypedFunction[] plan =
        [
            new([], 0, integer, [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 0), Ret()], RequiresOwnedAuthority: true),
            new([loan, loan, integer], 3, loan,
                [Designate(0), Eval(), Designate(1), Eval(), Designate(2), Eval(), new(PortableTypedOperation.Call, 2), Ret()], RequiresOwnedAuthority: true),
            new([loan, loan, integer], 3, loan,
                [Designate(2), Eval(), new(PortableTypedOperation.BranchFalse, 6), Designate(0), Eval(), new(PortableTypedOperation.Jump, 8), Designate(1), Eval(), Ret()], RequiresOwnedAuthority: true)
        ];
        var expected = PortableDesignationProvenance.InferModule(plan);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(0, plan, AuthorityDigest: new string('0', 64)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(21).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int size) { nint p = Marshal.AllocHGlobal(size); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128 * 8),
                functions = Alloc(128 * 8), sites = Alloc(128 * 8), flow = Alloc(1024 * 8),
                origins = Alloc(1024 * 8), effects = Alloc(12 * 8);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedReadFunctions", Address(input), bytes.Length.ToString(), Address(types), "128", Address(functions), "128", Address(trusted), binding.Length.ToString()));
            Assert.Equal(1L, Invoke("TemporalTypedBuildSites", Address(input), bytes.Length.ToString(), Address(types), Address(functions), Address(sites), "128"));
            Assert.Equal(1L, Invoke("TemporalTypedInferEffects", Address(input), bytes.Length.ToString(), Address(types), Address(functions), Address(sites), Address(flow), "1024", Address(origins), "1024", Address(effects), "11"));
            for (int fn = 1; fn < plan.Length; fn++)
            for (int arg = 0; arg < 3; arg++)
            {
                long flags = (long)expected[fn].Access[arg] | (expected[fn].ReturnArguments.Contains(arg) ? 4L : 0L);
                Assert.Equal(flags, Invoke("TemporalTypedEffectGet", Address(effects), fn.ToString(), arg.ToString()));
            }
            // Replace one forwarded loan with the address of its local
            // argument binding: the type check rejects the deeper designation.
            // Lifetime escape at a type-compatible return is covered by the
            // independent origin retirement test and managed verifier.
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedStepProjectionRejectsUnknownOrUncommittedOutcomes()
    {
        var runtime = NativeRuntime.Value;
        long Invoke(string name, params long[] args)
        {
            return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
        }
        long Kind(long status, long depth) => Invoke("TemporalTypedStepEventKind", status, depth);
        long Phase(long kind, long denialPhase) => Invoke("TemporalTypedStepPhase", kind, denialPhase);
        Assert.Equal(new long[] { 0, 1, 5, 2, 3, 0, 6, 0 },
            Enumerable.Range(0, 8).Select(status => Kind(status, 1)).ToArray());
        Assert.Equal(4L, Kind(4, 0));
        Assert.Equal(0L, Kind(1, 0));
        Assert.Equal(0L, Kind(3, 0));
        Assert.Equal(0L, Kind(2, 129));
        Assert.Equal(0L, Kind(long.MaxValue, 1));
        Assert.Equal(new long[] { 0, 1, 1, 1, 2, 3, 4, 0 },
            Enumerable.Range(0, 8).Select(kind => Phase(kind, 4)).ToArray());
        Assert.Equal(3L, Phase(6, 3));
        Assert.Equal(0L, Phase(6, 5));
        Assert.Equal(new long[] { 0, 1, 1, 0, 1, 0, 0 },
            Enumerable.Range(0, 7).Select(status => Invoke("TemporalTypedPipeOutcomeValid", status)).ToArray());
        Assert.Equal(new long[] { 0, 1, 1, 1, 1, 0, 0 },
            Enumerable.Range(0, 7).Select(status => Invoke("TemporalTypedMediumOutcomeValid", status)).ToArray());
    }

    [Fact]
    public void NativeTypedIndividualsSeparateIdentityStorageTypeAndLifetime()
    {
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(23 * 8), output = Marshal.AllocHGlobal(8);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Create(long region, long binding, long key, long bits) =>
                Invoke("TemporalTypedIndividualCreate", Address(arena), "0", "1", region.ToString(), binding.ToString(), key.ToString(), bits.ToString());
            long Read(long identity, long key, string context = "0", string activation = "1") =>
                Invoke("TemporalTypedIndividualRead", Address(arena), context, activation, identity.ToString(), key.ToString(), Address(output));
            long Write(long identity, long key, long bits) =>
                Invoke("TemporalTypedIndividualWrite", Address(arena), "0", "1", identity.ToString(), key.ToString(), bits.ToString());
            Marshal.WriteInt64(arena, 22 * 8, 123456);
            Assert.Equal(1L, Invoke("TemporalTypedIndividualInit", Address(arena), "22", "0", "3"));
            Assert.Equal(1L, Create(1, 0, 5, 255)); // signed byte canonicalizes to -1
            Assert.Equal(1L, Read(1, 5));
            Assert.Equal(-1L, Marshal.ReadInt64(output));
            Assert.Equal(0L, Read(1, 5, activation: "2"));
            Assert.Equal(0L, Read(1, 5, context: "1"));
            Assert.Equal(0L, Read(1, 4));
            Assert.Equal(0L, Create(2, 0, 5, 0)); // live binding cannot be initialized again
            Assert.Equal(2L, Create(0, 1, 65536 + 5, 1)); // local designation content
            Assert.Equal(3L, Create(0, 2, 1024 + 11, 7)); // readonly
            Assert.Equal(0L, Write(3, 1024 + 11, 9));
            Assert.Equal(0L, Create(0, 3, 11, 3)); // capacity
            long AllocateStatus(long binding) => Invoke("TemporalTypedIndividualAllocateStatus",
                Address(arena), "0", "1", "0", binding.ToString(), "11", "3", "11");
            Assert.Equal(2L, AllocateStatus(3)); // valid fresh binding, no free row
            Assert.Equal(0L, AllocateStatus(0)); // duplicate binding takes precedence over capacity
            Assert.Equal(3L, Marshal.ReadInt64(arena, 3 * 8));
            Marshal.WriteInt64(arena, 3 * 8, -1);
            Assert.Equal(0L, AllocateStatus(3)); // identity overflow is not a guest quota
            Marshal.WriteInt64(arena, 3 * 8, 3);
            Assert.Equal(1L, Invoke("TemporalTypedIndividualRetire", Address(arena), "0", "1", "1", "0"));
            Assert.Equal(0L, Read(1, 5));
            Assert.Equal(0L, Read(2, 65536 + 5)); // stale nested designation
            Assert.Equal(4L, Create(2, 0, 5, 12)); // same physical row, new identity
            Assert.Equal(0L, Read(1, 5));
            Assert.Equal(1L, Write(4, 5, 128));
            Assert.Equal(1L, Read(4, 5));
            Assert.Equal(-128L, Marshal.ReadInt64(output));
            Assert.Equal(3L, Invoke("TemporalTypedIndividualRetire", Address(arena), "0", "1", "0", "1"));
            Assert.Equal(123456L, Marshal.ReadInt64(arena, 22 * 8));
        }
        finally { Marshal.FreeHGlobal(output); Marshal.FreeHGlobal(arena); }
    }

    [Fact]
    public void NativeTypedLoansPreserveOwnerLineageAndAttenuation()
    {
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(28 * 8), ledger = Marshal.AllocHGlobal(33 * 8), output = Marshal.AllocHGlobal(8);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Enter(int caller, int borrower, int mask, int ceiling = 3) =>
                Invoke("TemporalTypedLoanEnter", Address(arena), Address(ledger), "1", caller.ToString(), borrower.ToString(), "1", "11", mask.ToString(), "0", "0", ceiling.ToString());
            long Read(int activation, int identity = 1, int key = 11) =>
                Invoke("TemporalTypedAccessRead", Address(arena), Address(ledger), "1", activation.ToString(), identity.ToString(), key.ToString(), Address(output));
            long Write(int activation, int bits) =>
                Invoke("TemporalTypedAccessWrite", Address(arena), Address(ledger), "1", activation.ToString(), "1", "11", bits.ToString());
            Assert.Equal(1L, Invoke("TemporalTypedIndividualInit", Address(arena), "28", "1", "4"));
            Marshal.WriteInt64(ledger, 32 * 8, 123456);
            Assert.Equal(1L, Invoke("TemporalTypedLoanInit", Address(ledger), "32", "1", "4"));
            Assert.Equal(1L, Invoke("TemporalTypedIndividualCreate", Address(arena), "1", "1", "0", "0", "11", "42"));
            Assert.Equal(0L, Read(2));
            Assert.Equal(0L, Enter(1, 2, 2, 1));
            Assert.Equal(1L, Enter(1, 2, 1));
            Assert.Equal(1L, Read(2));
            Assert.Equal(42L, Marshal.ReadInt64(output));
            Assert.Equal(0L, Write(2, 99));
            long Authority(int activation, int identity, int key, int mask) =>
                Invoke("TemporalTypedAccessAuthorityStatus", Address(arena), Address(ledger), "1",
                    activation.ToString(), identity.ToString(), key.ToString(), mask.ToString(), "0");
            Assert.Equal(1L, Authority(2, 1, 11, 0)); // resoluble without write
            Assert.Equal(1L, Authority(2, 1, 11, 1));
            Assert.Equal(6L, Authority(2, 1, 11, 2));
            Assert.Equal(0L, Authority(2, 1, 10, 2)); // exact-type mismatch
            Assert.Equal(0L, Authority(2, 999, 11, 2)); // nonexistent identity
            Assert.Equal(0L, Authority(4, 1, 11, 2)); // no valid lineage
            Assert.Equal(6L, Invoke("TemporalTypedAccessWriteStatus", Address(arena), Address(ledger),
                "1", "2", "1", "11", "99"));
            Assert.Equal(1L, Read(1));
            Assert.Equal(42L, Marshal.ReadInt64(output)); // denial has no mutation
            Assert.Equal(0L, Enter(2, 3, 2));
            Assert.Equal(2L, Enter(2, 3, 1));
            Assert.Equal(1L, Read(3));
            Assert.Equal(0L, Read(4));
            Assert.Equal(2L, Invoke("TemporalTypedAccessCreate", Address(arena), Address(ledger), "1", "2", "0", "0", "65547", "1"));
            Assert.Equal(1L, Read(2, 2, 65547));
            Assert.Equal(1L, Marshal.ReadInt64(output));
            Assert.Equal(2L, Invoke("TemporalTypedLoanClose", Address(ledger), "1", "2"));
            Assert.Equal(0L, Authority(3, 1, 11, 1)); // retired lineage is not a proven rights denial
            Assert.Equal(0L, Read(3));
            Assert.Equal(0L, Read(2, 2, 65547));
            Assert.Equal(3L, Enter(1, 4, 3));
            Assert.Equal(1L, Write(4, 99));
            Assert.Equal(1L, Read(1));
            Assert.Equal(99L, Marshal.ReadInt64(output));
            Assert.Equal(1L, Invoke("TemporalTypedIndividualRetire", Address(arena), "1", "1", "0", "1"));
            Assert.Equal(0L, Read(4));
            Assert.Equal(123456L, Marshal.ReadInt64(ledger, 32 * 8));
        }
        finally { Marshal.FreeHGlobal(output); Marshal.FreeHGlobal(ledger); Marshal.FreeHGlobal(arena); }
    }

    [Fact]
    public void NativeTypedActivationCallAndReturnPreserveBorrowedIdentity()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint frames = Alloc(17), arena = Alloc(28), ledger = Alloc(32), args = Alloc(10), output = Alloc(2);
            long Invoke(string name, params string[] operands)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], operands));
            }
            long Call(int target, long site, int count) =>
                Invoke("TemporalTypedActivationCall", Address(frames), Address(arena), Address(ledger), "0", "0", "0",
                    target.ToString(), site.ToString(), Address(args), count.ToString(), "7", "0");
            long Return(int key, int bits) =>
                Invoke("TemporalTypedActivationReturn", Address(frames), Address(arena), Address(ledger), "0", key.ToString(), bits.ToString(), Address(output));
            Assert.Equal(1L, Invoke("TemporalTypedActivationInit", Address(frames), "17", "1", "3"));
            Assert.Equal(1L, Invoke("TemporalTypedIndividualInit", Address(arena), "28", "1", "4"));
            Assert.Equal(1L, Invoke("TemporalTypedLoanInit", Address(ledger), "32", "1", "4"));
            Assert.Equal(1L, Call(0, uint.MaxValue, 0));
            Assert.Equal(1L, Invoke("TemporalTypedIndividualCreate", Address(arena), "1", "1", "0", "0", "11", "42"));
            // Second argument is an invalid loan. Do not publish a child.
            Marshal.Copy(new long[] { 65547,1,1,1,0, 65547,999,1,1,0 }, 0, args, 10);
            Assert.Equal(0L, Call(1, 3, 2));
            Assert.Equal(1L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 7 * 8)); // parent's PC
            Assert.Equal(0L, Marshal.ReadInt64(ledger, 3 * 8));
            long CallStatus(int target, long site, int count) =>
                Invoke("TemporalTypedActivationCallStatus", Address(frames), Address(arena), Address(ledger), "0", "0", "0",
                    target.ToString(), site.ToString(), Address(args), count.ToString(), "7", "0");
            Assert.Equal(0L, CallStatus(1, 3, 2)); // unresolved second argument
            Marshal.WriteInt64(arena, 2 * 8, 1);
            Assert.Equal(2L, CallStatus(1, 3, 1)); // valid argument, no available binding row
            Assert.Equal(1L, Marshal.ReadInt64(frames, 4 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(ledger, 3 * 8));
            Marshal.WriteInt64(arena, 2 * 8, 4);
            Assert.Equal(2L, Call(1, 3, 1));
            Assert.Equal(2L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(7L, Marshal.ReadInt64(frames, 7 * 8));
            Assert.Equal(2L, Invoke("TemporalTypedIndividualBinding", Address(arena), "1", "2", "0", "0"));
            // The child can resolve/read the incoming loan but cannot amplify it.
            Marshal.Copy(new long[] { 65547,1,2,2,0 }, 0, args, 5);
            Assert.Equal(6L, CallStatus(2, 4, 1));
            Assert.Equal(2L, Marshal.ReadInt64(frames, 4 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(ledger, 3 * 8));
            Marshal.Copy(new long[] { 65547,1,1,1,0 }, 0, args, 5);
            Marshal.WriteInt64(ledger, 2 * 8, 1);
            Assert.Equal(2L, CallStatus(2, 4, 1)); // only loan row already occupied
            Assert.Equal(2L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(2L, Marshal.ReadInt64(frames, 4 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(ledger, 3 * 8));
            Marshal.WriteInt64(ledger, 2 * 8, 4);
            // Child-owned parameter binding may not escape as its own identity.
            Assert.Equal(0L, Return(65547, 2));
            Assert.Equal(2L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(1L, Return(65547, 1));
            Assert.Equal(65547L, Marshal.ReadInt64(output));
            Assert.Equal(1L, Marshal.ReadInt64(output, 8));
            Assert.Equal(1L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(0L, Invoke("TemporalTypedIndividualBinding", Address(arena), "1", "2", "0", "0"));
            Assert.Equal(1L, Return(11, 42));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 3 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedScopeReentryRetiresOnlyExitedIndividualsAndRenewsOrdinals()
    {
        var runtime = NativeRuntime.Value;
        nint bytes = Marshal.AllocHGlobal(64), function = Marshal.AllocHGlobal(8 * 8),
            scope = Marshal.AllocHGlobal(385 * 8), arena = Marshal.AllocHGlobal(28 * 8);
        try
        {
            // Static regions 1 (iteration) and 2 (nested); path sequence
            // root, [1], [1,2], [1], root. Two bindings: root and region 1.
            byte[] evidence = new byte[64];
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(8), uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(16), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(20), 1);
            evidence[24] = 0;
            evidence[25] = 1; BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(26), 1);
            evidence[30] = 2; BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(31), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(35), 2);
            evidence[39] = 1; BinaryPrimitives.WriteUInt32LittleEndian(evidence.AsSpan(40), 1);
            evidence[44] = 0;
            Marshal.Copy(evidence, 0, bytes, evidence.Length);
            Marshal.Copy(new long[] { 0,2,0,0,5,0,8,45 }, 0, function, 8);
            long Invoke(string name, params string[] operands)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], operands));
            }
            long Transition(int from, int to) => Invoke("TemporalTypedScopeTransition", Address(bytes), Address(function),
                from.ToString(), to.ToString(), Address(scope), Address(arena), "1", "1");
            long Resolve(long region) => Invoke("TemporalTypedScopeResolve", Address(scope), "1", region.ToString());
            long Create(long region, int binding) => Invoke("TemporalTypedIndividualCreate", Address(arena), "1", "1",
                region.ToString(), binding.ToString(), "11", "42");
            long Binding(long region, int binding) => Invoke("TemporalTypedIndividualBinding", Address(arena), "1", "1",
                region.ToString(), binding.ToString());
            Marshal.Copy(new long[384], 0, scope, 384);
            Marshal.WriteInt64(scope, 1); // same initialized header as ScopeInit
            Marshal.WriteInt64(scope, 384 * 8, 123456);
            Assert.Equal(1L, Invoke("TemporalTypedIndividualInit", Address(arena), "28", "1", "4"));
            Assert.Equal(1L, Create(0, 0));
            Assert.Equal(1L, Transition(0, 1));
            Assert.Equal(2L, Resolve(1)); // encoded ordinal + 1
            Assert.Equal(2L, Create(1, 1));
            Assert.Equal(1L, Transition(1, 2));
            Assert.Equal(3L, Resolve(2));
            Assert.Equal(3L, Create(2, 2));
            Assert.Equal(1L, Transition(2, 1)); // iteration reentry retires both
            Assert.Equal(0L, Binding(1, 1));
            Assert.Equal(0L, Binding(2, 2));
            Assert.Equal(4L, Resolve(1));
            Assert.Equal(4L, Create(3, 1));
            Assert.Equal(1L, Binding(0, 0));
            Assert.Equal(1L, Transition(1, 4));
            Assert.Equal(0L, Binding(3, 1));
            Assert.Equal(1L, Binding(0, 0));
            Assert.Equal(0L, Resolve(1));
            Assert.Equal(123456L, Marshal.ReadInt64(scope, 384 * 8));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(scope); Marshal.FreeHGlobal(function); Marshal.FreeHGlobal(bytes); }
    }

    [Fact]
    public void NativeTypedBlockConversionsAndPowerMatchScalarKernel()
    {
        var runtime = NativeRuntime.Value;
        nint wire = Marshal.AllocHGlobal(32), keys = Marshal.AllocHGlobal(65 * 8), values = Marshal.AllocHGlobal(65 * 8);
        try
        {
            long Invoke(string name, params string[] operands)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], operands));
            }
            byte[] block = [2, 2,0,0,0, 7,4, 0,1];
            Marshal.Copy(block, 0, wire, block.Length);
            Marshal.Copy(new long[] { 0,11,11,11 }, 0, keys, 4);
            Marshal.Copy(new long[] { 0,42,12,256 }, 0, values, 4);
            long Enter() => Invoke("TemporalTypedBlockEnter", Address(wire), "0", Address(keys), Address(values), "3", "1");
            Assert.Equal(2L, Enter());
            Assert.Equal(11L, Marshal.ReadInt64(keys, 16));
            Assert.Equal(256L, Marshal.ReadInt64(values, 24));
            Marshal.WriteByte(wire, 8, 0);
            Assert.Equal(1L, Enter());
            Assert.Equal(42L, Marshal.ReadInt64(values, 8));
            Assert.Equal(7L, Marshal.ReadInt64(keys, 16));
            Assert.Equal(4L, Marshal.ReadInt64(keys, 24));
            Assert.Equal(0L, Marshal.ReadInt64(values, 24));
            Assert.Equal(1024L, Invoke("TemporalTypedPower", "2", "10"));
            Assert.Equal(1L, Invoke("TemporalTypedPower", "0", "0"));
            Assert.Equal(0L, Invoke("TemporalTypedPower", "2", "64"));
            byte[] select = new byte[33];
            select[0] = 11;
            BinaryPrimitives.WriteUInt32LittleEndian(select.AsSpan(1), 9);
            BinaryPrimitives.WriteUInt32LittleEndian(select.AsSpan(5), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(select.AsSpan(9), 42);
            BinaryPrimitives.WriteUInt32LittleEndian(select.AsSpan(17), 3);
            Marshal.Copy(select, 0, wire, 21);
            Assert.Equal(3L, Invoke("TemporalTypedSelect", Address(wire), "0", "42"));
            Assert.Equal(9L, Invoke("TemporalTypedSelect", Address(wire), "0", "43"));
        }
        finally { Marshal.FreeHGlobal(values); Marshal.FreeHGlobal(keys); Marshal.FreeHGlobal(wire); }
    }

    [Fact]
    public void NativeTypedScalarPipeKernelPreservesFifoCausalityAndExactRelations()
    {
        var runtime = NativeRuntime.Value;
        nint relations = Marshal.AllocHGlobal(6 * 8), queue = Marshal.AllocHGlobal(34 * 8),
            output = Marshal.AllocHGlobal(4 * 8);
        try
        {
            long Invoke(string name, params string[] operands)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], operands));
            }
            long Init() => Invoke("TemporalTypedPipeInit", Address(queue), "33", "3", "4", Address(relations), "2", "6");
            long Send(int from, int to, int type, long bits, long clock, long commit) =>
                Invoke("TemporalTypedPipeSend", Address(queue), Address(relations), "2", from.ToString(),
                    to.ToString(), type.ToString(), bits.ToString(), clock.ToString(), commit.ToString());
            long Receive(int from, int to, int type, string clock, long commit, int extent = 3) =>
                Invoke("TemporalTypedPipeReceive", Address(queue), Address(relations), "2", from.ToString(),
                    to.ToString(), type.ToString(), clock, commit.ToString(), Address(output), extent.ToString());
            Marshal.Copy(new long[] { 1,2,4, 1,2,11 }, 0, relations, 6);
            Marshal.WriteInt64(queue, 123456);
            Assert.Equal(0L, Init()); // duplicate endpoint pair
            Assert.Equal(123456L, Marshal.ReadInt64(queue));
            Marshal.Copy(new long[] { 1,2,4, 3,2,11 }, 0, relations, 6);
            Marshal.WriteInt64(queue, 33 * 8, 123456);
            Assert.Equal(1L, Init());
            Marshal.Copy(new long[] { 123,456,789,123456 }, 0, output, 4);
            Assert.Equal(2L, Receive(1,2,4,"5",1));
            Assert.Equal(123L, Marshal.ReadInt64(output));
            Assert.Equal(0L, Send(2,1,4,1,1,1));
            Assert.Equal(0L, Send(1,2,11,1,1,1));
            Assert.Equal(0L, Send(1,2,65540,1,1,1));
            Assert.Equal(1L, Send(1,2,4,300,7,2));
            Assert.Equal(1L, Send(3,2,11,99,3,3));
            Assert.Equal(1L, Send(1,2,4,22,8,4));
            Assert.Equal(0L, Send(1,2,4,23,9,4)); // reused send commit
            Assert.Equal(0L, Receive(1,2,4,"5",2)); // cannot precede send
            Assert.Equal(0L, Receive(1,2,4,"0xFFFFFFFFFFFFFFFF",5));
            Assert.Equal(0L, Receive(1,2,4,"5",5,2));
            Assert.Equal(123L, Marshal.ReadInt64(output));
            Assert.Equal(1L, Receive(1,2,4,"5",5));
            Assert.Equal(44L, Marshal.ReadInt64(output)); // canonical byte
            Assert.Equal(8L, Marshal.ReadInt64(output, 8));
            Assert.Equal(2L, Marshal.ReadInt64(output, 16));
            Assert.Equal(1L, Receive(1,2,4,"8",6));
            Assert.Equal(22L, Marshal.ReadInt64(output));
            Assert.Equal(9L, Marshal.ReadInt64(output, 8));
            Assert.Equal(4L, Marshal.ReadInt64(output, 16));
            Assert.Equal(2L, Receive(1,2,4,"9",7));
            Assert.Equal(1L, Receive(3,2,11,"9",8));
            Assert.Equal(99L, Marshal.ReadInt64(output));
            Assert.Equal(10L, Marshal.ReadInt64(output, 8));
            Assert.Equal(3L, Marshal.ReadInt64(output, 16));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 3 * 8));
            Assert.Equal(1L, Send(1,2,4,7,10,9));
            Assert.Equal(1L, Send(1,2,4,8,11,10));
            Assert.Equal(1L, Send(3,2,11,101,12,11));
            Assert.Equal(1L, Send(1,2,4,9,13,12));
            Assert.Equal(4L, Marshal.ReadInt64(queue, 3 * 8));
            Assert.Equal(0L, Send(1,2,4,10,14,13)); // all pending slots occupied
            Assert.Equal(12L, Marshal.ReadInt64(queue, 4 * 8));
            Assert.Equal(1L, Receive(1,2,4,"10",13));
            Assert.Equal(7L, Marshal.ReadInt64(output));
            Assert.Equal(9L, Marshal.ReadInt64(output, 16));
            // Removing the head swapped commit 12 ahead of commit 10.
            Assert.Equal(12L, Marshal.ReadInt64(queue, (5 + 6) * 8));
            Assert.Equal(1L, Send(1,2,4,10,14,14)); // reused physical slot
            Assert.Equal(1L, Receive(1,2,4,"11",15));
            Assert.Equal(8L, Marshal.ReadInt64(output));
            Assert.Equal(10L, Marshal.ReadInt64(output, 16));
            Assert.Equal(1L, Receive(1,2,4,"12",16));
            Assert.Equal(9L, Marshal.ReadInt64(output));
            Assert.Equal(12L, Marshal.ReadInt64(output, 16));
            Assert.Equal(1L, Receive(1,2,4,"13",17));
            Assert.Equal(10L, Marshal.ReadInt64(output));
            Assert.Equal(14L, Marshal.ReadInt64(output, 16));
            Assert.Equal(1L, Receive(3,2,11,"15",18));
            Assert.Equal(101L, Marshal.ReadInt64(output));
            Assert.Equal(11L, Marshal.ReadInt64(output, 16));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 3 * 8));
            Assert.Equal(14L, Marshal.ReadInt64(queue, 4 * 8));
            Assert.Equal(0L, Send(1,2,4,11,15,14)); // empty does not reset watermark
            for (int i = 5; i < 33; i++) Assert.Equal(0L, Marshal.ReadInt64(queue, i * 8));
            // Both admitted scalar edges target context 2. Closing the
            // source 1 cannot discard its committed outbound messages.
            Assert.Equal(1L, Send(1,2,4,11,20,20));
            Assert.Equal(1L, Send(3,2,11,99,21,21));
            Assert.Equal(1L, Send(1,2,4,12,22,22));
            long Close(int destination) => Invoke("TemporalTypedPipeCloseDestination", Address(queue), destination.ToString());
            Assert.Equal(0L, Close(1));
            Assert.Equal(3L, Marshal.ReadInt64(queue, 3 * 8));
            Assert.Equal(3L, Close(2));
            Assert.Equal(0L, Close(2));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 3 * 8));
            Assert.Equal(22L, Marshal.ReadInt64(queue, 4 * 8));
            for (int i = 5; i < 33; i++) Assert.Equal(0L, Marshal.ReadInt64(queue, i * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(output, 24));
            Assert.Equal(123456L, Marshal.ReadInt64(queue, 33 * 8));
        }
        finally { Marshal.FreeHGlobal(output); Marshal.FreeHGlobal(queue); Marshal.FreeHGlobal(relations); }
    }

    [Fact]
    public void NativeTypedBatchPreflightProjectsCanonicalProcessRelationsWithoutOwnedAdmission()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var sender = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 73),
             new(PortableTypedOperation.Send, 1), new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 0),
             new(PortableTypedOperation.Return)]);
        var receiver = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Receive, 0), new(PortableTypedOperation.Return)]);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [sender, receiver],
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)], [new(0, 1)])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int size) { nint p = Marshal.AllocHGlobal(size); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128 * 8),
                functions = Alloc(20 * 8), topology = Alloc(9 * 8), relations = Alloc(4 * 8);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            long Invoke(string name, params string[] operands)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], operands));
            }
            long Read(int length, int relationExtent = 3) => Invoke("TemporalTypedReadBatch", Address(input), length.ToString(),
                Address(types), "128", Address(functions), "19", Address(topology), "8",
                Address(relations), relationExtent.ToString(), Address(trusted), binding.Length.ToString());
            Marshal.WriteInt64(functions, 19 * 8, 123456);
            Marshal.WriteInt64(topology, 8 * 8, 123456);
            Marshal.WriteInt64(relations, 3 * 8, 123456);
            Assert.Equal(1L, Read(bytes.Length));
            Assert.Equal(2L, Marshal.ReadInt64(topology));
            Assert.Equal(1L, Marshal.ReadInt64(topology, 8));
            Assert.Equal(0L, Marshal.ReadInt64(topology, 4 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(topology, 7 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(relations));
            Assert.Equal(2L, Marshal.ReadInt64(relations, 8));
            Assert.Equal((long)(byte)Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64, Marshal.ReadInt64(relations, 16));
            int trailer = checked((int)Marshal.ReadInt64(functions, 18 * 8));
            int edge = trailer + 12 + 4 + "Producer".Length + 4 + 4 + "Consumer".Length + 4 + 8;
            Assert.Equal(0L, Invoke("TemporalTypedReadPrefix", Address(input), bytes.Length.ToString(), Address(types), "128"));
            Assert.Equal(0L, Read(bytes.Length - 1));
            Assert.Equal(0L, Read(bytes.Length, 2));
            void RejectMutation(int offset, byte value)
            {
                Marshal.WriteByte(input, offset, value);
                Assert.Equal(0L, Read(bytes.Length));
                Assert.Equal(0L, Marshal.ReadInt64(topology));
                Marshal.WriteByte(input, offset, bytes[offset]);
            }
            RejectMutation(4, 0); // entry must be NoEntry
            RejectMutation(trailer, 1); // imports
            RejectMutation(trailer + 16, (byte)'!'); // invalid process name
            RejectMutation(edge + 4, 0); // self relation
            RejectMutation(edge + 9, 1); // common-medium binder unsupported
            RejectMutation(bytes.Length - 1, (byte)(bytes[^1] ^ 1));
            Assert.Equal(1L, Read(bytes.Length));
            Assert.Equal(123456L, Marshal.ReadInt64(functions, 19 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(topology, 8 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(relations, 3 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedBatchRelationsFollowRootAuthorityThroughCallsAndCycles()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        var producer = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Call, 2), new(PortableTypedOperation.Return)]);
        var consumer = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Receive, 0), new(PortableTypedOperation.Return)]);
        var helper = new PortableTypedFunction([], 0, integer,
            [Push(73), new(PortableTypedOperation.Send, 1), Push(0), new(PortableTypedOperation.Return)]);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [producer, consumer, helper],
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)], [new(0, 1)])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int size) { nint p = Marshal.AllocHGlobal(size); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128 * 8),
                functions = Alloc(28 * 8), topology = Alloc(8 * 8), relations = Alloc(3 * 8),
                sites = Alloc(14 * 8), work = Alloc(7 * 8);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Check(int extent = 6)
            {
                string[] args = [Address(input), bytes.Length.ToString(), Address(types), "128",
                    Address(functions), "27", Address(topology), "8", Address(relations), "3",
                    Address(trusted), binding.Length.ToString(), Address(sites), "13", Address(work), extent.ToString()];
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCheckBatchRelations"], args));
            }
            Marshal.WriteInt64(work, 6 * 8, 123456);
            Marshal.WriteInt64(sites, 13 * 8, 123456);
            Assert.Equal(1L, Check());
            int Site(int fn, int pc) => checked((int)Marshal.ReadInt64(sites,
                checked((int)((5 + Marshal.ReadInt64(sites, (2 + fn) * 8) + pc) * 8))));
            int send = Site(2, 1), call = Site(0, 0), receive = Site(1, 0);
            int consumerName = checked((int)Marshal.ReadInt64(topology, 5 * 8));
            int consumerRoot = consumerName + "Consumer".Length;
            void Mutate(int offset, byte value, long expected)
            {
                Marshal.WriteByte(input, offset, value);
                Assert.Equal(expected, Check());
                Marshal.WriteByte(input, offset, bytes[offset]);
            }
            Mutate(send + 3, 0, 0); // self send inside helper
            Mutate(send + 7, 4, 0); // mismatched payload primitive
            Mutate(receive + 3, 1, 0); // self receive
            Mutate(consumerRoot, 0, 0); // same function, different root authority
            Mutate(call + 1, 0, 1); // cycle terminates; relation-only proof, not execution
            Mutate(call + 1, 1, 0); // producer cannot receive consumer's relation
            Assert.Equal(0L, Check(5));
            Assert.Equal(1L, Check());
            Assert.Equal(123456L, Marshal.ReadInt64(work, 6 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(sites, 13 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeTypedBatchSemanticsRejectContextualPipeContentAndInvalidOperandFlow(bool nonblocking)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        var sender = new PortableTypedFunction([integer], 0, integer,
            [Push(73), new(PortableTypedOperation.Initialize, 0), new(PortableTypedOperation.Designate, 0),
             new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Send, 1), Push(0), new(PortableTypedOperation.Return)]);
        var receiver = new PortableTypedFunction([], 0, integer, nonblocking
            ? [new(PortableTypedOperation.TryReceive, 0), new(PortableTypedOperation.Stack, Opcode: 0x12), new(PortableTypedOperation.Return)]
            : [new(PortableTypedOperation.Receive, 0), new(PortableTypedOperation.Return)]);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [sender, receiver],
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)], [new(0, 1)])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128),
                functions = Alloc(19), topology = Alloc(8), relations = Alloc(3), sites = Alloc(32),
                work = Alloc(5), flow = Alloc(1025), origins = Alloc(1025), effects = Alloc(33);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            string[] common = [Address(input), bytes.Length.ToString(), Address(types), "128",
                Address(functions), "19", Address(topology), "8", Address(relations), "3",
                Address(trusted), binding.Length.ToString(), Address(sites), "32", Address(work), "4"];
            long Relations() => Invoke("TemporalTypedCheckBatchRelations", common);
            long Verify(string flowExtent = "1024", string originExtent = "1024") =>
                Invoke("TemporalTypedCheckBatchSemantics", [.. common, Address(flow), flowExtent,
                    Address(origins), originExtent, Address(effects), "32"]);
            Marshal.WriteInt64(work, 4 * 8, 123456);
            Marshal.WriteInt64(flow, 1024 * 8, 123456);
            Marshal.WriteInt64(origins, 1024 * 8, 123456);
            Marshal.WriteInt64(effects, 32 * 8, 123456);
            Assert.Equal(1L, Verify());
            int Site(int fn, int pc) => checked((int)Marshal.ReadInt64(sites,
                checked((int)((4 + Marshal.ReadInt64(sites, (2 + fn) * 8) + pc) * 8))));
            int eval = Site(0, 3), receive = Site(1, 0);
            nint digest = Alloc(4), hashScratch = Alloc(352), receipt = Alloc(1);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Admit() => Invoke("TemporalTypedAdmitBatch", [Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", .. common.Skip(2), Address(flow), "1024", Address(origins), "1024",
                Address(effects), "32", Address(receipt)]);
            Marshal.WriteByte(digest, 0, (byte)(Marshal.ReadByte(digest) ^ 1));
            Assert.Equal(0L, Admit());
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Marshal.WriteByte(digest, 0, (byte)(Marshal.ReadByte(digest) ^ 1));
            Assert.Equal(1L, Admit());
            Assert.Equal(2L, Marshal.ReadInt64(receipt));
            // Exercise independently admitted roots and the shared ordinary dispatcher.
            nint queue = Alloc(19), senderFrames = Alloc(9), receiverFrames = Alloc(9),
                senderArena = Alloc(10), receiverArena = Alloc(10), senderLoans = Alloc(11), receiverLoans = Alloc(11),
                senderOperands = Alloc(514), receiverOperands = Alloc(514), pipeOutput = Alloc(7);
            Assert.Equal(1L, Invoke("TemporalTypedPipeInit", Address(queue), "19", "2", "2", Address(relations), "1", "3"));
            void Start(nint frames, nint arena, nint loans, nint operands, int context, int fn)
            {
                Assert.Equal(1L, Invoke("TemporalTypedActivationInit", Address(frames), "9", context.ToString(), "1"));
                Assert.Equal(1L, Invoke("TemporalTypedIndividualInit", Address(arena), "10", context.ToString(), "1"));
                Assert.Equal(1L, Invoke("TemporalTypedLoanInit", Address(loans), "11", context.ToString(), "1"));
                long Root() => Invoke("TemporalTypedStartBatchRoot", Address(receipt), Address(input), Address(types),
                    Address(functions), Address(topology), Address(frames), Address(arena), Address(loans), Address(operands), "514");
                Assert.Equal(1L, Root());
                Assert.Equal((long)fn, Marshal.ReadInt64(frames, 6 * 8));
                Assert.Equal(0L, Root()); // cannot readmit a live process
            }
            Start(senderFrames, senderArena, senderLoans, senderOperands, 1, 0);
            Start(receiverFrames, receiverArena, receiverLoans, receiverOperands, 2, 1);
            long Ordinary(nint frames, nint arena, nint loans, nint operands) =>
                Invoke("TemporalTypedDispatchRoot", Address(receipt), Address(input), bytes.Length.ToString(), Address(types),
                    Address(functions), Address(sites), "0", Address(frames), Address(arena), Address(loans),
                    "0", Address(operands), "514", Address(pipeOutput));
            for (int step = 0; step < 4; step++)
                Assert.Equal(1L, Ordinary(senderFrames, senderArena, senderLoans, senderOperands));
            Assert.Equal(4L, Marshal.ReadInt64(senderFrames, 7 * 8));
            long primitive = (byte)Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64;
            Assert.Equal(primitive, Marshal.ReadInt64(senderOperands, 8));
            Assert.Equal(73L, Marshal.ReadInt64(senderOperands, 66 * 8));
            long Dispatch(nint frames, nint arena, nint loans, nint operands, int clock, int commit) =>
                Invoke("TemporalTypedDispatchPipe", Address(receipt), Address(input), bytes.Length.ToString(), Address(types),
                    Address(functions), Address(sites), Address(topology), Address(relations), Address(queue),
                    Address(frames), Address(arena), Address(loans), Address(operands), "514",
                    clock.ToString(), commit.ToString(), Address(pipeOutput), "6");
            Marshal.Copy(new long[] { 123,123,123,123,123,123,123456 }, 0, pipeOutput, 7);
            Assert.Equal(nonblocking ? 1L : 2L, Dispatch(receiverFrames, receiverArena, receiverLoans, receiverOperands, 1, 1));
            if (nonblocking)
            {
                Assert.Equal(3L, Marshal.ReadInt64(pipeOutput));
                Assert.Equal(0L, Marshal.ReadInt64(receiverOperands, 66 * 8));
                Assert.Equal(1L, Marshal.ReadInt64(receiverOperands, 2 * 8));
                Assert.Equal(0L, Marshal.ReadInt64(receiverOperands, 67 * 8));
                Assert.Equal(2L, Marshal.ReadInt64(receiverFrames, 8 * 8));
                // Reset the private fixture to the initial receive site.
                Marshal.WriteInt64(receiverFrames, 7 * 8, 0);
                Marshal.WriteInt64(receiverFrames, 8 * 8, 0);
            }
            else
            {
                Assert.Equal(0L, Marshal.ReadInt64(receiverFrames, 7 * 8));
                Assert.Equal(0L, Marshal.ReadInt64(receiverFrames, 8 * 8));
                Assert.Equal(123L, Marshal.ReadInt64(pipeOutput));
            }
            Marshal.WriteInt64(senderOperands, 8, primitive + 65536);
            Assert.Equal(0L, Dispatch(senderFrames, senderArena, senderLoans, senderOperands, 7, 2));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 3 * 8));
            Marshal.WriteInt64(senderOperands, 8, primitive);
            Assert.Equal(1L, Dispatch(senderFrames, senderArena, senderLoans, senderOperands, 7, 2));
            Assert.Equal(1L, Marshal.ReadInt64(pipeOutput));
            Assert.Equal(8L, Marshal.ReadInt64(pipeOutput, 4 * 8));
            Assert.Equal(5L, Marshal.ReadInt64(senderFrames, 7 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(senderFrames, 8 * 8));
            Assert.Equal(1L, Dispatch(receiverFrames, receiverArena, receiverLoans, receiverOperands, 2, 3));
            Assert.Equal(2L, Marshal.ReadInt64(pipeOutput));
            Assert.Equal(73L, Marshal.ReadInt64(pipeOutput, 3 * 8));
            Assert.Equal(9L, Marshal.ReadInt64(pipeOutput, 4 * 8));
            Assert.Equal(2L, Marshal.ReadInt64(pipeOutput, 5 * 8));
            Assert.Equal(73L, Marshal.ReadInt64(receiverOperands, 66 * 8));
            Assert.Equal(nonblocking ? 2L : 1L, Marshal.ReadInt64(receiverFrames, 8 * 8));
            if (nonblocking) Assert.Equal(1L, Marshal.ReadInt64(receiverOperands, 67 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(pipeOutput, 6 * 8));
            // Run the same admitted program autonomously: no manual frame
            // edits, host turn callbacks, or nominal authority bank.
            nint batchStates = Alloc(19), batchFrames = Alloc(19), batchArenas = Alloc(21),
                batchLoans = Alloc(23), batchOperands = Alloc(1029), batchArguments = Alloc(320),
                batchQueue = Alloc(20), batchEvents = Alloc(17 * 32 + 1);
            string[] ScheduleArgs(int eventCells = 17 * 32) => [Address(receipt),
                Address(input), bytes.Length.ToString(), Address(types), Address(functions), Address(sites),
                Address(topology), Address(relations), "3", Address(effects), "20", "1", "1", "1",
                Address(batchStates), "18", Address(batchFrames), "18", Address(batchArenas), "20",
                Address(batchLoans), "22", Address(batchOperands), "1028", Address(batchArguments), "320",
                Address(batchQueue), "19", "2", Address(pipeOutput), "6", Address(batchEvents), eventCells.ToString()];
            long Schedule(int eventCells = 17 * 32) => Invoke("TemporalTypedScheduleBatch", ScheduleArgs(eventCells));
            Marshal.WriteInt64(batchEvents, 17 * 32 * 8, 123456);
            Marshal.WriteInt64(batchStates, 18 * 8, 123456);
            long count = Schedule();
            Assert.Equal(nonblocking ? 10L : 12L, count); // try-empty receiver closes before sender reaches SEND
            long[][] Events() => Enumerable.Range(0, checked((int)count)).Select(i =>
            {
                long[] row = new long[17];
                Marshal.Copy(batchEvents + i * 17 * 8, row, 0, row.Length);
                return row;
            }).ToArray();
            var events = Events();
            Assert.Equal(nonblocking ? 3L : 2L, Marshal.ReadInt64(batchStates, 0));
            Assert.Equal(2L, Marshal.ReadInt64(batchStates, 9 * 8));
            Assert.Equal(nonblocking ? 0L : 73L, Marshal.ReadInt64(batchStates, 14 * 8));
            if (nonblocking)
            {
                Assert.Single(events, e => e[5] == 11);
                Assert.Single(events, e => e[5] == 15);
                Assert.DoesNotContain(events, e => e[5] is 9 or 12);
            }
            else
            {
                var sendEvent = Assert.Single(events, e => e[5] == 9);
                Assert.Equal(73L, sendEvent[14]);
                var waitEvent = Assert.Single(events, e => e[5] == 12);
                var receiveEvent = Assert.Single(events, e => e[5] == 10);
                Assert.Equal(waitEvent[9], receiveEvent[9]);
                Assert.Equal(19L, waitEvent[9]);
                Assert.Equal(waitEvent[4], receiveEvent[16]);
                Assert.Equal(sendEvent[4], receiveEvent[15]);
                Assert.True(waitEvent[0] < sendEvent[0] && sendEvent[0] < receiveEvent[0]);
                Assert.True(receiveEvent[3] > sendEvent[3]);
                Assert.DoesNotContain(events, e => e[1] == 2 && e[4] > waitEvent[4] && e[4] < receiveEvent[4]);
            }
            Assert.Equal(0L, Schedule(17 * 3)); // bounded journal; unwind both contexts
            Assert.Equal(0L, Marshal.ReadInt64(batchFrames, 3 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(batchFrames, 12 * 8));
            Assert.Equal(count, Schedule());
            Assert.Equal(events.SelectMany(e => e).ToArray(), Events().SelectMany(e => e).ToArray());
            int expectedCells = checked((int)count * 17);
            nint expected = Alloc(expectedCells + 1);
            Marshal.Copy(events.SelectMany(e => e).ToArray(), 0, expected, expectedCells);
            Marshal.WriteInt64(expected, expectedCells * 8, 123456);
            long Replay(long expectedCount, int extent, nint expectedBuffer, int eventCells = 17 * 32) =>
                Invoke("TemporalTypedScheduleBatchReplay", [.. ScheduleArgs(eventCells), Address(expectedBuffer),
                    extent.ToString(), expectedCount.ToString()]);
            Assert.Equal(count, Replay(count, expectedCells, expected));
            // A first-root divergence must not initialize a second root
            // event or execute any guest instruction. Private state is discarded.
            Marshal.WriteInt64(expected, 0, 1);
            Marshal.WriteInt64(batchEvents, 17 * 8, 123456);
            Assert.Equal(0L, Replay(count, expectedCells, expected));
            Assert.Equal(123456L, Marshal.ReadInt64(batchEvents, 17 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(batchFrames, 3 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(batchFrames, 12 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(batchStates));
            Assert.Equal(0L, Marshal.ReadInt64(batchStates, 9 * 8));
            Marshal.WriteInt64(expected, 0, 0);
            Assert.Equal(count, Replay(count, expectedCells, expected));
            // Corrupt every field in a communication event (including both
            // dependencies), plus the final return value and event count.
            int eventIndex = Array.FindIndex(events, e => e[5] == (nonblocking ? 11 : 10));
            Assert.True(eventIndex >= 0);
            for (int field = 0; field < 17; field++)
            {
                int offset = (eventIndex * 17 + field) * 8;
                long original = Marshal.ReadInt64(expected, offset);
                Marshal.WriteInt64(expected, offset, original ^ 1);
                int nextRow = (eventIndex + 1) * 17 * 8;
                Marshal.WriteInt64(batchEvents, nextRow, 123456);
                Assert.Equal(0L, Replay(count, expectedCells, expected));
                Assert.Equal(123456L, Marshal.ReadInt64(batchEvents, nextRow));
                Assert.Equal(0L, Marshal.ReadInt64(batchQueue, 3 * 8));
                Marshal.WriteInt64(expected, offset, original);
            }
            Assert.Equal(0L, Replay(count - 1, expectedCells, expected));
            Assert.Equal(0L, Replay(count, expectedCells - 1, expected));
            Assert.Equal(0L, Replay(count, expectedCells, expected, expectedCells - 1));
            Assert.Equal(0L, Replay(count, expectedCells, batchEvents));
            Assert.Equal(0L, Replay(count, expectedCells, batchEvents + 8));
            Assert.Equal(count, Replay(count, expectedCells, expected));
            Assert.Equal(123456L, Marshal.ReadInt64(expected, expectedCells * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(batchEvents, 17 * 32 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(batchStates, 18 * 8));
            void RejectFlow(int offset, byte value)
            {
                Marshal.WriteByte(input, offset, value);
                Assert.Equal(1L, Relations()); // topology alone remains valid
                Assert.Equal(0L, Verify());
                Marshal.WriteByte(input, offset, bytes[offset]);
            }
            RejectFlow(eval, 0x01); // leave the contextual designation on the stack
            RejectFlow(receive + 2, (byte)(nonblocking ? 2 : 1)); // wrong result stack shape
            Assert.Equal(0L, Verify("1"));
            Assert.Equal(0L, Verify(originExtent: "1"));
            Assert.Equal(1L, Verify());
            Assert.Equal(123456L, Marshal.ReadInt64(work, 4 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(flow, 1024 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(origins, 1024 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(effects, 32 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(0)] // mutually waiting
    [InlineData(1)] // source retires without sending
    [InlineData(2)] // queued value survives source retirement
    [InlineData(3)] // initially runnable receive after source closure
    [InlineData(4)] // send after destination closure faults only sender
    [InlineData(5)] // full admitted queue faults only sender
    [InlineData(6)] // invocation exceeds admitted depth, other context finishes
    [InlineData(7)] // local arena exhausted, other context finishes
    public void NativeTypedBatchClosedFrontierCancelsOrDeliversDeterministically(int scenario)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        var source = new PortableTypedFunction(scenario == 7 ? [integer, integer] : [], 0, integer, scenario switch
        {
            0 => [new(PortableTypedOperation.Receive, 1), new(PortableTypedOperation.Return)],
            1 or 3 => [Push(0), new(PortableTypedOperation.Return)],
            4 => [.. Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 6),
                Push(73), new(PortableTypedOperation.Send, 1), Push(0), new(PortableTypedOperation.Return)],
            5 => [Push(73), new(PortableTypedOperation.Send, 1), Push(99),
                new(PortableTypedOperation.Send, 1), Push(0), new(PortableTypedOperation.Return)],
            6 => [new(PortableTypedOperation.Call, 1), new(PortableTypedOperation.Return)],
            7 => [Push(73), new(PortableTypedOperation.Initialize, 0),
                Push(99), new(PortableTypedOperation.Initialize, 1), Push(0), new(PortableTypedOperation.Return)],
            _ => [Push(73), new(PortableTypedOperation.Send, 1), Push(0), new(PortableTypedOperation.Return)]
        });
        var destination = new PortableTypedFunction([], 0, integer, scenario switch
        {
            2 or 3 or 5 => [.. Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 6),
                new(PortableTypedOperation.Receive, 0), new(PortableTypedOperation.Return)],
            4 or 6 or 7 => [Push(42), new(PortableTypedOperation.Return)],
            _ => [new(PortableTypedOperation.Receive, 0), new(PortableTypedOperation.Return)]
        });
        PortableTypedPipeGrant[] edges = scenario == 0 ? [new(0, 1), new(1, 0)] : [new(0, 1)];
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [source, destination],
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)], edges)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128),
                functions = Alloc(19), topology = Alloc(8), relations = Alloc(6), sites = Alloc(32),
                work = Alloc(4), flow = Alloc(1024), origins = Alloc(1024), effects = Alloc(32),
                digest = Alloc(4), scratch = Alloc(352), receipt = Alloc(1), states = Alloc(18),
                frames = Alloc(18), arenas = Alloc(20), loans = Alloc(22), operands = Alloc(1028),
                arguments = Alloc(320), queue = Alloc(19), output = Alloc(6), events = Alloc(17 * 32);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedAdmitBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(scratch), "352", Address(types), "128", Address(functions), "19", Address(topology), "8",
                Address(relations), "6", Address(trusted), binding.Length.ToString(), Address(sites), "32",
                Address(work), "4", Address(flow), "1024", Address(origins), "1024", Address(effects), "32", Address(receipt)));
            long count = Invoke("TemporalTypedScheduleBatch", Address(receipt), Address(input), bytes.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(topology), Address(relations), "6", Address(effects),
                "20", "1", "1", "1", Address(states), "18", Address(frames), "18", Address(arenas), "20",
                Address(loans), "22", Address(operands), "1028", Address(arguments), "320",
                Address(queue), "19", scenario == 5 ? "1" : "2", Address(output), "6", Address(events), (17 * 32).ToString());
            Assert.Equal(scenario switch { 0 or 1 => 6L, 2 or 5 => 14L, 3 => 11L, 6 => 5L, 7 => 8L, _ => 12L }, count);
            long[][] rows = Enumerable.Range(0, (int)count).Select(i =>
            {
                long[] row = new long[17];
                Marshal.Copy(events + i * 17 * 8, row, 0, 17);
                return row;
            }).ToArray();
            Assert.Equal(0L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 12 * 8));
            if (scenario == 0)
            {
                Assert.Equal(new long[] { 1, 2 }, rows.Where(r => r[5] == 14).Select(r => r[1]).ToArray());
                Assert.All(rows.Where(r => r[5] is 12 or 14), r => Assert.Equal(19L, r[9]));
                Assert.Equal(7L, Marshal.ReadInt64(states));
                Assert.Equal(7L, Marshal.ReadInt64(states, 9 * 8));
            }
            else if (scenario is 1 or 3)
            {
                var closed = Assert.Single(rows, r => r[5] == 13);
                var retired = Assert.Single(rows, r => r[5] == 4 && r[1] == 1);
                Assert.Equal(retired[4], closed[15]);
                Assert.True(closed[3] > retired[3]);
                if (scenario == 1)
                {
                    var wait = Assert.Single(rows, r => r[5] == 12);
                    Assert.Equal(wait[4], closed[16]);
                    Assert.Equal(wait[9], closed[9]);
                    Assert.Equal(19L, wait[9]);
                }
                else
                {
                    Assert.DoesNotContain(rows, r => r[5] == 12);
                    Assert.Equal(0L, closed[16]);
                }
                Assert.Equal(7L, Marshal.ReadInt64(states, 9 * 8));
            }
            else if (scenario == 7)
            {
                var trap = Assert.Single(rows, r => r[5] == 5);
                Assert.Equal(1L, trap[1]);
                Assert.Equal(3L, trap[8]);
                Assert.Equal(16L, trap[9]);
                Assert.Equal(3L, Marshal.ReadInt64(states));
                Assert.Equal(2L, Marshal.ReadInt64(states, 9 * 8));
                Assert.Equal(42L, Marshal.ReadInt64(states, 14 * 8));
                Assert.Equal(1L, Marshal.ReadInt64(arenas, 3 * 8)); // only first identity issued
                Assert.Equal(0L, Marshal.ReadInt64(arenas, 4 * 8)); // abort retires first binding
                foreach (bool parallel in new[] { false, true })
                {
                    var managed = PortableTypedTemporal.Run([source, destination], [0, 1], fuel: 20,
                        maxDepth: 1, maxStack: 64, pipes: edges, parallel: parallel, maxIndividuals: 1, maxLoans: 1);
                    using var snapshot = managed.Snapshot;
                    Assert.IsType<InvalidDataException>(managed.Results[0].Fault);
                    Assert.Null(managed.Results[1].Fault);
                    Assert.Equal(42L, managed.Results[1].Value!.Value.Bits);
                    for (int context = 0; context < 2; context++)
                        Assert.Equal((long)managed.Results[context].RemainingFuel,
                            Marshal.ReadInt64(states, (context * 9 + 1) * 8));
                }
            }
            else if (scenario == 6)
            {
                var trap = Assert.Single(rows, r => r[5] == 5);
                Assert.Equal(1L, trap[1]);
                Assert.Equal(0L, trap[8]);
                Assert.Equal(19L, trap[9]);
                Assert.Equal(3L, Marshal.ReadInt64(states));
                Assert.Equal(2L, Marshal.ReadInt64(states, 9 * 8));
                Assert.Equal(42L, Marshal.ReadInt64(states, 14 * 8));
                Assert.Equal(1L, Marshal.ReadInt64(frames, 4 * 8));
                var managed = PortableTypedTemporal.Run([source, destination], [0, 1],
                    fuel: 20, maxDepth: 1, pipes: edges);
                using var snapshot = managed.Snapshot;
                Assert.IsType<InvalidDataException>(managed.Results[0].Fault);
                Assert.Equal(19, managed.Results[0].RemainingFuel);
                Assert.Null(managed.Results[1].Fault);
                Assert.Equal(42L, managed.Results[1].Value!.Value.Bits);
            }
            else if (scenario == 5)
            {
                var send = Assert.Single(rows, r => r[5] == 9);
                var denied = Assert.Single(rows, r => r[5] == 6);
                var receive = Assert.Single(rows, r => r[5] == 10);
                Assert.Equal(1L, denied[1]);
                Assert.Equal(73L, receive[14]);
                Assert.Equal(send[4], receive[15]);
                Assert.Equal(3L, Marshal.ReadInt64(states));
                Assert.Equal(2L, Marshal.ReadInt64(states, 9 * 8));
                Assert.Equal(73L, Marshal.ReadInt64(states, 14 * 8));
                Assert.Equal(0L, Marshal.ReadInt64(queue, 3 * 8));
                foreach (bool parallel in new[] { false, true })
                {
                    var managed = PortableTypedTemporal.Run([source, destination], [0, 1],
                        fuel: 20, maxDepth: 1, maxStack: 64, pipes: edges, parallel: parallel, maxMessages: 1);
                    using var snapshot = managed.Snapshot;
                    Assert.IsType<InvalidDataException>(managed.Results[0].Fault);
                    Assert.Null(managed.Results[1].Fault);
                    Assert.Equal(73L, managed.Results[1].Value!.Value.Bits);
                    for (int context = 0; context < 2; context++)
                        Assert.Equal((long)managed.Results[context].RemainingFuel,
                            Marshal.ReadInt64(states, (context * 9 + 1) * 8));
                    var managedSend = Assert.Single(managed.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
                    var managedReceive = Assert.Single(managed.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
                    Assert.Equal(73UL, managedSend.Effect!.Message!.Payload);
                    Assert.Equal(73UL, managedReceive.Effect!.Message!.Payload);
                    Assert.Contains(managedSend.Id, managedReceive.Effect.Dependencies);
                }
            }
            else if (scenario == 4)
            {
                var retired = Assert.Single(rows, r => r[5] == 4 && r[1] == 2);
                var denied = Assert.Single(rows, r => r[5] == 15);
                Assert.Equal(1L, denied[1]);
                Assert.Equal(2L, denied[12]);
                Assert.Equal(retired[4], denied[15]);
                Assert.True(denied[3] > retired[3]);
                Assert.Equal(3L, Marshal.ReadInt64(states));
                Assert.Equal(2L, Marshal.ReadInt64(states, 9 * 8));
                Assert.Equal(42L, Marshal.ReadInt64(states, 14 * 8));
                Assert.Equal(0L, Marshal.ReadInt64(queue, 3 * 8));
                Assert.DoesNotContain(rows, r => r[5] == 9);
            }
            else
            {
                var retired = Assert.Single(rows, r => r[5] == 4 && r[1] == 1);
                var receive = Assert.Single(rows, r => r[5] == 10);
                Assert.True(retired[4] < receive[4]);
                Assert.Equal(73L, receive[14]);
                Assert.Equal(73L, Marshal.ReadInt64(states, 14 * 8));
                Assert.DoesNotContain(rows, r => r[5] is 13 or 14);
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(false, 1)] // simultaneous aliases exceed the loan budget
    [InlineData(false, 2)] // simultaneous aliases fit
    [InlineData(true, 1)] // sequential loans reuse storage, not tokens
    public void NativeTypedLoanBudgetMatchesManagedAndReclaimsRows(bool sequential, int capacity)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var reference = new PortableEntityTypeEntry(integer.Primitive, integer.Modifiers, 1);
        PortableTypedInstruction Push(ulong value) =>
            new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        var producer = new PortableTypedFunction([integer], 0, integer, sequential
            ? [Push(42), new(PortableTypedOperation.Initialize, 0), new(PortableTypedOperation.Designate, 0),
                new(PortableTypedOperation.Call, 2), new(PortableTypedOperation.Call, 2),
                new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]
            : [Push(42), new(PortableTypedOperation.Initialize, 0), new(PortableTypedOperation.Designate, 0),
                new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Call, 2),
                new(PortableTypedOperation.Return)]);
        var consumer = new PortableTypedFunction([], 0, integer, [Push(99), new(PortableTypedOperation.Return)]);
        var callee = sequential
            ? new PortableTypedFunction([reference], 1, reference,
                [new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Evaluate),
                 new(PortableTypedOperation.Return)])
            : new PortableTypedFunction([reference, reference], 2, integer,
                [new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Evaluate),
                 new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]);
        PortableTypedFunction[] functions = [producer, consumer, callee];
        PortableTypedPipeGrant[] edges = [new(0, 1)];
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, functions,
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)], edges)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            int loanCells = 4 + 7 * capacity;
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128),
                directory = Alloc(27), topology = Alloc(8), relations = Alloc(6), sites = Alloc(64),
                work = Alloc(16), flow = Alloc(4096), origins = Alloc(4096), effects = Alloc(64),
                digest = Alloc(4), scratch = Alloc(352), receipt = Alloc(1), states = Alloc(18),
                frames = Alloc(26), arenas = Alloc(44), loans = Alloc(2 * loanCells), operands = Alloc(2056),
                arguments = Alloc(320), queue = Alloc(19), output = Alloc(6), events = Alloc(17 * 32);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedAdmitBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(scratch), "352", Address(types), "128", Address(directory), "27", Address(topology), "8",
                Address(relations), "6", Address(trusted), binding.Length.ToString(), Address(sites), "64",
                Address(work), "16", Address(flow), "4096", Address(origins), "4096", Address(effects), "64", Address(receipt)));
            long count = Invoke("TemporalTypedScheduleBatch", Address(receipt), Address(input), bytes.Length.ToString(),
                Address(types), Address(directory), Address(sites), Address(topology), Address(relations), "6", Address(effects),
                "20", "2", "3", capacity.ToString(), Address(states), "18", Address(frames), "26", Address(arenas), "44",
                Address(loans), (2 * loanCells).ToString(), Address(operands), "2056", Address(arguments), "320",
                Address(queue), "19", "2", Address(output), "6", Address(events), (17 * 32).ToString());
            bool exhausted = !sequential && capacity == 1;
            Assert.Equal(exhausted ? 9L : sequential ? 17L : 14L, count);
            long Event(int index, int field) => Marshal.ReadInt64(events, (index * 17 + field) * 8);
            int[] OfKind(long kind) => Enumerable.Range(0, checked((int)count))
                .Where(i => Event(i, 5) == kind && Event(i, 1) == 1).ToArray();
            Assert.Equal(exhausted ? 3L : 2L, Marshal.ReadInt64(states));
            Assert.Equal(2L, Marshal.ReadInt64(states, 9 * 8));
            Assert.Equal(99L, Marshal.ReadInt64(states, 14 * 8));
            Assert.Equal(exhausted ? 1L : sequential ? 3L : 2L, Marshal.ReadInt64(frames, 4 * 8));
            Assert.Equal(exhausted ? 1L : 3L, Marshal.ReadInt64(arenas, 3 * 8));
            // Successful sequential calls each issued a new loan token,
            // despite reusing the only physical row.
            Assert.Equal(exhausted ? 0L : 2L, Marshal.ReadInt64(loans, 3 * 8));
            for (int context = 0; context < 2; context++)
            {
                Assert.Equal(0L, Marshal.ReadInt64(frames, (context * 13 + 3) * 8));
                for (int row = 0; row < 3; row++)
                    Assert.Equal(0L, Marshal.ReadInt64(arenas, (context * 22 + 4 + row * 6) * 8));
                for (int row = 0; row < capacity; row++)
                    Assert.Equal(0L, Marshal.ReadInt64(loans, (context * loanCells + 4 + row * 7) * 8));
            }
            if (exhausted)
            {
                int trap = Assert.Single(OfKind(5));
                Assert.Equal(4L, Event(trap, 8));
                Assert.Equal(15L, Event(trap, 9));
                Assert.Empty(OfKind(2));
            }
            else
            {
                Assert.Empty(OfKind(5));
                Assert.Equal(sequential ? 2 : 1, OfKind(2).Length);
                Assert.Equal(sequential ? 2 : 1, OfKind(3).Length);
                Assert.Equal(42L, Marshal.ReadInt64(states, 5 * 8));
            }
            foreach (bool parallel in new[] { false, true })
            {
                var managed = PortableTypedTemporal.Run(functions, [0, 1], fuel: 20, maxDepth: 2,
                    maxStack: 64, pipes: edges, parallel: parallel, maxIndividuals: 3, maxLoans: capacity);
                using var snapshot = managed.Snapshot;
                if (exhausted) Assert.IsType<InvalidDataException>(managed.Results[0].Fault);
                else
                {
                    Assert.Null(managed.Results[0].Fault);
                    Assert.Equal(42L, managed.Results[0].Value!.Value.Bits);
                }
                Assert.Null(managed.Results[1].Fault);
                Assert.Equal(99L, managed.Results[1].Value!.Value.Bits);
                Assert.Equal(exhausted ? 1 : sequential ? 3 : 2,
                    managed.Results[0].Activations.Count(x => x.Kind == PortableLifecycleKind.Enter));
                for (int context = 0; context < 2; context++)
                    Assert.Equal((long)managed.Results[context].RemainingFuel,
                        Marshal.ReadInt64(states, (context * 9 + 1) * 8));
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedStaticMediumSeparatesResolutionIdentityAndRights()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint locations = Alloc(9), grants = Alloc(24), table = Alloc(48);
            long primitive = (byte)Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64;
            Marshal.Copy(new long[] { 1, primitive, 73, 1, primitive, 73, 2, primitive, 73 }, 0, locations, 9);
            // Equal contents do not collapse identity. Same binder in a
            // different context is independent; different binders can
            // resolve to the same medium and same shared individual.
            Marshal.Copy(new long[] {
                1, 7, 1, 3, 10, 20,
                2, 99, 1, 0, 30, 40,
                2, 100, 2, 1, 30, 40,
                3, 7, 3, 1, 10, 20
            }, 0, grants, 24);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Init(int extent = 47) => Invoke("TemporalTypedMediumInit", Address(table), extent.ToString(), "3", "2",
                Address(locations), "3", "9", Address(grants), "4", "24");
            long Resolve(int context, int slot, int required) => Invoke("TemporalTypedMediumResolve", Address(table),
                context.ToString(), slot.ToString(), primitive.ToString(), required.ToString());
            long Transfer(int from, int to, int lo, int hi, int toLo, int toHi, int identity, long type) =>
                Invoke("TemporalTypedMediumTransfer", Address(table), from.ToString(), to.ToString(), lo.ToString(),
                    hi.ToString(), toLo.ToString(), toHi.ToString(), identity.ToString(), type.ToString());
            Marshal.WriteInt64(table, 0, 123456);
            Marshal.WriteInt64(table, 47 * 8, 123456);
            Assert.Equal(0L, Init(46));
            Assert.Equal(123456L, Marshal.ReadInt64(table));
            Marshal.WriteInt64(grants, 20 * 8, 2); // same context/binder across distinct media below
            Marshal.WriteInt64(grants, 18 * 8, 1);
            Assert.Equal(0L, Init()); // duplicate slot in context 1
            Marshal.WriteInt64(grants, 18 * 8, 3);
            Marshal.WriteInt64(grants, 20 * 8, 3);
            Assert.Equal(1L, Init());
            Assert.Equal(1L, Resolve(1, 7, 3));
            Assert.Equal(1L, Resolve(2, 99, 0));
            Assert.Equal(0L, Resolve(2, 99, 1));
            Assert.Equal(0L, Resolve(2, 99, 2));
            Assert.Equal(2L, Resolve(2, 100, 1));
            Assert.Equal(3L, Resolve(3, 7, 1));
            Assert.Equal(100L, Transfer(1, 2, 10, 20, 30, 40, 1, primitive));
            Assert.Equal(0L, Transfer(1, 2, 10, 20, 30, 40, 2, primitive)); // source cannot resolve this individual
            Assert.Equal(0L, Transfer(1, 3, 10, 20, 10, 20, 1, primitive)); // equal binder, distinct medium
            Assert.Equal(0L, Transfer(1, 2, 10, 21, 30, 40, 1, primitive));
            Assert.Equal(0L, Transfer(1, 2, 10, 20, 30, 40, 1, 1));
            Assert.Equal(0L, Resolve(2, 99, 1)); // transfer did not grant read authority
            Assert.Equal(123456L, Marshal.ReadInt64(table, 47 * 8));
            // Reject a binder mapped to two media within a single context,
            // even if the second grant has a different slot/identity.
            Marshal.WriteInt64(grants, 18 * 8, 2);
            Marshal.WriteInt64(grants, 19 * 8, 101);
            Marshal.WriteInt64(grants, 22 * 8, 30);
            Marshal.WriteInt64(grants, 23 * 8, 40);
            Assert.Equal(0L, Init());
            Assert.Equal(3L, Resolve(3, 7, 1)); // failed init did not replace projection
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedMediumEffectsPreserveVersionAuthorityAndWriterDependencies()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint locations = Alloc(6), grants = Alloc(30), table = Alloc(48), output = Alloc(14);
            const int u64 = 10, u8 = 4;
            Marshal.Copy(new long[] { 1, u64, 10, 1, u8, 255 }, 0, locations, 6);
            Marshal.Copy(new long[] {
                1, 7, 1, 7, 10, 20,
                2, 99, 1, 7, 30, 40,
                3, 5, 1, 1, 50, 60,
                1, 8, 2, 7, 10, 20,
                2, 100, 2, 2, 30, 40
            }, 0, grants, 30);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedMediumInit", Address(table), "47", "3", "1",
                Address(locations), "2", "6", Address(grants), "5", "30"));
            long Commit(int context, int slot, int primitive, int operation, ulong operand, ulong expected, ulong commit, int extent = 13) =>
                Invoke("TemporalTypedMediumCommit", Address(table), context.ToString(), slot.ToString(),
                    primitive.ToString(), operation.ToString(), operand.ToString(), expected.ToString(),
                    commit.ToString(), Address(output), extent.ToString());
            long[] Read(nint p, int cells) { long[] row = new long[cells]; Marshal.Copy(p, row, 0, cells); return row; }
            void Check(long[] expected) => Assert.Equal(expected, Read(output, 13));
            void Denied(int context, int slot, int primitive, int op, ulong operand, ulong expected, ulong commit, int extent = 13)
            {
                var oldTable = Read(table, 47);
                var oldOutput = Read(output, 14);
                Assert.Equal(0L, Commit(context, slot, primitive, op, operand, expected, commit, extent));
                Assert.Equal(oldTable, Read(table, 47));
                Assert.Equal(oldOutput, Read(output, 14));
            }
            Marshal.WriteInt64(table, 47 * 8, 123456);
            Marshal.WriteInt64(output, 13 * 8, 123456);
            Assert.Equal(1L, Commit(1, 7, u64, 3, 2, 0, 1));
            Check([1, 1, u64, 10, 12, 0, 1, 2, 0, 1, 0, 1, 12]);
            Assert.Equal(1L, Commit(2, 99, u64, 3, 3, 0, 2));
            Check([1, 1, u64, 12, 15, 1, 2, 3, 0, 1, 1, 2, 15]);
            Assert.Equal(1L, Commit(3, 5, u64, 1, 0, 0, 3));
            Check([1, 1, u64, 15, 15, 2, 2, 0, 0, 0, 2, 3, 15]);
            Assert.Equal(1L, Commit(2, 99, u64, 4, 99, 12, 4));
            Check([1, 1, u64, 15, 15, 2, 2, 99, 12, 0, 2, 4, 0]);
            Assert.Equal(1L, Commit(2, 99, u64, 4, 20, 15, 5));
            Check([1, 1, u64, 15, 20, 2, 3, 20, 15, 1, 2, 5, 1]);
            Denied(3, 5, u64, 2, 22, 0, 6); // read-only
            Denied(3, 5, u64, 3, 1, 0, 6);
            Denied(1, 7, u8, 1, 0, 0, 6); // wrong primitive
            Denied(1, 7, u64, 1, 1, 0, 6); // noncanonical request
            Denied(1, 7, u64, 2, 1, 1, 6);
            Denied(1, 7, u64, 1, 0, 0, 5); // prior writer's commit is not a new event
            Denied(1, 7, u64, 1, 0, 0, 6, 12);
            Denied(1, 8, u8, 3, 1, 0, 6); // atomic operations are UInt64 only
            Denied(2, 100, u8, 1, 0, 0, 6); // write-only
            Assert.Equal(1L, Commit(2, 100, u8, 2, 300, 0, 6));
            Check([2, 1, u8, 255, 44, 0, 1, 300, 0, 1, 0, 6, 44]);
            Assert.Equal(1L, Commit(1, 8, u8, 1, 0, 0, 7));
            Check([2, 1, u8, 44, 44, 1, 1, 0, 0, 0, 6, 7, 44]);
            Assert.Equal(1L, Commit(1, 7, u64, 2, ulong.MaxValue, 0, 8));
            Assert.Equal(1L, Commit(2, 99, u64, 3, 1, 0, 9));
            Check([1, 1, u64, -1, 0, 4, 5, 1, 0, 1, 8, 9, 0]);
            Marshal.WriteInt64(table, (5 + 4) * 8, -1); // exhausted version
            Denied(1, 7, u64, 2, 0, 0, 10);
            Denied(1, 7, u64, 4, 0, 0, 10);
            Assert.Equal(1L, Commit(3, 5, u64, 1, 0, 0, 10));
            Check([1, 1, u64, 0, 0, -1, -1, 0, 0, 0, 9, 10, 0]);
            Assert.Equal(123456L, Marshal.ReadInt64(table, 47 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(output, 13 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedDynamicMediumPreservesIdentityAcrossRetirementAndNeverReusesQuota()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint initial = Alloc(6), staticGrants = Alloc(6), table = Alloc(23),
                grants = Alloc(28), dynamicTable = Alloc(70), output = Alloc(14);
            Marshal.Copy(new long[] { 1, 10, 73, 2, 10, 73 }, 0, initial, 6);
            Marshal.Copy(new long[] { 1, 7, 1, 1, 10, 20 }, 0, staticGrants, 6);
            Marshal.Copy(new long[] {
                1, 1, 10, 15, 10, 20, 2,
                2, 1, 10, 1, 30, 40, 0,
                3, 2, 10, 15, 50, 60, 0,
                2, 1, 10, 0, 31, 41, 0
            }, 0, grants, 28);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedMediumInit", Address(table), "23", "3", "2",
                Address(initial), "2", "6", Address(staticGrants), "1", "6"));
            long Init(int extent = 69) => Invoke("TemporalTypedDynamicInit", Address(dynamicTable), extent.ToString(),
                Address(table), "2", Address(grants), "4", "28", "3");
            long Create(int context, int lo, int hi, int commit) =>
                Invoke("TemporalTypedDynamicCreate", Address(dynamicTable), context.ToString(), lo.ToString(), hi.ToString(),
                    "10", "73", commit.ToString(), Address(output), "13");
            long Receive(int destination, int lo, int hi, int identity) =>
                Invoke("TemporalTypedDynamicReceive", Address(dynamicTable), "1", destination.ToString(), "10", "20",
                    lo.ToString(), hi.ToString(), identity.ToString(), "10");
            long Resolve(int context, int lo, int hi, int identity, int rights) =>
                Invoke("TemporalTypedDynamicResolve", Address(dynamicTable), context.ToString(), lo.ToString(), hi.ToString(),
                    identity.ToString(), "10", rights.ToString());
            long Commit(int context, int lo, int hi, int identity, int operation, int operand, int commit) =>
                Invoke("TemporalTypedDynamicCommit", Address(dynamicTable), context.ToString(), lo.ToString(), hi.ToString(),
                    identity.ToString(), "10", operation.ToString(), operand.ToString(), "0", commit.ToString(), Address(output), "13");
            long Retire(int context, int lo, int hi, int identity, int commit) =>
                Invoke("TemporalTypedDynamicRetire", Address(dynamicTable), context.ToString(), lo.ToString(), hi.ToString(),
                    identity.ToString(), "10", commit.ToString(), Address(output), "13");
            Marshal.WriteInt64(dynamicTable, 69 * 8, 123456);
            Marshal.WriteInt64(output, 13 * 8, 123456);
            Assert.Equal(0L, Init(68));
            Marshal.WriteInt64(grants, 1 * 8, 2); // conflicts with static binder
            Assert.Equal(0L, Init());
            Marshal.WriteInt64(grants, 1 * 8, 1);
            Assert.Equal(1L, Init());
            Assert.Equal(0L, Create(2, 30, 40, 1)); // only receive authority
            Assert.Equal(3L, Create(1, 10, 20, 1));
            Assert.Equal(3L, Resolve(1, 10, 20, 3, 15));
            Assert.Equal(0L, Resolve(2, 30, 40, 3, 0));
            Assert.Equal(0L, Receive(3, 50, 60, 3)); // distinct medium
            Assert.Equal(3L, Receive(2, 30, 40, 3));
            Assert.Equal(3L, Receive(2, 30, 40, 3)); // idempotent
            Assert.Equal(3L, Resolve(2, 30, 40, 3, 1));
            Assert.Equal(0L, Resolve(2, 30, 40, 3, 2));
            Assert.Equal(0L, Retire(2, 30, 40, 3, 2));
            Assert.Equal(1L, Commit(2, 30, 40, 3, 1, 0, 2));
            Assert.Equal(1L, Marshal.ReadInt64(output, 10 * 8)); // creation dependency
            Assert.Equal(1L, Commit(1, 10, 20, 3, 2, 99, 3));
            Assert.Equal(1L, Retire(1, 10, 20, 3, 4));
            Assert.Equal(3L, Marshal.ReadInt64(output, 4 * 8)); // last writer
            Assert.Equal(4L, Invoke("TemporalTypedDynamicRetirement", Address(dynamicTable), "3"));
            Assert.Equal(3L, Resolve(2, 30, 40, 3, 0)); // identity survives
            Assert.Equal(0L, Commit(2, 30, 40, 3, 1, 0, 5));
            Assert.Equal(0L, Receive(2, 31, 41, 3)); // dead referent
            Assert.Equal(0L, Retire(1, 10, 20, 3, 5));
            Assert.Equal(4L, Create(1, 10, 20, 5)); // different ordinal, same content
            Assert.Equal(0L, Create(1, 10, 20, 6)); // lifetime quota exhausted
            Assert.Equal(0L, Receive(2, 30, 40, 4)); // resolution capacity exhausted
            Assert.Equal(4L, Invoke("TemporalTypedDynamicRetirement", Address(dynamicTable), "3"));
            Assert.Equal(0L, Invoke("TemporalTypedDynamicRetirement", Address(dynamicTable), "4"));
            Assert.Equal(123456L, Marshal.ReadInt64(dynamicTable, 69 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(output, 13 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedDesignationQueueDistinguishesDeliveryAndRetiredReferents()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint initial = Alloc(6), grants = Alloc(24), table = Alloc(41),
                authorities = Alloc(14), dynamicTable = Alloc(42), edges = Alloc(8), queue = Alloc(37), output = Alloc(14);
            Marshal.Copy(new long[] { 1, 10, 73, 1, 10, 73 }, 0, initial, 6);
            Marshal.Copy(new long[] { 1, 7, 1, 8, 10, 20, 2, 99, 1, 0, 30, 40,
                1, 8, 2, 8, 10, 20, 2, 100, 2, 1, 30, 40 }, 0, grants, 24);
            Marshal.Copy(new long[] { 1, 1, 10, 15, 10, 20, 1, 2, 1, 10, 1, 30, 40, 0 }, 0, authorities, 14);
            Marshal.Copy(new long[] { 1, 2, 10, 1, 10, 20, 30, 40 }, 0, edges, 8);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedMediumInit", Address(table), "41", "2", "1",
                Address(initial), "2", "6", Address(grants), "4", "24"));
            Assert.Equal(1L, Invoke("TemporalTypedDynamicInit", Address(dynamicTable), "41", Address(table),
                "1", Address(authorities), "2", "14", "2"));
            long Init() => Invoke("TemporalTypedDesignationPipeInit", Address(queue), "36", Address(table),
                Address(dynamicTable), Address(edges), "1", "8", "4");
            Marshal.WriteInt64(queue, 36 * 8, 123456);
            Marshal.WriteInt64(output, 13 * 8, 123456);
            Marshal.WriteInt64(edges, 7 * 8, 41);
            Assert.Equal(0L, Init());
            Marshal.WriteInt64(edges, 7 * 8, 40);
            Assert.Equal(1L, Init());
            long Send(int identity, int clock, int commit, int binder = 10) =>
                Invoke("TemporalTypedDesignationPipeSend", Address(queue), "1", "2", "10",
                    binder.ToString(), "20", identity.ToString(), clock.ToString(), commit.ToString());
            long Payload(int identity, int binder = 10) =>
                Invoke("TemporalTypedDesignationPipePayload", Address(queue), "1", "2", "10",
                    binder.ToString(), "20", identity.ToString());
            long Receive(int clock, int commit, int binder = 30) =>
                Invoke("TemporalTypedDesignationPipeReceive", Address(queue), "1", "2", "10",
                    binder.ToString(), "40", clock.ToString(), commit.ToString(), Address(output), "8");
            long Retire(int slot, int commit) =>
                Invoke("TemporalTypedMediumRetire", Address(table), "1", slot.ToString(), "10", "10", "20",
                    commit.ToString(), Address(output), "6");
            long[] Read() { long[] row = new long[8]; Marshal.Copy(output, row, 0, 8); return row; }
            Assert.Equal(2L, Receive(1, 1));
            Assert.Equal(1L, Payload(1));
            Assert.Equal(0L, Payload(1, 11));
            Assert.Equal(0L, Payload(3)); // not created yet
            Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8)); // pure validation
            Assert.Equal(0L, Send(1, 2, 1, 11)); // wrong source binder
            Assert.Equal(1L, Send(1, 2, 1));
            Assert.Equal(1L, Send(2, 3, 2));
            Assert.Equal(1L, Retire(7, 3));
            Assert.Equal(1L, Invoke("TemporalTypedMediumResolve", Address(table), "2", "99", "10", "0"));
            Assert.Equal(0L, Payload(1)); // historical identity, not live transport
            Assert.Equal(1L, Payload(2)); // another individual remains live
            Assert.Equal(0L, Send(1, 4, 4)); // retired, cannot enqueue again
            Assert.Equal(0L, Receive(4, 4, 31));
            Assert.Equal(3L, Receive(4, 4));
            Assert.Equal(new long[] { 1, 30, 40, 10, 1, 5, 1, 3 }, Read());
            Assert.Equal(1L, Receive(5, 5));
            Assert.Equal(new long[] { 2, 30, 40, 10, 1, 6, 2, 0 }, Read());
            Assert.Equal(3L, Invoke("TemporalTypedDynamicCreate", Address(dynamicTable), "1", "10", "20",
                "10", "73", "6", Address(output), "13"));
            Assert.Equal(1L, Payload(3));
            Assert.Equal(1L, Send(3, 7, 7));
            Assert.Equal(0L, Invoke("TemporalTypedDynamicResolve", Address(dynamicTable), "2", "30", "40", "3", "10", "0"));
            Assert.Equal(1L, Receive(6, 8));
            Assert.Equal(new long[] { 3, 30, 40, 10, 1, 8, 7, 0 }, Read());
            Assert.Equal(3L, Invoke("TemporalTypedDynamicResolve", Address(dynamicTable), "2", "30", "40", "3", "10", "1"));
            Assert.Equal(0L, Invoke("TemporalTypedDynamicResolve", Address(dynamicTable), "2", "30", "40", "3", "10", "2"));
            Assert.Equal(1L, Send(3, 9, 9));
            Assert.Equal(1L, Invoke("TemporalTypedDynamicRetire", Address(dynamicTable), "1", "10", "20", "3", "10", "10", Address(output), "13"));
            Assert.Equal(3L, Receive(8, 11));
            Assert.Equal(new long[] { 3, 30, 40, 10, 1, 10, 9, 10 }, Read());
            Assert.Equal(2L, Receive(10, 12));
            Assert.Equal(0L, Payload(3)); // retired dynamic identity
            Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(1L, Payload(2));
            Assert.Equal(1L, Send(2, 12, 12));
            Assert.Equal(1L, Send(2, 13, 13));
            Assert.Equal(1L, Send(2, 14, 14));
            Assert.Equal(1L, Send(2, 15, 15));
            Assert.Equal(4L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(1L, Payload(2)); // legal payload, pending budget full
            Assert.Equal(0L, Send(2, 16, 16));
            Assert.Equal(1L, Receive(15, 16));
            Assert.Equal(12L, Read()[6]);
            Assert.Equal(15L, Marshal.ReadInt64(queue, (7 + 9 + 4) * 8)); // swapped tail
            Assert.Equal(1L, Send(2, 17, 17));
            foreach (int commit in new[] { 13, 14, 15, 17 })
            {
                Assert.Equal(1L, Receive(18, 19 + commit));
                Assert.Equal((long)commit, Read()[6]);
            }
            Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(17L, Marshal.ReadInt64(queue, 6 * 8));
            Assert.Equal(0L, Send(2, 18, 17));
            for (int i = 16; i < 36; i++) Assert.Equal(0L, Marshal.ReadInt64(queue, i * 8));
            Assert.Equal(1L, Send(2, 20, 20));
            Assert.Equal(1L, Send(2, 21, 21));
            long Close(int destination) => Invoke("TemporalTypedDesignationPipeCloseDestination", Address(queue), destination.ToString());
            Assert.Equal(0L, Close(1));
            Assert.Equal(2L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(2L, Close(2));
            Assert.Equal(0L, Close(2));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(21L, Marshal.ReadInt64(queue, 6 * 8));
            Assert.Equal(1L, Payload(2)); // cleanup did not retire the individual
            for (int i = 16; i < 36; i++) Assert.Equal(0L, Marshal.ReadInt64(queue, i * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(queue, 36 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(output, 13 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedMediumWirePreflightProjectsExactBindingsWithoutExecutionAdmission()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var root = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 0), new(PortableTypedOperation.Return)]);
        Guid from = Guid.Parse("01020304-0506-0708-090a-0b0c0d0e0f10");
        Guid to = Guid.Parse("11121314-1516-1718-191a-1b1c1d1e1f20");
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)],
            [new(0, 7, 0, PortableSharedRights.Read, from), new(1, 99, 0, 0, to)],
            [new(0, from, PortableSharedRights.Read, 2)],
            [new(1, to, PortableSharedRights.Read)]);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root, root],
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)],
                [new(0, 1, from, to, AllowCreated: true)], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128),
                functions = Alloc(19), topology = Alloc(8), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(4), grants = Alloc(13), authorities = Alloc(15), relations = Alloc(3),
                designations = Alloc(9), table = Alloc(23), dynamicTable = Alloc(36), queue = Alloc(21);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Read(int length, int grantExtent = 12) => Invoke("TemporalTypedReadMediumBatch",
                Address(input), length.ToString(), Address(types), "128", Address(functions), "19",
                Address(topology), "8", Address(header), Address(names), "2304",
                Address(locations), "3", Address(grants), grantExtent.ToString(), Address(authorities), "14",
                Address(relations), "3", Address(designations), "8", Address(trusted), binding.Length.ToString(),
                Address(table), "23", Address(dynamicTable), "36", Address(queue), "21");
            Marshal.WriteInt64(grants, 12 * 8, 123456);
            Marshal.WriteInt64(designations, 8 * 8, 123456);
            Assert.Equal(1L, Read(bytes.Length));
            Assert.Equal(2L, Marshal.ReadInt64(topology));
            Assert.Equal(0L, Marshal.ReadInt64(topology, 8));
            long[] projection = new long[6];
            Marshal.Copy(header, projection, 0, 6);
            Assert.Equal(new long[] { 1, 1, 2, 2, 1, 0 }, projection);
            Assert.Equal(73L, Marshal.ReadInt64(locations, 2 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(designations, 3 * 8));
            byte[] fromBytes = from.ToByteArray(bigEndian: true);
            Assert.Equal(BitConverter.ToInt64(fromBytes, 0), Marshal.ReadInt64(designations, 4 * 8));
            Assert.Equal(BitConverter.ToInt64(fromBytes, 8), Marshal.ReadInt64(designations, 5 * 8));
            Assert.Equal(0L, Invoke("TemporalTypedReadBatch", Address(input), bytes.Length.ToString(),
                Address(types), "128", Address(functions), "19", Address(topology), "8",
                Address(relations), "3", Address(trusted), binding.Length.ToString()));
            Assert.Equal(0L, Read(bytes.Length, 11));
            Assert.Equal(0L, Read(bytes.Length - 1));
            Marshal.WriteByte(input, bytes.Length - 1, (byte)(bytes[^1] ^ 1));
            Assert.Equal(0L, Read(bytes.Length));
            Marshal.WriteByte(input, bytes.Length - 1, bytes[^1]);
            Assert.Equal(1L, Read(bytes.Length));
            Assert.Equal(123456L, Marshal.ReadInt64(grants, 12 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(designations, 8 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedDomainTypesPreserveRecursiveBindersAndExactSuffixes()
    {
        var scalar = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        Guid from = Guid.Parse("01020304-0506-0708-090a-0b0c0d0e0f10");
        Guid to = Guid.Parse("11121314-1516-1718-191a-1b1c1d1e1f20");
        var a = new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(from);
        var b = new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(to);
        var entries = new[] { scalar, scalar.Designate(), scalar.Designate(a), scalar.Designate(b),
            scalar.Designate(a).Designate(a), scalar.Designate(b).Designate(b), scalar.Designate(a).Designate(), scalar.Designate().Designate() }
            .Select(t => t.Encode()).OrderBy(t => Convert.ToHexString(t), StringComparer.Ordinal).ToArray();
        int Index(PortableEntityTypeEntry entry) => Array.FindIndex(entries, e => e.SequenceEqual(entry.Encode()));
        // Prefix-only fixture. The remaining minimum function bytes are
        // opaque here; no function admission or receipt is requested.
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(20); writer.Write(-1); writer.Write(1); writer.Write(entries.Length);
            foreach (byte[] entry in entries) { writer.Write(entry.Length); writer.Write(entry); }
            writer.Write(new byte[22]);
        }
        byte[] bytes = stream.ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), types = Alloc(38), output = Alloc(5), pool = Alloc(5 + 8 + 32 * 9), scratch = Alloc(128),
                initial = Alloc(3), grants = Alloc(12), table = Alloc(23);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Prefix(int profile) => Invoke("TemporalTypedReadPrefixCore", Address(input), bytes.Length.ToString(),
                Address(types), "37", profile.ToString());
            Assert.Equal(0L, Prefix(1));
            Marshal.WriteInt64(types, 37 * 8, 123456);
            Marshal.WriteInt64(output, 4 * 8, 123456);
            Assert.Equal(1L, Prefix(2));
            int mixed = Index(scalar.Designate(a).Designate());
            int nested = Index(scalar.Designate(a).Designate(a));
            int peer = Index(scalar.Designate(b).Designate(b));
            int single = Index(scalar.Designate(a));
            int local = Index(scalar.Designate()), nestedLocal = Index(scalar.Designate().Designate());
            Assert.Equal(1L, Invoke("TemporalTypedInternInit", Address(pool), (5 + 8 + 32 * 9).ToString(),
                "32", Address(input), bytes.Length.ToString(), Address(types), Address(scratch), "128"));
            foreach (int index in Enumerable.Range(0, entries.Length))
            {
                // Direct common scalar identities now cross same-context
                // temporal calls without creating contextual loan rows.
                // Mixed/nested common and closed-medium nested-local ABI
                // signatures remain deliberately gated.
                long expected = index == Index(scalar) || index == local ||
                    index == single || index == Index(scalar.Designate(b)) ? 1L : 0L;
                long key = Invoke("TemporalTypedInternWire", Address(pool), index.ToString());
                Assert.NotEqual(0L, key);
                Assert.Equal(expected, Invoke("TemporalTypedMediumInvocationType",
                    Address(types + (5 + index * 4) * 8), "1"));
                Assert.Equal(expected, Invoke("TemporalTypedOriginSignature", Address(pool), key.ToString()));
                Assert.Equal(expected, Invoke("TemporalTypedInternedCallType", Address(pool), key.ToString(), "1"));
            }
            Assert.True(nestedLocal >= 0); // parsed/interned, not an invocation type
            int offset = checked((int)Marshal.ReadInt64(types, (5 + mixed * 4) * 8));
            Assert.Equal(2L, Marshal.ReadInt64(types, (8 + mixed * 4) * 8));
            Assert.Equal(10L, Marshal.ReadInt64(types, (7 + mixed * 4) * 8));
            Assert.Equal(17L, Invoke("TemporalTypedDomainLayer", Address(input), Address(types),
                mixed.ToString(), "1", Address(output), "4"));
            Assert.Equal(2L, Marshal.ReadInt64(output));
            byte[] fromBytes = from.ToByteArray(bigEndian: true), toBytes = to.ToByteArray(bigEndian: true);
            long lo = BitConverter.ToInt64(fromBytes, 0), hi = BitConverter.ToInt64(fromBytes, 8);
            Assert.Equal(lo, Marshal.ReadInt64(output, 8));
            Assert.Equal(hi, Marshal.ReadInt64(output, 16));
            Assert.Equal(offset + 18L, Marshal.ReadInt64(output, 24));
            Assert.Equal(single + 1L, Invoke("TemporalTypedDomainSuffix", Address(input), Address(types), mixed.ToString()));
            Assert.Equal(single + 1L, Invoke("TemporalTypedDomainSuffix", Address(input), Address(types), nested.ToString()));
            Assert.Equal(0L, Invoke("TemporalTypedDomainSuffix", Address(input), Address(types), Index(scalar).ToString()));
            Marshal.Copy(new long[] { 1, 10, 73 }, 0, initial, 3);
            Marshal.Copy(new long[] { 1, 7, 1, 0, lo, hi, 2, 9, 1, 0,
                BitConverter.ToInt64(toBytes, 0), BitConverter.ToInt64(toBytes, 8) }, 0, grants, 12);
            Assert.Equal(1L, Invoke("TemporalTypedMediumInit", Address(table), "23", "2", "1",
                Address(initial), "1", "3", Address(grants), "2", "12"));
            long Compatible(int x, int y) => Invoke("TemporalTypedDomainCompatible", Address(input), Address(types),
                x.ToString(), y.ToString(), Address(table), "0", "1", "2");
            Assert.Equal(1L, Compatible(nested, peer));
            Assert.Equal(0L, Compatible(mixed, peer)); // contextual outer layer
            Assert.Equal(0L, Compatible(nested, nested)); // binder not admitted in destination
            Assert.Equal(0L, Compatible(single, peer)); // unequal depth
            byte[] descriptor = scalar.Designate(a).Encode();
            nint raw = Alloc(2182);
            Marshal.Copy(descriptor, 0, raw, descriptor.Length);
            long Parse(int size) => Invoke("TemporalTypedDomainType", Address(raw), size.ToString());
            Assert.Equal(2L, Parse(descriptor.Length));
            Assert.Equal(0L, Parse(descriptor.Length - 1));
            Marshal.Copy(new byte[16], 0, raw + 1, 16);
            Assert.Equal(0L, Parse(descriptor.Length));
            var max = scalar;
            for (int i = 0; i < 128; i++) max = max.Designate(a);
            byte[] deep = max.Encode();
            Marshal.Copy(deep, 0, raw, deep.Length);
            Assert.Equal(129L, Parse(deep.Length));
            Assert.Equal(123456L, Marshal.ReadInt64(types, 37 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(output, 4 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedInterningConstructsMissingSuffixesAndDistinguishesCollidingDomains()
    {
        var scalar = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        // Only nested type is declared; neither of its suffixes occurs
        // in the executable table. All three must become exact DAG nodes.
        var binder = new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(
            Guid.Parse("01000000-0000-0000-0000-000000000000"));
        byte[] descriptor = scalar.Designate(binder).Designate().Encode();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(20); writer.Write(-1); writer.Write(1); writer.Write(1);
            writer.Write(descriptor.Length); writer.Write(descriptor); writer.Write(new byte[22]);
        }
        byte[] bytes = stream.ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            const int capacity = 8, extent = 5 + 1 + capacity * 9;
            nint input = Alloc(bytes.Length), types = Alloc(9), pool = Alloc(extent + 1),
                scratch = Alloc(129), output = Alloc(8);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedReadPrefixCore", Address(input), bytes.Length.ToString(),
                Address(types), "9", "2"));
            long Init(int cap = capacity, int cells = extent) => Invoke("TemporalTypedInternInit", Address(pool),
                cells.ToString(), cap.ToString(), Address(input), bytes.Length.ToString(), Address(types), Address(scratch), "128");
            long Wire() => Invoke("TemporalTypedInternWire", Address(pool), "0");
            long Eval(long id) => Invoke("TemporalTypedInternEvaluate", Address(pool), id.ToString());
            long Scalar(int primitive, int flags = 0) => Invoke("TemporalTypedInternScalar", Address(pool),
                primitive.ToString(), flags.ToString());
            long Designate(long content, int tag, ulong lo = 0, ulong hi = 0) =>
                Invoke("TemporalTypedInternDesignate", Address(pool), content.ToString(), tag.ToString(), lo.ToString(), hi.ToString());
            long Describe(long id) => Invoke("TemporalTypedInternDescribe", Address(pool), id.ToString(), Address(output), "7");
            Marshal.WriteInt64(pool, extent * 8, 123456);
            Marshal.WriteInt64(scratch, 128 * 8, 123456);
            Marshal.WriteInt64(output, 7 * 8, 123456);
            Assert.Equal(0L, Init(2)); // cannot import all suffixes
            Assert.Equal(0L, Wire()); // failed import invalidates pool
            Assert.Equal(0L, Init(capacity, extent - 1));
            Assert.Equal(1L, Init());
            Assert.Equal(3L, Marshal.ReadInt64(pool, 2 * 8));
            long nested = Wire(), shared = Eval(nested), ordinary = Eval(shared);
            Assert.Equal(1L, ordinary);
            Assert.Equal(2L, shared);
            Assert.Equal(3L, nested);
            Assert.Equal(ordinary, Scalar(10));
            Assert.Equal(0L, Eval(ordinary));
            Assert.Equal(shared, Designate(ordinary, 2, 1, 0));
            Assert.Equal(nested, Designate(shared, 1));
            // Same bucket (lo modulo 17) but exact binder differs.
            long other = Designate(ordinary, 2, 18, 0);
            Assert.NotEqual(shared, other);
            Assert.Equal(other, Designate(ordinary, 2, 18, 0));
            Assert.Equal(ordinary, Eval(other));
            Assert.Equal(1L, Describe(other));
            Assert.Equal(18L, Marshal.ReadInt64(output, 8));
            Assert.Equal(0L, Designate(ordinary, 2));
            Assert.Equal(0L, Designate(ordinary, 1, 1));
            Assert.Equal(0L, Designate(0, 1));
            long empty = Scalar(0);
            Assert.NotEqual(0L, empty);
            Assert.Equal(0L, Designate(empty, 1));
            Assert.NotEqual(ordinary, Scalar(10, 512));
            Assert.NotEqual(0L, Designate(other, 1));
            Assert.NotEqual(0L, Scalar(1));
            Assert.Equal(8L, Marshal.ReadInt64(pool, 2 * 8));
            Assert.Equal(0L, Scalar(2)); // exhausted; exact existing IDs still resolve
            Assert.Equal(other, Designate(ordinary, 2, 18));
            Assert.Equal(8L, Marshal.ReadInt64(pool, 2 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(pool, extent * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(scratch, 128 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(output, 7 * 8));
            const int imageCells = 4 + 1 + capacity * 7;
            nint checkpoint = Alloc(imageCells + 1), rebuiltPool = Alloc(extent + 1);
            Marshal.WriteInt64(checkpoint, imageCells * 8, 123456);
            Assert.Equal(1L, Invoke("TemporalTypedInternCheckpointCapture", Address(pool), Address(checkpoint), imageCells.ToString()));
            Assert.Equal(123456L, Marshal.ReadInt64(checkpoint, imageCells * 8));
            long Reinit() => Invoke("TemporalTypedInternInit", Address(rebuiltPool), extent.ToString(), capacity.ToString(),
                Address(input), bytes.Length.ToString(), Address(types), Address(scratch), "128");
            long Rebuild() => Invoke("TemporalTypedInternCheckpointRebuild", Address(rebuiltPool), extent.ToString(),
                Address(checkpoint), imageCells.ToString());
            Assert.Equal(1L, Reinit());
            // Wrong wire mapping must not alter fresh admission.
            Marshal.WriteInt64(checkpoint, 4 * 8, ordinary);
            Assert.Equal(0L, Rebuild());
            Assert.Equal(3L, Marshal.ReadInt64(rebuiltPool, 2 * 8));
            Marshal.WriteInt64(checkpoint, 4 * 8, nested);
            // A duplicate node in the suffix cannot acquire a fresh ID.
            long[] lastNode = new long[7], duplicateNode = new long[7];
            Marshal.Copy(checkpoint + (5 + 7 * 7) * 8, lastNode, 0, 7);
            Marshal.Copy(checkpoint + 5 * 8, duplicateNode, 0, 7);
            Marshal.Copy(duplicateNode, 0, checkpoint + (5 + 7 * 7) * 8, 7);
            Assert.Equal(0L, Rebuild());
            Assert.Equal(0L, Marshal.ReadInt64(rebuiltPool)); // discard staging
            Marshal.Copy(lastNode, 0, checkpoint + (5 + 7 * 7) * 8, 7);
            Assert.Equal(1L, Reinit());
            Assert.Equal(1L, Rebuild());
            nint recaptured = Alloc(imageCells);
            Assert.Equal(1L, Invoke("TemporalTypedInternCheckpointCapture", Address(rebuiltPool), Address(recaptured), imageCells.ToString()));
            for (int j = 0; j < imageCells; j++)
                Assert.Equal(Marshal.ReadInt64(checkpoint, j * 8), Marshal.ReadInt64(recaptured, j * 8));
            Assert.Equal(other, Invoke("TemporalTypedInternDesignate", Address(rebuiltPool), ordinary.ToString(), "2", "18", "0"));
            Assert.Equal(0L, Invoke("TemporalTypedInternScalar", Address(rebuiltPool), "2", "0"));
            Assert.Equal(1L, Init());
            Assert.Equal(nested, Wire()); // deterministic fresh import
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedInternedFlowRejectsSameDepthDistinctBindersAtStore()
    {
        var scalar = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var a = scalar.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(
            Guid.Parse("01000000-0000-0000-0000-000000000000")));
        var b = scalar.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(
            Guid.Parse("02000000-0000-0000-0000-000000000000")));
        // Structural-only function: two local bindings holding common
        // designations. Deliberately omit their initialization; this is
        // a type proof fixture, NOT an executable/provenance proof.
        using var stream = new MemoryStream();
        int bindingOffset;
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(20); writer.Write(-1); writer.Write(1); writer.Write(3);
            foreach (var t in new[] { scalar, a, b })
            {
                byte[] entry = t.Encode(); writer.Write(entry.Length); writer.Write(entry);
            }
            writer.Write(0); writer.Write(2); writer.Write(0);
            bindingOffset = checked((int)stream.Position);
            writer.Write(1); writer.Write(1);
            writer.Write(6);
            writer.Write(new byte[] { 255, 240, 0 }); writer.Write(0); // designate destination
            writer.Write(new byte[] { 255, 240, 0 }); writer.Write(1); // designate source
            writer.Write((byte)80); // evaluate source
            writer.Write((byte)81); // store
            writer.Write((byte)17); writer.Write(0); writer.Write(0UL); // push scalar
            writer.Write((byte)9); // return
            writer.Write(-1); writer.Write(-1); // lexical owners
            writer.Write(0); writer.Write(new byte[6]); // no iterations; empty paths
            writer.Write(0); writer.Write(0); writer.Write(1); // imports, exports, roots
            writer.Write(4); writer.Write(System.Text.Encoding.ASCII.GetBytes("Root")); writer.Write(0);
        }
        byte[] bytes = stream.ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), types = Alloc(17), functions = Alloc(11),
                topology = Alloc(5), sites = Alloc(9), pool = Alloc(5 + 3 + 32 * 9),
                scratch = Alloc(128), flow = Alloc(480), origins = Alloc(1024), effects = Alloc(3);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Verify()
            {
                Assert.NotEqual(0L, Invoke("TemporalTypedReadBatchRootsCore", Address(input), bytes.Length.ToString(),
                    Address(types), "17", Address(functions), "11", Address(topology), "5", "2"));
                // Private structural test: the full trailer reader would
                // publish this count only after validating all media.
                Marshal.WriteInt64(functions, 1);
                Assert.Equal(1L, Invoke("TemporalTypedBuildSites", Address(input), bytes.Length.ToString(),
                    Address(types), Address(functions), Address(sites), "9"));
                Assert.Equal(1L, Invoke("TemporalTypedInternInit", Address(pool), (5 + 3 + 32 * 9).ToString(),
                    "32", Address(input), bytes.Length.ToString(), Address(types), Address(scratch), "128"));
                return Invoke("TemporalTypedVerifyInternedFlow", Address(input), bytes.Length.ToString(),
                    Address(types), Address(functions), Address(sites), Address(flow), "479", Address(pool));
            }
            Marshal.WriteInt64(flow, 479 * 8, 123456);
            Assert.Equal(1L, Verify());
            Assert.Equal(0L, Invoke("TemporalTypedInferMediumEffects", Address(input), bytes.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(flow), "479",
                Address(origins), "1024", Address(effects), "3", Address(pool))); // uninitialized local
            Marshal.WriteInt32(input, bindingOffset + 4, 2);
            Assert.Equal(0L, Verify()); // A != B despite equal depth and primitive
            Marshal.WriteInt32(input, bindingOffset + 4, 1);
            Assert.Equal(1L, Verify());
            Assert.Equal(123456L, Marshal.ReadInt64(flow, 479 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedMediumOpcodeFlowChecksExactDesignationAndSharedStackSignatures()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        Guid from = Guid.Parse("01000000-0000-0000-0000-000000000000");
        Guid to = Guid.Parse("02000000-0000-0000-0000-000000000000");
        var a = integer.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(from));
        var b = integer.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(to));
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        var producer = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.SharedRead, 7), new(PortableTypedOperation.SharedAdd, 7),
             new(PortableTypedOperation.SharedWrite, 7), Push(73), Push(74),
             new(PortableTypedOperation.SharedCompareExchange, 7), new(PortableTypedOperation.Stack, Opcode: 0x12),
             new(PortableTypedOperation.SharedDesignate, 7, LiteralType: a), new(PortableTypedOperation.SendDesignation, 1, LiteralType: a),
             Push(42), new(PortableTypedOperation.CreateDesignation, LiteralType: a),
             new(PortableTypedOperation.RetireDesignation, LiteralType: a), Push(0), new(PortableTypedOperation.Return)]);
        var consumer = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.ReceiveDesignation, 0, LiteralType: b), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)],
            [new(0, 7, 0, PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic, from),
             new(1, 99, 0, PortableSharedRights.Read, to)],
            [new(0, from, PortableSharedRights.Retire, 1)]);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [producer, consumer],
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)],
                [new(0, 1, from, to)], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(17),
                functions = Alloc(19), topology = Alloc(8), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(12), authorities = Alloc(7), relations = Alloc(3),
                designations = Alloc(8), table = Alloc(23), dynamicTable = Alloc(28), queue = Alloc(21),
                sites = Alloc(21), pool = Alloc(5 + 3 + 32 * 9), scratch = Alloc(128), flow = Alloc(1032),
                authorityWork = Alloc(5), origins = Alloc(2049), effects = Alloc(5),
                digest = Alloc(4), hashScratch = Alloc(352), receipt = Alloc(19);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Read() => Invoke("TemporalTypedReadMediumBatch", Address(input), bytes.Length.ToString(), Address(types), "17",
                Address(functions), "19", Address(topology), "8", Address(header), Address(names), "2304",
                Address(locations), "3", Address(grants), "12", Address(authorities), "7",
                Address(relations), "3", Address(designations), "8", Address(trusted), binding.Length.ToString(),
                Address(table), "23", Address(dynamicTable), "28", Address(queue), "21");
            long Verify()
            {
                Assert.Equal(1L, Read());
                Assert.Equal(1L, Invoke("TemporalTypedBuildSites", Address(input), bytes.Length.ToString(), Address(types),
                    Address(functions), Address(sites), "21"));
                Assert.Equal(1L, Invoke("TemporalTypedInternInit", Address(pool), (5 + 3 + 32 * 9).ToString(),
                    "32", Address(input), bytes.Length.ToString(), Address(types), Address(scratch), "128"));
                return Invoke("TemporalTypedVerifyInternedFlow", Address(input), bytes.Length.ToString(), Address(types),
                    Address(functions), Address(sites), Address(flow), "1031", Address(pool));
            }
            Assert.Equal(1L, Verify());
            int Site(int fn, int pc) => checked((int)Marshal.ReadInt64(sites,
                checked((int)((4 + Marshal.ReadInt64(sites, (2 + fn) * 8) + pc) * 8))));
            long Authority() => Invoke("TemporalTypedVerifyMediumRelations", Address(input), bytes.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(topology), Address(relations),
                Address(authorityWork), "4", Address(table), Address(dynamicTable), Address(queue));
            long Provenance() => Invoke("TemporalTypedInferMediumEffects", Address(input), bytes.Length.ToString(),
                Address(types), Address(functions), Address(sites), Address(flow), "1031", Address(origins), "2048",
                Address(effects), "4", Address(pool));
            Marshal.WriteInt64(authorityWork, 4 * 8, 123456);
            Marshal.WriteInt64(origins, 2048 * 8, 123456);
            Marshal.WriteInt64(effects, 4 * 8, 123456);
            Assert.Equal(1L, Authority());
            Assert.Equal(1L, Provenance());
            void RefreshDigest()
            {
                byte[] current = new byte[bytes.Length];
                Marshal.Copy(input, current, 0, current.Length);
                Marshal.Copy(System.Security.Cryptography.SHA256.HashData(current), 0, digest, 32);
            }
            long Admit(int receiptExtent = 18, int poolCapacity = 32, int creationCapacity = 1) =>
                Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                    Address(hashScratch), "352", Address(types), "17", Address(functions), "19",
                    Address(topology), "8", Address(header), Address(names), "2304",
                    Address(locations), "3", Address(grants), "12", Address(authorities), "7",
                    Address(relations), "3", Address(designations), "8", Address(trusted), binding.Length.ToString(),
                    Address(table), "23", Address(dynamicTable), "28", Address(queue), "21",
                    creationCapacity.ToString(), "1", "1", Address(sites), "21", Address(pool),
                    (5 + 3 + 32 * 9).ToString(), poolCapacity.ToString(), Address(scratch), "128",
                    Address(authorityWork), "4", Address(flow), "1031", Address(origins), "2048",
                    Address(effects), "4", Address(receipt), receiptExtent.ToString());
            RefreshDigest();
            Marshal.WriteInt64(receipt, 18 * 8, 123456);
            Assert.Equal(1L, Admit());
            Assert.Equal(3L, Marshal.ReadInt64(receipt));
            Assert.Equal(input.ToInt64(), Marshal.ReadInt64(receipt, 8));
            Assert.Equal(bytes.Length, Marshal.ReadInt64(receipt, 16));
            Assert.Equal(pool.ToInt64(), Marshal.ReadInt64(receipt, 15 * 8));
            Assert.Equal(0L, Admit(receiptExtent: 17));
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(0L, Admit(poolCapacity: 1));
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(0L, Admit(creationCapacity: 2)); // actual extent too small
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(1L, Admit());
            Marshal.WriteByte(digest, 0, (byte)(Marshal.ReadByte(digest) ^ 1));
            Assert.Equal(0L, Admit());
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            RefreshDigest();
            Assert.Equal(1L, Admit());
            int send = Site(0, 8), receive = Site(1, 0), create = Site(0, 10), cas = Site(0, 5);
            // The same function is not authorized under another root.
            Marshal.WriteInt64(topology, 7 * 8, 0);
            Assert.Equal(0L, Authority());
            Marshal.WriteInt64(topology, 7 * 8, 1);
            Assert.Equal(1L, Authority());
            Marshal.WriteInt32(input, cas + 3, 8);
            Assert.Equal(0L, Admit()); // digest mismatch
            RefreshDigest();
            Assert.Equal(0L, Admit()); // authenticated but unauthorized
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(1L, Verify()); // valid type, unauthorized slot
            Assert.Equal(0L, Authority());
            Marshal.WriteInt32(input, cas + 3, 7);
            Assert.Equal(1L, Verify());
            Assert.Equal(1L, Authority());
            int original = Marshal.ReadInt32(input, send + 7);
            int peerType = Marshal.ReadInt32(input, receive + 7);
            Assert.NotEqual(original, peerType);
            Marshal.WriteInt32(input, send + 7, peerType);
            Assert.Equal(0L, Verify()); // same-depth binder mismatch
            Assert.Equal(0L, Authority());
            Assert.Equal(0L, Provenance());
            Marshal.WriteInt32(input, send + 7, original);
            Marshal.WriteInt32(input, create + 3, 0);
            Assert.Equal(0L, Read()); // creation expects a common designation descriptor
            Marshal.WriteInt32(input, create + 3, original);
            Marshal.WriteByte(input, cas + 2, 3); // read in place of CAS: excess stack operands
            Assert.Equal(0L, Verify());
            Marshal.WriteByte(input, cas + 2, 6);
            Assert.Equal(1L, Verify());
            Assert.Equal(1L, Authority());
            Assert.Equal(1L, Provenance());
            Assert.Equal(123456L, Marshal.ReadInt64(origins, 2048 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(effects, 4 * 8));
            RefreshDigest();
            Assert.Equal(1L, Admit());
            Assert.Equal(3L, Marshal.ReadInt64(receipt));
            Assert.Equal(123456L, Marshal.ReadInt64(receipt, 18 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(authorityWork, 4 * 8));

            const int frameStride = 13, arenaStride = 16, loanStride = 18, operandStride = 1028;
            nint run = Alloc(12), frames = Alloc(frameStride * 2 + 1), arenas = Alloc(arenaStride * 2 + 1),
                loans = Alloc(loanStride * 2 + 1), operands = Alloc(operandStride * 2 + 1);
            Marshal.WriteInt64(run, 11 * 8, 123456);
            Marshal.WriteInt64(frames, frameStride * 2 * 8, 123456);
            Marshal.WriteInt64(arenas, arenaStride * 2 * 8, 123456);
            Marshal.WriteInt64(loans, loanStride * 2 * 8, 123456);
            Marshal.WriteInt64(operands, operandStride * 2 * 8, 123456);
            long Prepare(int operandExtent = operandStride * 2) => Invoke("TemporalTypedPrepareMediumBatch",
                Address(receipt), "18", Address(run), "11", "2", "2", "2",
                Address(frames), (frameStride * 2).ToString(), Address(arenas), (arenaStride * 2).ToString(),
                Address(loans), (loanStride * 2).ToString(), Address(operands), operandExtent.ToString());
            long Storage(int context, int kind) => Invoke("TemporalTypedMediumContextStorage",
                Address(run), context.ToString(), kind.ToString());
            Assert.Equal(0L, Prepare(operandStride * 2 - 1));
            Assert.Equal(3L, Marshal.ReadInt64(receipt));
            Assert.Equal(0L, Marshal.ReadInt64(run));
            Assert.Equal(2L, Prepare());
            Assert.Equal(4L, Marshal.ReadInt64(receipt));
            Assert.Equal(1L, Marshal.ReadInt64(run));
            for (int context = 1; context <= 2; context++)
            {
                int frameOffset = (context - 1) * frameStride * 8;
                Assert.Equal(frames.ToInt64() + frameOffset, Storage(context, 0));
                Assert.Equal(arenas.ToInt64() + (context - 1) * arenaStride * 8, Storage(context, 1));
                Assert.Equal(loans.ToInt64() + (context - 1) * loanStride * 8, Storage(context, 2));
                Assert.Equal(operands.ToInt64() + (context - 1) * operandStride * 8, Storage(context, 3));
                Assert.Equal((long)context, Marshal.ReadInt64(frames, frameOffset + 8));
                Assert.Equal(1L, Marshal.ReadInt64(frames, frameOffset + 3 * 8));
                Assert.Equal(1L, Marshal.ReadInt64(frames, frameOffset + 5 * 8)); // root ordinal
                Assert.Equal((long)(context - 1), Marshal.ReadInt64(frames, frameOffset + 6 * 8));
                Assert.Equal(0L, Marshal.ReadInt64(frames, frameOffset + 7 * 8)); // PC
                Assert.Equal(0L, Marshal.ReadInt64(frames, frameOffset + 8 * 8)); // empty stack
                Assert.Equal(1L, Marshal.ReadInt64(operands, ((context - 1) * operandStride + 130) * 8));
            }
            Assert.Equal(0L, Storage(0, 0));
            Assert.Equal(0L, Storage(3, 0));
            Assert.Equal(0L, Storage(1, 4));
            Assert.Equal(0L, Prepare()); // one-shot, no state destruction
            Assert.Equal(4L, Marshal.ReadInt64(receipt));
            Assert.Equal(1L, Marshal.ReadInt64(run));
            Assert.Equal(123456L, Marshal.ReadInt64(run, 11 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(frames, frameStride * 2 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(arenas, arenaStride * 2 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(loans, loanStride * 2 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(operands, operandStride * 2 * 8));
            nint stepOutput = Alloc(2);
            Marshal.WriteInt64(stepOutput, 123456);
            Assert.Equal(5L, Invoke("TemporalTypedInternedDispatch", Address(run), "1", Address(stepOutput), "2"));
            Assert.Equal(5L, Invoke("TemporalTypedInternedDispatch", Address(run), "2", Address(stepOutput), "2"));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 7 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(frames, (frameStride + 7) * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(stepOutput));
            // Exercise the new private access kernel with the already
            // admitted pool and prepared context-local storage.
            string TypeId(int wireIndex) => Invoke("TemporalTypedInternWire", Address(pool), wireIndex.ToString()).ToString();
            string scalarType = TypeId(0), fromType = TypeId(original), toType = TypeId(peerType);
            long Create(int context, int bindingIndex, string key, ulong bits) =>
                Invoke("TemporalTypedInternedAccessCreate", Address(run), context.ToString(), "1",
                    "0", bindingIndex.ToString(), key, bits.ToString());
            long LocalRead(int context, int activation, int identity, string key) =>
                Invoke("TemporalTypedInternedAccessRead", Address(run), context.ToString(), activation.ToString(),
                    identity.ToString(), key, Address(stepOutput));
            long LocalWrite(int context, int activation, int identity, string key, ulong bits) =>
                Invoke("TemporalTypedInternedAccessWrite", Address(run), context.ToString(), activation.ToString(),
                    identity.ToString(), key, bits.ToString());
            long Common(int context, string key, int identity, int rights) =>
                Invoke("TemporalTypedInternedCommonResolved", Address(run), context.ToString(), key,
                    identity.ToString(), rights.ToString());
            Assert.Equal(1L, Common(1, fromType, 1, 7));
            Assert.Equal(1L, Common(2, toType, 1, 1));
            Assert.Equal(0L, Common(2, toType, 1, 2));
            Assert.Equal(0L, Common(1, toType, 1, 0));
            Assert.Equal(1L, Create(1, 0, scalarType, 73));
            Assert.Equal(1L, Create(2, 0, toType, 1)); // same numeric local identity, distinct context
            Assert.Equal(0L, Create(1, 1, toType, 1)); // wrong binder
            Assert.Equal(2L, Create(1, 1, fromType, 1));
            Assert.Equal(0L, Create(1, 2, scalarType, 0)); // arena exhausted
            Assert.Equal(1L, LocalRead(1, 1, 1, scalarType));
            Assert.Equal(73L, Marshal.ReadInt64(stepOutput));
            Assert.Equal(0L, LocalRead(2, 1, 1, scalarType));
            Assert.Equal(1L, LocalRead(2, 1, 1, toType));
            Assert.Equal(1L, Marshal.ReadInt64(stepOutput));
            Assert.Equal(0L, LocalWrite(1, 1, 2, fromType, 999));
            Assert.Equal(1L, LocalRead(1, 1, 2, fromType));
            Assert.Equal(1L, Marshal.ReadInt64(stepOutput));
            Assert.Equal(0L, LocalRead(1, 2, 1, scalarType));
            Assert.Equal(1L, Invoke("TemporalTypedInternedLoanEnter", Address(run), "1", "1", "2", "1", scalarType, "1"));
            Assert.Equal(1L, LocalRead(1, 2, 1, scalarType));
            Assert.Equal(73L, Marshal.ReadInt64(stepOutput));
            Assert.Equal(0L, LocalWrite(1, 2, 1, scalarType, 42)); // no write authority
            Assert.Equal(6L, Invoke("TemporalTypedInternedAccessWriteStatus", Address(run), "1", "2", "1", scalarType, "42"));
            Assert.Equal(0L, Invoke("TemporalTypedInternedAccessWriteStatus", Address(run), "1", "2", "999", scalarType, "42"));
            Assert.Equal(1L, LocalRead(1, 1, 1, scalarType));
            Assert.Equal(73L, Marshal.ReadInt64(stepOutput));
            Assert.Equal(0L, Invoke("TemporalTypedInternedLoanEnter", Address(run), "1", "2", "3", "1", scalarType, "2"));
            Assert.Equal(2L, Invoke("TemporalTypedInternedLoanEnter", Address(run), "1", "2", "3", "1", scalarType, "1"));
            Assert.Equal(1L, LocalRead(1, 3, 1, scalarType));
            Assert.Equal(0L, Invoke("TemporalTypedInternedLoanEnter", Address(run), "1", "1", "2", "2", fromType, "1"));
            Assert.Equal(2L, Invoke("TemporalTypedLoanClose", Address(loans), "1", "2"));
            Assert.Equal(0L, LocalRead(1, 3, 1, scalarType));
            Assert.Equal(2L, Invoke("TemporalTypedIndividualRetire", Address(arenas), "1", "1", "0", "1"));
            Assert.Equal(0L, LocalRead(1, 1, 1, scalarType));
            Assert.Equal(3L, Create(1, 0, scalarType, 44)); // no token reuse
            Assert.Equal(0L, Invoke("TemporalTypedDispatchRoot", Address(receipt), Address(input),
                bytes.Length.ToString(), Address(types), Address(functions), Address(sites), "0",
                Address(frames), Address(arenas), Address(loans), "0", Address(operands),
                operandStride.ToString(), Address(stepOutput))); // legacy execution is closed
            // Discard the private kernel fixture and prepare a fresh run.
            Marshal.WriteInt64(run, 0);
            Marshal.WriteInt64(receipt, 0);
            RefreshDigest();
            Assert.Equal(1L, Admit());
            Assert.Equal(2L, Prepare());
            nint effect = Alloc(25);
            Marshal.WriteInt64(effect, 24 * 8, 123456);
            Marshal.WriteInt64(effect, 0, 123456);
            long Commit(int context, int clock, int ordinal, int extent = 24) =>
                Invoke("TemporalTypedInternedCommitEffect", Address(run), context.ToString(), "0",
                    clock.ToString(), ordinal.ToString(), Address(effect), extent.ToString());
            long Step(int context) => Invoke("TemporalTypedInternedDispatch", Address(run),
                context.ToString(), Address(stepOutput), "2");
            Assert.Equal(0L, Commit(1, 1, 3, 23));
            Assert.Equal(2L, Commit(2, 1, 3)); // empty designation receive
            Assert.Equal(123456L, Marshal.ReadInt64(effect));
            Assert.Equal(0L, Marshal.ReadInt64(frames, (frameStride + 7) * 8));
            // READ, ADD, WRITE: exact previous-writer dependencies.
            Assert.Equal(1L, Commit(1, 1, 3));
            Assert.Equal(73L, Marshal.ReadInt64(effect, 4 * 8));
            Assert.Equal(1L, Commit(1, 2, 4));
            Assert.Equal(146L, Marshal.ReadInt64(effect, 4 * 8));
            Assert.Equal(1L, Commit(1, 3, 5));
            Assert.Equal(4L, Marshal.ReadInt64(effect, 6 * 8));
            Assert.Equal(1L, Step(1)); // expected
            Assert.Equal(1L, Step(1)); // replacement
            Assert.Equal(1L, Commit(1, 6, 8)); // failed CAS: no write
            Assert.Equal(0L, Marshal.ReadInt64(effect, 4 * 8));
            Assert.Equal(5L, Marshal.ReadInt64(effect, 6 * 8));
            Assert.Equal(1L, Step(1)); // drop boolean
            Assert.Equal(1L, Commit(1, 8, 10)); // designate
            Assert.Equal(1L, Commit(1, 9, 11)); // send
            Assert.Equal(1L, Commit(2, 1, 12)); // receive exact destination binder
            Assert.Equal(9L, Marshal.ReadInt64(effect, 8 * 1)); // designation delivery kind (cell 1)
            Assert.Equal(11L, Marshal.ReadInt64(effect, 6 * 8));
            Assert.Equal(11L, Marshal.ReadInt64(effect, 5 * 8)); // merge sender clock
            Assert.Equal(1L, Commit(2, 11, 13)); // evaluate received identity
            Assert.Equal(146L, Marshal.ReadInt64(effect, 4 * 8));
            Assert.Equal(5L, Marshal.ReadInt64(effect, 6 * 8));
            Assert.Equal(4L, Step(2));
            Assert.Equal(146L, Marshal.ReadInt64(stepOutput, 8));
            Assert.Equal(1L, Step(1)); // initial created value
            Assert.Equal(1L, Commit(1, 11, 16)); // create
            Assert.Equal(2L, Marshal.ReadInt64(effect, 4 * 8));
            Assert.Equal(1L, Commit(1, 12, 17)); // retire
            Assert.Equal(16L, Marshal.ReadInt64(effect, 6 * 8));
            Assert.Equal(17L, Invoke("TemporalTypedDynamicRetirement", Address(dynamicTable), "2"));
            // Save real kernel-produced lifetime rows for isolated staging
            // below; the serialized native table pointer is always zero.
            long[] savedDynamic = new long[28];
            Marshal.Copy(dynamicTable, savedDynamic, 0, 28);
            savedDynamic[1] = 0;
            Assert.Equal(1L, Step(1));
            Assert.Equal(4L, Step(1));
            Assert.Equal(0L, Marshal.ReadInt64(stepOutput, 8));
            Assert.Equal(123456L, Marshal.ReadInt64(effect, 24 * 8));
            // Autonomous execution: the scheduler supplies every turn,
            // unique commit, wait dependency and merged logical clock.
            nint states = Alloc(23), scalarQueue = Alloc(13), events = Alloc(39 * 24 + 1);
            Marshal.WriteInt64(states, 22 * 8, 123456);
            Marshal.WriteInt64(scalarQueue, 12 * 8, 123456);
            Marshal.WriteInt64(events, 39 * 24 * 8, 123456);
            long Schedule(int capacity = 24) => Invoke("TemporalTypedScheduleMedium", Address(run), "20",
                Address(states), "22", Address(scalarQueue), "12", "1", Address(effect), "24",
                Address(events), (39 * capacity).ToString());
            long Event(int ordinal, int field) => Marshal.ReadInt64(events, ((ordinal - 1) * 39 + field) * 8);
            Assert.Equal(1L, Admit());
            Assert.Equal(2L, Prepare());
            Assert.Equal(20L, Schedule());
            Assert.Equal(2L, Marshal.ReadInt64(run));
            Assert.Equal(5L, Marshal.ReadInt64(receipt));
            Assert.Equal(2L, Marshal.ReadInt64(states));
            Assert.Equal(2L, Marshal.ReadInt64(states, 11 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(states, 5 * 8));
            Assert.Equal(146L, Marshal.ReadInt64(states, (11 + 5) * 8));
            Assert.Equal(12L, Event(4, 5)); // blocking receive
            Assert.Equal(9L, Event(12, 0)); // send round
            Assert.Equal(23L, Event(12, 5)); // designation send
            Assert.Equal(10L, Event(14, 0)); // wake only next round
            Assert.Equal(24L, Event(14, 5)); // designation delivery
            Assert.Equal(4L, Event(14, 12)); // wait dependency
            Assert.Equal(4L, Event(14, 13)); // previous local event
            Assert.Equal(12L, Event(14, 21)); // send dependency
            Assert.Equal(11L, Event(14, 3)); // causal clock
            Assert.Equal(6L, Event(16, 21)); // previous shared writer
            Assert.Equal(15L, Event(17, 21)); // creation before retirement
            Assert.Equal(0L, Schedule()); // finished run cannot restart

            // Re-admission reconstructs the exact initial type pool,
            // media, authority and topology. Replay compares every row
            // as it is emitted, not merely the terminal result.
            const int journalCount = 20, journalWidth = 39;
            nint expectedJournal = Alloc(journalWidth * 21 + 1);
            long[] journal = new long[journalWidth * journalCount];
            Marshal.Copy(events, journal, 0, journal.Length);
            Marshal.Copy(journal, 0, expectedJournal, journal.Length);
            Marshal.WriteInt64(expectedJournal, journalWidth * 21 * 8, 123456);
            long Replay(int count = journalCount, int expectedExtent = journalWidth * 21, nint expectedAddress = default) =>
                Invoke("TemporalTypedScheduleMediumReplay", Address(run), "20", Address(states), "22",
                    Address(scalarQueue), "12", "1", Address(effect), "24", Address(events),
                    (journalWidth * 24).ToString(), Address(expectedAddress == 0 ? expectedJournal : expectedAddress),
                    expectedExtent.ToString(), count.ToString());
            void Fresh()
            {
                Assert.Equal(1L, Admit());
                Assert.Equal(2L, Prepare());
            }
            Fresh();
            Assert.Equal(0L, Replay(expectedExtent: journal.Length - 1));
            Assert.Equal(0L, Replay(expectedAddress: events));
            Assert.Equal(0L, Replay(expectedAddress: events + 8)); // overlapping ranges
            Assert.Equal(1L, Marshal.ReadInt64(run)); // invalid replay arguments did not execute
            Assert.Equal(20L, Replay());
            Assert.Equal(2L, Marshal.ReadInt64(run));
            // First root divergence stops before any shared instruction.
            Fresh();
            Marshal.WriteInt64(expectedJournal, 3 * 8, journal[3] ^ 1);
            Marshal.WriteInt64(events, journalWidth * 8, 123456);
            Assert.Equal(0L, Replay());
            Assert.Equal(0L, Marshal.ReadInt64(run));
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(123456L, Marshal.ReadInt64(events, journalWidth * 8));
            Assert.Equal(73L, Marshal.ReadInt64(table, (5 + 3) * 8));
            Assert.Equal(0L, Marshal.ReadInt64(dynamicTable, 3 * 8));
            Marshal.WriteInt64(expectedJournal, 3 * 8, journal[3]);

            // Mutate individually a wait, local causal edge, send edge,
            // type key, kernel evidence and final result. No next row
            // may be published after the first divergent event.
            foreach (var (ordinal, field) in new (int, int)[]
                { (4, 2), (14, 12), (14, 13), (14, 21), (14, 24), (16, 29), (18, 11) })
            {
                Fresh();
                int index = (ordinal - 1) * journalWidth + field;
                Marshal.WriteInt64(expectedJournal, index * 8, journal[index] ^ 1);
                Marshal.WriteInt64(events, ordinal * journalWidth * 8, 123456);
                Assert.Equal(0L, Replay());
                Assert.Equal(0L, Marshal.ReadInt64(run));
                Assert.Equal(0L, Marshal.ReadInt64(receipt));
                Assert.Equal(123456L, Marshal.ReadInt64(events, ordinal * journalWidth * 8));
                Assert.Equal(0L, Marshal.ReadInt64(frames, 3 * 8));
                Assert.Equal(0L, Marshal.ReadInt64(frames, (frameStride + 3) * 8));
                Marshal.WriteInt64(expectedJournal, index * 8, journal[index]);
            }
            Fresh();
            Assert.Equal(0L, Replay(count: 19)); // missing terminal row
            Assert.Equal(0L, Marshal.ReadInt64(run));
            Fresh();
            Assert.Equal(0L, Replay(count: 21)); // surplus expected row
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Fresh();
            Assert.Equal(20L, Replay());
            long[] observed = new long[journal.Length];
            Marshal.Copy(events, observed, 0, observed.Length);
            Assert.Equal(journal, observed);
            Assert.Equal(123456L, Marshal.ReadInt64(expectedJournal, journalWidth * 21 * 8));

            // Independent managed execution of precisely the admitted wire
            // payload. Normalize only the journal representation: managed
            // context/activation lifecycle events introduce extra ordinals.
            // Compare effect order, sites, payloads, and explicit causal edges.
            PortableTemporalEffectKind? SemanticKind(int ordinal) => Event(ordinal, 5) switch
            {
                12 => PortableTemporalEffectKind.MessageReceiveWait,
                16 or 23 => PortableTemporalEffectKind.MessageSend,
                17 or 24 => PortableTemporalEffectKind.MessageReceive,
                18 => PortableTemporalEffectKind.MessageReceiveEmpty,
                19 => Event(ordinal, 15) switch
                {
                    515 or 80 => PortableTemporalEffectKind.SharedRead,
                    516 or 81 or 257 => PortableTemporalEffectKind.SharedWrite,
                    517 => PortableTemporalEffectKind.SharedAdd,
                    518 => PortableTemporalEffectKind.SharedCompareExchange,
                    _ => throw new InvalidDataException("Unknown native shared effect.")
                },
                21 => PortableTemporalEffectKind.SharedCreate,
                22 => PortableTemporalEffectKind.SharedRetire,
                25 => PortableTemporalEffectKind.MessageReceiveInvalidated,
                _ => null
            };
            bool Comparable(PortableTemporalEffectKind kind) => kind is
                PortableTemporalEffectKind.SharedRead or PortableTemporalEffectKind.SharedWrite or
                PortableTemporalEffectKind.SharedAdd or PortableTemporalEffectKind.SharedCompareExchange or
                PortableTemporalEffectKind.SharedCreate or PortableTemporalEffectKind.SharedRetire or
                PortableTemporalEffectKind.MessageSend or PortableTemporalEffectKind.MessageReceive or
                PortableTemporalEffectKind.MessageReceiveWait or PortableTemporalEffectKind.MessageReceiveEmpty or
                PortableTemporalEffectKind.MessageReceiveInvalidated;
            nint descriptor = Alloc(7);
            Guid Binder(int ordinal)
            {
                Invoke("TemporalTypedInternDescribe", Address(pool), Event(ordinal, 24).ToString(),
                    Address(descriptor), "7");
                Assert.Equal(2L, Marshal.ReadInt64(descriptor));
                byte[] binder = new byte[16];
                BinaryPrimitives.WriteInt64LittleEndian(binder.AsSpan(0, 8), Marshal.ReadInt64(descriptor, 8));
                BinaryPrimitives.WriteInt64LittleEndian(binder.AsSpan(8, 8), Marshal.ReadInt64(descriptor, 16));
                return new Guid(binder, bigEndian: true);
            }
            void CompareManaged(int count, long finalValue, bool casWritten)
            {
                byte[] payload = new byte[bytes.Length];
                Marshal.Copy(input, payload, 0, payload.Length);
                var decoded = PortableTypedBinary.DecodePayload(payload);
                Assert.Equal(payload, PortableTypedBinary.EncodePayload(decoded));
                byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
                    [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical,
                        "{}"u8.ToArray())], null));
                byte[] image = PortableTypedBinary.EncodeModule(ast, decoded);
                Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodeModule(image)));
                int[] nativeOrder = Enumerable.Range(1, count).Where(n => SemanticKind(n).HasValue).ToArray();
                var nativeIndex = nativeOrder.Select((ordinal, index) => (ordinal, index))
                    .ToDictionary(x => (long)x.ordinal, x => x.index);
                foreach (bool parallel in new[] { false, true })
                {
                    var managed = PortableTypedTemporal.RunProcessModule(image, fuel: 20, maxDepth: 2,
                        maxStack: 64, parallel: parallel);
                    using var snapshot = managed.Snapshot;
                    Assert.All(managed.Results, result => Assert.Null(result.Fault));
                    Assert.Equal(0L, managed.Results[0].Value!.Value.Bits);
                    Assert.Equal(finalValue, managed.Results[1].Value!.Value.Bits);
                    Assert.Equal(managed.Results[0].Value!.Value.Bits, Marshal.ReadInt64(states, 5 * 8));
                    Assert.Equal(managed.Results[1].Value!.Value.Bits, Marshal.ReadInt64(states, (11 + 5) * 8));
                    var managedOrder = managed.Events.Where(e => e.Effect is { } effectData &&
                        Comparable(effectData.Kind)).ToArray();
                    Assert.Equal(nativeOrder.Length, managedOrder.Length);
                    var managedIndex = managedOrder.Select((entry, index) => (entry.Id, index))
                        .ToDictionary(x => x.Id, x => x.index);
                    var managedClocks = managed.Events.ToDictionary(e => e.Id, e => e.LogicalTime);
                    for (int k = 0; k < nativeOrder.Length; k++)
                    {
                        int ordinal = nativeOrder[k];
                        var published = managedOrder[k];
                        var semantic = published.Effect!;
                        Assert.Equal(SemanticKind(ordinal)!.Value, semantic.Kind);
                        Assert.Equal(Event(ordinal, 1), checked((long)published.Id.Context.Ordinal));
                        var site = semantic.Typed!.Instruction!;
                        Assert.Equal(Event(ordinal, 6), checked((long)site.Activation.ActivationOrdinal));
                        Assert.Equal(Event(ordinal, 7), (long)site.Activation.FunctionIndex);
                        Assert.Equal(Event(ordinal, 8), (long)site.InstructionOrdinal);
                        // Explicit dependency IDs are translated to the same
                        // semantic-event index, never compared as raw ordinals.
                        long[] nativeDependencies = new[] { Event(ordinal, 12), Event(ordinal, 21), Event(ordinal, 22) }
                            .Where(n => n != 0).Distinct().ToArray();
                        int[] actualEdges = nativeDependencies.Select(n => nativeIndex[n]).Order().ToArray();
                        int[] referenceEdges = semantic.Dependencies.Select(id => managedIndex[id]).Distinct().Order().ToArray();
                        Assert.Equal(referenceEdges, actualEdges);
                        foreach (long dependency in nativeDependencies)
                        {
                            Assert.True(dependency < ordinal);
                            Assert.True(Event(checked((int)dependency), 3) < Event(ordinal, 3));
                        }
                        Assert.All(semantic.Dependencies, id => Assert.True(managedClocks[id] < published.LogicalTime));
                        if (semantic.Shared is { } shared)
                        {
                            Assert.Equal(new long[] {
                                checked((long)shared.Location), (long)shared.Primitive,
                                unchecked((long)shared.Before), unchecked((long)shared.After),
                                checked((long)shared.BeforeVersion), checked((long)shared.AfterVersion),
                                unchecked((long)shared.Operand), unchecked((long)shared.Expected),
                                shared.Written ? 1L : 0L
                            }, new long[] {
                                Event(ordinal, 26), Event(ordinal, 28), Event(ordinal, 29), Event(ordinal, 30),
                                Event(ordinal, 31), Event(ordinal, 32), Event(ordinal, 33), Event(ordinal, 34),
                                Event(ordinal, 35)
                            });
                            if (semantic.Kind == PortableTemporalEffectKind.SharedCompareExchange)
                            {
                                Assert.Equal(casWritten, shared.Written);
                                Assert.Equal(casWritten ? 1L : 0L, Event(ordinal, 19));
                            }
                        }
                        if (semantic.DesignationMessage is { } message)
                        {
                            bool sending = semantic.Kind == PortableTemporalEffectKind.MessageSend;
                            Assert.Equal(sending ? message.Source : message.Destination, (ulong)Event(ordinal, 1));
                            Assert.Equal(sending ? message.Destination : message.Source, (ulong)Event(ordinal, 17));
                            Assert.Equal(message.Location.GetValueOrDefault(), (ulong)Event(ordinal, 19));
                            Assert.Equal((long)message.Primitive, Event(ordinal, 18));
                            Assert.Equal(sending ? message.SourceBinder : message.DestinationBinder, Binder(ordinal));
                            Assert.Equal(from, message.SourceBinder);
                            Assert.Equal(to, message.DestinationBinder);
                        }
                        if (semantic.Kind is PortableTemporalEffectKind.SharedCreate or PortableTemporalEffectKind.SharedRetire)
                        {
                            Assert.Equal(semantic.Value, (ulong)Event(ordinal, 19));
                            if (semantic.Kind == PortableTemporalEffectKind.SharedCreate)
                            {
                                Assert.Equal(semantic.Auxiliary, (ulong)Event(ordinal, 29));
                                Assert.Equal((long)semantic.ReferentType!.Value, Event(ordinal, 18));
                            }
                        }
                    }
                }
            }
            CompareManaged(journalCount, 146, casWritten: false);
            // Change only the expected CAS literal. Both runtimes must
            // decode the new artifact, commit the successful CAS, and
            // transfer the changed value with the new writer dependency.
            int expectedLiteral = Site(0, 3) + 5;
            Marshal.WriteInt64(input, expectedLiteral, 146);
            RefreshDigest();
            Fresh();
            Assert.Equal(20L, Schedule());
            Assert.Equal(74L, Marshal.ReadInt64(states, (11 + 5) * 8));
            Assert.Equal(9L, Event(16, 21));
            CompareManaged(journalCount, 74, casWritten: true);
            Marshal.WriteInt64(input, expectedLiteral, 73);
            RefreshDigest();
            Assert.Equal(1L, Admit());
            Assert.Equal(2L, Prepare());
            Assert.Equal(0L, Schedule(19)); // journal exhaustion invalidates everything
            Assert.Equal(0L, Marshal.ReadInt64(run));
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(frames, (frameStride + 3) * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(states, 22 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(scalarQueue, 12 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(events, 39 * 24 * 8));
            Assert.Equal(0L, Invoke("TemporalTypedVerifyFlow", Address(input), bytes.Length.ToString(), Address(types),
                Address(functions), Address(sites), Address(flow), "1031"));
            Assert.Equal(0L, Invoke("TemporalTypedReadBatchRoots", Address(input), bytes.Length.ToString(),
                Address(types), "17", Address(functions), "19", Address(topology), "8"));

            // Isolated shared-dynamic staging: actual created then retired
            // identity, fresh admission, no execution or causal promotion.
            Assert.Equal(1L, Admit());
            Assert.Equal(2L, Prepare());
            nint checkpointControl = Alloc(20), frontier = Alloc(11), dynamicImage = Alloc(28);
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(checkpointControl), "20"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageBegin", Address(run), Address(checkpointControl), "20", "0"));
            Marshal.Copy(new long[] { 20, 1, 2, 0, 20, 22, 12, 1, 24, 2, 0 }, 0, frontier, 11);
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageFrontier", Address(run),
                Address(checkpointControl), "20", Address(frontier), "11", "20", "20",
                Address(states), "22", Address(scalarQueue), "12", "1", Address(effect), "24"));
            long dynamicWorkCells = Invoke("TemporalTypedMediumCheckpointDynamicWorkCells", Address(run), Address(checkpointControl), "20");
            Assert.Equal(3L, dynamicWorkCells);
            nint dynamicWork = Alloc((int)dynamicWorkCells);
            long StageDynamic() => Invoke("TemporalTypedMediumCheckpointStageSharedDynamic", Address(run),
                Address(checkpointControl), "20", Address(dynamicImage), "28", Address(dynamicWork), dynamicWorkCells.ToString());
            long[] freshDynamic = new long[28], actualDynamic = new long[28];
            Marshal.Copy(dynamicTable, freshDynamic, 0, 28);
            foreach (var mutation in new (int Cell, long Value)[]
            {
                (1, 123),  // serialized pointer
                (21, 1),   // replenished creator quota
                (27, savedDynamic[27] ^ 1), // changed exact resolution rights
                (14, 21),  // future retirement
                (11, 42),  // nonzero retired content
                (7, 18)    // wrong lifetime frontier
            })
            {
                Marshal.Copy(savedDynamic, 0, dynamicImage, 28);
                Marshal.WriteInt64(dynamicImage, mutation.Cell * 8, mutation.Value);
                Assert.Equal(0L, StageDynamic());
                Marshal.Copy(dynamicTable, actualDynamic, 0, 28);
                Assert.Equal(freshDynamic, actualDynamic);
            }
            Marshal.Copy(savedDynamic, 0, dynamicImage, 28);
            Assert.Equal(1L, StageDynamic());
            Marshal.Copy(dynamicTable, actualDynamic, 0, 28);
            Assert.Equal(table.ToInt64(), actualDynamic[1]);
            actualDynamic[1] = 0;
            Assert.Equal(savedDynamic, actualDynamic);
            long CheckpointCommon(int context, string key, long identity) =>
                Invoke("TemporalTypedMediumCheckpointCommonResolved", Address(run), Address(checkpointControl),
                    "20", context.ToString(), key, identity.ToString());
            // The common designation retains identity after retirement,
            // not permission to read content or execute the candidate.
            Assert.Equal(1L, CheckpointCommon(1, fromType, 1));
            Assert.Equal(1L, CheckpointCommon(2, toType, 1));
            Assert.Equal(0L, CheckpointCommon(2, fromType, 1));
            Assert.Equal(0L, CheckpointCommon(1, toType, 1));
            Assert.Equal(1L, CheckpointCommon(1, fromType, 2)); // retired dynamic identity
            Assert.Equal(0L, CheckpointCommon(2, toType, 2)); // never delivered
            Assert.Equal(0L, CheckpointCommon(1, fromType, 3)); // never issued
            Assert.Equal(0L, CheckpointCommon(1, fromType, 0));
            Assert.Equal(0L, CheckpointCommon(1, scalarType, 1));
            Assert.Equal(0L, CheckpointCommon(3, fromType, 1));
            Assert.Equal(0L, Common(1, fromType, 1, 0)); // normal entry remains locked
            Assert.Equal(0L, Common(1, fromType, 2, 0));
            // Exercise the common-origin arm of the frame proof directly.
            long CommonOrigin(int context, string key, long bits, int origin) =>
                Invoke("TemporalTypedCheckpointOriginMatches", Address(receipt), context.ToString(), key,
                    bits.ToString(), origin.ToString(), "0", "0", "0", "0");
            Assert.Equal(1L, CommonOrigin(1, fromType, 2, 8195));
            Assert.Equal(0L, CommonOrigin(2, toType, 2, 8195));
            Assert.Equal(0L, CommonOrigin(1, fromType, 2, 1));
            Assert.Equal(0L, CommonOrigin(1, fromType, 999, 8195));
            Marshal.Copy(dynamicTable, actualDynamic, 0, 28);
            actualDynamic[1] = 0;
            Assert.Equal(savedDynamic, actualDynamic); // proof read-only
            Assert.Equal(0L, Marshal.ReadInt64(run));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    internal static void MeasureNativeAffineScheduler(Action<string> output)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var root = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: ulong.MaxValue),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 3),
             new(PortableTypedOperation.Scalar, Opcode: 0x22),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 7),
             new(PortableTypedOperation.Scalar, Opcode: 0x20),
             new(PortableTypedOperation.Scalar, Opcode: 0x25),
             new(PortableTypedOperation.Jump, 1)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)], []);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root],
            Topology: new PortableTypedProcessTopology([new("Root", 0)], [], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(19), topology = Alloc(5), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(32), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(1024),
                work = Alloc(4), origins = Alloc(1024), effects = Alloc(8), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(13), arena = Alloc(28), ledger = Alloc(18), operands = Alloc(1028);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Admit() => Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", Address(types), "64", Address(functions), "19",
                Address(topology), "5", Address(header), Address(names), "2304", Address(locations), "3",
                Address(grants), "0", Address(authorities), "0", Address(relations), "0", Address(designations), "0",
                Address(trusted), binding.Length.ToString(), Address(table), "11", Address(dynamicTable), "20",
                Address(queue), "1", "1", "1", "1", Address(sites), "32", Address(pool), "512", "32",
                Address(scratch), "128", Address(work), "4", Address(flow), "1024", Address(origins), "1024",
                Address(effects), "8", Address(receipt), "18");
            long Prepare() => Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                "2", "4", "2", Address(frames), "13", Address(arena), "28", Address(ledger), "18", Address(operands), "1028");
            const int windowCells = 128 * 39, ownerCells = 871, arenaCells = 4096, scratchCells = 512;
            nint control = Alloc(20), state = Alloc(11), scalarQueue = Alloc(12),
                effect = Alloc(24), window = Alloc(windowCells), owner = Alloc(ownerCells),
                causalArena = Alloc(arenaCells), causalScratch = Alloc(scratchCells);
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            int Entry(string name) => runtime.AuthorityEntries["TemporalTyped" + name];
            ulong Native(int entry, ulong[] args) => runtime.Image.Invoke(entry, args.AsSpan());
            int scalarEntry = Entry("ScheduleMediumPaged"), regionalEntry = Entry("ScheduleMediumPagedRegional"),
                resolveEntry = Entry("MediumPagedResolve"), catchEntry = Entry("MediumPagedCausalCatchUp"),
                ackEntry = Entry("MediumPagedAcknowledge"), counterEntry = Entry("MediumCausalCompactCounter");
            ulong[] scalar = [Addr(run), 0, Addr(state), 11, Addr(scalarQueue), 12, 1, Addr(effect), 24,
                Addr(window), windowCells, Addr(control), 20];
            ulong[] regional = [.. scalar, 128UL];
            ulong[] resolve = [Addr(control), 20, Addr(window), 0, 0, 0, 0];
            ulong[] catchUp = [Addr(control), 20, Addr(owner), ownerCells, Addr(causalArena), arenaCells,
                Addr(causalScratch), scratchCells, 0];
            ulong[] ack = [Addr(control), 20, 0];
            ulong[] counter = [Addr(owner), ownerCells, Addr(causalArena), arenaCells,
                0, 1, Addr(causalScratch), scratchCells];
            void Accept(ulong ordinal)
            {
                if (Native(catchEntry, catchUp) != 1)
                    throw new InvalidOperationException("Native benchmark causal catch-up rejected");
                ack[2] = ordinal;
                if (Native(ackEntry, ack) != 1)
                    throw new InvalidOperationException("Native benchmark acknowledgement rejected");
            }
            void Start(int turns)
            {
                Assert.Equal(1L, Admit());
                Assert.Equal(1L, Prepare());
                Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
                Assert.Equal(1L, Invoke("TemporalTypedMediumCausalCompactIntervalInit",
                    Address(owner), ownerCells.ToString(), Address(causalArena), arenaCells.ToString(), "1", "3"));
                scalar[1] = regional[1] = (ulong)turns + 1;
                Assert.Equal(5UL, Native(scalarEntry, scalar));
                Accept(1);
                Assert.Equal(4UL, Native(scalarEntry, scalar));
                Assert.Equal(5UL, Native(resolveEntry, resolve));
                Accept(2);
            }
            output("native-affine-scheduler,turns,mode,sample,ns_per_turn,windows,scalar_resolutions,max_window,logical_history_bytes");
            output("native-affine-scheduler-phases,turns,mode,sample,total_ns_per_turn,schedule_ns_per_turn,resolve_ns_per_turn,causal_ns_per_turn,ack_ns_per_turn,unattributed_ns_per_turn,windows,scalar_resolutions");
            foreach (int turns in new[] { 4092, 16380 })
            {
                ulong expected = ulong.MaxValue;
                for (int i = 0; i < turns / 6; i++) expected = unchecked(expected * 3 + 8);
                // Separate uninstrumented throughput and instrumented
                // phase passes. Never subtract guessed timer overhead.
                for (int phasePass = 0; phasePass < 2; phasePass++)
                for (int sample = -1; sample < 3; sample++)
                for (int variant = 0; variant < 2; variant++)
                {
                    bool useRegional = (variant + sample + 1) % 2 == 1;
                    Start(turns);
                    ulong current = 2, windows = 0, resolutions = 0, maxWindow = 0;
                    long scheduleTicks = 0, resolveTicks = 0, causalTicks = 0, ackTicks = 0;
                    bool profile = phasePass != 0;
                    long start = System.Diagnostics.Stopwatch.GetTimestamp();
                    while (current < (ulong)turns + 2)
                    {
                        long mark = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        ulong status = useRegional ? Native(regionalEntry, regional) : Native(scalarEntry, scalar);
                        if (profile) scheduleTicks += System.Diagnostics.Stopwatch.GetTimestamp() - mark;
                        if (status == 4)
                        {
                            if (profile) mark = System.Diagnostics.Stopwatch.GetTimestamp();
                            status = Native(resolveEntry, resolve);
                            if (profile) resolveTicks += System.Diagnostics.Stopwatch.GetTimestamp() - mark;
                            resolutions++;
                        }
                        if (status != 5)
                            throw new InvalidOperationException($"Native scheduler rejected at {current}: {status}");
                        ulong next = Read(control, 1), count = Read(control, 18);
                        if (next <= current || next > (ulong)turns + 2 || count != next - current)
                            throw new InvalidOperationException("Native scheduler produced invalid window");
                        if (profile)
                        {
                            mark = System.Diagnostics.Stopwatch.GetTimestamp();
                            if (Native(catchEntry, catchUp) != 1)
                                throw new InvalidOperationException("Native benchmark causal catch-up rejected");
                            causalTicks += System.Diagnostics.Stopwatch.GetTimestamp() - mark;
                            ack[2] = next;
                            mark = System.Diagnostics.Stopwatch.GetTimestamp();
                            if (Native(ackEntry, ack) != 1)
                                throw new InvalidOperationException("Native benchmark acknowledgement rejected");
                            ackTicks += System.Diagnostics.Stopwatch.GetTimestamp() - mark;
                        }
                        else Accept(next);
                        windows++;
                        maxWindow = Math.Max(maxWindow, count);
                        current = next;
                    }
                    double ns = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds / turns;
                    Assert.Equal(expected, Read(operands, 66));
                    Assert.Equal(1UL, Read(frames, 7));
                    Assert.Equal(1UL, Read(frames, 8));
                    Assert.Equal(0UL, Read(state, 1));
                    Assert.Equal(current, Read(owner, 2));
                    Assert.Equal(1UL, Read(owner, 866));
                    Assert.Equal(2UL, Read(causalArena, 1));
                    foreach (ulong ordinal in new[] { 1UL, 2UL, current / 2, current })
                    {
                        counter[4] = ordinal;
                        Assert.Equal(ordinal, Native(counterEntry, counter));
                    }
                    if (useRegional) Assert.True(maxWindow >= 12);
                    else Assert.Equal((ulong)turns, resolutions);
                    if (sample >= 0)
                    {
                        if (!profile)
                            output(FormattableString.Invariant($"native-affine-scheduler,{turns},{(useRegional ? "regional" : "scalar")},{sample},{ns:F1},{windows},{resolutions},{maxWindow},{(871UL + Read(causalArena, 1)) * 8}"));
                        else
                        {
                            double scale = 1e9 / System.Diagnostics.Stopwatch.Frequency / turns;
                            double scheduleNs = scheduleTicks * scale, resolveNs = resolveTicks * scale,
                                causalNs = causalTicks * scale, ackNs = ackTicks * scale;
                            double unattributed = ns - scheduleNs - resolveNs - causalNs - ackNs;
                            output(FormattableString.Invariant($"native-affine-scheduler-phases,{turns},{(useRegional ? "regional" : "scalar")},{sample},{ns:F1},{scheduleNs:F1},{resolveNs:F1},{causalNs:F1},{ackNs:F1},{unattributed:F1},{windows},{resolutions}"));
                        }
                    }
                }
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeAffinePairPowerMatchesManagedAndIndependentIteration()
    {
        var runtime = NativeRuntime.Value;
        int entry = runtime.AuthorityEntries["TemporalTypedAffinePairPowerApply"];
        int directPower = runtime.AuthorityEntries["TemporalTypedAffinePairMemoPowerDirect"];
        int form = runtime.AuthorityEntries["TemporalTypedAffinePoweredForm"];
        int nativeForm = runtime.AuthorityEntries["TemporalTypedAffinePoweredFormNative"];
        nint output = Marshal.AllocHGlobal(16);
        nint memo = Marshal.AllocHGlobal(25 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(output, i * 8));
            var random = new Random(55063);
            var bytes = new byte[8];
            ulong Next() { random.NextBytes(bytes); return BinaryPrimitives.ReadUInt64LittleEndian(bytes); }
            ulong[] args = new ulong[11];
            args[9] = Addr(output); args[10] = 2;
            for (int trial = 0; trial < 96; trial++)
            {
                ulong a = Next(), b = Next(), c = Next(), d = Next(), e = Next(), f = Next();
                if (trial % 4 == 0) { a = 0; b = 0; }
                if (trial % 4 == 1) { a = 33; b = 1; c = 0; d = 0; e = 1; f = 1; }
                ulong x = Next(), y = trial % 2 == 0 ? ulong.MaxValue : Next();
                var map = new PortableAffinePair(new(a, b, c), new(d, e, f));
                args[0] = a; args[1] = b; args[2] = c; args[3] = d; args[4] = e; args[5] = f;
                args[6] = x; args[7] = y;
                foreach (ulong n in new ulong[] { 0, 1, 2, 3, 7, 31, 64, 257, 1UL << 63, ulong.MaxValue })
                {
                    args[8] = n;
                    Assert.Equal(1UL, runtime.Image.Invoke(entry, args.AsSpan()));
                    var power = map.Power(n);
                    var expected = power.Apply(x, y);
                    Assert.Equal(expected, (Read(0), Read(1)));
                    ulong[] formArgs = [power.X.X, power.X.Y, power.X.Constant, x, y];
                    Assert.Equal(expected.X, runtime.Image.Invoke(form, formArgs.AsSpan()));
                    Assert.Equal(expected.X, runtime.Image.Invoke(nativeForm, formArgs.AsSpan()));
                    formArgs[0] = power.Y.X; formArgs[1] = power.Y.Y; formArgs[2] = power.Y.Constant;
                    Assert.Equal(expected.Y, runtime.Image.Invoke(nativeForm, formArgs.AsSpan()));
                    ulong[] directArgs = [a, b, c, d, e, f, n, Addr(memo)];
                    Assert.Equal(1UL, runtime.Image.Invoke(directPower, directArgs.AsSpan()));
                    ulong ReadMemo(int index) => unchecked((ulong)Marshal.ReadInt64(memo, index * 8));
                    Assert.Equal(n, ReadMemo(17));
                    Assert.Equal((power.X.X, power.X.Y, power.X.Constant, power.Y.X, power.Y.Y, power.Y.Constant),
                        (ReadMemo(18), ReadMemo(19), ReadMemo(20), ReadMemo(21), ReadMemo(22), ReadMemo(23)));
                    if (n <= 257)
                    {
                        ulong ex = x, ey = y;
                        for (ulong i = 0; i < n; i++)
                            (ex, ey) = (unchecked(a * ex + b * ey + c), unchecked(d * ex + e * ey + f));
                        Assert.Equal((ex, ey), expected);
                    }
                }
            }
            ulong first = Read(0), second = Read(1);
            args[10] = 1;
            Assert.Equal(0UL, runtime.Image.Invoke(entry, args.AsSpan()));
            Assert.Equal((first, second), (Read(0), Read(1)));
            args[9] = 0; args[10] = 2;
            Assert.Equal(0UL, runtime.Image.Invoke(entry, args.AsSpan()));
            ulong[] invalidPower = [1, 0, 0, 0, 1, 0, 2, 0];
            Assert.Equal(0UL, runtime.Image.Invoke(directPower, invalidPower.AsSpan()));
        }
        finally { Marshal.FreeHGlobal(memo); Marshal.FreeHGlobal(output); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeAffinePairCompilerMatchesManagedCertificate(bool nonlinear)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        PortableTypedInstruction Scalar(byte opcode) => new(PortableTypedOperation.Scalar, Opcode: opcode);
        PortableTypedInstruction Stack(byte opcode) => new(PortableTypedOperation.Stack, Opcode: opcode);
        var root = new PortableTypedFunction([], 0, integer,
            nonlinear
                ? [Push(ulong.MaxValue), Push(17), Scalar(0x22), Stack(0x13), new(PortableTypedOperation.Jump, 2)]
                : [Push(ulong.MaxValue), Push(17), Stack(0x14), Push(33),
                   Scalar(0x22), Stack(0x16), Scalar(0x20), Stack(0x14), Scalar(0x25), new(PortableTypedOperation.Jump, 2)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)], []);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root],
            Topology: new PortableTypedProcessTopology([new("Root", 0)], [], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(19), topology = Alloc(5), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(32), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(1024),
                work = Alloc(4), origins = Alloc(1024), effects = Alloc(8), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Admit() => Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", Address(types), "64", Address(functions), "19",
                Address(topology), "5", Address(header), Address(names), "2304", Address(locations), "3",
                Address(grants), "0", Address(authorities), "0", Address(relations), "0", Address(designations), "0",
                Address(trusted), binding.Length.ToString(), Address(table), "11", Address(dynamicTable), "20",
                Address(queue), "1", "1", "1", "1", Address(sites), "32", Address(pool), "512", "32",
                Address(scratch), "128", Address(work), "4", Address(flow), "1024", Address(origins), "1024",
                Address(effects), "8", Address(receipt), "18");
            Assert.Equal(1L, Admit());
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            nint forms = Alloc(195);
            int entry = runtime.AuthorityEntries["TemporalTypedAffinePairCompile"];
            ulong key = runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedInternScalar"],
                new ulong[] { Addr(pool), 10, 0 }.AsSpan());
            Assert.NotEqual(0UL, key);
            ulong[] args = [Addr(input), (ulong)bytes.Length, Addr(functions), Addr(sites),
                Addr(pool), 0, 2, key, 2, Addr(forms), 195];
            ulong Compile() => runtime.Image.Invoke(entry, args.AsSpan());
            var plan = new PortableTypedRegionPlan(root, new PortableTypedLexicalTopology(root));
            bool managed = plan.TryCompileAffinePairCycle(2, out var cycle);
            Assert.Equal(!nonlinear, managed);
            ulong period = Compile();
            if (nonlinear)
            {
                Assert.Equal(0UL, period);
                return;
            }
            Assert.Equal((ulong)cycle.Period, period);
            var transform = new PortableAffinePair(new(Read(forms, 1), Read(forms, 66), Read(forms, 131)),
                new(Read(forms, 2), Read(forms, 67), Read(forms, 132)));
            Assert.Equal(cycle.Transform, transform);
            Assert.Equal(new PortableAffinePair(new(33, 1, 0), new(0, 1, 1)), transform);
            args[8] = 63; Assert.Equal(period, Compile());
            args[8] = 64; Assert.Equal(0UL, Compile()); // transient PUSH/OVER overflow
            args[8] = 1; Assert.Equal(0UL, Compile());
            args[8] = 2; args[6] = 3; Assert.Equal(0UL, Compile()); // wrong back edge
            args[6] = 2; args[10] = 194; Assert.Equal(0UL, Compile());
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    internal static void MeasureNativeVirtualPairScheduler(Action<string> output)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        PortableTypedInstruction Scalar(byte opcode) => new(PortableTypedOperation.Scalar, Opcode: opcode);
        PortableTypedInstruction Stack(byte opcode) => new(PortableTypedOperation.Stack, Opcode: opcode);
        var root = new PortableTypedFunction([], 0, integer,
            [Push(ulong.MaxValue), Push(17), Stack(0x14), Push(33),
             Scalar(0x22), Stack(0x16), Scalar(0x20), Stack(0x14),
             Scalar(0x25), new(PortableTypedOperation.Jump, 2)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)], []);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root],
            Topology: new PortableTypedProcessTopology([new("Root", 0)], [], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(19), topology = Alloc(5), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(32), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(1024),
                work = Alloc(4), origins = Alloc(1024), effects = Alloc(8), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(13), arena = Alloc(28), ledger = Alloc(18), operands = Alloc(1028);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Admit() => Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", Address(types), "64", Address(functions), "19",
                Address(topology), "5", Address(header), Address(names), "2304", Address(locations), "3",
                Address(grants), "0", Address(authorities), "0", Address(relations), "0", Address(designations), "0",
                Address(trusted), binding.Length.ToString(), Address(table), "11", Address(dynamicTable), "20",
                Address(queue), "1", "1", "1", "1", Address(sites), "32", Address(pool), "512", "32",
                Address(scratch), "128", Address(work), "4", Address(flow), "1024", Address(origins), "1024",
                Address(effects), "8", Address(receipt), "18");
            long Prepare() => Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                "2", "4", "2", Address(frames), "13", Address(arena), "28", Address(ledger), "18", Address(operands), "1028");
            const int materialCells = 128 * 39, ownerCells = 871, arenaCells = 4096;
            nint control = Alloc(20), state = Alloc(11), scalarQueue = Alloc(12), effect = Alloc(24),
                window = Alloc(materialCells), owner = Alloc(ownerCells), causalArena = Alloc(arenaCells),
                causalScratch = Alloc(512), segment = Alloc(14), request = Alloc(12), durable = Alloc(12),
                providerScratch = Alloc(44);
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            int Entry(string name) => runtime.AuthorityEntries["TemporalTyped" + name];
            ulong Native(int entry, ulong[] args) => runtime.Image.Invoke(entry, args.AsSpan());
            int scalarEntry = Entry("ScheduleMediumPaged"), pairEntry = Entry("MediumExecuteAffinePairCycle"),
                virtualEntry = Entry("ScheduleMediumPagedVirtual"), resolveEntry = Entry("MediumPagedResolve"),
                catchEntry = Entry("MediumPagedCausalCatchUp"), virtualCatchEntry = Entry("MediumVirtualCausalCatchUp"),
                ackEntry = Entry("MediumPagedAcknowledge"), virtualAckEntry = Entry("MediumVirtualAcknowledge"),
                prepareEntry = Entry("JournalProviderVirtualPrepare"), providerAckEntry = Entry("JournalProviderVirtualAcknowledge");
            ulong[] scalar = [Addr(run), 0, Addr(state), 11, Addr(scalarQueue), 12, 1, Addr(effect), 24,
                Addr(window), materialCells, Addr(control), 20];
            ulong[] pair = [Addr(control), 20, 0, 128, Addr(window), materialCells];
            ulong[] virt = [Addr(run), 0, Addr(state), 11, Addr(scalarQueue), 12, 1, Addr(effect), 24,
                Addr(window), 234, Addr(control), 20, 0, Addr(owner), ownerCells, Addr(causalArena), arenaCells];
            ulong[] resolve = [Addr(control), 20, Addr(window), 0, 0, 0, 0];
            ulong[] catchUp = [Addr(control), 20, Addr(owner), ownerCells, Addr(causalArena), arenaCells,
                Addr(causalScratch), 512, 0];
            ulong[] virtualCatch = [Addr(control), 20, Addr(owner), ownerCells, Addr(causalArena), arenaCells];
            ulong[] ack = [Addr(control), 20, 0];
            ulong[] prepare = [Addr(control), 20, Addr(segment), 14, Addr(request), 12, Addr(providerScratch), 352];
            ulong[] providerAck = [Addr(control), 20, Addr(segment), 14, Addr(request), 12,
                Addr(durable), 12, Addr(providerScratch), 352];
            var prefixRows = new long[3 * 39];
            void Start(int turns)
            {
                Assert.Equal(1L, Admit()); Assert.Equal(1L, Prepare());
                Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
                Assert.Equal(1L, Invoke("TemporalTypedMediumCausalCompactIntervalInit",
                    Address(owner), ownerCells.ToString(), Address(causalArena), arenaCells.ToString(), "1", "3"));
                scalar[1] = virt[1] = (ulong)turns + 2;
                virt[13] = (ulong)turns;
                for (int i = 0; i < 3; i++)
                {
                    ulong status = Native(scalarEntry, scalar);
                    if (i != 0)
                    {
                        Assert.Equal(4UL, status);
                        status = Native(resolveEntry, resolve);
                    }
                    Assert.Equal(5UL, status);
                    Marshal.Copy(window, prefixRows, i * 39, 39);
                    Assert.Equal(1UL, Native(catchEntry, catchUp));
                    ack[2] = (ulong)i + 1;
                    Assert.Equal(1UL, Native(ackEntry, ack));
                }
            }
            double Ns(long start) => System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalNanoseconds;
            output("native-pair-region,turns,mode,sample,total_ns,ns_per_turn,windows,output_bytes,causal_live_bytes");
            output("native-pair-persistence,turns,sample,schedule_ns,causal_ns,seal_hash_ns,host_publish_ns,receipt_ack_ns,segment_bytes");
            output("managed-pair-workload,turns,sample,total_ns,logical_events,allocated_bytes,covered_instructions");
            foreach (int turns in new[] { 128, 1024, 10_000, 100_000, 999_992 })
            {
                ulong x = ulong.MaxValue, y = 17;
                for (int i = 0; i < turns / 8; i++) (x, y) = (unchecked(33 * x + y), unchecked(y + 1));
                void CheckState()
                {
                    Assert.Equal(x, Read(operands, 66)); Assert.Equal(y, Read(operands, 67));
                    Assert.Equal(2UL, Read(frames, 7)); Assert.Equal(2UL, Read(frames, 8));
                    Assert.Equal(0UL, Read(state, 1));
                    Assert.Equal((ulong)turns + 3, Read(owner, 2));
                    Assert.Equal(1UL, Read(owner, 866));
                }
                // Rotate order, warm each path, report uninstrumented totals.
                for (int sample = -1; sample < 5; sample++)
                for (int variant = 0; variant < 2; variant++)
                {
                    bool useVirtual = (variant + sample + 1) % 2 == 1;
                    Start(turns);
                    ulong current = 3, windows = 0, outputBytes = 0;
                    long start = System.Diagnostics.Stopwatch.GetTimestamp();
                    while (current < (ulong)turns + 3)
                    {
                        pair[2] = current;
                        ulong status = useVirtual ? Native(virtualEntry, virt) : Native(pairEntry, pair);
                        if (status != (useVirtual ? 6UL : 5UL))
                            throw new InvalidOperationException($"Pair scheduler rejected {turns}/{useVirtual}/{current}: {status}");
                        ulong next = Read(control, 1), count = Read(control, 18);
                        if (next <= current || next > (ulong)turns + 3 || next - current != count)
                            throw new InvalidOperationException("Invalid pair region frontier.");
                        if (Native(useVirtual ? virtualCatchEntry : catchEntry, useVirtual ? virtualCatch : catchUp) != 1)
                            throw new InvalidOperationException("Pair causal publication failed.");
                        ack[2] = next;
                        if (Native(useVirtual ? virtualAckEntry : ackEntry, ack) != 1)
                            throw new InvalidOperationException("Pair acknowledgement failed.");
                        windows++; outputBytes += useVirtual ? 64UL : count * 312;
                        current = next;
                    }
                    double elapsed = Ns(start);
                    CheckState();
                    if (useVirtual) Assert.Equal(1UL, windows);
                    if (sample >= 0)
                        output(FormattableString.Invariant($"native-pair-region,{turns},{(useVirtual ? "virtual" : "materialized")},{sample},{elapsed:F1},{elapsed / turns:F3},{windows},{outputBytes},{(871UL + Read(causalArena, 1)) * 8}"));
                }

                // Equal observation windows: isolate static certificate
                // reuse without conflating it with larger virtual batches.
                if (turns == 100_000)
                {
                    nint memo = Alloc(25);
                    int memoInit = Entry("MediumAffinePairMemoInit");
                    int memoEntry = Entry("MediumExecuteAffinePairVirtualMemo");
                    int fusedEntry = Entry("MediumExecuteAffinePairVirtualMemoFused");
                    int rootEntry = Entry("MediumExecuteAffinePairVirtualMemoRoot");
                    int directPowerEntry = Entry("MediumExecuteAffinePairVirtualMemoDirectPower");
                    int formEntry = Entry("MediumExecuteAffinePairVirtualMemoForm");
                    int nativeFormEntry = Entry("MediumExecuteAffinePairVirtualMemoNative");
                    int directEntry = Entry("MediumExecuteAffinePairVirtual");
                    int virtualMemoEntry = Entry("ScheduleMediumPagedVirtualMemo");
                    int publishEntry = Entry("ScheduleMediumPagedVirtualPublish");
                    int optimizedEntry = Entry("ScheduleMediumPagedVirtualOptimized");
                    int fusedCatchEntry = Entry("MediumVirtualCausalCatchUpFused");
                    ulong[] virtualMemo = [.. virt, Addr(memo), 25UL];
                    ulong[] direct = [Addr(control), 20, 0, 128, Addr(window), 234];
                    ulong[] cached = [.. direct, Addr(memo), 17UL];
                    output("native-pair-memo,mode,sample,turns,windows,first_schedule_ns,mean_hot_schedule_ns,total_ns_per_window,hits,power_hits");
                    for (int sample = -1; sample < 5; sample++)
                    for (int variant = 0; variant < 13; variant++)
                    {
                        int mode = (variant + sample + 1) % 13;
                        bool useMemo = mode is not (0 or 4);
                        bool usePower = mode is not (0 or 1 or 4);
                        ulong extent = usePower ? 25UL : 17UL;
                        cached[7] = extent;
                        Start(turns);
                        Array.Copy(virt, virtualMemo, virt.Length);
                        virt[13] = virtualMemo[13] = 128;
                        Assert.Equal(1UL, Native(memoInit, [Addr(memo), extent]));
                        ulong current = 3, windows = 0;
                        double first = 0, hot = 0;
                        long start = System.Diagnostics.Stopwatch.GetTimestamp();
                        while (current < (ulong)turns + 3)
                        {
                            direct[2] = cached[2] = current;
                            long mark = System.Diagnostics.Stopwatch.GetTimestamp();
                            ulong status = mode switch
                            {
                                4 => Native(virtualEntry, virt),
                                5 => Native(virtualMemoEntry, virtualMemo),
                                6 => Native(rootEntry, cached),
                                7 => Native(directPowerEntry, cached),
                                8 => Native(virtualMemoEntry, virtualMemo),
                                9 => Native(publishEntry, virtualMemo),
                                10 => Native(formEntry, cached),
                                11 => Native(nativeFormEntry, cached),
                                12 => Native(optimizedEntry, virtualMemo),
                                _ => useMemo ? Native(mode == 3 ? fusedEntry : memoEntry, cached) : Native(directEntry, direct)
                            };
                            double scheduleNs = Ns(mark);
                            Assert.Equal(mode is 9 or 12 ? 7UL : 6UL, status);
                            if (windows == 0) first = scheduleNs; else hot += scheduleNs;
                            ulong next = Read(control, 1);
                            Assert.True(next > current);
                            if (mode is 9 or 12)
                                Assert.Equal(next, Read(owner, 2));
                            else
                                Assert.Equal(1UL, Native(mode == 8 ? fusedCatchEntry : virtualCatchEntry, virtualCatch));
                            ack[2] = next;
                            Assert.Equal(1UL, Native(virtualAckEntry, ack));
                            current = next; windows++;
                        }
                        double total = Ns(start);
                        CheckState();
                        Assert.Equal(useMemo ? windows - 1 : 0, Read(memo, 16));
                        ulong powerHits = usePower ? Read(memo, 24) : 0;
                        if (usePower) Assert.Equal(windows - 2, powerHits);
                        if (sample >= 0)
                            output(FormattableString.Invariant($"native-pair-memo,{(mode == 12 ? "scheduler-optimized" : mode == 11 ? "native-form" : mode == 10 ? "ubc-form" : mode == 9 ? "scheduler-publish" : mode == 8 ? "scheduler-fast-catch" : mode == 7 ? "direct-power" : mode == 6 ? "root-fused" : mode == 5 ? "scheduler-memo" : mode == 4 ? "scheduler" : mode == 3 ? "fused" : mode == 2 ? "powered" : useMemo ? "cached" : "uncached")},{sample},{turns},{windows},{first:F1},{hot / (windows - 1):F1},{total / windows:F1},{Read(memo, 16)},{powerHits}"));
                    }
                }

                // Separate real file-backed publication phase. Setup and
                // prefix publication excluded; SHA and receipt included.
                for (int sample = -1; sample < 5; sample++)
                {
                    Start(turns);
                    string directory = Directory.CreateTempSubdirectory("ubytec-pair-bench-").FullName;
                    try
                    {
                        var store = new FileJournalBlockStore(Path.Combine(directory, "blocks"), JournalStorageAccess.Buffered);
                        using var heads = new FileJournalHeadStore(Path.Combine(directory, "heads"), store,
                            Guid.NewGuid(), 39, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                        using var prefix = new PublicJournalSegment(directory, JournalStorageAccess.Buffered, 39, 128, 1);
                        for (int i = 0; i < 3; i++)
                            Assert.True(prefix.TryAppend(prefixRows.Skip(i * 39).Take(39).Select(v => unchecked((ulong)v)).ToArray()));
                        var predecessor = heads.Append(heads.Create(), 1, 3, prefix.Seal());
                        var image = new byte[112]; var words = new long[12];
                        long start = System.Diagnostics.Stopwatch.GetTimestamp();
                        ulong status = Native(virtualEntry, virt);
                        double scheduleNs = Ns(start);
                        Assert.Equal(6UL, status);
                        start = System.Diagnostics.Stopwatch.GetTimestamp();
                        ulong projected = Native(virtualCatchEntry, virtualCatch);
                        double causalNs = Ns(start);
                        Assert.Equal(1UL, projected);
                        start = System.Diagnostics.Stopwatch.GetTimestamp();
                        ulong prepared = Native(prepareEntry, prepare);
                        double sealNs = Ns(start);
                        Assert.Equal(1UL, prepared);
                        Marshal.Copy(segment, image, 0, image.Length); Marshal.Copy(request, words, 0, 12);
                        start = System.Diagnostics.Stopwatch.GetTimestamp();
                        var published = NativePublicJournalProvider.Publish(heads, predecessor, image, words);
                        double hostNs = Ns(start);
                        Marshal.Copy(published.Receipt, 0, durable, 12);
                        start = System.Diagnostics.Stopwatch.GetTimestamp();
                        ulong accepted = Native(providerAckEntry, providerAck);
                        double ackNs = Ns(start);
                        Assert.Equal(1UL, accepted);
                        Assert.Equal((ulong)turns + 3, published.Checkpoint.LastOrdinal);
                        CheckState();
                        if (sample >= 0)
                            output(FormattableString.Invariant($"native-pair-persistence,{turns},{sample},{scheduleNs:F1},{causalNs:F1},{sealNs:F1},{hostNs:F1},{ackNs:F1},112"));
                    }
                    finally { Directory.Delete(directory, recursive: true); }
                }

                // Managed reference: same instruction stream and fuel.
                // Includes admission, lifecycle and snapshot creation,
                // unlike the native region-only measurement; no disk.
                // Keep the large managed workload bounded independently.
                if (turns <= 100_000)
                for (int sample = -1; sample < 5; sample++)
                {
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    long start = System.Diagnostics.Stopwatch.GetTimestamp();
                    var managed = PortableTypedTemporal.Run(new[] { root }, new[] { 0 }, fuel: turns + 2,
                        parallel: false, causalMode: PortableLiveCausalMode.Adaptive,
                        regionalScalarPublication: true, regionalCertificates: true,
                        regionalAffine: true, regionalAffineCycles: true, regionalAffinePairs: true);
                    double elapsed = Ns(start);
                    long bytesAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    using var snapshot = managed.Snapshot;
                    var result = Assert.Single(managed.Results);
                    Assert.Equal(0, result.RemainingFuel);
                    Assert.IsType<InvalidDataException>(result.Fault);
                    if (sample >= 0)
                        output(FormattableString.Invariant($"managed-pair-workload,{turns},{sample},{elapsed:F1},{managed.Events.Count},{bytesAllocated},{result.AffinePairCycleInstructions}"));
                }
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeCertifiedAffinePairCycleMatchesScalarJournalAtFuelAndWindowCuts()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        PortableTypedInstruction Scalar(byte opcode) => new(PortableTypedOperation.Scalar, Opcode: opcode);
        PortableTypedInstruction Stack(byte opcode) => new(PortableTypedOperation.Stack, Opcode: opcode);
        var root = new PortableTypedFunction([], 0, integer,
            [Push(ulong.MaxValue), Push(17), Stack(0x14), Push(33),
             Scalar(0x22), Stack(0x16), Scalar(0x20), Stack(0x14),
             Scalar(0x25), new(PortableTypedOperation.Jump, 2)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)], []);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root],
            Topology: new PortableTypedProcessTopology([new("Root", 0)], [], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(19), topology = Alloc(5), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(32), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(1024),
                work = Alloc(4), origins = Alloc(1024), effects = Alloc(8), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(13), arena = Alloc(28), ledger = Alloc(18), operands = Alloc(1028);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Admit() => Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", Address(types), "64", Address(functions), "19",
                Address(topology), "5", Address(header), Address(names), "2304", Address(locations), "3",
                Address(grants), "0", Address(authorities), "0", Address(relations), "0", Address(designations), "0",
                Address(trusted), binding.Length.ToString(), Address(table), "11", Address(dynamicTable), "20",
                Address(queue), "1", "1", "1", "1", Address(sites), "32", Address(pool), "512", "32",
                Address(scratch), "128", Address(work), "4", Address(flow), "1024", Address(origins), "1024",
                Address(effects), "8", Address(receipt), "18");
            long Prepare() => Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                "2", "4", "2", Address(frames), "13", Address(arena), "28", Address(ledger), "18", Address(operands), "1028");
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            nint control = Alloc(20), state = Alloc(11), scalarQueue = Alloc(12),
                effect = Alloc(24), window = Alloc(39);
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            long fuelBudget = 67;
            long Paged() => Invoke("TemporalTypedScheduleMediumPaged", Address(run), fuelBudget.ToString(),
                Address(state), "11", Address(scalarQueue), "12", "1", Address(effect), "24",
                Address(window), "39", Address(control), "20");
            long Ack(long ordinal) => Invoke("TemporalTypedMediumPagedAcknowledge", Address(control), "20", ordinal.ToString());
            void ScalarTurn(long ordinal)
            {
                Assert.Equal(4L, Paged());
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(window), "0", "0", "0", "0"));
                Assert.Equal(1L, Ack(ordinal));
            }
            void Start()
            {
                Assert.Equal(1L, Admit());
                Assert.Equal(1L, Prepare());
                Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
                Assert.Equal(5L, Paged());
                Assert.Equal(1L, Ack(1));
                ScalarTurn(2);
                ScalarTurn(3);
            }
            const int period = 8, turns = 64;
            (long X, long Y, long Height, long Third) ReadStack()
            {
                long height = Marshal.ReadInt64(frames, 8 * 8);
                return (Marshal.ReadInt64(operands, 66 * 8), Marshal.ReadInt64(operands, 67 * 8),
                    height, height >= 3 ? Marshal.ReadInt64(operands, 68 * 8) : 0);
            }
            Start();
            var scalarRows = new long[turns * 39];
            var scalarBits = new (long X, long Y, long Height, long Third)[turns];
            for (int i = 0; i < turns; i++)
            {
                ScalarTurn(i + 4);
                Marshal.Copy(window, scalarRows, i * 39, 39);
                scalarBits[i] = ReadStack();
            }
            ulong x = ulong.MaxValue, y = 17;
            for (int i = 0; i < turns / period; i++)
                (x, y) = (unchecked(33 * x + y), unchecked(y + 1));
            Assert.Equal((unchecked((long)x), unchecked((long)y), 2L, 0L), scalarBits[^1]);
            var scalarState = new long[11]; var scalarControl = new long[20]; var scalarFrames = new long[13];
            Marshal.Copy(state, scalarState, 0, 11);
            Marshal.Copy(control, scalarControl, 0, 20);
            Marshal.Copy(frames, scalarFrames, 0, 13);
            nint regional = Alloc(128 * 39);
            long Execute(long ordinal, int budget, int cells) =>
                Invoke("TemporalTypedMediumExecuteAffinePairCycle", Address(control), "20", ordinal.ToString(),
                    budget.ToString(), Address(regional), cells.ToString());
            foreach (int budget in new[] { 15, 16, 23, 24, 64, 128 })
            {
                Start();
                Assert.Equal(0L, Execute(1, budget, 128 * 39));
                Assert.Equal(0L, Execute(3, 15, 128 * 39));
                Assert.Equal(0L, Execute(3, 128, 15 * 39));
                long current = 3, specialized = 0;
                while (current < turns + 3)
                {
                    long result = Execute(current, budget, 128 * 39);
                    int n;
                    nint actualRows;
                    if (result == 0)
                    {
                        ScalarTurn(current + 1);
                        n = 1; actualRows = window;
                    }
                    else
                    {
                        Assert.Equal(5L, result);
                        n = (int)Marshal.ReadInt64(control, 18 * 8);
                        Assert.True(n >= 2 * period && n % period == 0);
                        Assert.True(n <= budget);
                        specialized += n;
                        actualRows = regional;
                        Assert.Equal(0L, Execute(current + n, budget, 128 * 39));
                        Assert.Equal(1L, Ack(current + n));
                    }
                    // Compare the entire canonical row stream, not just
                    // the terminal arithmetic value.
                    Assert.True(current + n <= turns + 3);
                    var actual = new long[n * 39];
                    Marshal.Copy(actualRows, actual, 0, actual.Length);
                    Assert.Equal(scalarRows.Skip((int)(current - 3) * 39).Take(actual.Length), actual);
                    current += n;
                    Assert.Equal(scalarBits[current - 4], ReadStack());
                }
                Assert.Equal(budget >= 16, specialized > 0);
                Assert.Equal(0L, Execute(current, 128, 128 * 39)); // one fuel left
                var actualState = new long[11]; var actualControl = new long[20]; var actualFrames = new long[13];
                Marshal.Copy(state, actualState, 0, 11);
                Marshal.Copy(control, actualControl, 0, 20);
                Marshal.Copy(frames, actualFrames, 0, 13);
                Assert.Equal(scalarState, actualState);
                Assert.Equal(scalarControl, actualControl);
                Assert.Equal(scalarFrames, actualFrames);
                ScalarTurn(current + 1); // last fuel, partial cycle
                Assert.Equal(0L, Execute(current + 1, 128, 128 * 39));
            }

            // A run-local memo cannot skip live checks, and retains
            // exact row/state equivalence over consecutive hot regions.
            nint pairMemo = Alloc(17), memoWindow = Alloc(234);
            long InitMemo() => Invoke("TemporalTypedMediumAffinePairMemoInit", Address(pairMemo), "17");
            long MemoExecute(long ordinal, int budget) => Invoke("TemporalTypedMediumExecuteAffinePairVirtualMemo",
                Address(control), "20", ordinal.ToString(), budget.ToString(), Address(memoWindow), "234", Address(pairMemo), "17");
            Start();
            Assert.Equal(1L, InitMemo());
            Assert.Equal(0L, MemoExecute(2, 16));
            Assert.Equal(0L, MemoExecute(3, 15));
            Assert.Equal(0L, Marshal.ReadInt64(pairMemo));
            var memoRows = new long[39];
            for (int block = 0; block < 4; block++)
            {
                long prior = 3 + block * 16;
                Assert.Equal(6L, MemoExecute(prior, 16));
                Assert.Equal((long)block, Marshal.ReadInt64(pairMemo, 16 * 8));
                Assert.Equal(0L, MemoExecute(prior + 16, 16)); // pending
                for (int i = 0; i < 16; i++)
                {
                    Assert.Equal(1L, Invoke("TemporalTypedMediumVirtualRow", Address(memoWindow), "8",
                        i.ToString(), Address(regional), "39"));
                    Marshal.Copy(regional, memoRows, 0, 39);
                    Assert.Equal(scalarRows.Skip((block * 16 + i) * 39).Take(39), memoRows);
                }
                Assert.Equal(1L, Invoke("TemporalTypedMediumVirtualAcknowledge", Address(control), "20", (prior + 16).ToString()));
                Assert.Equal(scalarBits[block * 16 + 15], ReadStack());
            }
            Assert.Equal(1L, InitMemo());
            Assert.Equal(0L, Marshal.ReadInt64(pairMemo));
            Assert.Equal(0L, Marshal.ReadInt64(pairMemo, 16 * 8));

            // Compare the exact reference conjunction against its
            // specialized root boundary before touching any live state.
            Start();
            long Prefix(long ordinal, int mode) => mode == 4
                ? Invoke("TemporalTypedMediumCertifiedPairRootPrefix", Address(control), "20", ordinal.ToString(), "64")
                : Invoke("TemporalTypedMediumCertifiedLocalPrefix", Address(control), "20", ordinal.ToString(), "64", mode.ToString());
            Assert.Equal(0L, Invoke("TemporalTypedMediumCertifiedLocalPrefix", Address(control), "20", "3", "64", "4"));
            Assert.Equal(0L, Invoke("TemporalTypedMediumExecuteLocalRegion", Address(control), "20", "3", "64", Address(regional), (128 * 39).ToString(), "4"));
            Assert.Equal(64L, Prefix(3, 3));
            Assert.Equal(Prefix(3, 3), Prefix(3, 4));
            foreach (int cell in new[] { 0, 1, 2, 3, 4, 9, 10, 13, 15, 16, 17, 18, 19 })
            {
                long original = Marshal.ReadInt64(control, cell * 8);
                try
                {
                    foreach (long value in new long[] { 0, 1, 2, 3, 11, 24, 128, 1_000_001 })
                    {
                        Marshal.WriteInt64(control, cell * 8, value);
                        Assert.Equal(Prefix(3, 3), Prefix(3, 4));
                    }
                }
                finally { Marshal.WriteInt64(control, cell * 8, original); }
            }
            foreach (int cell in new[] { 5, 6, 7, 8, 14 })
            {
                long original = Marshal.ReadInt64(control, cell * 8);
                try
                {
                    Marshal.WriteInt64(control, cell * 8, 0);
                    Assert.Equal(0L, Prefix(3, 3));
                    Assert.Equal(0L, Prefix(3, 4));
                }
                finally { Marshal.WriteInt64(control, cell * 8, original); }
            }

            // Exercise the same static certificate with repeated and
            // changed exponents; values must never be memoized.
            nint powerMemo = Alloc(25);
            Start();
            Assert.Equal(1L, Invoke("TemporalTypedMediumAffinePairMemoInit", Address(powerMemo), "25"));
            // Compare fused arithmetic against the original predicates
            // over zero, equal, adjacent and overlapping addresses.
            foreach (long w in new long[] { 0, 100, 108, 116 })
            foreach (long m in new long[] { 0, 100, 108, 116 })
            foreach (long o in new long[] { 0, 100, 108, 116 })
            {
                long first = Invoke("TemporalTypedJournalDisjoint", w.ToString(), "1", o.ToString(), "1");
                long second = Invoke("TemporalTypedJournalDisjoint", m.ToString(), "2", o.ToString(), "1");
                Assert.Equal(first & second, Invoke("TemporalTypedMediumPairOutputsDisjoint",
                    w.ToString(), "1", m.ToString(), "2", o.ToString(), "1"));
            }
            Assert.Equal(0L, Invoke("TemporalTypedMediumExecuteAffinePairVirtualMemoFused",
                Address(control), "20", "3", "16", Address(memoWindow), "234", Address(memoWindow), "25"));
            Assert.Equal(0L, Invoke("TemporalTypedMediumExecuteAffinePairVirtualMemoFused",
                Address(control), "20", "3", "16", Address(memoWindow), "234", Address(state), "25"));
            int consumed = 0;
            foreach (int budget in new[] { 16, 16, 32 })
            {
                long prior = 3 + consumed;
                Assert.Equal(6L, Invoke("TemporalTypedMediumExecuteAffinePairVirtualMemoNative",
                    Address(control), "20", prior.ToString(), budget.ToString(), Address(memoWindow), "234", Address(powerMemo), "25"));
                Assert.Equal(consumed == 0 ? 0L : 1L, Marshal.ReadInt64(powerMemo, 24 * 8));
                Assert.Equal((long)(budget / 8), Marshal.ReadInt64(powerMemo, 17 * 8));
                for (int i = 0; i < budget; i++)
                {
                    Assert.Equal(1L, Invoke("TemporalTypedMediumVirtualRow", Address(memoWindow), "8",
                        i.ToString(), Address(regional), "39"));
                    Marshal.Copy(regional, memoRows, 0, 39);
                    Assert.Equal(scalarRows.Skip((consumed + i) * 39).Take(39), memoRows);
                }
                consumed += budget;
                Assert.Equal(scalarBits[consumed - 1], ReadStack());
                Assert.Equal(1L, Invoke("TemporalTypedMediumVirtualAcknowledge", Address(control), "20", (3 + consumed).ToString()));
            }
            Assert.Equal(1L, Invoke("TemporalTypedMediumAffinePairMemoInit", Address(powerMemo), "25"));
            Assert.Equal(0L, Marshal.ReadInt64(powerMemo, 17 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(powerMemo, 24 * 8));

            // Virtual publication uses constant scratch and reconstructs
            // every canonical row, including fuel and causal predecessor.
            nint descriptor = Alloc(234), reconstructed = Alloc(39);
            long Virtual(long ordinal, long budget = 128) => Invoke("TemporalTypedMediumExecuteAffinePairVirtual",
                Address(control), "20", ordinal.ToString(), budget.ToString(), Address(descriptor), "234");
            long VirtualAck(long ordinal) => Invoke("TemporalTypedMediumVirtualAcknowledge",
                Address(control), "20", ordinal.ToString());
            long Row(int index) => Invoke("TemporalTypedMediumVirtualRow", Address(descriptor),
                "8", index.ToString(), Address(reconstructed), "39");
            // Independently admit the scalar prefix to an interval
            // owner with exactly one descriptor of capacity.
            nint causalOwner = Alloc(871), causalArena = Alloc(4096), causalScratch = Alloc(512);
            Assert.Equal(1L, Invoke("TemporalTypedMediumCausalCompactIntervalInit",
                Address(causalOwner), "871", Address(causalArena), "4096", "1", "3"));
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            long CatchUp() => Invoke("TemporalTypedMediumPagedCausalCatchUp", Address(control), "20",
                Address(causalOwner), "871", Address(causalArena), "4096", Address(causalScratch), "512", "0");
            long VirtualCatchUp() => Invoke("TemporalTypedMediumVirtualCausalCatchUp", Address(control), "20",
                Address(causalOwner), "871", Address(causalArena), "4096");
            long FusedCatchUp() => Invoke("TemporalTypedMediumVirtualCausalCatchUpFused", Address(control), "20",
                Address(causalOwner), "871", Address(causalArena), "4096");
            Assert.Equal(5L, Paged());
            Assert.Equal(1L, CatchUp());
            Assert.Equal(1L, Ack(1));
            for (int ordinal = 2; ordinal <= 3; ordinal++)
            {
                Assert.Equal(4L, Paged());
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(window), "0", "0", "0", "0"));
                Assert.Equal(1L, CatchUp());
                Assert.Equal(1L, Ack(ordinal));
            }
            Assert.Equal(0L, VirtualCatchUp());
            Assert.Equal(0L, FusedCatchUp());
            long arenaUsed = Marshal.ReadInt64(causalArena, 8);
            Assert.Equal(6L, Virtual(3));
            Assert.Equal(64L, Marshal.ReadInt64(descriptor, 2 * 8));
            Assert.Equal(0L, CatchUp()); // materialized ABI rejects virtual status
            Assert.Equal(3L, Marshal.ReadInt64(causalOwner, 2 * 8));
            // Reject a mismatched descriptor before publishing any history.
            Marshal.WriteInt64(descriptor, 1 * 8, 2L);
            Assert.Equal(0L, VirtualCatchUp());
            Assert.Equal(0L, FusedCatchUp());
            Assert.Equal(3L, Marshal.ReadInt64(causalOwner, 2 * 8));
            Marshal.WriteInt64(descriptor, 1 * 8, 3L);
            var priorOwner = new long[871];
            Marshal.Copy(causalOwner, priorOwner, 0, priorOwner.Length);
            Assert.Equal(1L, VirtualCatchUp());
            var referenceOwner = new long[871];
            Marshal.Copy(causalOwner, referenceOwner, 0, referenceOwner.Length);
            Marshal.Copy(priorOwner, 0, causalOwner, priorOwner.Length);
            Assert.Equal(1L, FusedCatchUp());
            var fusedOwner = new long[871];
            Marshal.Copy(causalOwner, fusedOwner, 0, fusedOwner.Length);
            Assert.Equal(referenceOwner, fusedOwner);
            Assert.Equal(1L, FusedCatchUp()); // retry while pending
            Assert.Equal(1L, VirtualCatchUp());
            Assert.Equal(67L, Marshal.ReadInt64(causalOwner, 2 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(causalOwner, 866 * 8));
            Assert.Equal(arenaUsed, Marshal.ReadInt64(causalArena, 8));
            for (int ordinal = 1; ordinal <= 67; ordinal++)
                Assert.Equal((long)ordinal, Invoke("TemporalTypedMediumCausalCompactCounter", Address(causalOwner),
                    "871", Address(causalArena), "4096", ordinal.ToString(), "1", Address(causalScratch), "512"));
            Assert.Equal(0L, Ack(67));
            Assert.Equal(0L, VirtualAck(66));
            Assert.Equal(0L, Virtual(67));
            Assert.Equal(0L, Paged());
            var rebuilt = new long[39];
            for (int i = turns - 1; i >= 0; i--)
            {
                Assert.Equal(1L, Row(i));
                Marshal.Copy(reconstructed, rebuilt, 0, 39);
                Assert.Equal(scalarRows.Skip(i * 39).Take(39), rebuilt);
            }
            Assert.Equal(0L, Row(turns));
            Assert.Equal(0L, Invoke("TemporalTypedMediumVirtualRow", Address(descriptor),
                "8", "0", Address(descriptor), "39"));
            // Persist the descriptor itself, then reload at a distinct
            // address and use the ordinary catalog and historical reader.
            nint segment = Alloc(14), relocated = Alloc(14), request = Alloc(12),
                durable = Alloc(12), providerScratch = Alloc(44), catalog = Alloc(9), range = Alloc(3);
            long ProviderPrepare() => Invoke("TemporalTypedJournalProviderVirtualPrepare", Address(control), "20",
                Address(segment), "14", Address(request), "12", Address(providerScratch), "352");
            long ProviderAck() => Invoke("TemporalTypedJournalProviderVirtualAcknowledge", Address(control), "20",
                Address(segment), "14", Address(request), "12", Address(durable), "12", Address(providerScratch), "352");
            Assert.Equal(1L, ProviderPrepare());
            var persisted = new long[14]; Marshal.Copy(segment, persisted, 0, 14);
            Marshal.Copy(persisted, 0, relocated, 14);
            Assert.Equal(3L, persisted[0]);
            Assert.Equal(64L, persisted[3]);
            Assert.Equal(1L, Invoke("TemporalTypedJournalSegmentValidate", Address(relocated), "14"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogInit", Address(catalog), "9", "39", "4"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogAppend", Address(catalog), "9", Address(relocated), "14"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogSeal", Address(catalog), "9"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogFind", Address(catalog), "9", "67", Address(range), "3"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogMatch", Address(range), Address(relocated), "14", "39"));
            for (int i = turns - 1; i >= 0; i--)
            {
                Assert.Equal(39L, Invoke("TemporalTypedJournalSegmentRead", Address(relocated), "14",
                    (4 + i).ToString(), Address(reconstructed), "39"));
                Marshal.Copy(reconstructed, rebuilt, 0, 39);
                Assert.Equal(scalarRows.Skip(i * 39).Take(39), rebuilt);
            }
            Marshal.WriteInt64(relocated, 3 * 8, 63L);
            Assert.Equal(0L, Invoke("TemporalTypedJournalSegmentValidate", Address(relocated), "14"));
            Assert.Equal(0L, Invoke("TemporalTypedJournalSegmentRead", Address(relocated), "14", "4", Address(reconstructed), "39"));
            var evidence = new long[12]; Marshal.Copy(request, evidence, 0, 12);
            evidence[0] = 2; Marshal.Copy(evidence, 0, durable, 12);
            Marshal.WriteInt64(durable, 4 * 8, evidence[4] ^ 1);
            Assert.Equal(0L, ProviderAck());
            Marshal.Copy(evidence, 0, durable, 12);
            // Structurally valid descriptor mutation must not resume.
            long originalPc = Marshal.ReadInt64(descriptor, 5 * 8);
            Marshal.WriteInt64(descriptor, 5 * 8, originalPc + 1);
            Assert.Equal(0L, ProviderAck());
            Marshal.WriteInt64(descriptor, 5 * 8, originalPc);
            Assert.Equal(1L, ProviderPrepare());
            Assert.Equal(1L, ProviderAck());
            Assert.Equal(0L, VirtualAck(67));
            Assert.Equal(scalarBits[^1], ReadStack());
            var virtualState = new long[11]; var virtualControl = new long[20]; var virtualFrames = new long[13];
            Marshal.Copy(state, virtualState, 0, 11);
            Marshal.Copy(control, virtualControl, 0, 20);
            Marshal.Copy(frames, virtualFrames, 0, 13);
            Assert.Equal(scalarState, virtualState);
            Assert.Equal(scalarControl, virtualControl);
            Assert.Equal(scalarFrames, virtualFrames);
            ScalarTurn(68);

            // Large observation window: bounded by real fuel, not by
            // the 128-row materialized ABI. Same fixed scratch/segment.
            fuelBudget = 1_000_000;
            Assert.Equal(1L, Invoke("TemporalTypedMediumCausalCompactIntervalInit",
                Address(causalOwner), "871", Address(causalArena), "4096", "1", "3"));
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumAffinePairMemoInit", Address(powerMemo), "25"));
            long Scheduled(long budget, long suppliedFuel, nint? cache = null) => Invoke("TemporalTypedScheduleMediumPagedVirtualOptimized",
                Address(run), suppliedFuel.ToString(), Address(state), "11", Address(scalarQueue), "12", "1",
                Address(effect), "24", Address(descriptor), "234", Address(control), "20", budget.ToString(),
                Address(causalOwner), "871", Address(causalArena), "4096", Address(cache ?? powerMemo), "25");
            Assert.Equal(0L, Scheduled(1, fuelBudget, causalOwner));
            Assert.Equal(0L, Scheduled(1, fuelBudget, causalArena));
            Assert.Equal(0L, Scheduled(1, fuelBudget, descriptor));
            Assert.Equal(0L, Scheduled(1, fuelBudget, control));
            var prefixRows = new long[3 * 39];
            Assert.Equal(5L, Scheduled(long.MaxValue, fuelBudget));
            Marshal.Copy(descriptor, prefixRows, 0, 39);
            Assert.Equal(1L, CatchUp());
            Assert.Equal(1L, Ack(1));
            for (int ordinal = 2; ordinal <= 3; ordinal++)
            {
                Assert.Equal(4L, Scheduled(1, fuelBudget));
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(descriptor), "0", "0", "0", "0"));
                Marshal.Copy(descriptor, prefixRows, (ordinal - 1) * 39, 39);
                Assert.Equal(1L, CatchUp());
                Assert.Equal(1L, Ack(ordinal));
            }
            long initialFuel = Marshal.ReadInt64(state, 8);
            long largeCount = initialFuel / period * period;
            Assert.True(largeCount > 999_000);
            Assert.Equal(0L, Scheduled(0, fuelBudget));
            Assert.Equal(0L, Scheduled(long.MaxValue, fuelBudget - 1));
            Assert.Equal(7L, Scheduled(long.MaxValue, fuelBudget));
            Assert.Equal(6L, Marshal.ReadInt64(control));
            Assert.Equal(0L, Scheduled(long.MaxValue, fuelBudget)); // pending publication
            Assert.Equal(largeCount, Marshal.ReadInt64(descriptor, 2 * 8));
            long lastOrdinal = 3 + largeCount;
            Assert.Equal(lastOrdinal, Marshal.ReadInt64(control, 8));
            Assert.Equal(initialFuel - largeCount, Marshal.ReadInt64(state, 8));
            Assert.Equal(lastOrdinal, Marshal.ReadInt64(causalOwner, 2 * 8));
            Assert.Equal(1L, FusedCatchUp());
            Assert.Equal(1L, VirtualCatchUp());
            Assert.Equal(1L, VirtualCatchUp());
            Assert.Equal(1L, Marshal.ReadInt64(causalOwner, 866 * 8));
            Assert.Equal(1L, ProviderPrepare());
            Assert.Equal(largeCount, Marshal.ReadInt64(segment, 3 * 8));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogInit", Address(catalog), "9", "39", "4"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogAppend", Address(catalog), "9", Address(segment), "14"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogSeal", Address(catalog), "9"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogFind", Address(catalog), "9", lastOrdinal.ToString(), Address(range), "3"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogMatch", Address(range), Address(segment), "14", "39"));
            foreach (long index in new[] { 0L, 7L, 8L, largeCount / 2, largeCount - 1 })
            {
                Assert.Equal(39L, Invoke("TemporalTypedJournalSegmentRead", Address(segment), "14",
                    (4 + index).ToString(), Address(reconstructed), "39"));
                Marshal.Copy(reconstructed, rebuilt, 0, 39);
                var expectedRow = scalarRows.Skip((int)(index % period) * 39).Take(39).ToArray();
                expectedRow[0] = 3 + index;
                expectedRow[2] = expectedRow[3] = expectedRow[4] = 4 + index;
                expectedRow[9] = initialFuel - index - 1;
                expectedRow[13] = 3 + index;
                Assert.Equal(expectedRow, rebuilt);
                Assert.Equal(4 + index, Invoke("TemporalTypedMediumCausalCompactCounter", Address(causalOwner),
                    "871", Address(causalArena), "4096", (4 + index).ToString(), "1", Address(causalScratch), "512"));
            }
            Assert.Equal(0L, Invoke("TemporalTypedJournalSegmentRead", Address(segment), "14",
                (lastOrdinal + 1).ToString(), Address(reconstructed), "39"));
            x = ulong.MaxValue; y = 17;
            for (long i = 0; i < largeCount / period; i++)
                (x, y) = (unchecked(33 * x + y), unchecked(y + 1));
            Assert.Equal((unchecked((long)x), unchecked((long)y), 2L, 0L), ReadStack());
            // Actual host storage publication and relocation; no
            // synthetic receipt for this large virtual range.
            string virtualDirectory = Directory.CreateTempSubdirectory("ubytec-virtual-provider-").FullName;
            try
            {
                var store = new FileJournalBlockStore(Path.Combine(virtualDirectory, "blocks"), JournalStorageAccess.Buffered);
                using var heads = new FileJournalHeadStore(Path.Combine(virtualDirectory, "heads"), store,
                    Guid.NewGuid(), 39, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                var genesis = heads.Create();
                using var prefix = new PublicJournalSegment(virtualDirectory, JournalStorageAccess.Buffered, 39, 128, 1);
                for (int i = 0; i < 3; i++)
                    Assert.True(prefix.TryAppend(prefixRows.Skip(i * 39).Take(39).Select(v => unchecked((ulong)v)).ToArray()));
                var predecessor = heads.Append(genesis, 1, 3, prefix.Seal());
                var image = new byte[112];
                Marshal.Copy(segment, image, 0, image.Length);
                Marshal.Copy(request, evidence, 0, 12);
                var (head, receiptWords) = NativePublicJournalProvider.Publish(heads, predecessor, image, evidence);
                Assert.Equal((ulong)lastOrdinal, head.LastOrdinal);
                var retry = NativePublicJournalProvider.Publish(heads, predecessor, image, evidence);
                Assert.Equal(head.Digest, retry.Checkpoint.Digest);
                Assert.Equal(receiptWords, retry.Receipt);
                var rangeRef = Assert.IsType<JournalRangeReference>(heads.FindRange(head, (ulong)lastOrdinal));
                Assert.Equal(112, rangeRef.Block.Length);
                var reader = new PublicJournalSegment.Reader(heads.ReadBlock(rangeRef.Block), 39, 4, (ulong)largeCount);
                Assert.True(reader.IsVirtual);
                ulong[] managedRow = new ulong[39];
                foreach (long index in new[] { 0L, largeCount / 2, largeCount - 1 })
                {
                    Assert.True(reader.TryRead((ulong)(4 + index), managedRow));
                    Assert.Equal(39L, Invoke("TemporalTypedJournalSegmentRead", Address(segment), "14",
                        (4 + index).ToString(), Address(reconstructed), "39"));
                    Marshal.Copy(reconstructed, rebuilt, 0, 39);
                    Assert.Equal(rebuilt.Select(v => unchecked((ulong)v)).ToArray(), managedRow);
                }
                Assert.False(reader.TryRead((ulong)lastOrdinal + 1, managedRow));
                Marshal.Copy(receiptWords, 0, durable, 12);
                Assert.Equal(1L, ProviderAck());
            }
            finally { Directory.Delete(virtualDirectory, recursive: true); }
            Assert.Equal(0L, Virtual(lastOrdinal, long.MaxValue)); // incomplete cycle at fuel cut
            for (long ordinal = lastOrdinal + 1; ordinal <= lastOrdinal + initialFuel - largeCount; ordinal++)
                ScalarTurn(ordinal);
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeCertifiedAffineCycleMatchesScalarJournalAtFuelAndWindowCuts()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var root = new PortableTypedFunction([], 0, integer,
            [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: ulong.MaxValue),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 3),
             new(PortableTypedOperation.Scalar, Opcode: 0x22),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 7),
             new(PortableTypedOperation.Scalar, Opcode: 0x20),
             new(PortableTypedOperation.Scalar, Opcode: 0x25),
             new(PortableTypedOperation.Jump, 1)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)], []);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root],
            Topology: new PortableTypedProcessTopology([new("Root", 0)], [], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(19), topology = Alloc(5), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(32), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(1024),
                work = Alloc(4), origins = Alloc(1024), effects = Alloc(8), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(13), arena = Alloc(28), ledger = Alloc(18), operands = Alloc(1028), output = Alloc(3);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Admit() => Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", Address(types), "64", Address(functions), "19",
                Address(topology), "5", Address(header), Address(names), "2304", Address(locations), "3",
                Address(grants), "0", Address(authorities), "0", Address(relations), "0", Address(designations), "0",
                Address(trusted), binding.Length.ToString(), Address(table), "11", Address(dynamicTable), "20",
                Address(queue), "1", "1", "1", "1", Address(sites), "32", Address(pool), "512", "32",
                Address(scratch), "128", Address(work), "4", Address(flow), "1024", Address(origins), "1024",
                Address(effects), "8", Address(receipt), "18");
            long Prepare() => Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                "2", "4", "2", Address(frames), "13", Address(arena), "28", Address(ledger), "18", Address(operands), "1028");
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            nint control = Alloc(20), state = Alloc(11), scalarQueue = Alloc(12),
                effect = Alloc(24), window = Alloc(39);
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            long Paged() => Invoke("TemporalTypedScheduleMediumPaged", Address(run), "32",
                Address(state), "11", Address(scalarQueue), "12", "1", Address(effect), "24",
                Address(window), "39", Address(control), "20");
            long Ack(long ordinal) => Invoke("TemporalTypedMediumPagedAcknowledge", Address(control), "20", ordinal.ToString());
            void ScalarTurn(long ordinal)
            {
                Assert.Equal(4L, Paged());
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(window), "0", "0", "0", "0"));
                Assert.Equal(1L, Ack(ordinal));
            }
            void Start()
            {
                Assert.Equal(1L, Admit());
                Assert.Equal(1L, Prepare());
                Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
                Assert.Equal(5L, Paged());
                Assert.Equal(1L, Ack(1));
                ScalarTurn(2);
            }
            const int period = 6, turns = 30;
            Start();
            var scalarRows = new long[turns * 39];
            var scalarBits = new long[turns];
            for (int i = 0; i < turns; i++)
            {
                ScalarTurn(i + 3);
                Marshal.Copy(window, scalarRows, i * 39, 39);
                scalarBits[i] = Marshal.ReadInt64(operands, 66 * 8);
            }
            ulong expected = ulong.MaxValue;
            for (int i = 0; i < turns / period; i++) expected = unchecked(expected * 3 + 8);
            Assert.Equal(unchecked((long)expected), scalarBits[^1]);
            var scalarState = new long[11]; var scalarControl = new long[20]; var scalarFrames = new long[13];
            Marshal.Copy(state, scalarState, 0, 11);
            Marshal.Copy(control, scalarControl, 0, 20);
            Marshal.Copy(frames, scalarFrames, 0, 13);
            nint regional = Alloc(128 * 39);
            long Execute(long ordinal, int budget, int cells) =>
                Invoke("TemporalTypedMediumExecuteAffineCycle", Address(control), "20", ordinal.ToString(),
                    budget.ToString(), Address(regional), cells.ToString());
            foreach (int budget in new[] { 11, 12, 17, 18, 30, 128 })
            {
                Start();
                Assert.Equal(0L, Execute(1, budget, 128 * 39));
                Assert.Equal(0L, Execute(2, 11, 128 * 39));
                Assert.Equal(0L, Execute(2, 128, 11 * 39));
                long current = 2;
                while (current < turns + 2)
                {
                    long result = Execute(current, budget, 128 * 39);
                    int n;
                    nint actualRows;
                    if (result == 0)
                    {
                        ScalarTurn(current + 1);
                        n = 1; actualRows = window;
                    }
                    else
                    {
                        Assert.Equal(5L, result);
                        n = (int)Marshal.ReadInt64(control, 18 * 8);
                        Assert.True(n >= 2 * period && n % period == 0);
                        Assert.True(n <= budget);
                        actualRows = regional;
                        Assert.Equal(0L, Execute(current + n, budget, 128 * 39));
                        Assert.Equal(1L, Ack(current + n));
                    }
                    // Compare the entire canonical row stream, not just
                    // the terminal arithmetic value.
                    Assert.True(current + n <= turns + 2);
                    var actual = new long[n * 39];
                    Marshal.Copy(actualRows, actual, 0, actual.Length);
                    Assert.Equal(scalarRows.Skip((int)(current - 2) * 39).Take(actual.Length), actual);
                    current += n;
                    Assert.Equal(scalarBits[current - 3], Marshal.ReadInt64(operands, 66 * 8));
                }
                Assert.Equal(0L, Execute(current, 128, 128 * 39)); // one fuel left
                var actualState = new long[11]; var actualControl = new long[20]; var actualFrames = new long[13];
                Marshal.Copy(state, actualState, 0, 11);
                Marshal.Copy(control, actualControl, 0, 20);
                Marshal.Copy(frames, actualFrames, 0, 13);
                Assert.Equal(scalarState, actualState);
                Assert.Equal(scalarControl, actualControl);
                Assert.Equal(scalarFrames, actualFrames);
                ScalarTurn(current + 1); // last fuel, partial cycle
                Assert.Equal(0L, Execute(current + 1, 128, 128 * 39));
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeCertifiedNopPrefixIsDerivedFromAcknowledgedExecution()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var loan = integer.Designate();
        var root = new PortableTypedFunction([integer], 0, integer,
            [.. Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 4),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: ulong.MaxValue),
             new(PortableTypedOperation.Scalar, Opcode: 0x25), new(PortableTypedOperation.Scalar, Opcode: 0x26),
             new(PortableTypedOperation.Scalar, Opcode: 0x27), new(PortableTypedOperation.Scalar, Opcode: 0x33),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 3), new(PortableTypedOperation.Scalar, Opcode: 0x22),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 7), new(PortableTypedOperation.Scalar, Opcode: 0x20),
             new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 2), new(PortableTypedOperation.Scalar, Opcode: 0x21),
             new(PortableTypedOperation.Initialize, 0), new(PortableTypedOperation.Designate, 0),
             new(PortableTypedOperation.Call, 1), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]);
        var callee = new PortableTypedFunction([loan, integer], 1, loan,
            [new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)], []);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root, callee],
            Topology: new PortableTypedProcessTopology([new("Root", 0)], [], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        // Size verifier workspaces from the expanded executable, not the
        // earlier short NOP-only fixture. Provenance uses at most two
        // bindings per function here; the common bound covers both.
        int maxCode = Math.Max(root.Code.Count, callee.Code.Count);
        int flowCells = checked(69 * maxCode + 65);
        int originCells = checked((maxCode + 2) * (65 + 2) + 2 * maxCode + 1);
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(19), topology = Alloc(5), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(32), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(flowCells),
                work = Alloc(4), origins = Alloc(originCells), effects = Alloc(8), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(13), arena = Alloc(28), ledger = Alloc(18), operands = Alloc(1028);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Admit() => Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", Address(types), "64", Address(functions), "19",
                Address(topology), "5", Address(header), Address(names), "2304", Address(locations), "3",
                Address(grants), "0", Address(authorities), "0", Address(relations), "0", Address(designations), "0",
                Address(trusted), binding.Length.ToString(), Address(table), "11", Address(dynamicTable), "20",
                Address(queue), "1", "1", "1", "1", Address(sites), "32", Address(pool), "512", "32",
                Address(scratch), "128", Address(work), "4", Address(flow), flowCells.ToString(), Address(origins), originCells.ToString(),
                Address(effects), "8", Address(receipt), "18");
            long Prepare() => Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                "2", "4", "2", Address(frames), "13", Address(arena), "28", Address(ledger), "18", Address(operands), "1028");
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            nint control = Alloc(20), state = Alloc(11), scalarQueue = Alloc(12),
                effect = Alloc(24), window = Alloc(39);
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            long Paged() => Invoke("TemporalTypedScheduleMediumPaged", Address(run), "32",
                Address(state), "11", Address(scalarQueue), "12", "1", Address(effect), "24",
                Address(window), "39", Address(control), "20");
            long Plan(long ordinal, long budget) => Invoke("TemporalTypedMediumCertifiedNopPrefix",
                Address(control), "20", ordinal.ToString(), budget.ToString());
            long Ack(long ordinal) => Invoke("TemporalTypedMediumPagedAcknowledge", Address(control), "20", ordinal.ToString());
            Assert.Equal(0L, Plan(1, 32));
            Assert.Equal(5L, Paged());
            Assert.Equal(0L, Plan(1, 32));
            Assert.Equal(1L, Ack(1));
            Assert.Equal(4L, Plan(1, 32));
            Assert.Equal(2L, Plan(1, 2));
            Assert.Equal(0L, Plan(1, 0));
            Assert.Equal(0L, Plan(2, 32));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 7 * 8));
            Assert.Equal(32L, Marshal.ReadInt64(state, 8));
            var scalarRows = new long[4 * 39];
            for (long ordinal = 2; ordinal <= 5; ordinal++)
            {
                Assert.Equal(4L, Paged());
                Assert.Equal(0L, Plan(ordinal, 32));
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(window), "0", "0", "0", "0"));
                Assert.Equal(0L, Plan(ordinal, 32));
                Marshal.Copy(window, scalarRows, (int)(ordinal - 2) * 39, 39);
                Assert.Equal(1L, Ack(ordinal));
                Assert.Equal(5L - ordinal, Plan(ordinal, 32));
                Assert.Equal(ordinal - 1, Marshal.ReadInt64(frames, 7 * 8));
                Assert.Equal(33L - ordinal, Marshal.ReadInt64(state, 8));
            }
            Assert.Equal(0L, Plan(5, 32)); // PUSH is not a NOP region.
            var scalarState = new long[11];
            var scalarControl = new long[20];
            var scalarFrames = new long[13];
            Marshal.Copy(state, scalarState, 0, 11);
            Marshal.Copy(control, scalarControl, 0, 20);
            Marshal.Copy(frames, scalarFrames, 0, 13);
            long UnaryPlan(long ordinal, long budget) => Invoke("TemporalTypedMediumCertifiedUnaryPrefix",
                Address(control), "20", ordinal.ToString(), budget.ToString());
            void ScalarTurn(long ordinal)
            {
                Assert.Equal(4L, Paged());
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(window), "0", "0", "0", "0"));
                Assert.Equal(1L, Ack(ordinal));
            }
            Assert.Equal(0L, UnaryPlan(5, 32)); // PUSH remains scalar.
            ScalarTurn(6);
            Assert.Equal(4L, UnaryPlan(6, 32));
            Assert.Equal(2L, UnaryPlan(6, 2));
            Assert.Equal(0L, Plan(6, 32));
            var unaryRows = new long[4 * 39];
            var unaryBits = new long[4];
            for (long ordinal = 7; ordinal <= 10; ordinal++)
            {
                ScalarTurn(ordinal);
                Marshal.Copy(window, unaryRows, (int)(ordinal - 7) * 39, 39);
                unaryBits[ordinal - 7] = Marshal.ReadInt64(operands, 66 * 8);
                Assert.Equal(10L - ordinal, UnaryPlan(ordinal, 32));
            }
            Assert.Equal(new long[] { 0, -1, 1, -2 }, unaryBits);
            var unaryState = new long[11]; var unaryControl = new long[20]; var unaryFrames = new long[13];
            Marshal.Copy(state, unaryState, 0, 11);
            Marshal.Copy(control, unaryControl, 0, 20);
            Marshal.Copy(frames, unaryFrames, 0, 13);
            long AffinePlan(long ordinal, long budget) => Invoke("TemporalTypedMediumCertifiedAffinePrefix",
                Address(control), "20", ordinal.ToString(), budget.ToString());
            Assert.Equal(6L, AffinePlan(10, 32));
            Assert.Equal(1L, AffinePlan(10, 1));
            var affineRows = new long[6 * 39];
            var affineHeights = new long[6];
            var affineValues = new long[6, 2];
            for (long ordinal = 11; ordinal <= 16; ordinal++)
            {
                ScalarTurn(ordinal);
                int i = (int)(ordinal - 11);
                Marshal.Copy(window, affineRows, i * 39, 39);
                affineHeights[i] = Marshal.ReadInt64(frames, 8 * 8);
                affineValues[i, 0] = Marshal.ReadInt64(operands, 66 * 8);
                affineValues[i, 1] = Marshal.ReadInt64(operands, 67 * 8);
            }
            Assert.Equal(-1L, affineValues[5, 0]);
            Assert.Equal(0L, AffinePlan(16, 32));
            var affineState = new long[11]; var affineControl = new long[20]; var affineFrames = new long[13];
            Marshal.Copy(state, affineState, 0, 11);
            Marshal.Copy(control, affineControl, 0, 20);
            Marshal.Copy(frames, affineFrames, 0, 13);
            nint regionalWindow = Alloc(6 * 39), causalOwner = Alloc(871),
                causalArena = Alloc(4096), causalScratch = Alloc(512);
            long Execute(long ordinal, long budget, nint dest, int cells) =>
                Invoke("TemporalTypedMediumExecuteNopRegion", Address(control), "20",
                    ordinal.ToString(), budget.ToString(), Address(dest), cells.ToString());
            long CatchUp() => Invoke("TemporalTypedMediumPagedCausalCatchUp", Address(control), "20",
                Address(causalOwner), "871", Address(causalArena), "4096", Address(causalScratch), "512", "0");
            for (int cut = 1; cut <= 6; cut++)
            {
                Assert.Equal(1L, Admit());
                Assert.Equal(1L, Prepare());
                Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
                Assert.Equal(1L, Invoke("TemporalTypedMediumCausalCompactIntervalInit",
                    Address(causalOwner), "871", Address(causalArena), "4096", "1", "3"));
                Assert.Equal(0L, Execute(1, 4, regionalWindow, 156));
                Assert.Equal(5L, Paged());
                Assert.Equal(0L, Execute(1, 4, regionalWindow, 156));
                Assert.Equal(1L, CatchUp());
                Assert.Equal(1L, Ack(1));
                Assert.Equal(0L, Execute(2, 4, regionalWindow, 156));
                Assert.Equal(0L, Execute(1, 4, regionalWindow, 38));
                Assert.Equal(0L, Execute(1, 4, control, 156));
                Assert.Equal(0L, Marshal.ReadInt64(frames, 7 * 8));
                long current = 1;
                while (current < 5)
                {
                    int remaining = (int)(5 - current);
                    int n = Math.Min(cut, remaining);
                    Assert.Equal(5L, Execute(current, 32, regionalWindow, n * 39));
                    Assert.Equal((long)n, Marshal.ReadInt64(control, 18 * 8));
                    long[] actual = new long[n * 39];
                    Marshal.Copy(regionalWindow, actual, 0, actual.Length);
                    Assert.Equal(scalarRows.Skip((int)(current - 1) * 39).Take(n * 39), actual);
                    Assert.Equal(1L, Invoke("TemporalTypedJournalProviderRoute", Address(control), "20"));
                    Assert.Equal(0L, Execute(current + n, 4, regionalWindow, 156));
                    Assert.Equal(1L, CatchUp());
                    Assert.Equal(1L, CatchUp()); // idempotent while pending
                    current += n;
                    Assert.Equal(1L, Ack(current));
                }
                Assert.Equal(0L, Execute(5, 4, regionalWindow, 156));
                Assert.Equal(1L, Marshal.ReadInt64(causalOwner, 866 * 8));
                Assert.Equal(2L, Marshal.ReadInt64(causalArena, 8));
                for (int i = 1; i <= 5; i++)
                    Assert.Equal((long)i, Invoke("TemporalTypedMediumCausalCompactCounter", Address(causalOwner),
                        "871", Address(causalArena), "4096", i.ToString(), "1", Address(causalScratch), "512"));
                var actualState = new long[11]; var actualControl = new long[20]; var actualFrames = new long[13];
                Marshal.Copy(state, actualState, 0, 11);
                Marshal.Copy(control, actualControl, 0, 20);
                Marshal.Copy(frames, actualFrames, 0, 13);
                Assert.Equal(scalarState, actualState);
                Assert.Equal(scalarControl, actualControl);
                Assert.Equal(scalarFrames, actualFrames);
                Assert.Equal(0L, UnaryPlan(5, 32));
                Assert.Equal(4L, Paged()); // PUSH
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(window), "0", "0", "0", "0"));
                Assert.Equal(1L, CatchUp());
                Assert.Equal(1L, Ack(6));
                current = 6;
                while (current < 10)
                {
                    int n = Math.Min(cut, (int)(10 - current));
                    Assert.Equal(5L, Invoke("TemporalTypedMediumExecuteUnaryRegion", Address(control), "20",
                        current.ToString(), "32", Address(regionalWindow), (n * 39).ToString()));
                    Assert.Equal((long)n, Marshal.ReadInt64(control, 18 * 8));
                    long[] actual = new long[n * 39];
                    Marshal.Copy(regionalWindow, actual, 0, actual.Length);
                    Assert.Equal(unaryRows.Skip((int)(current - 6) * 39).Take(n * 39), actual);
                    Assert.Equal(unaryBits[current + n - 7], Marshal.ReadInt64(operands, 66 * 8));
                    Assert.Equal(1L, CatchUp());
                    current += n;
                    Assert.Equal(1L, Ack(current));
                }
                Assert.Equal(0L, UnaryPlan(10, 32)); // PUSH belongs to the general affine profile.
                Marshal.Copy(state, actualState, 0, 11);
                Marshal.Copy(control, actualControl, 0, 20);
                Marshal.Copy(frames, actualFrames, 0, 13);
                Assert.Equal(unaryState, actualState);
                Assert.Equal(unaryControl, actualControl);
                Assert.Equal(unaryFrames, actualFrames);
                Assert.Equal(1L, Marshal.ReadInt64(causalOwner, 866 * 8));
                Assert.Equal(2L, Marshal.ReadInt64(causalArena, 8));
                Assert.Equal(10L, Marshal.ReadInt64(causalOwner, 2 * 8));
                current = 10;
                while (current < 16)
                {
                    int budget = Math.Min(cut, (int)(16 - current));
                    long n = AffinePlan(current, budget);
                    if (n == 0)
                    {
                        // A cut after PUSH leaves two dynamic operands
                        // at the next PC. Preserve the scalar fallback.
                        Assert.Equal(4L, Paged());
                        Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                            Address(window), "0", "0", "0", "0"));
                        n = 1;
                        long[] actual = new long[39];
                        Marshal.Copy(window, actual, 0, 39);
                        Assert.Equal(affineRows.Skip((int)(current - 10) * 39).Take(39), actual);
                    }
                    else
                    {
                        Assert.Equal(5L, Invoke("TemporalTypedMediumExecuteAffineRegion", Address(control), "20",
                            current.ToString(), budget.ToString(), Address(regionalWindow), (budget * 39).ToString()));
                        Assert.Equal(n, Marshal.ReadInt64(control, 18 * 8));
                        long[] actual = new long[(int)n * 39];
                        Marshal.Copy(regionalWindow, actual, 0, actual.Length);
                        Assert.Equal(affineRows.Skip((int)(current - 10) * 39).Take(actual.Length), actual);
                    }
                    Assert.Equal(1L, CatchUp());
                    current += n;
                    int i = (int)(current - 11);
                    Assert.Equal(affineHeights[i], Marshal.ReadInt64(frames, 8 * 8));
                    Assert.Equal(affineValues[i, 0], Marshal.ReadInt64(operands, 66 * 8));
                    Assert.Equal(affineValues[i, 1], Marshal.ReadInt64(operands, 67 * 8));
                    Assert.Equal(1L, Ack(current));
                }
                Assert.Equal(0L, AffinePlan(16, 32));
                Marshal.Copy(state, actualState, 0, 11);
                Marshal.Copy(control, actualControl, 0, 20);
                Marshal.Copy(frames, actualFrames, 0, 13);
                Assert.Equal(affineState, actualState);
                Assert.Equal(affineControl, actualControl);
                Assert.Equal(affineFrames, actualFrames);
                Assert.Equal(16L, Marshal.ReadInt64(causalOwner, 2 * 8));
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeTypedInternedCallsPreserveLoanIdentityAndRejectChildEscape()
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var loan = integer.Designate();
        var root = new PortableTypedFunction([integer], 0, integer,
            [new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 42),
             new(PortableTypedOperation.Initialize, 0), new(PortableTypedOperation.Designate, 0),
             new(PortableTypedOperation.Call, 1), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]);
        var callee = new PortableTypedFunction([loan, integer], 1, loan,
            [new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)], []);
        byte[] bytes = PortableTypedBinary.EncodePayload(new PortableTypedBinaryPlan(-1, [root, callee],
            Topology: new PortableTypedProcessTopology([new("Root", 0)], [], [medium])));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(19), topology = Alloc(5), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(3), grants = Alloc(1), authorities = Alloc(1), relations = Alloc(1),
                designations = Alloc(1), table = Alloc(11), dynamicTable = Alloc(20), queue = Alloc(1),
                sites = Alloc(13), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(1024),
                work = Alloc(4), origins = Alloc(1024), effects = Alloc(8), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(13), arena = Alloc(28), ledger = Alloc(18), operands = Alloc(1028), output = Alloc(3);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Admit() => Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                Address(hashScratch), "352", Address(types), "64", Address(functions), "19",
                Address(topology), "5", Address(header), Address(names), "2304", Address(locations), "3",
                Address(grants), "0", Address(authorities), "0", Address(relations), "0", Address(designations), "0",
                Address(trusted), binding.Length.ToString(), Address(table), "11", Address(dynamicTable), "20",
                Address(queue), "1", "1", "1", "1", Address(sites), "13", Address(pool), "512", "32",
                Address(scratch), "128", Address(work), "4", Address(flow), "1024", Address(origins), "1024",
                Address(effects), "8", Address(receipt), "18");
            long Prepare() => Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                "2", "4", "2", Address(frames), "13", Address(arena), "28", Address(ledger), "18", Address(operands), "1028");
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            long scalar = Invoke("TemporalTypedInternScalar", Address(pool), "10", "0");
            long reference = Invoke("TemporalTypedInternDesignate", Address(pool), scalar.ToString(), "1", "0", "0");
            Assert.Equal(1L, Invoke("TemporalTypedInternedAccessCreate", Address(run), "1", "1", "0", "0", scalar.ToString(), "42"));
            Marshal.WriteInt64(arena, 2 * 8, 1);
            long CreateStatus(long bindingIndex) => Invoke("TemporalTypedInternedAccessCreateStatus",
                Address(run), "1", "1", "0", bindingIndex.ToString(), scalar.ToString(), "99");
            Assert.Equal(2L, CreateStatus(1));
            Assert.Equal(0L, CreateStatus(0));
            Assert.Equal(1L, Marshal.ReadInt64(arena, 3 * 8));
            Marshal.WriteInt64(arena, 2 * 8, 4);
            // Seed only the verified operand snapshots at the instruction
            // boundaries; the remaining dispatcher is not implemented yet.
            Marshal.WriteInt64(frames, 7 * 8, 3); // root CALL PC
            Marshal.WriteInt64(frames, 8 * 8, 1);
            Marshal.WriteInt64(operands, 8, reference);
            Marshal.WriteInt64(operands, 66 * 8, 999);
            long Call() => Invoke("TemporalTypedInternedDispatchCall", Address(run), "1");
            long Return() => Invoke("TemporalTypedInternedDispatchReturn", Address(run), "1", Address(output), "2");
            Assert.Equal(0L, Call()); // nonexistent argument identity
            Assert.Equal(1L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(3L, Marshal.ReadInt64(frames, 7 * 8));
            Marshal.WriteInt64(operands, 66 * 8, 1);
            Marshal.WriteInt64(frames, 2 * 8, 1);
            Assert.Equal(2L, Invoke("TemporalTypedInternedDispatch", Address(run), "1", Address(output), "2"));
            Assert.Equal(1L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(frames, 4 * 8));
            Assert.Equal(3L, Marshal.ReadInt64(frames, 7 * 8));
            Marshal.WriteInt64(frames, 2 * 8, 2);
            Assert.Equal(2L, Call());
            Assert.Equal(2L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(4L, Marshal.ReadInt64(frames, 7 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 8 * 8));
            Assert.Equal(2L, Invoke("TemporalTypedIndividualBinding", Address(arena), "1", "2", "0", "0"));
            Assert.Equal(3L, Invoke("TemporalTypedInternedAccessCreate", Address(run), "1", "2", "0", "1", scalar.ToString(), "99"));
            Marshal.WriteInt64(frames, 11 * 8, 2); // child RETURN PC
            Marshal.WriteInt64(frames, 12 * 8, 1);
            Marshal.WriteInt64(operands, (514 + 1) * 8, reference);
            Marshal.WriteInt64(operands, (514 + 66) * 8, 3); // child-owned identity
            Marshal.WriteInt64(output, 0, 123456);
            Marshal.WriteInt64(output, 16, 123456);
            Assert.Equal(0L, Return());
            Assert.Equal(123456L, Marshal.ReadInt64(output));
            Assert.Equal(2L, Marshal.ReadInt64(frames, 3 * 8));
            Marshal.WriteInt64(operands, (514 + 66) * 8, 1);
            Assert.Equal(1L, Return());
            Assert.Equal(reference, Marshal.ReadInt64(output));
            Assert.Equal(1L, Marshal.ReadInt64(output, 8));
            Assert.Equal(1L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(1L, Marshal.ReadInt64(frames, 8 * 8));
            Assert.Equal(reference, Marshal.ReadInt64(operands, 8));
            Assert.Equal(1L, Marshal.ReadInt64(operands, 66 * 8));
            Assert.Equal(0L, Invoke("TemporalTypedIndividualBinding", Address(arena), "1", "2", "0", "0"));
            Assert.Equal(0L, Invoke("TemporalTypedIndividualBinding", Address(arena), "1", "2", "0", "1"));
            Marshal.WriteInt64(frames, 7 * 8, 5); // root RETURN
            Marshal.WriteInt64(operands, 8, scalar);
            Marshal.WriteInt64(operands, 66 * 8, 42);
            Assert.Equal(2L, Return());
            Assert.Equal(scalar, Marshal.ReadInt64(output));
            Assert.Equal(42L, Marshal.ReadInt64(output, 8));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(123456L, Marshal.ReadInt64(output, 16));

            // Fresh admission after root completion. Execute the entire
            // program with no seeded operands or manually advanced PCs.
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            long Step() => Invoke("TemporalTypedInternedDispatch", Address(run), "1", Address(output), "2");
            foreach (long expected in new long[] { 1, 1, 1, 3, 1, 1, 4, 1, 4 })
                Assert.Equal(expected, Step());
            Assert.Equal(scalar, Marshal.ReadInt64(output));
            Assert.Equal(42L, Marshal.ReadInt64(output, 8));
            Assert.Equal(0L, Marshal.ReadInt64(frames, 3 * 8));
            Assert.Equal(0L, Step());
            Assert.Equal(123456L, Marshal.ReadInt64(output, 16));

            // Run again under the real paged scheduler. Capture active
            // and retired loans at acknowledged instruction boundaries.
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            nint control = Alloc(20), state = Alloc(11), scalarQueue = Alloc(12),
                effect = Alloc(24), window = Alloc(39), capture = Alloc(18), individuals = Alloc(28);
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            long Paged() => Invoke("TemporalTypedScheduleMediumPaged", Address(run), "32",
                Address(state), "11", Address(scalarQueue), "12", "1", Address(effect), "24",
                Address(window), "39", Address(control), "20");
            long Capture(long ordinal) => Invoke("TemporalTypedMediumCheckpointLoans", Address(control),
                "20", ordinal.ToString(), "1", Address(capture), "18");
            nint savedFrontier = Alloc(11), savedContexts = Alloc(11), savedFrames = Alloc(13),
                savedOperands = Alloc(1028), savedIndividuals = Alloc(28), savedLoans = Alloc(18);
            // The causal index consumes the same immutable resolved
            // scheduler window, but remains independent of journal durability.
            nint causalOwner = Alloc(866 + 3 * 32), causalArena = Alloc(8192), causalScratch = Alloc(512);
            Assert.Equal(1L, Invoke("TemporalTypedMediumCausalCompactInit", Address(causalOwner),
                (866 + 3 * 32).ToString(), Address(causalArena), "8192", "32", "3"));
            long CausalCatchUp() => Invoke("TemporalTypedMediumPagedCausalCatchUp", Address(control), "20",
                Address(causalOwner), (866 + 3 * 32).ToString(), Address(causalArena), "8192",
                Address(causalScratch), "512", "0");
            long CausalCounter(long ordinal) => Invoke("TemporalTypedMediumCausalCompactCounter",
                Address(causalOwner), (866 + 3 * 32).ToString(), Address(causalArena), "8192",
                ordinal.ToString(), "1", Address(causalScratch), "512");
            Assert.Equal(5L, Paged());
            Assert.Equal(0L, Capture(1));
            Assert.Equal(1L, CausalCatchUp());
            Assert.Equal(Marshal.ReadInt64(window, 2 * 8), CausalCounter(1));
            Assert.Equal(5L, Marshal.ReadInt64(control));
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedAcknowledge", Address(control), "20", "1"));
            for (long ordinal = 2; ordinal <= 10; ordinal++)
            {
                Assert.Equal(4L, Paged());
                Assert.Equal(0L, Capture(ordinal));
                Assert.Equal(0L, CausalCatchUp()); // unresolved window
                Assert.Equal(5L, Invoke("TemporalTypedMediumPagedResolve", Address(control), "20",
                    Address(window), "0", "0", "0", "0"));
                Assert.Equal(1L, CausalCatchUp());
                Assert.Equal(Marshal.ReadInt64(window, 2 * 8), CausalCounter(ordinal));
                Assert.Equal(1L, CausalCounter(1));
                Assert.Equal(5L, Marshal.ReadInt64(control));
                Assert.Equal(1L, Invoke("TemporalTypedMediumPagedAcknowledge", Address(control), "20", ordinal.ToString()));
                Assert.Equal(1L, Capture(ordinal));
                if (ordinal == 5)
                {
                    Assert.Equal(1L, Marshal.ReadInt64(capture, 3 * 8)); // issued
                    Assert.Equal(1L, Marshal.ReadInt64(capture, 4 * 8)); // token
                    Assert.Equal(2L, Marshal.ReadInt64(capture, 5 * 8)); // borrower
                    Assert.Equal(1L, Marshal.ReadInt64(capture, 6 * 8)); // caller
                    Assert.Equal(1L, Marshal.ReadInt64(capture, 7 * 8)); // individual
                    Assert.Equal(scalar, Marshal.ReadInt64(capture, 8 * 8));
                    Assert.Equal(0L, Marshal.ReadInt64(capture, 10 * 8)); // owner origin
                    Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointIndividuals", Address(control),
                        "20", ordinal.ToString(), "1", Address(individuals), "28"));
                    Assert.Equal(1L, Marshal.ReadInt64(individuals, 4 * 8));
                    Assert.Equal(42L, Marshal.ReadInt64(individuals, 9 * 8));
                    foreach (var item in new (string Name, nint Destination, int Cells, bool Local)[]
                    {
                        ("Frontier", savedFrontier, 11, false), ("Contexts", savedContexts, 11, false),
                        ("Activations", savedFrames, 13, false), ("Operands", savedOperands, 1028, true),
                        ("Individuals", savedIndividuals, 28, true), ("Loans", savedLoans, 18, true)
                    })
                    {
                        string[] args = item.Local
                            ? [Address(control), "20", "5", "1", Address(item.Destination), item.Cells.ToString()]
                            : [Address(control), "20", "5", Address(item.Destination), item.Cells.ToString()];
                        Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpoint" + item.Name, args));
                    }
                    long savedParent = Marshal.ReadInt64(ledger, 10 * 8);
                    try
                    {
                        Marshal.WriteInt64(ledger, 10 * 8, 1); // cyclic parent
                        Marshal.WriteInt64(capture, 0, 123456);
                        Assert.Equal(0L, Capture(ordinal));
                        Assert.Equal(123456L, Marshal.ReadInt64(capture));
                    }
                    finally { Marshal.WriteInt64(ledger, 10 * 8, savedParent); }
                }
                if (ordinal >= 8)
                {
                    Assert.Equal(1L, Marshal.ReadInt64(capture, 3 * 8));
                    for (int j = 4; j < 18; j++) Assert.Equal(0L, Marshal.ReadInt64(capture, j * 8));
                }
            }
            Assert.Equal(2L, Paged());

            // Restore the real nonempty arena at the suspended CALL,
            // into a fresh locked admission; no guest code runs.
            Assert.Equal(1L, Admit());
            Assert.Equal(1L, Prepare());
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageBegin", Address(run), Address(control), "20", "0"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageFrontier", Address(run), Address(control),
                "20", Address(savedFrontier), "11", "5", "32", Address(state), "11", Address(scalarQueue), "12",
                "1", Address(effect), "24"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageContexts", Address(run), Address(control),
                "20", Address(savedContexts), "11"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageActivations", Address(run), Address(control),
                "20", Address(savedFrames), "13"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageOperands", Address(run), Address(control),
                "20", "1", Address(savedOperands), "1028"));
            long workCells = Invoke("TemporalTypedMediumCheckpointIndividualWorkCells", Address(run), Address(control), "20");
            Assert.Equal(132L, workCells);
            nint individualWork = Alloc((int)workCells);
            long StageIndividuals() => Invoke("TemporalTypedMediumCheckpointStageIndividuals", Address(run), Address(control),
                "20", "1", Address(savedIndividuals), "28", Address(individualWork), workCells.ToString());
            Assert.Equal(1L, StageIndividuals());
            long[] expectedIndividuals = new long[28], actualIndividuals = new long[28];
            Marshal.Copy(savedIndividuals, expectedIndividuals, 0, 28);
            Marshal.Copy(arena, actualIndividuals, 0, 28);
            Assert.Equal(expectedIndividuals, actualIndividuals);
            Assert.Equal(2L, expectedIndividuals[3]);
            // Same identity, distinct valid bindings.
            Marshal.WriteInt64(savedIndividuals, 10 * 8, expectedIndividuals[4]);
            Assert.Equal(0L, StageIndividuals());
            Marshal.Copy(expectedIndividuals, 0, savedIndividuals, 28);
            // New identity, same owner and binding (a duplicate grant).
            Marshal.Copy(expectedIndividuals, 4, savedIndividuals + 10 * 8, 6);
            Marshal.WriteInt64(savedIndividuals, 10 * 8, 2);
            Assert.Equal(0L, StageIndividuals());
            Marshal.Copy(expectedIndividuals, 0, savedIndividuals, 28);
            Marshal.WriteInt64(savedIndividuals, 6 * 8, 99);
            Assert.Equal(0L, StageIndividuals());
            Marshal.Copy(expectedIndividuals, 0, savedIndividuals, 28);
            Marshal.WriteInt64(savedIndividuals, 16 * 8 + 5 * 8, 99); // dirty vacant slot
            Assert.Equal(0L, StageIndividuals());
            Marshal.Copy(arena, actualIndividuals, 0, 28);
            Assert.Equal(expectedIndividuals, actualIndividuals);
            long loanWorkCells = Invoke("TemporalTypedMediumCheckpointLoanWorkCells", Address(run), Address(control), "20");
            Assert.Equal(6L, loanWorkCells);
            nint loanWork = Alloc((int)loanWorkCells);
            long StageLoans() => Invoke("TemporalTypedMediumCheckpointStageLoans", Address(run), Address(control),
                "20", "1", Address(savedLoans), "18", Address(loanWork), loanWorkCells.ToString());
            Assert.Equal(1L, StageLoans());
            long[] expectedLoans = new long[18], actualLoans = new long[18];
            Marshal.Copy(savedLoans, expectedLoans, 0, 18);
            Marshal.Copy(ledger, actualLoans, 0, 18);
            Assert.Equal(expectedLoans, actualLoans);
            foreach (var mutation in new (int Cell, long Value)[]
            {
                (10, 1), // self parent
                (7, 99), // missing individual
                (6, 2),  // invalid caller
                (9, 4),  // invalid mask
                (9, 1),  // well-formed read grant, but not inferred by this CALL
                (9, 2),  // well-formed write grant, but not inferred by this CALL
                (11 + 6, 1) // dirty vacancy
            })
            {
                Marshal.WriteInt64(savedLoans, mutation.Cell * 8, mutation.Value);
                Assert.Equal(0L, StageLoans());
                Marshal.Copy(expectedLoans, 0, savedLoans, 18);
            }
            for (int j = 4; j < 11; j++) Marshal.WriteInt64(savedLoans, j * 8, 0);
            Assert.Equal(0L, StageLoans()); // missing mandatory zero-mask forwarding loan
            Marshal.Copy(expectedLoans, 0, savedLoans, 18);
            Marshal.Copy(expectedLoans, 4, savedLoans + 11 * 8, 7); // duplicate token
            Assert.Equal(0L, StageLoans());
            Marshal.WriteInt64(savedLoans, 3 * 8, 2);
            Marshal.WriteInt64(savedLoans, 11 * 8, 2);
            Assert.Equal(0L, StageLoans()); // distinct, structurally valid but extra grant
            Marshal.Copy(ledger, actualLoans, 0, 18);
            Assert.Equal(expectedLoans, actualLoans);
            long originCells = Invoke("TemporalTypedMediumCheckpointOriginCells", Address(run), Address(control), "20");
            long flowCells = Invoke("TemporalTypedMediumCheckpointFlowCells", Address(run), Address(control), "20");
            long poolCells = Invoke("TemporalTypedInternCells", Marshal.ReadInt64(pool, 8).ToString(), Marshal.ReadInt64(pool, 24).ToString());
            nint originWork = Alloc((int)originCells), originFlow = Alloc((int)flowCells), originPool = Alloc((int)poolCells);
            long ProveOrigins() => Invoke("TemporalTypedMediumCheckpointStageOrigins", Address(run), Address(control),
                "20", Address(originFlow), flowCells.ToString(), Address(originPool), poolCells.ToString(),
                Address(originWork), originCells.ToString());
            Assert.Equal(1L, ProveOrigins());
            try
            {
                Marshal.WriteInt64(arena, 15 * 8, 999); // wrong designation in child argument
                Assert.Equal(0L, ProveOrigins());
                Marshal.Copy(expectedIndividuals, 0, arena, 28);
                for (int j = 4; j < 10; j++) Marshal.WriteInt64(arena, j * 8, 0);
                Assert.Equal(0L, ProveOrigins()); // missing statically initialized binding
                Marshal.Copy(expectedIndividuals, 0, arena, 28);
                Marshal.WriteInt64(arena, 3 * 8, 3);
                Marshal.WriteInt64(arena, 16 * 8, 3);
                Marshal.WriteInt64(arena, 17 * 8, 2);
                Marshal.WriteInt64(arena, 19 * 8, 1);
                Marshal.WriteInt64(arena, 20 * 8, scalar);
                Marshal.WriteInt64(arena, 21 * 8, 42);
                Assert.Equal(0L, ProveOrigins()); // valid shape but never initialized binding
            }
            finally { Marshal.Copy(expectedIndividuals, 0, arena, 28); }
            Assert.Equal(1L, ProveOrigins());
            // Static medium has no grants here. A fresh value can be
            // restored but neither a fabricated writer nor a retirement.
            nint staticImage = Alloc(11);
            long[] initialStatic = new long[11], actualStatic = new long[11];
            Marshal.Copy(table, initialStatic, 0, 11);
            Marshal.Copy(initialStatic, 0, staticImage, 11);
            long StageStatic() => Invoke("TemporalTypedMediumCheckpointStageSharedStatic", Address(run),
                Address(control), "20", Address(staticImage), "11");
            Marshal.WriteInt64(staticImage, 8 * 8, 999);
            Assert.Equal(0L, StageStatic()); // changed initial value, zero writes
            Marshal.WriteInt64(staticImage, 9 * 8, 1);
            Marshal.WriteInt64(staticImage, 10 * 8, 2);
            Assert.Equal(0L, StageStatic()); // no admitted write right
            Marshal.Copy(initialStatic, 0, staticImage, 11);
            Marshal.WriteInt64(staticImage, 5 * 8, 0);
            Marshal.WriteInt64(staticImage, 8 * 8, 0);
            Marshal.WriteInt64(staticImage, 10 * 8, 2);
            Assert.Equal(0L, StageStatic()); // no admitted retire right
            Marshal.Copy(table, actualStatic, 0, 11);
            Assert.Equal(initialStatic, actualStatic);
            Marshal.Copy(initialStatic, 0, staticImage, 11);
            Assert.Equal(1L, StageStatic());
            Assert.Equal(0L, Marshal.ReadInt64(run));
            Assert.Equal(3L, Marshal.ReadInt64(control));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData("common-call", false)]
    [InlineData("common-call-denied", false)]
    [InlineData("retired-in-transit", false)]
    [InlineData("retired-in-transit", true)]
    [InlineData("retired-send", false)]
    [InlineData("retired-send", true)]
    [InlineData("abandoned-inbox", false)]
    [InlineData("abandoned-inbox", true)]
    [InlineData("created-send-denied", false)]
    [InlineData("created-send-denied", true)]
    [InlineData("deadlock", false)]
    [InlineData("deadlock", true)]
    [InlineData("closed-source", false)]
    [InlineData("closed-source", true)]
    [InlineData("late-closed-source", false)]
    [InlineData("late-closed-source", true)]
    [InlineData("no-read", false)]
    [InlineData("no-read", true)]
    [InlineData("quota", false)]
    [InlineData("quota", true)]
    [InlineData("full-inbox", false)]
    [InlineData("full-inbox", true)]
    public void NativeMediumFaultsAndWaitClosureAgreeWithManaged(string scenario, bool paged)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        Guid from = Guid.Parse("01000000-0000-0000-0000-000000000000");
        Guid to = Guid.Parse("02000000-0000-0000-0000-000000000000");
        var a = integer.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(from));
        var b = integer.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(to));
        PortableTypedInstruction Zero() => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: 0);
        PortableTypedInstruction Designate() => new(PortableTypedOperation.SharedDesignate, 7, LiteralType: a);
        PortableTypedInstruction Receive() => new(PortableTypedOperation.ReceiveDesignation, 0, LiteralType: b);
        PortableTypedInstruction[] producer = scenario switch
        {
            "full-inbox" => [Designate(), new(PortableTypedOperation.SendDesignation, 1, LiteralType: a),
                Designate(), new(PortableTypedOperation.SendDesignation, 1, LiteralType: a), Zero(), new(PortableTypedOperation.Return)],
            "retired-in-transit" => [Designate(), new(PortableTypedOperation.SendDesignation, 1, LiteralType: a),
                Designate(), new(PortableTypedOperation.RetireDesignation, LiteralType: a), Zero(), new(PortableTypedOperation.Return)],
            "retired-send" => [Designate(), Designate(), new(PortableTypedOperation.RetireDesignation, LiteralType: a),
                new(PortableTypedOperation.SendDesignation, 1, LiteralType: a), Zero(), new(PortableTypedOperation.Return)],
            "created-send-denied" => [Zero(), new(PortableTypedOperation.CreateDesignation, LiteralType: a),
                new(PortableTypedOperation.SendDesignation, 1, LiteralType: a), Zero(), new(PortableTypedOperation.Return)],
            "deadlock" => [new(PortableTypedOperation.ReceiveDesignation, 1, LiteralType: a),
                new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)],
            "closed-source" or "late-closed-source" or "common-call" or "common-call-denied" => [Zero(), new(PortableTypedOperation.Return)],
            "quota" => [Zero(), new(PortableTypedOperation.CreateDesignation, LiteralType: a),
                new(PortableTypedOperation.Stack, Opcode: 0x12), Zero(),
                new(PortableTypedOperation.CreateDesignation, LiteralType: a),
                new(PortableTypedOperation.RetireDesignation, LiteralType: a), Zero(), new(PortableTypedOperation.Return)],
            _ => [Designate(), new(PortableTypedOperation.SendDesignation, 1, LiteralType: a),
                Zero(), new(PortableTypedOperation.Return)]
        };
        PortableTypedInstruction[] consumer = scenario switch
        {
            "common-call" or "common-call-denied" =>
                [new(PortableTypedOperation.SharedDesignate, 99, LiteralType: b),
                 new(PortableTypedOperation.Call, 2), new(PortableTypedOperation.Call, 3),
                 new(PortableTypedOperation.Return)],
            "retired-in-transit" or "late-closed-source" or "full-inbox" => [.. Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 8),
                Receive(), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)],
            "abandoned-inbox" => [Zero(), new(PortableTypedOperation.Return)],
            "quota" or "retired-send" or "created-send-denied" => [.. Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 8),
                Zero(), new(PortableTypedOperation.Return)],
            _ => [Receive(), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]
        };
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)],
            [new(0, 7, 0, PortableSharedRights.Read | PortableSharedRights.Retire, from),
             new(1, 99, 0, scenario is "no-read" or "common-call-denied" ? 0 : PortableSharedRights.Read, to)],
            [new(0, from, PortableSharedRights.Retire, 1)]);
        var functionsForScenario = new List<PortableTypedFunction>
        {
            new([], 0, integer, producer), new([], 0, integer, consumer)
        };
        if (scenario is "common-call" or "common-call-denied")
        {
            functionsForScenario.Add(new([b], 1, b,
                [new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]));
            functionsForScenario.Add(new([b], 1, integer,
                [new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Evaluate),
                 new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]));
        }
        var plan = new PortableTypedBinaryPlan(-1, functionsForScenario,
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Consumer", 1)],
                scenario == "deadlock" ? [new(0, 1, from, to), new(1, 0, to, from)] : [new(0, 1, from, to)], [medium]));
        byte[] bytes = PortableTypedBinary.EncodePayload(plan);
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] image = PortableTypedBinary.EncodeModule(ast, plan);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodeModule(image)));
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        const int frameCapacity = 2, individualCapacity = 4, loanCapacity = 4;
        const int activationStride = 5 + frameCapacity * 4;
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(64),
                functions = Alloc(64), topology = Alloc(16), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(32), grants = Alloc(64), authorities = Alloc(64), relations = Alloc(64),
                designations = Alloc(64), table = Alloc(128), dynamicTable = Alloc(128), queue = Alloc(128),
                sites = Alloc(64), pool = Alloc(512), scratch = Alloc(128), flow = Alloc(2048),
                work = Alloc(16), origins = Alloc(4096), effects = Alloc(32), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(64), arenas = Alloc(128), loans = Alloc(128), operands = Alloc(2056),
                states = Alloc(22), scalarQueue = Alloc(64), effect = Alloc(24), events = Alloc(39 * 64),
                continuation = Alloc(20), relocated = Alloc(39 * 64), window = Alloc(39 * 2),
                dependencyScratch = Alloc(39 * 4);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            void PrepareRun()
            {
                Assert.Equal(1L, Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                    Address(hashScratch), "352", Address(types), "64", Address(functions), "64",
                    Address(topology), "16", Address(header), Address(names), "2304", Address(locations), "32",
                    Address(grants), "64", Address(authorities), "64", Address(relations), "64", Address(designations), "64",
                    Address(trusted), binding.Length.ToString(), Address(table), "128", Address(dynamicTable), "128",
                    Address(queue), "128", "4", "4", scenario == "full-inbox" ? "1" : "4", Address(sites), "64", Address(pool), "512", "32",
                    Address(scratch), "128", Address(work), "16", Address(flow), "2048", Address(origins), "4096",
                    Address(effects), "32", Address(receipt), "18"));
                Assert.Equal(2L, Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                    frameCapacity.ToString(), individualCapacity.ToString(), loanCapacity.ToString(),
                    Address(frames), "64", Address(arenas), "128", Address(loans), "128", Address(operands), "2056"));
            }
            PrepareRun();
            int count;
            if (paged)
            {
                string journalPath = Directory.CreateTempSubdirectory("ubytec-medium-paged-").FullName;
                try
                {
                    var blockCache = new CachedJournalBlockStore(new FileJournalBlockStore(
                        Path.Combine(journalPath, "blocks"), JournalStorageAccess.Mapped), 0);
                    var blocks = new CustodiedJournalBlockStore(blockCache);
                    using var heads = new FileJournalHeadStore(Path.Combine(journalPath, "heads"), blocks,
                        Guid.NewGuid(), 39, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                    var sourceGenesis = heads.Create();
                    string genesisDigest = sourceGenesis.Digest;
                    using var writer = new PublicJournalWriter(heads, sourceGenesis,
                        journalPath, JournalStorageAccess.Mapped, 59);
                    var bridge = new PublicMediumJournalBridge(writer);
                    ulong[] ReadWindow(int rowCount)
                    {
                        long[] cells = new long[39 * rowCount];
                        Marshal.Copy(window, cells, 0, cells.Length);
                        return cells.Select(x => unchecked((ulong)x)).ToArray();
                    }
                    // Materialize the exact vector projection while each
                    // resolved native window is still pending. Test-only
                    // in-memory history is the trusted predecessor provider.
                    bool checkVectors = scenario is "late-closed-source" or "retired-in-transit";
                    Guid vectorSession = Guid.NewGuid();
                    var vectorHistory = new Dictionary<ulong, (nint Buffer, PortableVectorClock Clock)>();
                    nint vectorEvidence = Alloc(20), vectorA = Alloc(8), vectorB = Alloc(8);
                    void CheckPendingVectors(int rowCount)
                    {
                        if (!checkVectors) return;
                        ulong[] rows = ReadWindow(rowCount);
                        for (int index = 0; index < rowCount; index++)
                        {
                            int start = index * 39;
                            ulong ordinal = rows[start + 4];
                            long[] table = new long[20];
                            var parents = new List<PortableVectorClock>();
                            int[] fields = [13, 12, 14, 21, 22];
                            for (int slot = 0; slot < fields.Length; slot++)
                            {
                                ulong edge = rows[start + fields[slot]];
                                if (edge == 0) continue;
                                var source = vectorHistory[edge];
                                parents.Add(source.Clock);
                                table[slot * 4] = checked((long)edge);
                                table[slot * 4 + 1] = (long)source.Buffer;
                                table[slot * 4 + 2] = 8;
                                table[slot * 4 + 3] = source.Clock.Components.Length;
                            }
                            Marshal.Copy(table, 0, vectorEvidence, 20);
                            var expected = PortableVectorClock.Commit(
                                new(new(vectorSession, rows[start + 1]), rows[start + 2]), parents);
                            nint result = Alloc(8);
                            string[] args = [Address(continuation), "20", index.ToString(), Address(vectorEvidence), "20",
                                Address(vectorA), Address(vectorB), "8", Address(result)];
                            Marshal.WriteInt64(result, 0, 987);
                            Assert.Equal(0L, Invoke("TemporalTypedMediumPagedVector", [.. args, "1"]));
                            Assert.Equal(987L, Marshal.ReadInt64(result));
                            // Wrong ordinal must not authorize even an
                            // otherwise valid vector from the provider.
                            Marshal.WriteInt64(vectorEvidence, 0, unchecked((long)ordinal));
                            Assert.Equal(0L, Invoke("TemporalTypedMediumPagedVector", [.. args, "8"]));
                            Assert.Equal(987L, Marshal.ReadInt64(result));
                            Marshal.Copy(table, 0, vectorEvidence, 20);
                            Assert.Equal((long)expected.Components.Length + 1,
                                Invoke("TemporalTypedMediumPagedVector", [.. args, "8"]));
                            int cell = 0;
                            foreach (var lane in expected.Components)
                            {
                                Assert.Equal(lane.Dimension, unchecked((ulong)Marshal.ReadInt64(result, cell++ * 8)));
                                Assert.Equal(lane.Counter, unchecked((ulong)Marshal.ReadInt64(result, cell++ * 8)));
                            }
                            vectorHistory.Add(ordinal, (result, expected));
                        }
                        Assert.Equal(rows, ReadWindow(rowCount));
                        Assert.Equal(5L, Marshal.ReadInt64(continuation));
                    }
                    Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(continuation), "20"));
                    long ContinuePage(int capacity) => Invoke("TemporalTypedScheduleMediumPaged", Address(run), "32",
                        Address(states), "22", Address(scalarQueue), "64", "4", Address(effect), "24",
                        Address(window), (39 * capacity).ToString(), Address(continuation), "20");
                    long Ack(ulong ordinal) => Invoke("TemporalTypedMediumPagedAcknowledge",
                        Address(continuation), "20", ordinal.ToString());
                    Assert.Equal(5L, ContinuePage(2));
                    Assert.Equal(2L, Marshal.ReadInt64(continuation, 8));
                    Assert.Equal(2L, Marshal.ReadInt64(continuation, 18 * 8));
                    Assert.Equal(0L, ContinuePage(2)); // cannot execute before publication
                    Assert.Equal(0L, Ack(1));
                    CheckPendingVectors(2);
                    Assert.Equal(2UL, bridge.Publish(ReadWindow(2), 2).LastOrdinal);
                    Assert.Equal(1L, Ack(2));
                    int accepted = 2;
                    nint staticCapture = Alloc(128), dynamicCapture = Alloc(128);
                    long staticCells = Invoke("TemporalTypedMediumCheckpointSharedCells", Address(continuation), "20", "2", "0");
                    long dynamicCells = Invoke("TemporalTypedMediumCheckpointSharedCells", Address(continuation), "20", "2", "1");
                    Assert.InRange(staticCells, 1L, 128L);
                    Assert.InRange(dynamicCells, 1L, 128L);
                    void CheckSharedCapture(ulong ordinal)
                    {
                        Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointShared", Address(continuation), "20",
                            ordinal.ToString(), "0", Address(staticCapture), staticCells.ToString()));
                        Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointShared", Address(continuation), "20",
                            ordinal.ToString(), "1", Address(dynamicCapture), dynamicCells.ToString()));
                        for (int j = 0; j < staticCells; j++)
                            Assert.Equal(Marshal.ReadInt64(table, j * 8), Marshal.ReadInt64(staticCapture, j * 8));
                        Assert.Equal(0L, Marshal.ReadInt64(dynamicCapture, 8)); // no static table address
                        for (int j = 0; j < dynamicCells; j++)
                            if (j != 1) Assert.Equal(Marshal.ReadInt64(dynamicTable, j * 8), Marshal.ReadInt64(dynamicCapture, j * 8));
                    }
                    nint queueCapture = Alloc(64);
                    bool capturedPendingDesignation = false, capturedRetiredDesignation = false;
                    void CheckQueueCapture(ulong ordinal)
                    {
                        for (int section = 0; section <= 1; section++)
                        {
                            nint original = section == 0 ? scalarQueue : queue;
                            int header = section == 0 ? 5 : 7 + checked((int)Marshal.ReadInt64(queue, 3 * 8)) * 9;
                            int width = section == 0 ? 7 : 5;
                            int capacity = checked((int)Marshal.ReadInt64(original, (section == 0 ? 2 : 4) * 8));
                            int pending = checked((int)Marshal.ReadInt64(original, (section == 0 ? 3 : 5) * 8));
                            long Capture(int chunk, int cells) => Invoke("TemporalTypedMediumCheckpointQueue", Address(continuation), "20",
                                ordinal.ToString(), section.ToString(), chunk.ToString(), Address(queueCapture), cells.ToString());
                            Assert.Equal((long)header, Invoke("TemporalTypedMediumCheckpointQueueCells", Address(continuation), "20",
                                ordinal.ToString(), section.ToString(), "0"));
                            Assert.Equal(1L, Capture(0, header));
                            for (int j = 0; j < header; j++)
                                Assert.Equal(section == 1 && (j is 1 or 2) ? 0L : Marshal.ReadInt64(original, j * 8),
                                    Marshal.ReadInt64(queueCapture, j * 8));
                            Assert.Equal(1L, Capture(1, capacity * width));
                            for (int j = 0; j < capacity * width; j++)
                                Assert.Equal(j < pending * width ? Marshal.ReadInt64(original, (header + j) * 8) : 0L,
                                    Marshal.ReadInt64(queueCapture, j * 8));
                            Assert.Equal(0L, Capture(2, width));
                            if (section == 1 && pending != 0)
                            {
                                capturedPendingDesignation = true;
                                if (Marshal.ReadInt64(table, 5 * 8) == 0)
                                    capturedRetiredDesignation = true;
                                int sentOffset = (header + 4) * 8;
                                long savedSent = Marshal.ReadInt64(original, sentOffset);
                                try
                                {
                                    Marshal.WriteInt64(original, sentOffset, checked((long)ordinal + 1));
                                    Marshal.WriteInt64(queueCapture, 0, 987654);
                                    Assert.Equal(0L, Capture(1, capacity * width));
                                    Assert.Equal(987654L, Marshal.ReadInt64(queueCapture));
                                }
                                finally { Marshal.WriteInt64(original, sentOffset, savedSent); }
                            }
                        }
                    }
                    CheckSharedCapture(2);
                    CheckQueueCapture(2);
                    for (int attempts = 0; attempts < 64; attempts++)
                    {
                        long status = ContinuePage(1);
                        if (status == 2) break;
                        Assert.Equal(4L, status);
                        Assert.Equal((long)accepted + 1, Marshal.ReadInt64(continuation, 8));
                        Assert.Equal(0L, ContinuePage(1));
                        string Dependency(int field)
                        {
                            long ordinal = Marshal.ReadInt64(window, field * 8);
                            if (ordinal == 0) return "0";
                            Assert.InRange(ordinal, 1L, (long)accepted);
                            ulong[] row = new ulong[39];
                            Assert.True(bridge.TryReadDependency((ulong)ordinal, row));
                            int slot = field switch { 12 => 0, 14 => 1, 21 => 2, _ => 3 };
                            nint address = dependencyScratch + slot * 39 * 8;
                            Marshal.Copy(row.Select(x => unchecked((long)x)).ToArray(), 0, address, 39);
                            return Address(address);
                        }
                        string[] deps = new[] { 12, 14, 21, 22 }.Select(Dependency).ToArray();
                        long Resolve(string[] evidence) => Invoke("TemporalTypedMediumPagedResolve",
                            Address(continuation), "20", Address(window), evidence[0], evidence[1], evidence[2], evidence[3]);
                        if (deps.Any(d => d != "0"))
                        {
                            long[] provisional = new long[39];
                            Marshal.Copy(window, provisional, 0, 39);
                            Assert.Equal(0L, Resolve(["0", "0", "0", "0"]));
                            long[] unchanged = new long[39];
                            Marshal.Copy(window, unchanged, 0, 39);
                            Assert.Equal(provisional, unchanged);
                        }
                        Assert.Equal(5L, Resolve(deps));
                        Assert.Equal(0L, ContinuePage(1));
                        ulong ordinal = (ulong)accepted + 1;
                        CheckPendingVectors(1);
                        Assert.Equal(ordinal, bridge.Publish(ReadWindow(1), ordinal).LastOrdinal);
                        accepted++;
                        Assert.Equal(1L, Ack(ordinal));
                        CheckSharedCapture(ordinal);
                        CheckQueueCapture(ordinal);
                    }
                    if (scenario == "retired-in-transit")
                    {
                        Assert.True(capturedPendingDesignation);
                        Assert.True(capturedRetiredDesignation);
                    }
                    Assert.Equal(2L, Marshal.ReadInt64(continuation));
                    count = accepted;
                    Assert.Equal((long)count, Marshal.ReadInt64(continuation, 8));
                    Assert.Equal((ulong)count, bridge.PublishedOrdinal);
                    Assert.Equal(0, blockCache.ResidentCount);
                    // Re-admit the identical artifact and initial state, then
                    // actually replay from the pinned file-backed history.
                    // Neither the native window nor the replay cursor holds
                    // a full prefix, and the original journal is read-only.
                    var pinned = writer.Published;
                    PrepareRun();
                    ulong CallEntry(string entry, ReadOnlySpan<ulong> args) =>
                        unchecked((ulong)Invoke(entry, args.ToArray().Select(x =>
                            x.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray()));
                    NativeMediumJournalSession Session(NativeMediumJournalMode mode) =>
                        new(CallEntry, mode, run, 32, states, 22, scalarQueue, 64, 4,
                            effect, 24, window, 2, continuation);
                    if (scenario == "late-closed-source")
                    {
                        // Exercise the real persistent archive with the
                        // native writer, not only a standalone codec test.
                        Guid vectorArchiveId = Guid.NewGuid();
                        using var vectorHeads = MediumJournalVectorArchive.OpenBound(
                            Path.Combine(journalPath, "native-vector-heads"), blocks, heads,
                            vectorArchiveId, genesisDigest,
                            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                        var vectorGenesis = vectorHeads.Create();
                        var vectorStore = new MediumJournalVectorArchive(heads, pinned, vectorHeads, vectorGenesis);
                        Assert.Equal((ulong)count, vectorStore.Extend((ulong)count, 4, 4096, CallEntry, JournalStorageAccess.Mapped, journalPath).LastOrdinal);
                        var vectorPin = vectorStore.Checkpoint;
                        vectorStore = MediumJournalVectorArchive.Recover(heads, pinned, vectorHeads, vectorGenesis);
                        Assert.Equal(vectorPin, vectorStore.Checkpoint);
                        Assert.Throws<InvalidDataException>(() => MediumJournalVectorArchive.Recover(
                            heads, heads.OpenCheckpoint(0, genesisDigest), vectorHeads, vectorGenesis));
                        for (ulong ordinal = 1; ordinal <= (ulong)count; ordinal++)
                        {
                            Assert.True(vectorStore.TryRead(ordinal, out var saved, CallEntry));
                            var reference = vectorHistory[ordinal].Clock;
                            Assert.Equal(reference.Components.ToArray(), saved!.Components.ToArray());
                            Assert.True(vectorStore.TryRead(ordinal, out var managedSaved));
                            Assert.Equal(managedSaved!.Components.ToArray(), saved.Components.ToArray());
                        }
                        Assert.Equal(0, blockCache.ResidentCount);
                    }
                    var replay = new PublicMediumJournalReplay(heads, pinned);
                    var driver = Session(NativeMediumJournalMode.PublicReplay).Replay(replay);
                    MediumReplayProgress progress = MediumReplayProgress.Advanced;
                    for (int i = 0; i < 256 && progress == MediumReplayProgress.Advanced; i++)
                        progress = driver.Step();
                    Assert.Equal(MediumReplayProgress.Complete, progress);
                    Assert.Equal((ulong)count, driver.Matched);
                    Assert.Null(heads.ReadNext(pinned));
                    Assert.Equal(0, blockCache.ResidentCount);
                    Assert.Throws<InvalidOperationException>(() => driver.Step());
                    // Exercise the common publication driver through the
                    // same concrete native binding, not a mock scheduler.
                    if (scenario == "late-closed-source")
                    {
                        PrepareRun();
                        using var secondHeads = new FileJournalHeadStore(Path.Combine(journalPath, "second-heads"),
                            blocks, Guid.NewGuid(), 39, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                        // Model interruption during root rotation: only the
                        // first initial root is reachable from a committed head.
                        var empty = secondHeads.Create();
                        ulong[] firstRoot = new ulong[39];
                        Assert.True(writer.TryRead(1, firstRoot));
                        JournalHeadCheckpoint partial;
                        using (var first = new PublicJournalSegment(journalPath, JournalStorageAccess.Mapped, 39, 47, 1))
                        {
                            Assert.True(first.TryAppend(firstRoot));
                            partial = secondHeads.Append(empty, 1, 1, first.Seal());
                        }
                        var repairSession = Session(NativeMediumJournalMode.PublicReplay);
                        var repaired = repairSession.RepairInitialRoots(secondHeads, partial,
                            journalPath, JournalStorageAccess.Mapped);
                        Assert.Equal(2UL, repaired.LastOrdinal);
                        Assert.Equal(partial.Generation + 1, repaired.Generation);
                        Assert.Equal(5UL, repairSession.Snapshot().Status);
                        Assert.Throws<InvalidOperationException>(() => repairSession.Advance());
                        Assert.Throws<InvalidOperationException>(() =>
                            repairSession.Recover(new PublicMediumJournalReplay(secondHeads, repaired)));
                        // Reopening an already repaired root window is idempotent.
                        PrepareRun();
                        var again = Session(NativeMediumJournalMode.PublicReplay).RepairInitialRoots(secondHeads,
                            repaired, journalPath, JournalStorageAccess.Buffered);
                        Assert.Equal(repaired.Digest, again.Digest);
                        Assert.Null(secondHeads.ReadNext(repaired));
                        PrepareRun();
                        using var secondWriter = new PublicJournalWriter(secondHeads, repaired,
                            journalPath, JournalStorageAccess.Mapped, 59);
                        var secondBridge = new PublicMediumJournalBridge(secondWriter);
                        var rootRecovery = Session(NativeMediumJournalMode.PublicReplay);
                        var rootReplay = rootRecovery.Recover(new PublicMediumJournalReplay(secondHeads, repaired));
                        MediumReplayProgress rootProgress = MediumReplayProgress.Advanced;
                        for (int i = 0; i < 16 && rootProgress == MediumReplayProgress.Advanced; i++)
                            rootProgress = rootReplay.Step();
                        Assert.Equal(MediumReplayProgress.PrefixMatched, rootProgress);
                        Assert.Throws<InvalidOperationException>(() => rootRecovery.CaptureCheckpointFrontier(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded));
                        using var publication = rootRecovery.Resume(secondBridge);
                        using (var initialFrontier = rootRecovery.CaptureCheckpointFrontier(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded))
                        {
                            var cells = MemoryMarshal.Cast<byte, ulong>(initialFrontier.ReadOnlySpan);
                            Assert.Equal(2UL, cells[0]);
                            Assert.Equal(0UL, cells[1]);
                            Assert.Equal(2UL, cells[2]);
                            Assert.Equal(0UL, cells[3]);
                            Assert.Equal(2UL, cells[9]);
                            Assert.Equal(0UL, cells[10]);
                        }
                        using (var initialContexts = rootRecovery.CaptureCheckpointContexts(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded))
                        {
                            var cells = MemoryMarshal.Cast<byte, ulong>(initialContexts.ReadOnlySpan);
                            Assert.Equal(22, cells.Length);
                            for (int i = 0; i < 2; i++)
                            {
                                Assert.Equal(1UL, cells[i * 11]);
                                Assert.Equal(32UL, cells[i * 11 + 1]);
                                Assert.Equal(1UL, cells[i * 11 + 2]);
                                Assert.Equal(1UL, cells[i * 11 + 3]);
                                Assert.Equal((ulong)i + 1, cells[i * 11 + 10]);
                            }
                        }
                        using (var initialActivations = rootRecovery.CaptureCheckpointActivations(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded))
                        {
                            var cells = MemoryMarshal.Cast<byte, ulong>(initialActivations.ReadOnlySpan);
                            const int stride = activationStride; // five header cells + four cells per admitted frame
                            Assert.Equal(2 * stride, cells.Length);
                            for (int i = 0; i < 2; i++)
                            {
                                int start = i * stride;
                                Assert.Equal(1UL, cells[start]);
                                Assert.Equal((ulong)i + 1, cells[start + 1]);
                                Assert.Equal((ulong)frameCapacity, cells[start + 2]);
                                Assert.Equal(1UL, cells[start + 3]);
                                Assert.Equal(1UL, cells[start + 4]);
                                Assert.Equal(1UL, cells[start + 5]);
                                Assert.Equal((ulong)i, cells[start + 6]); // admitted producer/consumer root function
                                Assert.Equal(0UL, cells[start + 7]);
                                Assert.Equal(0UL, cells[start + 8]);
                                for (int j = 9; j < stride; j++) Assert.Equal(0UL, cells[start + j]);
                            }
                        }
                        using (var initialOperands = rootRecovery.CaptureCheckpointOperands(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded, 1))
                        {
                            var cells = MemoryMarshal.Cast<byte, ulong>(initialOperands.ReadOnlySpan);
                            Assert.Equal(2 * 514, cells.Length);
                            Assert.Equal(1UL, cells[130]); // root scope activation
                            for (int j = 0; j < cells.Length; j++)
                                if (j != 130) Assert.Equal(0UL, cells[j]);
                        }
                        Assert.Throws<ArgumentOutOfRangeException>(() => rootRecovery.CaptureCheckpointOperands(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded, 3));
                        using (var initialIndividuals = rootRecovery.CaptureCheckpointIndividuals(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded, 1))
                        {
                            var cells = MemoryMarshal.Cast<byte, ulong>(initialIndividuals.ReadOnlySpan);
                            Assert.Equal(4 + individualCapacity * 6, cells.Length);
                            Assert.Equal(1UL, cells[0]);
                            Assert.Equal(1UL, cells[1]);
                            Assert.Equal((ulong)individualCapacity, cells[2]);
                            for (int j = 3; j < cells.Length; j++) Assert.Equal(0UL, cells[j]);
                        }
                        Assert.Throws<ArgumentOutOfRangeException>(() => rootRecovery.CaptureCheckpointIndividuals(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded, 3));
                        MediumPublicationProgress recorded = MediumPublicationProgress.Advanced;
                        // Simulate process loss after a committed non-root turn.
                        for (int i = 0; i < 256 && publication.Acknowledged < 3; i++)
                        {
                            recorded = publication.Step();
                            Assert.Equal(MediumPublicationProgress.Advanced, recorded);
                        }
                        Assert.Equal(3UL, publication.Acknowledged);
                        var interrupted = secondWriter.Published;
                        // Identical rows and ordinal in a different authenticated
                        // journal are not a checkpoint of this publication.
                        using (var foreignHeads = new FileJournalHeadStore(
                            Path.Combine(journalPath, "foreign-checkpoint-source"), blocks, Guid.NewGuid(), 39,
                            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)))
                        {
                            var foreign = foreignHeads.Create();
                            for (ulong ordinal = 1; ordinal <= interrupted.LastOrdinal;)
                            {
                                var range = secondHeads.FindRange(interrupted, ordinal)!;
                                Assert.Equal(ordinal, range.First);
                                foreign = foreignHeads.Append(foreign, range.First,
                                    range.Last - range.First + 1, secondHeads.ReadBlock(range.Block));
                                ordinal = range.Last + 1;
                            }
                            Assert.Equal(interrupted.LastOrdinal, foreign.LastOrdinal);
                            Assert.Throws<InvalidOperationException>(() => rootRecovery.CaptureCheckpointFrontier(
                                foreignHeads, foreign, ConfidentialPlaintextMemory.Guarded));
                        }
                        Assert.Throws<InvalidOperationException>(() => rootRecovery.CaptureCheckpointFrontier(
                            secondHeads, repaired, ConfidentialPlaintextMemory.Guarded));
                        using var capturedFrontier = rootRecovery.CaptureCheckpointFrontier(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded);
                        Assert.Equal(3UL, MemoryMarshal.Cast<byte, ulong>(capturedFrontier.ReadOnlySpan)[0]);
                        using var capturedContexts = rootRecovery.CaptureCheckpointContexts(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded);
                        using var capturedActivations = rootRecovery.CaptureCheckpointActivations(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded);
                        using var capturedOperands = rootRecovery.CaptureCheckpointOperands(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1);
                        using var capturedOtherOperands = rootRecovery.CaptureCheckpointOperands(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 2);
                        // Public fixture only: compare direct roots to the
                        // exact pinned source rows. Production consumers
                        // must not export confidential root membership.
                        var causalRoots = new List<(ulong Ordinal, ulong Clock, ulong Role)>();
                        rootRecovery.VisitCheckpointCausalRoots(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded, root =>
                            {
                                ulong[] evidence = new ulong[39];
                                Assert.True(secondWriter.TryRead(root[0], evidence));
                                Assert.Equal(root[0], evidence[4]);
                                if (root[1] != 0) Assert.Equal(root[1], evidence[3]);
                                causalRoots.Add((root[0], root[1], root[2]));
                            });
                        Assert.Equal(2, causalRoots.Count(r => r.Role == 1));
                        Assert.Contains(causalRoots, r => r.Ordinal == 3 && r.Role == 1);
                        using var recoveryVectorHeads = MediumJournalVectorArchive.OpenBound(
                            Path.Combine(journalPath, "recovery-vector-heads"), blocks, secondHeads,
                            Guid.NewGuid(), empty.Digest, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                        var recoveryVectors = new MediumJournalVectorArchive(secondHeads, interrupted,
                            recoveryVectorHeads, recoveryVectorHeads.Create());
                        int visited = 0;
                        Assert.Throws<InvalidDataException>(() => rootRecovery.VisitCheckpointCausalEvidence(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, recoveryVectors, _ => visited++));
                        Assert.Equal(0, visited);
                        recoveryVectors.Extend(interrupted.LastOrdinal, 4, 4096, CallEntry);
                        var evidenceBefore = new List<ulong[]>();
                        rootRecovery.VisitCheckpointCausalEvidence(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded, recoveryVectors, evidence =>
                            {
                                Assert.Equal(causalRoots[evidenceBefore.Count].Ordinal, evidence[0]);
                                Assert.Equal(causalRoots[evidenceBefore.Count].Role, evidence[2]);
                                Assert.True(recoveryVectors.TryRead(evidence[0], out var expectedVector));
                                Assert.Equal((ulong)expectedVector!.Components.Length, evidence[5]);
                                Assert.Equal(10 + MediumCheckpointCausalEvidence.EventCells, evidence.Length); // two public context lanes
                                ulong[] authenticatedEvent = new ulong[39];
                                Assert.True(secondWriter.TryRead(evidence[0], authenticatedEvent));
                                Assert.True(MediumCheckpointCausalEvidence.Event(evidence).SequenceEqual(authenticatedEvent));
                                evidenceBefore.Add(evidence.ToArray());
                            });
                        Assert.Equal(causalRoots.Count, evidenceBefore.Count);
                        var layout = rootRecovery.DescribeCheckpointLayout(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded);
                        Assert.Equal(2, layout.Contexts);
                        Assert.True(layout.EvidenceSlots >= (ulong)causalRoots.Count);
                        var sectionBytes = new List<byte[]>();
                        rootRecovery.VisitCheckpointSections(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded, layout, (section, bytes) =>
                            {
                                Assert.Equal(layout[sectionBytes.Count], section);
                                Assert.Equal(section.Cells * sizeof(ulong), bytes.Length);
                                sectionBytes.Add(bytes.ToArray()); // public fixture
                            });
                        Assert.Equal(layout.Count, sectionBytes.Count);
                        Assert.Equal(MediumCheckpointSectionKind.Admission, layout[0].Kind);
                        Assert.Equal(System.Security.Cryptography.SHA256.HashData(bytes), sectionBytes[0]);
                        using var sparseEvidence = rootRecovery.CreateCheckpointEvidenceStore(
                            Path.Combine(journalPath, "sparse-evidence"), blocks, Guid.NewGuid(),
                            secondHeads, interrupted, recoveryVectors,
                            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), ConfidentialPlaintextMemory.Guarded);
                        Assert.Equal(layout.EvidenceSlots, sparseEvidence.PublicSlots);
                        var sparsePin = rootRecovery.BuildCheckpointCausalEvidence(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded, recoveryVectors, sparseEvidence);
                        Assert.Equal(2UL, sparsePin.LastOrdinal); // one data page and completion marker
                        foreach (var expected in evidenceBefore)
                            Assert.True(sparseEvidence.TryVisit(sparsePin, expected[0], row =>
                            {
                                Assert.True(row[..2].SequenceEqual(expected.AsSpan(0, 2)));
                                Assert.True(row[3..].SequenceEqual(expected.AsSpan(3)));
                            }));
                        int orderedEvidence = 0;
                        sparseEvidence.VisitOrdered(sparsePin, row =>
                        {
                            Assert.True(row.SequenceEqual(evidenceBefore[orderedEvidence++]));
                        });
                        Assert.Equal(evidenceBefore.Count, orderedEvidence);
                        void EmitRoots(NativeMediumJournalSession.CheckpointCausalRootVisitor emit)
                        {
                            foreach (var root in causalRoots)
                                emit(new ulong[] { root.Ordinal, root.Clock, root.Role });
                        }
                        int verifiedRoots = 0;
                        sparseEvidence.VerifyOrderedRoots(sparsePin, EmitRoots, row =>
                        {
                            Assert.True(row.SequenceEqual(evidenceBefore[verifiedRoots++]));
                        });
                        Assert.Equal(causalRoots.Count, verifiedRoots);
                        Assert.Throws<InvalidDataException>(() =>
                            sparseEvidence.VerifyOrderedRoots(sparsePin, _ => { }, _ => { }));
                        Assert.Throws<InvalidDataException>(() =>
                            sparseEvidence.VerifyOrderedRoots(sparsePin, emit =>
                            {
                                EmitRoots(emit);
                                var root = causalRoots[0];
                                emit(new ulong[] { root.Ordinal, root.Clock, root.Role });
                            }, _ => { }));
                        Assert.Throws<InvalidDataException>(() =>
                            sparseEvidence.VerifyOrderedRoots(sparsePin, emit =>
                            {
                                var root = causalRoots[0];
                                emit(new ulong[] { root.Ordinal, root.Clock, root.Role == 1 ? 2UL : 1UL });
                            }, _ => { }));
                        JournalHeadCheckpoint? stagedCheckpointPin = null;
                        Guid stagedCheckpointId = Guid.Empty;
                        byte[]? stagedCheckpointKey = null;
                        Guid restartRetirementId = Guid.Empty;
                        byte[]? restartRetirementKey = null;
                        JournalHeadCheckpoint? restartRetirementGenesis = null;
                        // Strict persistence path is currently provided by
                        // the Linux directory barrier. Do not silently use
                        // process-only durability on Windows.
                        if (OperatingSystem.IsLinux())
                        {
                            var barrier = new LinuxJournalDirectoryBarrier();
                            Guid checkpointId = Guid.NewGuid();
                            byte[] checkpointKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                            string checkpointPath = Path.Combine(journalPath, "semantic-checkpoint");
                            JournalHeadCheckpoint checkpointPin;
                            using (var checkpoint = new MediumCheckpointStore(checkpointPath, blocks, checkpointId,
                                secondHeads.JournalId, interrupted, recoveryVectors.Checkpoint, sparseEvidence,
                                sparsePin, layout, checkpointKey, ConfidentialPlaintextMemory.Guarded, barrier))
                                checkpointPin = checkpoint.Build(secondHeads, rootRecovery, recoveryVectors);
                            Assert.Equal((ulong)layout.Count + 1, checkpointPin.LastOrdinal);
                            stagedCheckpointPin = checkpointPin;
                            stagedCheckpointId = checkpointId;
                            stagedCheckpointKey = checkpointKey;
                            using var reopenedCheckpoint = new MediumCheckpointStore(checkpointPath, blocks, checkpointId,
                                secondHeads.JournalId, interrupted, recoveryVectors.Checkpoint, sparseEvidence,
                                sparsePin, layout, checkpointKey, ConfidentialPlaintextMemory.Guarded, barrier);
                            int restoredSection = 0;
                            reopenedCheckpoint.Visit(checkpointPin, (section, bytes) =>
                            {
                                Assert.Equal(layout[restoredSection], section);
                                Assert.True(bytes.SequenceEqual(sectionBytes[restoredSection++]));
                            });
                            Assert.Equal(layout.Count, restoredSection);
                            // The durable catalog owns deterministic paths and
                            // keys. Reopen without retaining the original
                            // checkpoint/evidence objects or per-object keys.
                            string catalogPath = Path.Combine(journalPath, "checkpoint-catalog");
                            byte[] catalogKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                            Guid catalogCheckpointId = Guid.NewGuid(), catalogEvidenceId = Guid.NewGuid();
                            using var catalogRetirement = new MediumJournalRetirementLog(
                                Path.Combine(journalPath, "catalog-retirement"), blocks, Guid.NewGuid(),
                                secondHeads.JournalId, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), barrier);
                            var catalogGenesis = catalogRetirement.Create();
                            JournalHeadCheckpoint catalogIntent;
                            using (var catalog = new MediumCheckpointCatalog(catalogPath, blocks, secondHeads.JournalId,
                                catalogKey, barrier))
                            using (var catalogEvidence = catalog.OpenEvidence(catalogEvidenceId, interrupted,
                                recoveryVectors.Checkpoint, layout.Contexts, layout, ConfidentialPlaintextMemory.Guarded))
                            {
                                var catalogEvidencePin = rootRecovery.BuildCheckpointCausalEvidence(secondHeads,
                                    interrupted, ConfidentialPlaintextMemory.Guarded, recoveryVectors, catalogEvidence);
                                using var catalogCheckpoint = catalog.OpenCheckpoint(catalogCheckpointId,
                                    interrupted, recoveryVectors.Checkpoint, catalogEvidence, catalogEvidencePin, layout,
                                    ConfidentialPlaintextMemory.Guarded);
                                var catalogManifest = catalogCheckpoint.Build(secondHeads, rootRecovery, recoveryVectors);
                                catalog.Register(catalogCheckpoint, catalogManifest, layout, ConfidentialPlaintextMemory.Guarded);
                                catalog.Register(catalogCheckpoint, catalogManifest, layout, ConfidentialPlaintextMemory.Guarded);
                                catalogIntent = catalog.PublishRetirement(catalogRetirement, catalogGenesis, secondHeads,
                                    interrupted, catalogCheckpoint, catalogManifest, MediumJournalRetention.RecoveryOnly,
                                    layout, ConfidentialPlaintextMemory.Guarded);
                            }
                            using (var catalog = new MediumCheckpointCatalog(catalogPath, blocks, secondHeads.JournalId,
                                catalogKey, barrier))
                            {
                                var record = catalogRetirement.Read(catalogIntent)!;
                                Assert.Equal(catalogCheckpointId, record.CheckpointId);
                                var descriptor = catalog.Read(catalogCheckpointId);
                                Assert.Equal(catalogEvidenceId, descriptor.EvidenceId);
                                Assert.Equal(interrupted.Digest, descriptor.Source.Digest);
                                Assert.Equal(layout.Contexts, descriptor.LaneCapacity);
                                Assert.Throws<InvalidDataException>(() => catalog.Resolve(record with
                                    { Manifest = record.Manifest with { LastOrdinal = 1 } }, layout,
                                    ConfidentialPlaintextMemory.Guarded));
                                using var lease = catalog.Resolve(record, layout, ConfidentialPlaintextMemory.Guarded);
                                var catalogPlan = MediumJournalRestartPlan.Select(secondHeads, empty, catalogRetirement,
                                    catalogGenesis, _ => lease.Checkpoint);
                                Assert.Equal(interrupted.LastOrdinal, catalogPlan.ReplayFrom);
                                Assert.Equal(catalogCheckpointId, catalogPlan.CheckpointId);
                                // Cadence is a maintenance trigger, not a
                                // scheduler quota. A committed root batch may
                                // cross the interval without any interruption.
                                var cadence = new MediumJournalCheckpointCadence(2);
                                Assert.True(cadence.IsDue(3, 0, 0, MediumJournalRetention.RecoveryOnly));
                                Assert.False(cadence.IsDue(3, 0, 0, MediumJournalRetention.Full));
                                Assert.False(cadence.IsDue(4, 3, 3, MediumJournalRetention.RecoveryOnly));
                                Assert.True(cadence.IsDue(5, 3, 3, MediumJournalRetention.RecoveryOnly));
                                Assert.False(cadence.IsDue(5, 3, 3, MediumJournalRetention.Tail(3)));
                                Assert.True(cadence.IsDue(ulong.MaxValue, 3, 3, MediumJournalRetention.RecoveryOnly));
                                Assert.False(MediumJournalCheckpointMaintenance.IsDue(rootRecovery, catalogRetirement,
                                    catalogIntent, cadence, MediumJournalRetention.RecoveryOnly));
                                using var maintenanceLog = new MediumJournalRetirementLog(
                                    Path.Combine(journalPath, "maintenance-log"), blocks, Guid.NewGuid(),
                                    secondHeads.JournalId, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), barrier);
                                var maintenanceGenesis = maintenanceLog.Create();
                                Assert.True(MediumJournalCheckpointMaintenance.IsDue(rootRecovery, maintenanceLog,
                                    maintenanceGenesis, cadence, MediumJournalRetention.RecoveryOnly));
                                using var maintenanceVectorHeads = MediumJournalVectorArchive.OpenBound(
                                    Path.Combine(journalPath, "maintenance-vectors"), blocks, secondHeads,
                                    Guid.NewGuid(), empty.Digest, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), barrier);
                                var maintenanceVectorGenesis = maintenanceVectorHeads.Create();
                                var maintenanceVectors = new MediumJournalVectorArchive(secondHeads, interrupted,
                                    maintenanceVectorHeads, maintenanceVectorGenesis);
                                Assert.Null(MediumJournalCheckpointMaintenance.CaptureIfDue(rootRecovery, secondHeads,
                                    interrupted, maintenanceVectors, catalog, maintenanceLog, maintenanceGenesis,
                                    cadence, MediumJournalRetention.Full, ConfidentialPlaintextMemory.Guarded, 4, 4096));
                                Assert.Equal(0UL, maintenanceVectors.Checkpoint.LastOrdinal);
                                Assert.Throws<ArgumentException>(() => MediumJournalCheckpointMaintenance.CaptureIfDue(
                                    rootRecovery, secondHeads, interrupted, maintenanceVectors, catalog, maintenanceLog,
                                    maintenanceGenesis, cadence, MediumJournalRetention.RecoveryOnly,
                                    ConfidentialPlaintextMemory.Guarded, 4, 0));
                                Assert.Null(maintenanceLog.Read(maintenanceGenesis));
                                var maintenanceHead = publication.MaintainIfDue(rootRecovery, secondHeads,
                                    maintenanceVectorHeads, maintenanceVectors.Checkpoint, catalog, maintenanceLog,
                                    maintenanceGenesis, cadence, MediumJournalRetention.RecoveryOnly,
                                    ConfidentialPlaintextMemory.Guarded, 4, 4096, native: CallEntry);
                                var maintenanceRecord = maintenanceLog.Read(maintenanceHead)!;
                                var maintenance = new MediumCheckpointPublication(maintenanceRecord.CheckpointId,
                                    maintenanceRecord.Manifest, maintenanceHead);
                                maintenanceVectors = MediumJournalVectorArchive.Recover(secondHeads, interrupted,
                                    maintenanceVectorHeads, maintenanceVectors.Checkpoint);
                                Assert.Equal(interrupted.LastOrdinal, maintenanceVectors.Checkpoint.LastOrdinal);
                                Assert.Equal(maintenance.CheckpointId, maintenanceLog.Read(maintenance.RetirementHead)!.CheckpointId);
                                using var maintenanceLease = catalog.Resolve(maintenanceLog.Read(maintenance.RetirementHead)!,
                                    layout, ConfidentialPlaintextMemory.Guarded);
                                Assert.Equal(interrupted.LastOrdinal, maintenanceLease.Checkpoint.SourceOrdinal);
                                // Adopt the already published intent through
                                // the periodic driver path without recapture.
                                var recoveredMaintenance = publication.MaintainIfDue(rootRecovery, secondHeads,
                                    maintenanceVectorHeads, maintenanceVectors.Checkpoint, catalog, maintenanceLog,
                                    maintenanceGenesis, cadence, MediumJournalRetention.RecoveryOnly,
                                    ConfidentialPlaintextMemory.Guarded, 4, 4096, native: CallEntry);
                                Assert.Equal(maintenance.RetirementHead.Digest, recoveredMaintenance.Digest);
                                Assert.Equal(maintenance.RetirementHead.Digest, publication.MaintainIfDue(rootRecovery,
                                    secondHeads, maintenanceVectorHeads, maintenanceVectors.Checkpoint, catalog,
                                    maintenanceLog, maintenanceGenesis, cadence, MediumJournalRetention.Full,
                                    ConfidentialPlaintextMemory.Guarded, 4, 4096).Digest);
                                var ownedPublic = publication.ActiveRetainedCheckpoint!.Value;
                                Assert.NotSame(maintenanceLease.Checkpoint, ownedPublic.Checkpoint);
                                Assert.Equal(maintenance.Manifest.Digest, ownedPublic.Manifest.Digest);
                                var sweepState = rootRecovery.Snapshot();
                                Assert.Throws<IOException>(() => publication.StepWithMaintenance(() =>
                                {
                                    Assert.Throws<InvalidOperationException>(() => publication.Step());
                                    Assert.Throws<InvalidOperationException>(() => publication.StepWithMaintenance(() => { }));
                                    Assert.Throws<InvalidOperationException>(() => publication.Dispose());
                                    throw new IOException("Defer this maintenance tick.");
                                }));
                                Assert.Equal(sweepState, rootRecovery.Snapshot());
                                Assert.Equal(interrupted.LastOrdinal, publication.Acknowledged);
                                bool inventoryCalled = false;
                                Assert.Throws<InvalidOperationException>(() => publication.SweepActiveRetainedPrefix(
                                    secondHeads, maintenanceLog, maintenanceGenesis, journalPath, barrier,
                                    (_, _) => throw new Exception("Stale pin must not be persisted."),
                                    _ => throw new Exception("Stale intent must not be swept.")));
                                Assert.Throws<IOException>(() => publication.SweepActiveRetainedPrefix(
                                    secondHeads, maintenanceLog, maintenance.RetirementHead, journalPath, barrier,
                                    (_, _) => throw new IOException("External pin store unavailable."),
                                    _ => inventoryCalled = true));
                                Assert.False(inventoryCalled);
                                using (blocks.EnterOperation())
                                    Assert.Throws<InvalidOperationException>(() => publication.SweepActiveRetainedPrefix(
                                        secondHeads, maintenanceLog, maintenance.RetirementHead, journalPath, barrier,
                                        (_, _) => throw new Exception("Busy provider must not persist pins."),
                                        _ => throw new Exception("Busy provider must not sweep.")));
                                // Register the independent full-history reader,
                                // vector sidecar and catalog checkpoint once.
                                // Sweep must inventory them without the callback.
                                using var historyRoot = blocks.RegisterMediumPin(secondHeads, interrupted);
                                using var vectorRoot = blocks.RegisterSelfContainedPin(maintenanceVectorHeads,
                                    maintenanceVectors.Checkpoint);
                                using var checkpointRoot = blocks.RegisterCheckpoint(maintenanceLease.Checkpoint,
                                    maintenance.Manifest);
                                using var lineageRoot = blocks.RegisterHeadLineage(secondHeads, empty, interrupted);
                                using var extraRoot = blocks.RegisterBlock(interrupted.Root);
                                using (blocks.EnterSweep())
                                using (var registered = new JournalLiveReferenceIndex(journalPath))
                                {
                                    blocks.MarkRegisteredRoots(registered);
                                    registered.Seal();
                                    Assert.True(registered.Contains(interrupted.Root));
                                    Assert.True(registered.Contains(empty.Root));
                                    Assert.True(registered.Contains(secondHeads.FindRange(interrupted, 3)!.Block));
                                    Assert.True(registered.Contains(maintenanceVectors.Checkpoint.Root));
                                    Assert.True(registered.Contains(maintenance.Manifest.Root));
                                    Assert.Throws<InvalidOperationException>(() => historyRoot.Dispose());
                                    Assert.Throws<InvalidOperationException>(() => blocks.RegisterBlock(interrupted.Root));
                                }
                                bool pinsPersisted = false;
                                publication.SweepActiveRetainedPrefix(secondHeads, maintenanceLog,
                                    maintenance.RetirementHead, journalPath, barrier,
                                    (sourcePin, intentPin) =>
                                    {
                                        Assert.Equal(interrupted.Digest, sourcePin.Digest);
                                        Assert.Equal(maintenance.RetirementHead.Digest, intentPin.Digest);
                                        Assert.Throws<InvalidOperationException>(() => publication.Step());
                                        pinsPersisted = true; // fixture for external custody
                                    },
                                    live =>
                                    {
                                        Assert.True(pinsPersisted);
                                        inventoryCalled = true;
                                        Assert.Throws<InvalidOperationException>(() => blocks.Put(
                                            JournalStorageBlock.FromPublic("must not publish during sweep"u8)));
                                        Assert.Throws<InvalidOperationException>(() => blocks.EnterSweep());
                                        JournalCustodyTests.AssertForeignThreadRejected(() =>
                                            secondHeads.OpenCheckpoint(interrupted.Generation, interrupted.Digest));
                                        Assert.Throws<InvalidOperationException>(() => publication.Dispose());
                                        // No manual root inventory here: the
                                        // registered full-history pin protects the bytes.
                                        Assert.Throws<InvalidOperationException>(() => historyRoot.Dispose());
                                    });
                                Assert.True(inventoryCalled);
                                // Integrated coordinator: capture has already
                                // published the intent, but external minima
                                // still point at genesis. Failure before pin
                                // custody cannot run inventory or delete.
                                var mismatchedMinimum = MediumJournalMaintenanceCoordinator.Public(rootRecovery,
                                    publication, secondHeads, maintenanceVectorHeads, catalog, maintenanceLog,
                                    new MediumJournalMaintenancePins(empty,
                                        maintenanceVectors.Checkpoint with { LastOrdinal = 0 }, maintenanceGenesis),
                                    cadence, MediumJournalRetention.RecoveryOnly, ConfidentialPlaintextMemory.Guarded,
                                    4, 4096, barrier, _ => throw new Exception("Invalid minimum must not persist."),
                                    journalPath, native: CallEntry);
                                Assert.Throws<InvalidDataException>(() => mismatchedMinimum.TryMaintain());
                                string minimumDirectory = Path.Combine(journalPath, "independent-minimum-test");
                                byte[] minimumKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                                var initialMinima = new MediumJournalMaintenancePins(empty,
                                    maintenanceVectorGenesis, maintenanceGenesis);
                                using var minimumStore = new FileMediumJournalMinimumStore(minimumDirectory,
                                    secondHeads, maintenanceVectorHeads, maintenanceLog, minimumKey, barrier);
                                Assert.Throws<FileNotFoundException>(() => minimumStore.Load());
                                minimumStore.Initialize(initialMinima);
                                Assert.Throws<IOException>(() => minimumStore.Initialize(initialMinima));
                                Assert.Equal(maintenanceGenesis.Digest, minimumStore.Load().Retirement.Digest);
                                int persistedTuples = 0, coordinatedSweeps = 0;
                                bool failPinCommit = true;
                                var coordinator = MediumJournalMaintenanceCoordinator.Public(rootRecovery,
                                    publication, secondHeads, maintenanceVectorHeads, catalog, maintenanceLog,
                                    minimumStore.Load(),
                                    cadence, MediumJournalRetention.RecoveryOnly, ConfidentialPlaintextMemory.Guarded,
                                    4, 4096, barrier, pins =>
                                    {
                                        ++persistedTuples;
                                        Assert.Equal(interrupted.Digest, pins.Source.Digest);
                                        Assert.Equal(maintenance.RetirementHead.Digest, pins.Retirement.Digest);
                                        Assert.Equal(maintenanceVectors.Checkpoint.Digest, pins.Vector.Digest);
                                        Assert.Throws<InvalidOperationException>(() => publication.Step());
                                        if (failPinCommit) throw new IOException("External tuple not committed.");
                                        minimumStore.Commit(pins);
                                    }, journalPath, sweep: true, externalRoots: _ => ++coordinatedSweeps,
                                    native: CallEntry);
                                Assert.Throws<IOException>(() => coordinator.TryMaintain());
                                Assert.Equal(maintenanceGenesis.Digest, coordinator.Minima.Retirement.Digest);
                                Assert.Equal(0, coordinatedSweeps);
                                failPinCommit = false;
                                Assert.True(coordinator.TryMaintain());
                                Assert.Equal(maintenance.RetirementHead.Digest, coordinator.Minima.Retirement.Digest);
                                Assert.Equal(1, coordinatedSweeps);
                                Assert.True(coordinator.TryMaintain());
                                Assert.Equal(2, persistedTuples);
                                Assert.Equal(1, coordinatedSweeps);
                                Assert.True(coordinator.TryMaintain(retrySweep: true));
                                Assert.Equal(3, persistedTuples);
                                Assert.Equal(2, coordinatedSweeps);
                                using (var reopenedMinima = new FileMediumJournalMinimumStore(minimumDirectory,
                                    secondHeads, maintenanceVectorHeads, maintenanceLog, minimumKey, barrier))
                                {
                                    var reopened = reopenedMinima.Load();
                                    Assert.Equal(interrupted.Digest, reopened.Source.Digest);
                                    Assert.Equal(maintenanceVectors.Checkpoint.Digest, reopened.Vector.Digest);
                                    Assert.Equal(maintenance.RetirementHead.Digest, reopened.Retirement.Digest);
                                    Assert.Throws<InvalidDataException>(() => reopenedMinima.Commit(initialMinima));
                                    reopenedMinima.Commit(reopened); // idempotent
                                }
                                using (var wrongMinimumKey = new FileMediumJournalMinimumStore(minimumDirectory,
                                    secondHeads, maintenanceVectorHeads, maintenanceLog,
                                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), barrier))
                                    Assert.Throws<System.Security.Cryptography.CryptographicException>(() => wrongMinimumKey.Load());
                                string minimumFile = Path.Combine(minimumDirectory, "minima.mjp");
                                byte[] minimumBytes = File.ReadAllBytes(minimumFile);
                                byte[] tamperedMinimum = (byte[])minimumBytes.Clone();
                                tamperedMinimum[64] ^= 1;
                                File.WriteAllBytes(minimumFile, tamperedMinimum);
                                try
                                {
                                    Assert.Throws<System.Security.Cryptography.CryptographicException>(() => minimumStore.Load());
                                    Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                                        minimumStore.Commit(coordinator.Minima));
                                }
                                finally { File.WriteAllBytes(minimumFile, minimumBytes); }
                                Assert.Equal(sweepState, rootRecovery.Snapshot());
                                Assert.True(secondWriter.TryRead(3, new ulong[39]));
                                // Independent leases do not collapse into one
                                // reference count. Releasing one leaves the other.
                                var testBlock = JournalStorageBlock.FromPublic("independent live root lease"u8).Reference;
                                using var firstRetentionLease = blocks.RegisterBlock(testBlock);
                                using var secondRoot = blocks.RegisterBlock(testBlock);
                                firstRetentionLease.Dispose();
                                using (blocks.EnterSweep())
                                using (var registered = new JournalLiveReferenceIndex(journalPath))
                                {
                                    blocks.MarkRegisteredRoots(registered);
                                    registered.Seal();
                                    Assert.True(registered.Contains(testBlock));
                                }
                                secondRoot.Dispose();
                                using (blocks.EnterSweep())
                                using (var registered = new JournalLiveReferenceIndex(journalPath))
                                {
                                    blocks.MarkRegisteredRoots(registered);
                                    registered.Seal();
                                    Assert.False(registered.Contains(testBlock));
                                }
                                Assert.Equal(sweepState, rootRecovery.Snapshot());
                                Assert.Same(ownedPublic.Checkpoint, publication.ActiveRetainedCheckpoint!.Value.Checkpoint);
                                Assert.True(secondWriter.TryRead(3, new ulong[39]));
                                Assert.False(MediumJournalCheckpointMaintenance.IsDue(rootRecovery, maintenanceLog,
                                    maintenance.RetirementHead, cadence, MediumJournalRetention.RecoveryOnly));
                            }
                            using (var wrongCatalog = new MediumCheckpointCatalog(catalogPath, blocks, secondHeads.JournalId,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), barrier))
                                Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                                    wrongCatalog.Read(catalogCheckpointId));
                            int retirementCandidates = 0;
                            void Candidate(JournalRangeReference range, JournalStorageReference payload)
                            {
                                Assert.Equal(0, range.Level);
                                Assert.Equal(range.Block.Digest, payload.Digest);
                                Assert.Equal(JournalStorageKind.Public, payload.Kind);
                                ++retirementCandidates;
                            }
                            Assert.Equal(0UL, reopenedCheckpoint.PlanSourcePayloadRetirement(secondHeads,
                                interrupted, checkpointPin, MediumJournalRetention.Full, Candidate));
                            Assert.Equal(0, retirementCandidates);
                            Assert.Equal(2UL, reopenedCheckpoint.PlanSourcePayloadRetirement(secondHeads,
                                interrupted, checkpointPin, MediumJournalRetention.Tail(1), Candidate));
                            Assert.InRange(retirementCandidates, 1, 2);
                            retirementCandidates = 0;
                            Assert.Equal(interrupted.LastOrdinal, reopenedCheckpoint.PlanSourcePayloadRetirement(secondHeads,
                                interrupted, checkpointPin, MediumJournalRetention.RecoveryOnly, Candidate));
                            Assert.InRange(retirementCandidates, 2, 3);
                            Assert.Throws<InvalidDataException>(() =>
                                reopenedCheckpoint.PlanSourcePayloadRetirement(secondHeads,
                                    interrupted with { LastOrdinal = 2 }, checkpointPin,
                                    MediumJournalRetention.RecoveryOnly, Candidate));
                            Guid retirementId = Guid.NewGuid();
                            byte[] retirementKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                            string retirementPath = Path.Combine(journalPath, "retirement-intents");
                            JournalHeadCheckpoint retirementGenesis, firstRetirement, secondRetirement;
                            using (var retirement = new MediumJournalRetirementLog(retirementPath,
                                blocks, retirementId, secondHeads.JournalId, retirementKey, barrier))
                            {
                                retirementGenesis = retirement.Create();
                                restartRetirementId = retirementId;
                                restartRetirementKey = retirementKey;
                                restartRetirementGenesis = retirementGenesis;
                                Assert.Null(retirement.Read(retirementGenesis));
                                var fullPlan = MediumJournalRestartPlan.Select(secondHeads, empty, retirement,
                                    retirementGenesis, _ => throw new InvalidOperationException("No checkpoint expected."));
                                Assert.Equal(NativeMediumJournalMode.PublicReplay, fullPlan.AdmissionMode);
                                Assert.Equal(0UL, fullPlan.ReplayFrom);
                                Assert.Equal(interrupted.Digest, fullPlan.Target.Digest);
                                Assert.Equal(retirementGenesis, retirement.Publish(retirementGenesis, secondHeads,
                                    interrupted, reopenedCheckpoint, checkpointPin, MediumJournalRetention.Full));
                                firstRetirement = retirement.Publish(retirementGenesis, secondHeads,
                                    interrupted, reopenedCheckpoint, checkpointPin, MediumJournalRetention.Tail(1));
                                Assert.Throws<InvalidOperationException>(() => fullPlan.Begin(rootRecovery));
                                var firstRecord = retirement.Read(firstRetirement)!;
                                Assert.Equal(0UL, firstRecord.PreviousThrough);
                                Assert.Equal(2UL, firstRecord.Through);
                                Assert.Equal(2UL, firstRecord.CandidateCount); // separately repaired roots
                                Assert.Equal(checkpointId, firstRecord.CheckpointId);
                                Assert.Equal(interrupted.Digest, firstRecord.Source.Digest);
                                Assert.Equal(checkpointPin.Digest, firstRecord.Manifest.Digest);
                                Assert.Throws<InvalidOperationException>(() => retirement.Publish(retirementGenesis,
                                    secondHeads, interrupted, reopenedCheckpoint, checkpointPin,
                                    MediumJournalRetention.RecoveryOnly));
                            }
                            // Restart from an independently retained genesis pin.
                            using (var retirement = new MediumJournalRetirementLog(retirementPath,
                                blocks, retirementId, secondHeads.JournalId, retirementKey, barrier))
                            {
                                Assert.Equal(firstRetirement.Digest, retirement.RecoverLatest(retirementGenesis).Digest);
                                Assert.Equal(firstRetirement, retirement.Publish(firstRetirement, secondHeads,
                                    interrupted, reopenedCheckpoint, checkpointPin, MediumJournalRetention.Tail(1)));
                                // Simulate absent retired payloads while retaining
                                // authenticated head and routing metadata. The
                                // fixture shares storage with a full-history oracle,
                                // so restore the files before that oracle resumes.
                                var retiredPayload = secondHeads.FindRange(interrupted, 1)!.Block;
                                string retiredFile = Path.Combine(journalPath, "blocks", retiredPayload.Digest + ".block");
                                string hiddenFile = retiredFile + ".test-hidden";
                                File.Move(retiredFile, hiddenFile);
                                try
                                {
                                    Assert.Throws<FileNotFoundException>(() => secondHeads.ReadBlock(retiredPayload));
                                    secondRetirement = retirement.Publish(firstRetirement, secondHeads,
                                        interrupted, reopenedCheckpoint, checkpointPin, MediumJournalRetention.RecoveryOnly);
                                    var liveLeaves = new List<JournalRangeReference>();
                                    int metadataCount = 0;
                                    secondHeads.VisitLiveReferences(interrupted, 2, _ => ++metadataCount, liveLeaves.Add);
                                    Assert.True(metadataCount > 0);
                                    Assert.Single(liveLeaves);
                                    Assert.Equal(3UL, liveLeaves[0].First);
                                    Assert.Equal(3UL, liveLeaves[0].Last);
                                }
                                finally { File.Move(hiddenFile, retiredFile); }
                                // Exact physical identity is global across pins.
                                using (var liveIndex = new JournalLiveReferenceIndex(journalPath))
                                {
                                    var lastRange = secondHeads.FindRange(interrupted, 3)!;
                                    Assert.Throws<InvalidOperationException>(() => liveIndex.Contains(retiredPayload));
                                    liveIndex.MarkHead(secondHeads, interrupted, 2, (_, _) => { });
                                    // An independent still-live pin protects the
                                    // same content-addressed retired candidate.
                                    liveIndex.MarkHead(secondHeads, repaired, 0, (_, _) => { });
                                    liveIndex.Seal();
                                    Assert.True(liveIndex.Contains(retiredPayload));
                                    Assert.True(liveIndex.Contains(lastRange.Block));
                                    Assert.True(liveIndex.Contains(interrupted.Root));
                                    Assert.True(liveIndex.Contains(repaired.Root));
                                    Assert.False(liveIndex.Contains(JournalStorageBlock.FromPublic("not referenced"u8).Reference));
                                    Assert.Throws<InvalidOperationException>(() => liveIndex.Mark(retiredPayload));
                                }
                                using (var liveIndex = new JournalLiveReferenceIndex(journalPath))
                                {
                                    liveIndex.MarkMediumHead(secondHeads, interrupted, 2);
                                    liveIndex.MarkMediumHead(secondHeads, interrupted, 2);
                                    Assert.True(liveIndex.ReusedSubtrees > 0);
                                    liveIndex.Seal();
                                    Assert.False(liveIndex.Contains(retiredPayload));
                                }
                                // Metadata-only coverage never certifies a
                                // subsequent stronger full-history root.
                                using (var liveIndex = new JournalLiveReferenceIndex(journalPath))
                                {
                                    liveIndex.MarkMediumHead(secondHeads, interrupted, 2);
                                    liveIndex.MarkMediumHead(secondHeads, interrupted, 0);
                                    ulong beforeReuse = liveIndex.ReusedSubtrees;
                                    liveIndex.MarkMediumHead(secondHeads, interrupted, 2);
                                    Assert.True(liveIndex.ReusedSubtrees > beforeReuse);
                                    liveIndex.Seal();
                                    Assert.True(liveIndex.Contains(retiredPayload));
                                    Assert.True(liveIndex.Contains(secondHeads.FindRange(interrupted, 3)!.Block));
                                }
                                // Candidate-projected marking is conservative
                                // across classification aliases; unrelated
                                // metadata need not create a disk marker.
                                using var candidateFilter = new JournalRetirementCandidateFilter(1000, journalPath);
                                candidateFilter.Add(retiredPayload);
                                candidateFilter.Seal();
                                var aliasPayload = new JournalStorageReference(JournalStorageKind.Confidential,
                                    retiredPayload.Length, retiredPayload.Digest);
                                Assert.True(candidateFilter.MayContain(aliasPayload));
                                Assert.Throws<InvalidOperationException>(() => candidateFilter.Add(secondHeads.FindRange(interrupted, 3)!.Block));
                                using (var projected = new JournalLiveReferenceIndex(journalPath, candidateFilter))
                                {
                                    projected.MarkMediumHead(secondHeads, interrupted, 0);
                                    projected.Mark(aliasPayload);
                                    Assert.True(projected.SkippedNonCandidates > 0);
                                    projected.Seal();
                                    Assert.True(projected.Contains(retiredPayload));
                                    Assert.True(projected.Contains(aliasPayload));
                                }
                                using (var projected = new JournalLiveReferenceIndex(journalPath, candidateFilter))
                                {
                                    projected.MarkMediumHead(secondHeads, interrupted, 2);
                                    projected.Seal();
                                    Assert.False(projected.Contains(retiredPayload));
                                }
                                var secondRecord = retirement.Read(secondRetirement)!;
                                Assert.Equal(2UL, secondRecord.PreviousThrough);
                                Assert.Equal(3UL, secondRecord.Through);
                                Assert.Equal(1UL, secondRecord.CandidateCount);
                                Assert.NotEqual(retirement.Read(firstRetirement)!.CandidateDigest, secondRecord.CandidateDigest);
                                Assert.Equal(secondRetirement.Digest, retirement.RecoverLatest(retirementGenesis).Digest);
                                Assert.Throws<InvalidDataException>(() => MediumJournalRestartPlan.Select(secondHeads,
                                    empty, retirement, retirementGenesis, _ => null));
                                var selection = MediumJournalRestartPlan.Select(secondHeads, empty, retirement,
                                    retirementGenesis, record =>
                                    {
                                        Assert.Equal(checkpointId, record.CheckpointId);
                                        Assert.Equal(checkpointPin.Digest, record.Manifest.Digest);
                                        return reopenedCheckpoint;
                                    });
                                Assert.Equal(secondRetirement.Digest, selection.RetirementHead.Digest);
                                Assert.Equal(3UL, selection.RetiredThrough);
                                Assert.Equal(3UL, selection.ReplayFrom);
                                Assert.Equal(NativeMediumJournalMode.Public, selection.AdmissionMode);
                                Assert.Throws<InvalidDataException>(() =>
                                    retirement.Read(secondRetirement with { LastOrdinal = 1 }));
                                Assert.Equal(secondRetirement, retirement.Publish(secondRetirement, secondHeads,
                                    interrupted, reopenedCheckpoint, checkpointPin, MediumJournalRetention.Full));
                                // The same source payload is still reachable
                                // from the retained full-history fixture pin.
                                using (blocks.EnterSweep())
                                    retirement.SweepOffline(secondRetirement, secondHeads, reopenedCheckpoint,
                                        journalPath, barrier, live =>
                                            live.MarkHead(secondHeads, interrupted, 0, (_, _) => { }));
                                Assert.True(secondWriter.TryRead(3, new ulong[39]));
                                // Keep the newest candidate live, but release the
                                // earlier candidate that was skipped in the first
                                // sweep. Only the complete retirement history can
                                // rediscover both separately published roots (ordinals 1 and 2).
                                var secondRootRange = secondHeads.FindRange(interrupted, 2)!;
                                Assert.Equal(2UL, secondRootRange.First);
                                Assert.Equal(2UL, secondRootRange.Last);
                                var secondRootPayload = secondRootRange.Block;
                                Assert.NotEqual(retiredPayload.Digest, secondRootPayload.Digest);
                                string deferredPath = Path.Combine(journalPath, "blocks", retiredPayload.Digest + ".block");
                                byte[] deferredBytes = File.ReadAllBytes(deferredPath);
                                string secondDeferredPath = Path.Combine(journalPath, "blocks", secondRootPayload.Digest + ".block");
                                byte[] secondDeferredBytes = File.ReadAllBytes(secondDeferredPath);
                                var newestPayload = secondHeads.FindRange(interrupted, 3)!.Block;
                                string queuePath = Path.Combine(retirementPath, "retirement.pending-index");
                                byte[] initialQueue = File.ReadAllBytes(queuePath);
                                Assert.Equal(124 + 3 * 40, initialQueue.Length);
                                // Verify exact physical membership, not just the serialized extent.
                                using (var staged = new MemoryStream())
                                {
                                    // Independently derive the domain-separated queue key from the
                                    // fixture master. Neither the runtime's key nor a new authority
                                    // accessor is needed for this authenticated format check.
                                    Span<byte> ids = stackalloc byte[32];
                                    secondHeads.JournalId.TryWriteBytes(ids[..16]);
                                    retirementId.TryWriteBytes(ids[16..]);
                                    using var mac = System.Security.Cryptography.IncrementalHash.CreateHMAC(
                                        System.Security.Cryptography.HashAlgorithmName.SHA256, retirementKey);
                                    mac.AppendData("UBYTEC-MEDIUM-RETIREMENT-LOG-V0\0"u8);
                                    mac.AppendData(ids);
                                    byte[] logKey = mac.GetHashAndReset();
                                    byte[] queueKey = new byte[32];
                                    try
                                    {
                                        System.Security.Cryptography.HMACSHA256.HashData(logKey,
                                            "UBYTEC-MEDIUM-RETIREMENT-QUEUE-KEY-V0\0"u8, queueKey);
                                        var queueIndex = new MediumJournalRetirementQueue(retirementPath, queueKey);
                                        Assert.Equal(secondRetirement, queueIndex.Load(staged));
                                    }
                                    finally
                                    {
                                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(logKey);
                                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(queueKey);
                                    }
                                    Assert.Equal(3L * 40, staged.Length);
                                    var actualDigests = new List<string>();
                                    byte[] entries = staged.ToArray();
                                    for (int offset = 0; offset < entries.Length; offset += 40)
                                        actualDigests.Add(Convert.ToHexString(entries.AsSpan(offset + 8, 32)));
                                    Assert.Equal(new[] { retiredPayload.Digest, secondRootPayload.Digest, newestPayload.Digest }
                                        .OrderBy(x => x, StringComparer.Ordinal), actualDigests.OrderBy(x => x, StringComparer.Ordinal));
                                }
                                byte[] corruptQueue = (byte[])initialQueue.Clone();
                                corruptQueue[100] ^= 1;
                                File.WriteAllBytes(queuePath, corruptQueue);
                                try
                                {
                                    using (blocks.EnterSweep())
                                        Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                                            retirement.SweepOffline(secondRetirement, secondHeads, reopenedCheckpoint,
                                                journalPath, barrier, _ => { }));
                                    Assert.True(File.Exists(deferredPath));
                                    Assert.True(File.Exists(secondDeferredPath));
                                }
                                finally { File.WriteAllBytes(queuePath, initialQueue); }
                                try
                                {
                                    using (blocks.EnterSweep())
                                        retirement.SweepOffline(secondRetirement, secondHeads, reopenedCheckpoint,
                                            journalPath, barrier, live => live.Mark(newestPayload));
                                    Assert.False(File.Exists(deferredPath));
                                    Assert.False(File.Exists(secondDeferredPath));
                                    Assert.Equal(124 + 40, new FileInfo(queuePath).Length);
                                    Assert.Throws<FileNotFoundException>(() => secondHeads.ReadBlock(retiredPayload));
                                    Assert.Throws<FileNotFoundException>(() => secondHeads.ReadBlock(secondRootPayload));
                                    Assert.True(secondWriter.TryRead(3, new ulong[39]));
                                    // Already deleted candidates must be harmless
                                    // on subsequent passes (including crash retry).
                                    using (blocks.EnterSweep())
                                        retirement.SweepOffline(secondRetirement, secondHeads, reopenedCheckpoint,
                                            journalPath, barrier, live => live.Mark(newestPayload));
                                    Assert.False(File.Exists(deferredPath));
                                    Assert.False(File.Exists(secondDeferredPath));
                                    Assert.Equal(124 + 40, new FileInfo(queuePath).Length);
                                    // Losing the optimization state is not
                                    // losing retirement authority. Rebuild
                                    // from the authenticated log, without
                                    // requiring the already missing payload.
                                    File.Delete(queuePath);
                                    using (blocks.EnterSweep())
                                        retirement.SweepOffline(secondRetirement, secondHeads, reopenedCheckpoint,
                                            journalPath, barrier, live => live.Mark(newestPayload));
                                    Assert.False(File.Exists(deferredPath));
                                    Assert.False(File.Exists(secondDeferredPath));
                                    Assert.Equal(124 + 40, new FileInfo(queuePath).Length);
                                }
                                finally
                                {
                                    // Restore only for the separate full-history
                                    // oracle fixture; production never resurrects
                                    // a retired payload.
                                    blocks.Put(JournalStorageBlock.AdmitStored(retiredPayload, deferredBytes));
                                    blocks.Put(JournalStorageBlock.AdmitStored(secondRootPayload, secondDeferredBytes));
                                }
                                // Independently exercise the physical provider
                                // with a private test namespace, not the shared
                                // oracle. Cache aliases must all be invalidated.
                                var sweepBacking = new FileJournalBlockStore(Path.Combine(journalPath, "sweep-test"),
                                    JournalStorageAccess.Buffered);
                                var sweepCache = new CachedJournalBlockStore(sweepBacking, 4096);
                                var disposableBlock = JournalStorageBlock.FromPublic("retirable test payload"u8);
                                sweepCache.Put(disposableBlock);
                                var alternate = new JournalStorageReference(JournalStorageKind.Confidential,
                                    disposableBlock.Reference.Length, disposableBlock.Reference.Digest);
                                _ = sweepCache.Read(alternate);
                                Assert.Equal(2, sweepCache.ResidentCount);
                                sweepCache.RetireUnreferenced(disposableBlock.Reference, barrier);
                                Assert.Equal(0, sweepCache.ResidentCount);
                                Assert.Equal(0L, sweepCache.ResidentBytes);
                                Assert.Throws<FileNotFoundException>(() => sweepCache.Read(disposableBlock.Reference));
                                Assert.Throws<FileNotFoundException>(() => sweepCache.Read(alternate));
                                sweepCache.RetireUnreferenced(disposableBlock.Reference, barrier); // retry

                            }
                            // Intents never delete payloads, including when a
                            // later retention policy cannot undo the prior floor.
                            for (ulong ordinal = 1; ordinal <= interrupted.LastOrdinal; ++ordinal)
                            {
                                ulong[] stillPresent = new ulong[39];
                                Assert.True(secondWriter.TryRead(ordinal, stillPresent));
                            }
                            // Retained dependency lookup does not receive
                            // either the source store or the vector archive.
                            ulong[] retainedEvent = new ulong[39], retainedVector = new ulong[2];
                            foreach (var expected in evidenceBefore)
                            {
                                Assert.True(reopenedCheckpoint.TryReadRetainedDependency(checkpointPin, expected[0], retainedEvent));
                                Assert.True(MediumCheckpointCausalEvidence.Event(expected).SequenceEqual(retainedEvent));
                                Assert.True(reopenedCheckpoint.TryReadRetainedVector(checkpointPin, expected[0], retainedVector));
                                ulong[] dense = new ulong[2];
                                MediumCheckpointVectorHistory.Decode(MediumCheckpointCausalEvidence.Vector(expected),
                                    (int)expected[5], dense);
                                Assert.Equal(dense, retainedVector);
                            }
                            // The old first context genesis has been
                            // superseded by event 3 and is not retained.
                            Assert.DoesNotContain(causalRoots, root => root.Ordinal == 1);
                            Assert.False(reopenedCheckpoint.TryReadRetainedDependency(checkpointPin, 1, retainedEvent));
                            Assert.All(retainedEvent, cell => Assert.Equal(0UL, cell));
                            Assert.False(reopenedCheckpoint.TryReadRetainedVector(checkpointPin, 1, retainedVector));
                            Assert.All(retainedVector, cell => Assert.Equal(0UL, cell));
                            Assert.Throws<InvalidOperationException>(() =>
                                reopenedCheckpoint.TryReadRetainedDependency(checkpointPin, interrupted.LastOrdinal + 1, retainedEvent));
                            Assert.Throws<InvalidDataException>(() => reopenedCheckpoint.TryReadRetainedDependency(
                                checkpointPin with { LastOrdinal = checkpointPin.LastOrdinal - 1 }, 3, retainedEvent));
                            Assert.Throws<InvalidDataException>(() => reopenedCheckpoint.OpenComplete(
                                checkpointPin with { LastOrdinal = checkpointPin.LastOrdinal - 1 }));
                            int suffixReads = 0;
                            bool ReadSuffix(ulong ordinal, Span<ulong> destination)
                            {
                                ++suffixReads;
                                destination.Fill(123UL);
                                destination[3] = 4;
                                destination[4] = ordinal;
                                return ordinal == 4;
                            }
                            var readClock = reopenedCheckpoint.BindRetainedClockReader(checkpointPin,
                                secondHeads.JournalId, interrupted, null, ReadSuffix);
                            foreach (var expected in evidenceBefore)
                            {
                                Assert.True(readClock(expected[0], retainedEvent));
                                for (int field = 0; field < retainedEvent.Length; ++field)
                                    Assert.Equal(field == 3 ? expected[1] : field == 4 ? expected[0] : 0UL,
                                        retainedEvent[field]);
                            }
                            Assert.False(readClock(1, retainedEvent));
                            Assert.All(retainedEvent, cell => Assert.Equal(0UL, cell));
                            Assert.Equal(0, suffixReads);
                            Assert.True(readClock(4, retainedEvent));
                            Assert.Equal(4UL, retainedEvent[3]);
                            Assert.Equal(4UL, retainedEvent[4]);
                            Assert.Equal(1, suffixReads);
                            Assert.False(readClock(5, retainedEvent));
                            Assert.All(retainedEvent, cell => Assert.Equal(0UL, cell));
                            Assert.Equal(2, suffixReads);
                            Assert.Throws<InvalidDataException>(() => reopenedCheckpoint.BindRetainedClockReader(
                                checkpointPin, Guid.NewGuid(), interrupted, null, ReadSuffix));
                            Assert.Throws<InvalidDataException>(() => reopenedCheckpoint.BindRetainedClockReader(
                                checkpointPin, secondHeads.JournalId, interrupted with { LastOrdinal = 2 }, null, ReadSuffix));
                        }
                        using var capturedTypes = rootRecovery.CaptureCheckpointTypes(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded);
                        using var capturedScalarHeader = rootRecovery.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, false, 0);
                        using var capturedScalarRows = rootRecovery.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, false, 1);
                        using var capturedDesignationHeader = rootRecovery.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, true, 0);
                        using var capturedDesignationRows = rootRecovery.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, true, 1);
                        using var capturedLoans = rootRecovery.CaptureCheckpointLoans(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1);
                        using var capturedOtherLoans = rootRecovery.CaptureCheckpointLoans(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 2);
                        Assert.Equal(32, MemoryMarshal.Cast<byte, ulong>(capturedLoans.ReadOnlySpan).Length);
                        Assert.Throws<ArgumentOutOfRangeException>(() => rootRecovery.CaptureCheckpointLoans(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 3));
                        using var capturedStatic = rootRecovery.CaptureCheckpointSharedStatic(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded);
                        using var capturedDynamic = rootRecovery.CaptureCheckpointSharedDynamic(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded);
                        using (var seeded = rootRecovery.CreateCheckpointMediumHistory(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded))
                        {
                            var staticSection = new MediumCheckpointSection(MediumCheckpointSectionKind.SharedStatic, 0,
                                capturedStatic.ReadOnlySpan.Length / 8);
                            var dynamicSection = new MediumCheckpointSection(MediumCheckpointSectionKind.SharedDynamic, 0,
                                capturedDynamic.ReadOnlySpan.Length / 8);
                            Assert.Throws<InvalidDataException>(() => seeded.RequireCompleteSeed());
                            Assert.Throws<InvalidDataException>(() => seeded.SeedSection(dynamicSection,
                                capturedDynamic.ReadOnlySpan, interrupted.LastOrdinal));
                            seeded.SeedSection(staticSection, capturedStatic.ReadOnlySpan, interrupted.LastOrdinal);
                            Assert.Throws<InvalidDataException>(() => seeded.Apply(new ulong[39]));
                            byte[] wrongPointer = capturedDynamic.ReadOnlySpan.ToArray();
                            wrongPointer[8] = 1;
                            Assert.Throws<InvalidDataException>(() => seeded.SeedSection(dynamicSection,
                                wrongPointer, interrupted.LastOrdinal));
                            seeded.SeedSection(dynamicSection, capturedDynamic.ReadOnlySpan, interrupted.LastOrdinal);
                            seeded.RequireCompleteSeed();
                            seeded.Compare(staticSection, capturedStatic.ReadOnlySpan);
                            seeded.Compare(dynamicSection, capturedDynamic.ReadOnlySpan);
                        }
                        using (var history = rootRecovery.CreateCheckpointMediumHistory(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded))
                        {
                            ulong[] eventRow = new ulong[39]; // public fixture
                            for (ulong ordinal = 1; ordinal <= interrupted.LastOrdinal; ++ordinal)
                            {
                                Assert.True(secondWriter.TryRead(ordinal, eventRow));
                                history.Apply(eventRow);
                            }
                            history.Compare(new(MediumCheckpointSectionKind.SharedStatic, 0, capturedStatic.ReadOnlySpan.Length / 8),
                                capturedStatic.ReadOnlySpan);
                            history.Compare(new(MediumCheckpointSectionKind.SharedDynamic, 0, capturedDynamic.ReadOnlySpan.Length / 8),
                                capturedDynamic.ReadOnlySpan);
                            byte[] wrong = capturedStatic.ReadOnlySpan.ToArray();
                            wrong[8 * 8] ^= 1;
                            Assert.Throws<InvalidDataException>(() => history.Compare(
                                new(MediumCheckpointSectionKind.SharedStatic, 0, wrong.Length / 8), wrong));
                        }
                        Assert.Equal(0UL, MemoryMarshal.Cast<byte, ulong>(capturedDynamic.ReadOnlySpan)[1]);
                        using var capturedIndividuals = rootRecovery.CaptureCheckpointIndividuals(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1);
                        using var capturedOtherIndividuals = rootRecovery.CaptureCheckpointIndividuals(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 2);
                        // This root has no bindings; simulate stale data in a
                        // vacant slot and a nonzero retired identity counter.
                        long savedArenaCounter = Marshal.ReadInt64(arenas, 3 * sizeof(ulong));
                        long savedArenaIdentity = Marshal.ReadInt64(arenas, 4 * sizeof(ulong));
                        long savedArenaBits = Marshal.ReadInt64(arenas, 9 * sizeof(ulong));
                        try
                        {
                            Assert.Equal(0L, savedArenaIdentity);
                            Marshal.WriteInt64(arenas, 3 * sizeof(ulong), 77);
                            Marshal.WriteInt64(arenas, 9 * sizeof(ulong), -1);
                            using var retired = rootRecovery.CaptureCheckpointIndividuals(
                                secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1);
                            var cells = MemoryMarshal.Cast<byte, ulong>(retired.ReadOnlySpan);
                            Assert.Equal(77UL, cells[3]);
                            Assert.Equal(0UL, cells[9]);
                            // A fabricated live row without a valid owner/type
                            // must never be accepted as restorable data.
                            Marshal.WriteInt64(arenas, 4 * sizeof(ulong), 1);
                            Assert.Throws<InvalidDataException>(() => rootRecovery.CaptureCheckpointIndividuals(
                                secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1));
                        }
                        finally
                        {
                            Marshal.WriteInt64(arenas, 3 * sizeof(ulong), savedArenaCounter);
                            Marshal.WriteInt64(arenas, 4 * sizeof(ulong), savedArenaIdentity);
                            Marshal.WriteInt64(arenas, 9 * sizeof(ulong), savedArenaBits);
                        }
                        // Slot zero is never a live operand, and must not
                        // enter the canonical capture even if storage is dirty.
                        long savedScratch = Marshal.ReadInt64(operands, 0);
                        try
                        {
                            Marshal.WriteInt64(operands, 0, -1);
                            using var dirtyOperands = rootRecovery.CaptureCheckpointOperands(
                                secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1);
                            Assert.True(capturedOperands.ReadOnlySpan.SequenceEqual(dirtyOperands.ReadOnlySpan));
                        }
                        finally { Marshal.WriteInt64(operands, 0, savedScratch); }
                        long savedIssued = Marshal.ReadInt64(frames, 4 * sizeof(ulong));
                        try
                        {
                            Marshal.WriteInt64(frames, 4 * sizeof(ulong), 0);
                            Assert.Throws<InvalidDataException>(() => rootRecovery.CaptureCheckpointActivations(
                                secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded));
                        }
                        finally { Marshal.WriteInt64(frames, 4 * sizeof(ulong), savedIssued); }
                        // Corrupt a logical sequence temporarily: the native
                        // preflight must deny it rather than export a snapshot.
                        long savedSequence = Marshal.ReadInt64(states, 2 * 8);
                        try
                        {
                            Marshal.WriteInt64(states, 2 * 8, 0);
                            Assert.Throws<InvalidDataException>(() => rootRecovery.CaptureCheckpointContexts(
                                secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded));
                        }
                        finally { Marshal.WriteInt64(states, 2 * 8, savedSequence); }
                        publication.Dispose();
                        PrepareRun();
                        var freshStaging = Session(NativeMediumJournalMode.Public);
                        Assert.Equal(layout.Digest(), freshStaging.DescribeFreshCheckpointLayout().Digest());
                        if (OperatingSystem.IsLinux() && stagedCheckpointPin is not null)
                        {
                            using var checkpoint = new MediumCheckpointStore(
                                Path.Combine(journalPath, "semantic-checkpoint"), blocks, stagedCheckpointId,
                                secondHeads.JournalId, interrupted, recoveryVectors.Checkpoint, sparseEvidence,
                                sparsePin, layout, stagedCheckpointKey!, ConfidentialPlaintextMemory.Guarded,
                                new LinuxJournalDirectoryBarrier());
                            // Corruption of admitted bytes is rejected even
                            // before locking/importing the fresh candidate.
                            byte originalByte = Marshal.ReadByte(input, bytes.Length - 1);
                            try
                            {
                                Marshal.WriteByte(input, bytes.Length - 1, (byte)(originalByte ^ 1));
                                Assert.Throws<InvalidDataException>(() =>
                                    freshStaging.StageCheckpointScheduler(checkpoint, stagedCheckpointPin));
                                Assert.Equal(0UL, freshStaging.Snapshot().Status);
                            }
                            finally { Marshal.WriteByte(input, bytes.Length - 1, originalByte); }
                            freshStaging.StageCheckpointScheduler(checkpoint, stagedCheckpointPin);
                            Assert.Equal(0L, Marshal.ReadInt64(run)); // dispatch locked
                            Assert.Equal(3UL, freshStaging.Snapshot().Status);
                            Assert.Equal(interrupted.LastOrdinal, freshStaging.Snapshot().LastOrdinal);
                            freshStaging.ValidateStagedCheckpointEvidence(checkpoint, stagedCheckpointPin);
                            long savedFuel = Marshal.ReadInt64(states, 8);
                            try
                            {
                                Marshal.WriteInt64(states, 8, savedFuel + 1);
                                Assert.Throws<InvalidDataException>(() =>
                                    freshStaging.ValidateStagedCheckpointEvidence(checkpoint, stagedCheckpointPin));
                            }
                            finally { Marshal.WriteInt64(states, 8, savedFuel); }
                            // The same authenticated root evidence cannot
                            // validate a different emitting sequence/clock.
                            long savedClock = Marshal.ReadInt64(states, 3 * 8);
                            try
                            {
                                Marshal.WriteInt64(states, 3 * 8, savedClock + 1);
                                Assert.Throws<InvalidDataException>(() =>
                                    freshStaging.ValidateStagedCheckpointEvidence(checkpoint, stagedCheckpointPin));
                            }
                            finally { Marshal.WriteInt64(states, 3 * 8, savedClock); }
                            freshStaging.ValidateStagedCheckpointEvidence(checkpoint, stagedCheckpointPin);
                            var frontierCells = MemoryMarshal.Cast<byte, ulong>(capturedFrontier.ReadOnlySpan);
                            for (int j = 1; j <= 4; j++)
                                Assert.Equal(frontierCells[j - 1], unchecked((ulong)Marshal.ReadInt64(continuation, j * 8)));
                            byte[] restoredContexts = new byte[capturedContexts.ReadOnlySpan.Length];
                            Marshal.Copy(states, restoredContexts, 0, restoredContexts.Length);
                            Assert.True(capturedContexts.ReadOnlySpan.SequenceEqual(restoredContexts));
                            byte[] restoredFrames = new byte[capturedActivations.ReadOnlySpan.Length];
                            Marshal.Copy(frames, restoredFrames, 0, restoredFrames.Length);
                            Assert.True(capturedActivations.ReadOnlySpan.SequenceEqual(restoredFrames));
                            byte[] restoredOperands = new byte[capturedOperands.ReadOnlySpan.Length];
                            Marshal.Copy(operands, restoredOperands, 0, restoredOperands.Length);
                            Assert.True(capturedOperands.ReadOnlySpan.SequenceEqual(restoredOperands));
                            byte[] restoredOtherOperands = new byte[capturedOtherOperands.ReadOnlySpan.Length];
                            Marshal.Copy(operands + restoredOperands.Length, restoredOtherOperands, 0, restoredOtherOperands.Length);
                            Assert.True(capturedOtherOperands.ReadOnlySpan.SequenceEqual(restoredOtherOperands));
                            byte[] restoredIndividuals = new byte[capturedIndividuals.ReadOnlySpan.Length];
                            Marshal.Copy(arenas, restoredIndividuals, 0, restoredIndividuals.Length);
                            Assert.True(capturedIndividuals.ReadOnlySpan.SequenceEqual(restoredIndividuals));
                            byte[] restoredOtherIndividuals = new byte[capturedOtherIndividuals.ReadOnlySpan.Length];
                            Marshal.Copy(arenas + restoredIndividuals.Length, restoredOtherIndividuals, 0, restoredOtherIndividuals.Length);
                            Assert.True(capturedOtherIndividuals.ReadOnlySpan.SequenceEqual(restoredOtherIndividuals));
                            byte[] restoredScalarHeader = new byte[capturedScalarHeader.ReadOnlySpan.Length];
                            Marshal.Copy(scalarQueue, restoredScalarHeader, 0, restoredScalarHeader.Length);
                            Assert.True(capturedScalarHeader.ReadOnlySpan.SequenceEqual(restoredScalarHeader));
                            byte[] restoredScalarRows = new byte[capturedScalarRows.ReadOnlySpan.Length];
                            Marshal.Copy(scalarQueue + restoredScalarHeader.Length, restoredScalarRows, 0, restoredScalarRows.Length);
                            Assert.True(capturedScalarRows.ReadOnlySpan.SequenceEqual(restoredScalarRows));
                            nint invalidScalar = Alloc(restoredScalarRows.Length / 8);
                            Marshal.Copy(restoredScalarRows, 0, invalidScalar, restoredScalarRows.Length);
                            Marshal.WriteInt64(invalidScalar, 4 * 8, 999); // dirty vacancy
                            Assert.Equal(0L, Invoke("TemporalTypedMediumCheckpointStageScalarQueue",
                                Address(run), Address(continuation), "20", "1", Address(invalidScalar),
                                (restoredScalarRows.Length / 8).ToString()));
                            Marshal.Copy(scalarQueue + restoredScalarHeader.Length, restoredScalarRows, 0, restoredScalarRows.Length);
                            Assert.True(capturedScalarRows.ReadOnlySpan.SequenceEqual(restoredScalarRows));
                            byte[] restoredDesignationHeader = new byte[capturedDesignationHeader.ReadOnlySpan.Length];
                            Marshal.Copy(queue, restoredDesignationHeader, 0, restoredDesignationHeader.Length);
                            Assert.Equal(table.ToInt64(), BinaryPrimitives.ReadInt64LittleEndian(restoredDesignationHeader.AsSpan(8, 8)));
                            Assert.Equal(dynamicTable.ToInt64(), BinaryPrimitives.ReadInt64LittleEndian(restoredDesignationHeader.AsSpan(16, 8)));
                            restoredDesignationHeader.AsSpan(8, 16).Clear();
                            Assert.True(capturedDesignationHeader.ReadOnlySpan.SequenceEqual(restoredDesignationHeader));
                            byte[] restoredDesignationRows = new byte[capturedDesignationRows.ReadOnlySpan.Length];
                            Marshal.Copy(queue + restoredDesignationHeader.Length, restoredDesignationRows, 0, restoredDesignationRows.Length);
                            Assert.True(capturedDesignationRows.ReadOnlySpan.SequenceEqual(restoredDesignationRows));
                            byte[] restoredDynamic = new byte[capturedDynamic.ReadOnlySpan.Length];
                            Marshal.Copy(dynamicTable, restoredDynamic, 0, restoredDynamic.Length);
                            Assert.Equal(table.ToInt64(), BinaryPrimitives.ReadInt64LittleEndian(restoredDynamic.AsSpan(8, 8)));
                            restoredDynamic.AsSpan(8, 8).Clear();
                            Assert.True(capturedDynamic.ReadOnlySpan.SequenceEqual(restoredDynamic));
                            byte[] restoredStatic = new byte[capturedStatic.ReadOnlySpan.Length];
                            Marshal.Copy(table, restoredStatic, 0, restoredStatic.Length);
                            Assert.True(capturedStatic.ReadOnlySpan.SequenceEqual(restoredStatic));
                            nint invalidStatic = Alloc(restoredStatic.Length / 8);
                            Marshal.Copy(restoredStatic, 0, invalidStatic, restoredStatic.Length);
                            long StageStatic() => Invoke("TemporalTypedMediumCheckpointStageSharedStatic",
                                Address(run), Address(continuation), "20", Address(invalidStatic),
                                (restoredStatic.Length / 8).ToString());
                            Marshal.WriteInt64(invalidStatic, 14 * 8, 15); // widened first grant
                            Assert.Equal(0L, StageStatic());
                            Marshal.Copy(restoredStatic, 0, invalidStatic, restoredStatic.Length);
                            Marshal.WriteInt64(invalidStatic, 15 * 8, Marshal.ReadInt64(invalidStatic, 15 * 8) ^ 1);
                            Assert.Equal(0L, StageStatic()); // changed nominal binder
                            Marshal.Copy(restoredStatic, 0, invalidStatic, restoredStatic.Length);
                            Marshal.WriteInt64(invalidStatic, 10 * 8, long.MaxValue);
                            Assert.Equal(0L, StageStatic()); // future writer
                            Marshal.Copy(table, restoredStatic, 0, restoredStatic.Length);
                            Assert.True(capturedStatic.ReadOnlySpan.SequenceEqual(restoredStatic));
                            freshStaging.ValidateStagedCheckpointFlow(ConfidentialPlaintextMemory.Guarded);
                            // A plausible height within the 64-slot bound
                            // is still invalid if it contradicts the exact
                            // abstract stack at the current admitted PC.
                            long actualHeight = Marshal.ReadInt64(frames, 8 * 8);
                            try
                            {
                                Marshal.WriteInt64(frames, 8 * 8, actualHeight == 0 ? 1 : actualHeight - 1);
                                Assert.Throws<InvalidDataException>(() => freshStaging.ValidateStagedCheckpointFlow(
                                    ConfidentialPlaintextMemory.Guarded));
                            }
                            finally { Marshal.WriteInt64(frames, 8 * 8, actualHeight); }
                            freshStaging.ValidateStagedCheckpointFlow(ConfidentialPlaintextMemory.Guarded);
                            Assert.Equal(0L, Marshal.ReadInt64(run));

                            // Native preflight must not partially overwrite
                            // the staged section on a malformed image.
                            nint invalidContexts = Alloc(restoredContexts.Length / 8);
                            Marshal.Copy(restoredContexts, 0, invalidContexts, restoredContexts.Length);
                            Marshal.WriteInt64(invalidContexts, 2 * 8, 0);
                            Assert.Equal(0L, Invoke("TemporalTypedMediumCheckpointStageContexts",
                                Address(run), Address(continuation), "20", Address(invalidContexts),
                                (restoredContexts.Length / 8).ToString()));
                            Marshal.Copy(states, restoredContexts, 0, restoredContexts.Length);
                            Assert.True(capturedContexts.ReadOnlySpan.SequenceEqual(restoredContexts));
                            nint invalidFrames = Alloc(restoredFrames.Length / 8);
                            Marshal.Copy(restoredFrames, 0, invalidFrames, restoredFrames.Length);
                            Marshal.WriteInt64(invalidFrames, 7 * 8, long.MaxValue);
                            Assert.Equal(0L, Invoke("TemporalTypedMediumCheckpointStageActivations",
                                Address(run), Address(continuation), "20", Address(invalidFrames),
                                (restoredFrames.Length / 8).ToString()));
                            Marshal.Copy(frames, restoredFrames, 0, restoredFrames.Length);
                            Assert.True(capturedActivations.ReadOnlySpan.SequenceEqual(restoredFrames));
                            nint invalidOperands = Alloc(restoredOperands.Length / 8);
                            Marshal.Copy(restoredOperands, 0, invalidOperands, restoredOperands.Length);
                            Marshal.WriteInt64(invalidOperands, 0, 1); // reserved stack cell
                            long StageOperands(int context, int count) =>
                                Invoke("TemporalTypedMediumCheckpointStageOperands", Address(run), Address(continuation),
                                    "20", context.ToString(), Address(invalidOperands), count.ToString());
                            Assert.Equal(0L, StageOperands(1, restoredOperands.Length / 8));
                            Marshal.Copy(restoredOperands, 0, invalidOperands, restoredOperands.Length);
                            Marshal.WriteInt64(invalidOperands, 130 * 8, long.MaxValue); // wrong scope owner
                            Assert.Equal(0L, StageOperands(1, restoredOperands.Length / 8));
                            Assert.Equal(0L, StageOperands(3, restoredOperands.Length / 8));
                            Assert.Equal(0L, StageOperands(1, restoredOperands.Length / 8 - 1));
                            Marshal.Copy(operands, restoredOperands, 0, restoredOperands.Length);
                            Assert.True(capturedOperands.ReadOnlySpan.SequenceEqual(restoredOperands));
                            Assert.Throws<InvalidOperationException>(() => freshStaging.Advance());
                            Assert.Throws<InvalidOperationException>(() => freshStaging.StageCheckpointScheduler(checkpoint, stagedCheckpointPin));
                            // Re-capture the rebuilt exact pool directly;
                            // no scheduler or candidate promotion occurs.
                            int typeCells = capturedTypes.ReadOnlySpan.Length / 8;
                            nint rebuiltTypes = Alloc(typeCells);
                            Assert.Equal(1L, Invoke("TemporalTypedInternCheckpointCapture",
                                Address(pool), Address(rebuiltTypes), typeCells.ToString()));
                            var rebuiltBytes = new byte[typeCells * 8];
                            Marshal.Copy(rebuiltTypes, rebuiltBytes, 0, rebuiltBytes.Length);
                            Assert.True(capturedTypes.ReadOnlySpan.SequenceEqual(rebuiltBytes));
                        }
                        PrepareRun();
                        var restarted = Session(NativeMediumJournalMode.PublicReplay);
                        var prefix = restarted.Recover(new PublicMediumJournalReplay(secondHeads, interrupted));
                        Assert.Throws<InvalidOperationException>(() => restarted.Resume(secondBridge));
                        MediumReplayProgress recovered = MediumReplayProgress.Advanced;
                        for (int i = 0; i < 256 && recovered == MediumReplayProgress.Advanced; i++)
                            recovered = prefix.Step();
                        Assert.Equal(MediumReplayProgress.PrefixMatched, recovered);
                        Assert.Equal(3UL, prefix.Matched);
                        Assert.Null(secondHeads.ReadNext(interrupted));
                        Assert.Throws<InvalidOperationException>(() => prefix.Step());
                        using var retainedCheckpoint = stagedCheckpointPin is null ? null : new MediumCheckpointStore(
                            Path.Combine(journalPath, "semantic-checkpoint"), blocks, stagedCheckpointId,
                            secondHeads.JournalId, interrupted, recoveryVectors.Checkpoint, sparseEvidence,
                            sparsePin, layout, stagedCheckpointKey!, ConfidentialPlaintextMemory.Guarded,
                            new LinuxJournalDirectoryBarrier());
                        if (retainedCheckpoint is not null)
                        {
                            // The full replay above remains the independent
                            // oracle. Discard its native state and actually
                            // restore a newly admitted candidate instead.
                            PrepareRun();
                            restarted = Session(NativeMediumJournalMode.Public);
                        }
                        using var resumed = retainedCheckpoint is null
                            ? restarted.Resume(secondBridge)
                            : restarted.RestoreFromCheckpoint(secondBridge, retainedCheckpoint, stagedCheckpointPin!);
                        using (var replayedFrontier = restarted.CaptureCheckpointFrontier(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded))
                            Assert.True(capturedFrontier.ReadOnlySpan.SequenceEqual(replayedFrontier.ReadOnlySpan));
                        using (var replayedContexts = restarted.CaptureCheckpointContexts(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded))
                            Assert.True(capturedContexts.ReadOnlySpan.SequenceEqual(replayedContexts.ReadOnlySpan));
                        using (var replayedActivations = restarted.CaptureCheckpointActivations(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded))
                            Assert.True(capturedActivations.ReadOnlySpan.SequenceEqual(replayedActivations.ReadOnlySpan));
                        using (var replayedOperands = restarted.CaptureCheckpointOperands(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1))
                            Assert.True(capturedOperands.ReadOnlySpan.SequenceEqual(replayedOperands.ReadOnlySpan));
                        using (var replayedOtherOperands = restarted.CaptureCheckpointOperands(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 2))
                            Assert.True(capturedOtherOperands.ReadOnlySpan.SequenceEqual(replayedOtherOperands.ReadOnlySpan));
                        using (var replayedIndividuals = restarted.CaptureCheckpointIndividuals(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1))
                            Assert.True(capturedIndividuals.ReadOnlySpan.SequenceEqual(replayedIndividuals.ReadOnlySpan));
                        using (var replayedOtherIndividuals = restarted.CaptureCheckpointIndividuals(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 2))
                            Assert.True(capturedOtherIndividuals.ReadOnlySpan.SequenceEqual(replayedOtherIndividuals.ReadOnlySpan));
                        var replayedRoots = new List<(ulong Ordinal, ulong Clock, ulong Role)>();
                        restarted.VisitCheckpointCausalRoots(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded, root =>
                                replayedRoots.Add((root[0], root[1], root[2])));
                        Assert.Equal(causalRoots.ToArray(), replayedRoots.ToArray());
                        int evidenceIndex = 0;
                        restarted.VisitCheckpointCausalEvidence(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded, recoveryVectors, evidence =>
                                Assert.True(evidence.SequenceEqual(evidenceBefore[evidenceIndex++])));
                        Assert.Equal(evidenceBefore.Count, evidenceIndex);
                        var replayLayout = restarted.DescribeCheckpointLayout(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded);
                        Assert.Equal(layout.Digest(), replayLayout.Digest());
                        int sectionIndex = 0;
                        restarted.VisitCheckpointSections(secondHeads, interrupted,
                            ConfidentialPlaintextMemory.Guarded, replayLayout, (section, bytes) =>
                            {
                                Assert.Equal(layout[sectionIndex], section);
                                Assert.True(bytes.SequenceEqual(sectionBytes[sectionIndex++]));
                            });
                        Assert.Equal(layout.Count, sectionIndex);
                        using (var replayedTypes = restarted.CaptureCheckpointTypes(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded))
                            Assert.True(capturedTypes.ReadOnlySpan.SequenceEqual(replayedTypes.ReadOnlySpan));
                        using (var replayedScalarHeader = restarted.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, false, 0))
                            Assert.True(capturedScalarHeader.ReadOnlySpan.SequenceEqual(replayedScalarHeader.ReadOnlySpan));
                        using (var replayedScalarRows = restarted.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, false, 1))
                            Assert.True(capturedScalarRows.ReadOnlySpan.SequenceEqual(replayedScalarRows.ReadOnlySpan));
                        using (var replayedDesignationHeader = restarted.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, true, 0))
                            Assert.True(capturedDesignationHeader.ReadOnlySpan.SequenceEqual(replayedDesignationHeader.ReadOnlySpan));
                        using (var replayedDesignationRows = restarted.CaptureCheckpointQueueChunk(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, true, 1))
                            Assert.True(capturedDesignationRows.ReadOnlySpan.SequenceEqual(replayedDesignationRows.ReadOnlySpan));
                        using (var replayedLoans = restarted.CaptureCheckpointLoans(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 1))
                            Assert.True(capturedLoans.ReadOnlySpan.SequenceEqual(replayedLoans.ReadOnlySpan));
                        using (var replayedOtherLoans = restarted.CaptureCheckpointLoans(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded, 2))
                            Assert.True(capturedOtherLoans.ReadOnlySpan.SequenceEqual(replayedOtherLoans.ReadOnlySpan));
                        using (var replayedStatic = restarted.CaptureCheckpointSharedStatic(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded))
                            Assert.True(capturedStatic.ReadOnlySpan.SequenceEqual(replayedStatic.ReadOnlySpan));
                        using (var replayedDynamic = restarted.CaptureCheckpointSharedDynamic(
                            secondHeads, interrupted, ConfidentialPlaintextMemory.Guarded))
                            Assert.True(capturedDynamic.ReadOnlySpan.SequenceEqual(replayedDynamic.ReadOnlySpan));
                        Assert.Equal(3UL, resumed.Acknowledged);
                        var suffixBasis = recoveryVectors.Checkpoint;
                        if (retainedCheckpoint is not null && count > 4)
                        {
                            // Stop after a single durable suffix event. No
                            // completion transition or further dispatch.
                            for (int step = 0; step < 256 && resumed.Acknowledged < 4; ++step)
                                Assert.Equal(MediumPublicationProgress.Advanced, resumed.Step());
                            Assert.Equal(4UL, resumed.Acknowledged);
                            var nextSource = secondWriter.Published;
                            var incrementalVectors = new MediumJournalVectorArchive(secondHeads, nextSource,
                                recoveryVectorHeads, suffixBasis);
                            incrementalVectors.UseRetainedPrefix(retainedCheckpoint, stagedCheckpointPin!);
                            suffixBasis = incrementalVectors.Extend(nextSource.LastOrdinal, 4, 4096, CallEntry);
                            var completeVectors = new MediumJournalVectorArchive(secondHeads, nextSource,
                                recoveryVectorHeads, suffixBasis);
                            var nextLayout = restarted.DescribeCheckpointLayout(secondHeads, nextSource,
                                ConfidentialPlaintextMemory.Guarded);
                            var predecessor = retainedCheckpoint.DescribePredecessor(stagedCheckpointPin!);
                            var barrier = new LinuxJournalDirectoryBarrier();
                            using var incrementalEvidence = restarted.CreateCheckpointEvidenceStore(
                                Path.Combine(journalPath, "incremental-evidence"), blocks, Guid.NewGuid(),
                                secondHeads, nextSource, incrementalVectors,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
                                ConfidentialPlaintextMemory.Guarded);
                            var incrementalEvidencePin = restarted.BuildCheckpointCausalEvidence(secondHeads, nextSource,
                                ConfidentialPlaintextMemory.Guarded, incrementalVectors, incrementalEvidence);
                            using var completeEvidence = restarted.CreateCheckpointEvidenceStore(
                                Path.Combine(journalPath, "complete-evidence"), blocks, Guid.NewGuid(),
                                secondHeads, nextSource, completeVectors,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
                                ConfidentialPlaintextMemory.Guarded);
                            var completeEvidencePin = restarted.BuildCheckpointCausalEvidence(secondHeads, nextSource,
                                ConfidentialPlaintextMemory.Guarded, completeVectors, completeEvidence);
                            var expectedRoots = new List<ulong[]>();
                            completeEvidence.VisitOrdered(completeEvidencePin, record => expectedRoots.Add(record.ToArray()));
                            int rootIndex = 0;
                            incrementalEvidence.VisitOrdered(incrementalEvidencePin, record =>
                            {
                                Assert.True(rootIndex < expectedRoots.Count);
                                Assert.True(record.SequenceEqual(expectedRoots[rootIndex++]));
                            });
                            Assert.Equal(expectedRoots.Count, rootIndex);
                            string incrementalPath = Path.Combine(journalPath, "incremental-checkpoint");
                            var incrementalId = Guid.NewGuid();
                            byte[] incrementalKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                            JournalHeadCheckpoint nextPin;
                            using (var incremental = new MediumCheckpointStore(incrementalPath, blocks, incrementalId,
                                secondHeads.JournalId, nextSource, suffixBasis, incrementalEvidence, incrementalEvidencePin,
                                nextLayout, incrementalKey, ConfidentialPlaintextMemory.Guarded, barrier,
                                predecessor: predecessor))
                            {
                                Assert.Throws<InvalidDataException>(() =>
                                    incremental.Build(secondHeads, restarted, completeVectors, retainedCheckpoint, stagedCheckpointPin));
                                Assert.Throws<InvalidDataException>(() =>
                                    incremental.Build(secondHeads, restarted, incrementalVectors));
                                nextPin = incremental.Build(secondHeads, restarted, incrementalVectors,
                                    retainedCheckpoint, stagedCheckpointPin);
                            }
                            using var complete = new MediumCheckpointStore(Path.Combine(journalPath, "complete-checkpoint"),
                                blocks, Guid.NewGuid(), secondHeads.JournalId, nextSource, suffixBasis,
                                completeEvidence, completeEvidencePin, nextLayout,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
                                ConfidentialPlaintextMemory.Guarded, barrier);
                            var completePin = complete.Build(secondHeads, restarted, completeVectors);
                            var expectedSections = new List<byte[]>();
                            complete.Visit(completePin, (section, bytes) =>
                            {
                                Assert.Equal(nextLayout[expectedSections.Count], section);
                                expectedSections.Add(bytes.ToArray());
                            });
                            // No predecessor store is supplied to reopen
                            // or read any successor section or root.
                            using var reopenedIncremental = new MediumCheckpointStore(incrementalPath, blocks, incrementalId,
                                secondHeads.JournalId, nextSource, suffixBasis, incrementalEvidence, incrementalEvidencePin,
                                nextLayout, incrementalKey, ConfidentialPlaintextMemory.Guarded, barrier,
                                predecessor: predecessor);
                            int nextSection = 0;
                            reopenedIncremental.Visit(nextPin, (section, bytes) =>
                            {
                                Assert.Equal(nextLayout[nextSection], section);
                                Assert.True(bytes.SequenceEqual(expectedSections[nextSection++]));
                            });
                            Assert.Equal(expectedSections.Count, nextSection);
                            rootIndex = 0;
                            reopenedIncremental.VisitRestoreEvidence(nextPin, record =>
                                Assert.True(record.SequenceEqual(expectedRoots[rootIndex++])));
                            Assert.Equal(expectedRoots.Count, rootIndex);
                            // The actual running driver is still at event 4.
                            // Switch from the event-3 checkpoint to this
                            // authenticated successor without restoring native state.
                            using var liveRetirement = new MediumJournalRetirementLog(
                                Path.Combine(journalPath, "live-rebind-retirement"), blocks, Guid.NewGuid(),
                                secondHeads.JournalId, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), barrier);
                            var liveGenesis = liveRetirement.Create();
                            var liveIntent = liveRetirement.Publish(liveGenesis, secondHeads, nextSource,
                                reopenedIncremental, nextPin, MediumJournalRetention.RecoveryOnly);
                            var beforeRebind = restarted.Snapshot();
                            Assert.Throws<InvalidOperationException>(() => resumed.RebindRetainedDependencies(
                                secondHeads, liveRetirement, liveGenesis, reopenedIncremental));
                            Assert.Throws<InvalidDataException>(() => resumed.RebindRetainedDependencies(
                                secondHeads, liveRetirement, liveIntent, retainedCheckpoint));
                            resumed.RebindRetainedDependencies(secondHeads, liveRetirement, liveIntent, reopenedIncremental);
                            Assert.Equal(beforeRebind, restarted.Snapshot());
                            Assert.Equal(4UL, resumed.Acknowledged);
                            Assert.Throws<InvalidOperationException>(() => resumed.RebindRetainedDependencies(
                                secondHeads, liveRetirement, liveIntent, reopenedIncremental));
                            // Complete while the new evidence store is alive.
                            // Hide the event-4 source payload; the retained
                            // resolver must not depend on the old journal.
                            var oldPayload = secondHeads.FindRange(nextSource, 4)!.Block;
                            string oldFile = Path.Combine(journalPath, "blocks", oldPayload.Digest + ".block");
                            string hiddenFile = oldFile + ".live-rebind";
                            File.Move(oldFile, hiddenFile);
                            try
                            {
                                recorded = MediumPublicationProgress.Advanced;
                                for (int i = 0; i < 256 && recorded == MediumPublicationProgress.Advanced; i++)
                                    recorded = resumed.Step();
                                Assert.Equal(MediumPublicationProgress.Complete, recorded);
                            }
                            finally { File.Move(hiddenFile, oldFile); }
                            Assert.Throws<InvalidOperationException>(() => resumed.RebindRetainedDependencies(
                                secondHeads, liveRetirement, liveIntent, reopenedIncremental));
                        }
                        else
                        {
                            recorded = MediumPublicationProgress.Advanced;
                            for (int i = 0; i < 256 && recorded == MediumPublicationProgress.Advanced; i++)
                                recorded = resumed.Step();
                        }
                        Assert.Equal(MediumPublicationProgress.Complete, recorded);
                        Assert.Equal((ulong)count, resumed.Acknowledged);
                        if (retainedCheckpoint is not null)
                        {
                            var suffixVectors = new MediumJournalVectorArchive(secondHeads, secondWriter.Published,
                                recoveryVectorHeads, suffixBasis);
                            suffixVectors.UseRetainedPrefix(retainedCheckpoint, stagedCheckpointPin!);
                            Assert.Throws<InvalidOperationException>(() =>
                                suffixVectors.UseRetainedPrefix(retainedCheckpoint, stagedCheckpointPin!));
                            foreach (var expected in evidenceBefore)
                            {
                                Assert.True(suffixVectors.TryRead(expected[0], out var retainedClock));
                                Assert.True(recoveryVectors.TryRead(expected[0], out var originalClock));
                                Assert.Equal(CausalRelation.Equal, retainedClock!.Compare(originalClock!));
                            }
                            Assert.Throws<InvalidDataException>(() => suffixVectors.TryRead(1, out _));
                            Assert.Equal((ulong)count, suffixVectors.Extend((ulong)count, 4, 4096, CallEntry).LastOrdinal);
                            using var oracleHeads = MediumJournalVectorArchive.OpenBound(
                                Path.Combine(journalPath, "suffix-vector-oracle"), blocks, secondHeads,
                                Guid.NewGuid(), empty.Digest, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                            var oracle = new MediumJournalVectorArchive(secondHeads, secondWriter.Published,
                                oracleHeads, oracleHeads.Create());
                            oracle.Extend((ulong)count, 4, 4096, CallEntry);
                            for (ulong i = interrupted.LastOrdinal + 1; i <= (ulong)count; ++i)
                            {
                                Assert.True(suffixVectors.TryRead(i, out var actual));
                                Assert.True(oracle.TryRead(i, out var expected));
                                Assert.Equal(CausalRelation.Equal, actual!.Compare(expected!));
                            }
                        }
                        for (ulong i = 1; i <= (ulong)count; i++)
                        {
                            ulong[] original = new ulong[39], regenerated = new ulong[39];
                            Assert.True(writer.TryRead(i, original));
                            Assert.True(secondWriter.TryRead(i, regenerated));
                            Assert.Equal(original, regenerated);
                        }
                        if (retainedCheckpoint is not null)
                        {
                            resumed.Dispose();
                            var target = secondWriter.Published;
                            Assert.True(target.LastOrdinal > interrupted.LastOrdinal);
                            var retired = secondHeads.FindRange(interrupted, 1)!.Block;
                            string originalPath = Path.Combine(journalPath, "blocks", retired.Digest + ".block");
                            string hiddenPath = originalPath + ".suffix-test";
                            File.Move(originalPath, hiddenPath);
                            try
                            {
                                using var restartLog = new MediumJournalRetirementLog(
                                    Path.Combine(journalPath, "retirement-intents"), blocks, restartRetirementId,
                                    secondHeads.JournalId, restartRetirementKey!, new LinuxJournalDirectoryBarrier());
                                var restartPlan = MediumJournalRestartPlan.Select(secondHeads, empty, restartLog,
                                    restartRetirementGenesis!, record =>
                                    {
                                        Assert.Equal(stagedCheckpointId, record.CheckpointId);
                                        Assert.Equal(stagedCheckpointPin!.Digest, record.Manifest.Digest);
                                        return retainedCheckpoint;
                                    });
                                Assert.Equal(target.Digest, restartPlan.Target.Digest);
                                Assert.Equal(interrupted.LastOrdinal, restartPlan.ReplayFrom);
                                PrepareRun();
                                var suffixRecovery = Session(restartPlan.AdmissionMode);
                                var suffixReplay = restartPlan.Begin(suffixRecovery);
                                Assert.Throws<InvalidOperationException>(() => restartPlan.Begin(suffixRecovery));
                                Assert.Equal(interrupted.LastOrdinal, suffixReplay.Matched);
                                Assert.Throws<InvalidOperationException>(() => suffixRecovery.Resume(secondBridge));
                                MediumReplayProgress suffixReplayProgress = MediumReplayProgress.Advanced;
                                for (int step = 0; step < 256 && suffixReplayProgress == MediumReplayProgress.Advanced; ++step)
                                    suffixReplayProgress = suffixReplay.Step();
                                Assert.Equal(MediumReplayProgress.PrefixMatched, suffixReplayProgress);
                                Assert.Equal(target.LastOrdinal, suffixReplay.Matched);
                                using var suffixPublication = suffixRecovery.Resume(secondBridge);
                                Assert.Equal(target.LastOrdinal, suffixPublication.Acknowledged);
                                MediumPublicationProgress completed = MediumPublicationProgress.Advanced;
                                for (int step = 0; step < 256 && completed == MediumPublicationProgress.Advanced; ++step)
                                    completed = suffixPublication.Step();
                                Assert.Equal(MediumPublicationProgress.Complete, completed);
                                Assert.Equal(target.Digest, secondWriter.Published.Digest);
                            }
                            finally { File.Move(hiddenPath, originalPath); }
                        }
                        // Repeat the checkpoint/continuation boundary with
                        // encrypted execution turns, state and vectors.
                        // The KEMs are deterministic test doubles only.
                        if (OperatingSystem.IsLinux())
                        {
                            PrepareRun();
                            var protectedMemory = ConfidentialPlaintextMemory.Guarded;
                            Guid protectedDomain = Guid.NewGuid();
                            var protectedPolicy = new ConfidentialProtectionContext(new byte[32],
                                ConfidentialProtectionProfile.SoftwareDual,
                                new(Enumerable.Repeat((byte)1, 1184).ToArray()),
                                new(Enumerable.Repeat((byte)2, 1184).ToArray()));
                            var protectedSender = new VectorTestSender();
                            bool allowState = true, allowOrdinal = true;
                            var protectedAccess = new ConfidentialMediumReplayAuthority(protectedDomain, protectedPolicy,
                                new VectorTestReceiver(), new VectorTestReceiver(), _ => allowOrdinal,
                                (_, _) => true, protectedMemory);
                            var protectedRoute = new ConfidentialJournalRoute(protectedDomain, protectedPolicy,
                                protectedSender, protectedMemory, 1);
                            using var protectedHeads = new FileJournalHeadStore(
                                Path.Combine(journalPath, "protected-heads"), blocks, Guid.NewGuid(), 39,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                            var protectedGenesis = protectedHeads.Create();
                            using var protectedWriter = new MixedJournalWriter(protectedHeads, protectedGenesis,
                                journalPath, JournalStorageAccess.Buffered, 59);
                            using var protectedBridge = new MixedMediumJournalBridge(protectedWriter);
                            var protectedSession = Session(NativeMediumJournalMode.Confidential);
                            using (var protectedPublication = protectedSession.Publish(protectedBridge, protectedRoute))
                            {
                                for (int step = 0; step < 256 && protectedPublication.Acknowledged < 3; ++step)
                                    Assert.Equal(MediumPublicationProgress.Advanced, protectedPublication.Step());
                                Assert.Equal(3UL, protectedPublication.Acknowledged);
                            }
                            var protectedPrefix = protectedWriter.Published;
                            using var protectedVectorHeads = ConfidentialMediumVectorArchive.OpenBound(
                                Path.Combine(journalPath, "protected-vectors"), blocks, protectedHeads, Guid.NewGuid(),
                                protectedGenesis.Digest, protectedDomain, protectedPolicy, 2,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), recordsPerSegment: 4);
                            var protectedVectors = new ConfidentialMediumVectorArchive(protectedHeads, protectedPrefix,
                                protectedVectorHeads, protectedVectorHeads.Create(), protectedAccess, CallEntry, 2, recordsPerSegment: 4);
                            var protectedVectorPin = protectedVectors.Extend(3, protectedSender);
                            var protectedLayout = protectedSession.DescribeCheckpointLayout(protectedHeads, protectedPrefix, protectedMemory);
                            var protectedBarrier = new LinuxJournalDirectoryBarrier();
                            using var protectedEvidence = protectedSession.CreateCheckpointEvidenceStore(
                                Path.Combine(journalPath, "protected-evidence"), blocks, Guid.NewGuid(),
                                protectedHeads, protectedPrefix, protectedVectors,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedMemory,
                                protectedAccess, protectedBarrier);
                            var protectedEvidencePin = protectedSession.BuildCheckpointCausalEvidence(protectedHeads,
                                protectedPrefix, protectedMemory, protectedVectors, protectedEvidence, protectedSender);
                            using var protectedCheckpoint = new MediumCheckpointStore(Path.Combine(journalPath, "protected-checkpoint"),
                                blocks, Guid.NewGuid(), protectedHeads.JournalId, protectedPrefix, protectedVectorPin,
                                protectedEvidence, protectedEvidencePin, protectedLayout,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedMemory,
                                protectedBarrier, protectedAccess, (_, _) => allowState);
                            var protectedPin = protectedCheckpoint.Build(protectedHeads, protectedSession, protectedVectors, protectedSender);
                            int secretPayloads = 0, projections = 0;
                            Assert.Equal(3UL, protectedCheckpoint.PlanSourcePayloadRetirement(protectedHeads,
                                protectedPrefix, protectedPin, MediumJournalRetention.RecoveryOnly, (range, payload) =>
                                {
                                    if (range.First != 3) return;
                                    Assert.NotEqual(range.Block.Digest, payload.Digest); // keep descriptor
                                    if (payload.Kind == JournalStorageKind.Confidential) ++secretPayloads;
                                    else ++projections;
                                }));
                            Assert.Equal(1, secretPayloads);
                            Assert.Equal(1, projections);
                            using var protectedRetirement = new MediumJournalRetirementLog(
                                Path.Combine(journalPath, "protected-retirement"), blocks, Guid.NewGuid(),
                                protectedHeads.JournalId, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
                                protectedBarrier);
                            var protectedRetirementGenesis = protectedRetirement.Create();
                            var protectedIntent = protectedRetirement.Publish(protectedRetirementGenesis,
                                protectedHeads, protectedPrefix, protectedCheckpoint, protectedPin,
                                MediumJournalRetention.RecoveryOnly);
                            // Catalog-backed confidential maintenance must
                            // preserve authority and guarded custody at reopen.
                            using var protectedCatalog = new MediumCheckpointCatalog(
                                Path.Combine(journalPath, "protected-catalog"), blocks, protectedHeads.JournalId,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedBarrier);
                            using var protectedMaintenanceLog = new MediumJournalRetirementLog(
                                Path.Combine(journalPath, "protected-maintenance-log"), blocks, Guid.NewGuid(),
                                protectedHeads.JournalId, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
                                protectedBarrier);
                            var protectedMaintenanceGenesis = protectedMaintenanceLog.Create();
                            using var protectedMaintenanceVectorHeads = ConfidentialMediumVectorArchive.OpenBound(
                                Path.Combine(journalPath, "protected-maintenance-vectors"), blocks, protectedHeads, Guid.NewGuid(),
                                protectedGenesis.Digest, protectedDomain, protectedPolicy, 2,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedBarrier, recordsPerSegment: 4);
                            var protectedMaintenanceVectors = new ConfidentialMediumVectorArchive(protectedHeads, protectedPrefix,
                                protectedMaintenanceVectorHeads, protectedMaintenanceVectorHeads.Create(),
                                protectedAccess, CallEntry, 2, recordsPerSegment: 4);
                            var protectedCadence = new MediumJournalCheckpointCadence(2);
                            allowOrdinal = false;
                            Assert.Throws<UnauthorizedAccessException>(() => MediumJournalCheckpointMaintenance.CaptureIfDue(
                                protectedSession, protectedHeads, protectedPrefix, protectedMaintenanceVectors, protectedCatalog,
                                protectedMaintenanceLog, protectedMaintenanceGenesis, protectedCadence,
                                MediumJournalRetention.RecoveryOnly, protectedMemory, protectedAccess, protectedSender, (_, _) => allowState));
                            Assert.Equal(0UL, protectedMaintenanceVectors.Checkpoint.LastOrdinal);
                            Assert.Null(protectedMaintenanceLog.Read(protectedMaintenanceGenesis));
                            allowOrdinal = true;
                            var protectedMaintenance = MediumJournalCheckpointMaintenance.CaptureIfDue(protectedSession,
                                protectedHeads, protectedPrefix, protectedMaintenanceVectors, protectedCatalog,
                                protectedMaintenanceLog, protectedMaintenanceGenesis, protectedCadence, MediumJournalRetention.RecoveryOnly,
                                protectedMemory, protectedAccess, protectedSender, (_, _) => allowState)!.Value;
                            Assert.Equal(protectedPrefix.LastOrdinal, protectedMaintenanceVectors.Checkpoint.LastOrdinal);
                            var protectedMaintenanceRecord = protectedMaintenanceLog.Read(protectedMaintenance.RetirementHead)!;
                            using var protectedMaintenanceLease = protectedCatalog.Resolve(protectedMaintenanceRecord,
                                protectedLayout, protectedMemory, protectedAccess, (_, _) => allowState);
                            Assert.Equal(protectedPrefix.LastOrdinal, protectedMaintenanceLease.Checkpoint.SourceOrdinal);
                            Assert.Throws<InvalidDataException>(() => protectedCatalog.Resolve(protectedMaintenanceRecord,
                                protectedLayout, protectedMemory));
                            // A state grant and a per-event grant are independent.
                            allowState = false;
                            Assert.Throws<UnauthorizedAccessException>(() => protectedCatalog.Resolve(protectedMaintenanceRecord,
                                protectedLayout, protectedMemory, protectedAccess, (_, _) => allowState));
                            Assert.Throws<UnauthorizedAccessException>(() => MediumJournalRestartPlan.Select(
                                protectedHeads, protectedGenesis, protectedRetirement, protectedRetirementGenesis,
                                _ => protectedCheckpoint, protectedAccess));
                            Assert.Throws<UnauthorizedAccessException>(() =>
                                protectedCheckpoint.Visit(protectedPin, (_, _) => throw new InvalidOperationException("Denied state exposed.")));
                            allowState = true;
                            using (var deniedBuffer = new ConfidentialPlaintextBuffer(39 * sizeof(ulong), protectedMemory))
                            {
                                deniedBuffer.Span.Fill(0xff);
                                allowOrdinal = false;
                                Assert.Throws<UnauthorizedAccessException>(() => protectedCheckpoint.TryReadRetainedDependency(
                                    protectedPin, 3, MemoryMarshal.Cast<byte, ulong>(deniedBuffer.Span)));
                                Assert.True(deniedBuffer.ReadOnlySpan.IndexOfAnyExcept((byte)0) < 0);
                                allowOrdinal = true;
                            }
                            PrepareRun();
                            var protectedRestart = Session(NativeMediumJournalMode.ConfidentialReplay);
                            var protectedReplay = protectedRestart.Recover(new ConfidentialMediumJournalReplay(
                                protectedHeads, protectedPrefix, protectedAccess));
                            MediumReplayProgress protectedProgress = MediumReplayProgress.Advanced;
                            for (int step = 0; step < 256 && protectedProgress == MediumReplayProgress.Advanced; ++step)
                                protectedProgress = protectedReplay.Step();
                            Assert.Equal(MediumReplayProgress.PrefixMatched, protectedProgress);
                            PrepareRun();
                            protectedRestart = Session(NativeMediumJournalMode.Confidential);
                            using var protectedResume = protectedRestart.RestoreFromCheckpoint(protectedBridge, protectedRoute,
                                protectedCheckpoint, protectedPin);
                            protectedResume.RebindRetainedDependencies(protectedHeads, protectedMaintenanceLog,
                                protectedMaintenance.RetirementHead, protectedCatalog, protectedLayout,
                                protectedMemory, protectedAccess, (_, _) => allowState);
                            var oldOwned = protectedResume.ActiveRetainedCheckpoint!.Value;
                            Assert.Equal(protectedMaintenance.Manifest.Digest, oldOwned.Manifest.Digest);
                            for (int step = 0; step < 256 && protectedResume.Acknowledged < 4; ++step)
                                Assert.Equal(MediumPublicationProgress.Advanced, protectedResume.Step());
                            Assert.Equal(4UL, protectedResume.Acknowledged);
                            var protectedNext = protectedWriter.Published;
                            var extendedProtected = new ConfidentialMediumVectorArchive(protectedHeads, protectedNext,
                                protectedVectorHeads, protectedVectorPin, protectedAccess, CallEntry, 2, recordsPerSegment: 4);
                            extendedProtected.UseRetainedPrefix(protectedCheckpoint, protectedPin);
                            var extendedProtectedPin = extendedProtected.Extend(4, protectedSender);
                            var completeProtected = new ConfidentialMediumVectorArchive(protectedHeads, protectedNext,
                                protectedVectorHeads, extendedProtectedPin, protectedAccess, CallEntry, 2, recordsPerSegment: 4);
                            var protectedNextLayout = protectedRestart.DescribeCheckpointLayout(protectedHeads, protectedNext, protectedMemory);
                            using var nextProtectedEvidence = protectedRestart.CreateCheckpointEvidenceStore(
                                Path.Combine(journalPath, "protected-next-evidence"), blocks, Guid.NewGuid(),
                                protectedHeads, protectedNext, extendedProtected,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedMemory,
                                protectedAccess, protectedBarrier);
                            var nextProtectedEvidencePin = protectedRestart.BuildCheckpointCausalEvidence(protectedHeads,
                                protectedNext, protectedMemory, extendedProtected, nextProtectedEvidence, protectedSender);
                            using var nextProtectedCheckpoint = new MediumCheckpointStore(
                                Path.Combine(journalPath, "protected-next-checkpoint"), blocks, Guid.NewGuid(),
                                protectedHeads.JournalId, protectedNext, extendedProtectedPin,
                                nextProtectedEvidence, nextProtectedEvidencePin, protectedNextLayout,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedMemory,
                                protectedBarrier, protectedAccess, (_, _) => allowState,
                                predecessor: protectedCheckpoint.DescribePredecessor(protectedPin));
                            Assert.Throws<InvalidDataException>(() => nextProtectedCheckpoint.Build(protectedHeads,
                                protectedRestart, completeProtected, protectedSender, protectedCheckpoint, protectedPin));
                            var nextProtectedPin = nextProtectedCheckpoint.Build(protectedHeads, protectedRestart,
                                extendedProtected, protectedSender, protectedCheckpoint, protectedPin);
                            // Independent full-history proof at the same frontier.
                            // Compare one guarded section at a time; no managed
                            // plaintext arrays or private hashes are exported.
                            using var fullProtectedEvidence = protectedRestart.CreateCheckpointEvidenceStore(
                                Path.Combine(journalPath, "protected-full-evidence"), blocks, Guid.NewGuid(),
                                protectedHeads, protectedNext, completeProtected,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedMemory,
                                protectedAccess, protectedBarrier);
                            var fullProtectedEvidencePin = protectedRestart.BuildCheckpointCausalEvidence(protectedHeads,
                                protectedNext, protectedMemory, completeProtected, fullProtectedEvidence, protectedSender);
                            using var fullProtectedCheckpoint = new MediumCheckpointStore(
                                Path.Combine(journalPath, "protected-full-checkpoint"), blocks, Guid.NewGuid(),
                                protectedHeads.JournalId, protectedNext, extendedProtectedPin,
                                fullProtectedEvidence, fullProtectedEvidencePin, protectedNextLayout,
                                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), protectedMemory,
                                protectedBarrier, protectedAccess, (_, _) => allowState);
                            var fullProtectedPin = fullProtectedCheckpoint.Build(protectedHeads, protectedRestart,
                                completeProtected, protectedSender);
                            int comparedProtectedSections = 0;
                            nextProtectedCheckpoint.Visit(nextProtectedPin, (section, sectionBytes) =>
                            {
                                using var saved = new ConfidentialPlaintextBuffer(sectionBytes.Length, protectedMemory);
                                sectionBytes.CopyTo(saved.Span);
                                int matches = 0;
                                fullProtectedCheckpoint.Visit(fullProtectedPin, (expectedSection, expectedBytes) =>
                                {
                                    if (expectedSection != section) return;
                                    Assert.True(saved.ReadOnlySpan.SequenceEqual(expectedBytes));
                                    ++matches;
                                });
                                Assert.Equal(1, matches);
                                ++comparedProtectedSections;
                            });
                            Assert.Equal(protectedNextLayout.Count, comparedProtectedSections);
                            var nextMaintenanceVectors = new ConfidentialMediumVectorArchive(protectedHeads,
                                protectedNext, protectedMaintenanceVectorHeads, protectedMaintenanceVectors.Checkpoint,
                                protectedAccess, CallEntry, 2, recordsPerSegment: 4);
                            nextMaintenanceVectors.UseRetainedPrefix(oldOwned.Checkpoint, oldOwned.Manifest);
                            var nextMaintenance = MediumJournalCheckpointMaintenance.CaptureIfDue(protectedRestart,
                                protectedHeads, protectedNext, nextMaintenanceVectors, protectedCatalog, protectedMaintenanceLog,
                                protectedMaintenance.RetirementHead, new MediumJournalCheckpointCadence(1),
                                MediumJournalRetention.RecoveryOnly, protectedMemory, protectedAccess, protectedSender,
                                (_, _) => allowState, oldOwned.Checkpoint, oldOwned.Manifest)!.Value;
                            allowState = false;
                            Assert.Throws<UnauthorizedAccessException>(() => protectedResume.RebindRetainedDependencies(
                                protectedHeads, protectedMaintenanceLog, nextMaintenance.RetirementHead, protectedCatalog,
                                protectedNextLayout, protectedMemory, protectedAccess, (_, _) => allowState));
                            Assert.Same(oldOwned.Checkpoint, protectedResume.ActiveRetainedCheckpoint!.Value.Checkpoint);
                            allowState = true;
                            Assert.Equal(oldOwned.Manifest.Digest, oldOwned.Checkpoint.OpenComplete(oldOwned.Manifest).Digest);
                            var adopted = protectedResume.MaintainIfDue(protectedRestart, protectedHeads,
                                protectedMaintenanceVectorHeads, protectedMaintenanceVectors.Checkpoint,
                                protectedCatalog, protectedMaintenanceLog, protectedMaintenance.RetirementHead,
                                new MediumJournalCheckpointCadence(1), MediumJournalRetention.RecoveryOnly,
                                protectedMemory, protectedAccess, CallEntry, 2, protectedSender, (_, _) => allowState,
                                recordsPerSegment: 4);
                            Assert.Equal(nextMaintenance.RetirementHead.Digest, adopted.Digest);
                            var newOwned = protectedResume.ActiveRetainedCheckpoint!.Value;
                            Assert.Equal(nextMaintenance.Manifest.Digest, newOwned.Manifest.Digest);
                            Assert.NotSame(oldOwned.Checkpoint, newOwned.Checkpoint);
                            Assert.Throws<ObjectDisposedException>(() => oldOwned.Checkpoint.OpenComplete(oldOwned.Manifest));
                            recorded = MediumPublicationProgress.Advanced;
                            for (int step = 0; step < 256 && recorded == MediumPublicationProgress.Advanced; ++step)
                                recorded = protectedResume.Step();
                            Assert.Equal(MediumPublicationProgress.Complete, recorded);
                            Assert.Equal((ulong)count, protectedResume.Acknowledged);
                            protectedResume.Dispose();
                            Assert.Null(protectedResume.ActiveRetainedCheckpoint);
                            Assert.Throws<ObjectDisposedException>(() => newOwned.Checkpoint.OpenComplete(newOwned.Manifest));
                            var protectedTarget = protectedWriter.Published;
                            var secretRange = protectedHeads.FindRange(protectedPrefix, 3)!;
                            var secretDescriptor = ConfidentialJournalRange.Decode(protectedHeads.ReadBlock(secretRange.Block),
                                protectedHeads.JournalId, 39, secretRange.First, secretRange.Last - secretRange.First + 1);
                            string cipherPath = Path.Combine(journalPath, "blocks", secretDescriptor.Ciphertext.Digest + ".block");
                            string cipherHidden = cipherPath + ".suffix-test";
                            File.Move(cipherPath, cipherHidden);
                            try
                            {
                                var protectedSuffixPlan = MediumJournalRestartPlan.Select(protectedHeads, protectedGenesis,
                                    protectedRetirement, protectedRetirementGenesis, _ => protectedCheckpoint, protectedAccess);
                                Assert.Equal(protectedIntent.Digest, protectedSuffixPlan.RetirementHead.Digest);
                                Assert.Equal(protectedTarget.Digest, protectedSuffixPlan.Target.Digest);
                                Assert.Equal(NativeMediumJournalMode.Confidential, protectedSuffixPlan.AdmissionMode);
                                Assert.Equal(protectedPrefix.LastOrdinal, protectedSuffixPlan.RetiredThrough);
                                PrepareRun();
                                var suffixRecovery = Session(protectedSuffixPlan.AdmissionMode);
                                var suffixReplay = protectedSuffixPlan.Begin(suffixRecovery);
                                Assert.Equal(protectedPrefix.LastOrdinal, suffixReplay.Matched);
                                MediumReplayProgress protectedSuffixProgress = MediumReplayProgress.Advanced;
                                for (int step = 0; step < 256 && protectedSuffixProgress == MediumReplayProgress.Advanced; ++step)
                                    protectedSuffixProgress = suffixReplay.Step();
                                Assert.Equal(MediumReplayProgress.PrefixMatched, protectedSuffixProgress);
                                Assert.Equal(protectedTarget.LastOrdinal, suffixReplay.Matched);
                                using var continued = suffixRecovery.Resume(protectedBridge, protectedRoute);
                                Assert.Equal(protectedTarget.LastOrdinal, continued.Acknowledged);
                                MediumPublicationProgress completed = MediumPublicationProgress.Advanced;
                                for (int step = 0; step < 256 && completed == MediumPublicationProgress.Advanced; ++step)
                                    completed = continued.Step();
                                Assert.Equal(MediumPublicationProgress.Complete, completed);
                                Assert.Equal(protectedTarget.Digest, protectedWriter.Published.Digest);
                            }
                            finally { File.Move(cipherHidden, cipherPath); }
                        }
                    }
                    // Only materialize the completed fixture for the existing
                    // differential assertions; execution never used this array.
                    for (int i = 1; i <= count; i++)
                    {
                        ulong[] row = new ulong[39];
                        Assert.True(writer.TryRead((ulong)i, row));
                        Marshal.Copy(row.Select(x => unchecked((long)x)).ToArray(), 0, events + (i - 1) * 39 * 8, 39);
                    }
                }
                finally { Directory.Delete(journalPath, recursive: true); }
            }
            else
            {
                Assert.Equal(1L, Invoke("TemporalTypedMediumContinuationInit", Address(continuation), "16"));
                long Continue(nint journal, int capacity, int budget) =>
                    Invoke("TemporalTypedScheduleMediumContinue", Address(run), "32",
                        Address(states), "22", Address(scalarQueue), "64", "4", Address(effect), "24",
                        Address(journal), (39 * capacity).ToString(), Address(continuation), "16", budget.ToString());
                // Only the two initial root entries fit. Suspend before any guest effect.
                Assert.Equal(1L, Continue(events, 2, 1));
                Assert.Equal(2L, Marshal.ReadInt64(continuation, 8));
                Assert.Equal(1L, Marshal.ReadInt64(continuation, 16));
                Assert.Equal(0L, Marshal.ReadInt64(continuation, 32));
                long[] prefix = new long[39 * 2];
                Marshal.Copy(events, prefix, 0, prefix.Length);
                Assert.Equal(1L, Continue(events, 2, 1)); // repeated backpressure is inert
                Assert.Equal(2L, Marshal.ReadInt64(continuation, 8));
                long[] unchanged = new long[prefix.Length];
                Marshal.Copy(events, unchanged, 0, unchanged.Length);
                Assert.Equal(prefix, unchanged);
                Marshal.Copy(prefix, 0, relocated, prefix.Length);
                events = relocated;
                long status = 1;
                int attempts = 0;
                while (status == 1 && attempts++ < 64)
                {
                    long before = Marshal.ReadInt64(continuation, 8);
                    status = Continue(events, 64, 1);
                    long after = Marshal.ReadInt64(continuation, 8);
                    Assert.InRange(after - before, 0L, 1L);
                }
                Assert.Equal(2L, status);
                count = checked((int)Marshal.ReadInt64(continuation, 8));
            }
            Assert.InRange(count, 1, 64);
            Assert.Equal(2L, Marshal.ReadInt64(run));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(scalarQueue, 3 * 8));
            long Event(int ordinal, int field) => Marshal.ReadInt64(events, ((ordinal - 1) * 39 + field) * 8);
            int[] OfKind(long kind) => Enumerable.Range(1, count).Where(n => Event(n, 5) == kind).ToArray();
            if (scenario == "full-inbox")
            {
                // The native designation queue and the managed combined
                // queue have equal capacity for this single-transport fixture.
                int sent = Assert.Single(OfKind(23));
                int denied = Assert.Single(OfKind(6));
                int delivered = Assert.Single(OfKind(24));
                Assert.Equal(1L, Event(denied, 1));
                Assert.Equal((long)sent, Event(delivered, 21));
                Assert.Equal(3L, Marshal.ReadInt64(states));
                Assert.Equal(2L, Marshal.ReadInt64(states, 11 * 8));
                Assert.Equal(73L, Marshal.ReadInt64(states, 16 * 8));
            }
            foreach (bool parallel in new[] { false, true })
            {
                var managed = PortableTypedTemporal.RunProcessModule(image, fuel: 32, maxDepth: 2, maxStack: 64,
                    parallel: parallel, maxMessages: scenario == "full-inbox" ? 1 : 4);
                using var snapshot = managed.Snapshot;
                for (int context = 0; context < 2; context++)
                {
                    long phase = Marshal.ReadInt64(states, context * 11 * 8);
                    Assert.Equal(managed.Results[context].Fault is not null, phase is 3 or 7);
                    if (managed.Results[context].Fault is null)
                    {
                        Assert.Equal(2L, phase);
                        Assert.Equal(managed.Results[context].Value!.Value.Bits, Marshal.ReadInt64(states, (context * 11 + 5) * 8));
                    }
                }
                int Count(PortableTemporalEffectKind kind) => managed.Events.Count(e => e.Effect?.Kind == kind);
                Assert.Equal(Count(PortableTemporalEffectKind.MessageSend), OfKind(23).Length);
                Assert.Equal(Count(PortableTemporalEffectKind.MessageReceive), OfKind(24).Length);
                Assert.Equal(Count(PortableTemporalEffectKind.MessageReceiveWait), OfKind(12).Length);
                Assert.Equal(Count(PortableTemporalEffectKind.SharedCreate), OfKind(21).Length);
                Assert.Equal(Count(PortableTemporalEffectKind.SharedRetire), OfKind(22).Length);
                Assert.Equal(Count(PortableTemporalEffectKind.MessageReceiveInvalidated), OfKind(25).Length);
                Assert.Equal(scenario is "full-inbox" or "common-call" ? 1 : 0, Count(PortableTemporalEffectKind.SharedRead));
                if (scenario == "common-call")
                {
                    Assert.Null(managed.Results[1].Fault);
                    Assert.Equal(73L, managed.Results[1].Value!.Value.Bits);
                    Assert.Single(OfKind(19));
                }
                if (scenario == "common-call-denied")
                {
                    Assert.IsType<InvalidDataException>(managed.Results[1].Fault);
                    Assert.Empty(OfKind(19));
                }
                if (scenario == "full-inbox")
                {
                    Assert.IsType<InvalidDataException>(managed.Results[0].Fault);
                    Assert.Null(managed.Results[1].Fault);
                    Assert.Equal(73L, managed.Results[1].Value!.Value.Bits);
                    for (int context = 0; context < 2; context++)
                        Assert.Equal((long)managed.Results[context].RemainingFuel,
                            Marshal.ReadInt64(states, (context * 11 + 1) * 8));
                    var sent = Assert.Single(managed.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
                    var delivered = Assert.Single(managed.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
                    Assert.Contains(sent.Id, delivered.Effect!.Dependencies);
                    Assert.Equal(sent.Effect!.DesignationMessage!.Location, delivered.Effect.DesignationMessage!.Location);
                    Assert.Single(OfKind(19)); // shared read of delivered identity
                }
                if (scenario == "retired-in-transit")
                {
                    int invalid = Assert.Single(OfKind(25));
                    Assert.Equal((long)Assert.Single(OfKind(23)), Event(invalid, 21));
                    Assert.Equal((long)Assert.Single(OfKind(22)), Event(invalid, 22));
                    Assert.True(Event(invalid, 3) > Event(checked((int)Event(invalid, 21)), 3));
                    Assert.True(Event(invalid, 3) > Event(checked((int)Event(invalid, 22)), 3));
                    var sent = Assert.Single(managed.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
                    var retired = Assert.Single(managed.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
                    var fault = Assert.Single(managed.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveInvalidated);
                    Assert.Contains(sent.Id, fault.Effect!.Dependencies);
                    Assert.Contains(retired.Id, fault.Effect.Dependencies);
                }
                if (scenario == "deadlock")
                {
                    Assert.Equal(2, OfKind(14).Length);
                    foreach (int ordinal in OfKind(12).Concat(OfKind(14)))
                        Assert.Equal(31L, Event(ordinal, 9));
                    Assert.All(managed.Results, r => Assert.Equal(31, r.RemainingFuel));
                }
                if (scenario is "closed-source" or "late-closed-source")
                {
                    int closed = Assert.Single(OfKind(13));
                    Assert.Equal((long)Assert.Single(OfKind(4)), Event(closed, 14));
                    Assert.Equal(scenario == "closed-source" ? 1 : 0, OfKind(12).Length);
                    if (scenario == "late-closed-source") Assert.Equal(0L, Event(closed, 12));
                    else
                    {
                        int wait = Assert.Single(OfKind(12));
                        Assert.Equal(Event(wait, 9), Event(closed, 9));
                        Assert.Equal(31L, Event(wait, 9));
                        Assert.Equal(31, managed.Results[1].RemainingFuel);
                    }
                }
                if (scenario == "abandoned-inbox")
                {
                    Assert.Single(OfKind(23));
                    Assert.Empty(OfKind(24));
                    Assert.Equal(2, OfKind(4).Length);
                    Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
                }
                if (scenario is "retired-send" or "created-send-denied")
                {
                    Assert.Empty(OfKind(23));
                    Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
                    Assert.Equal(scenario == "retired-send" ? 1 : 0, OfKind(22).Length);
                    Assert.Equal(scenario == "created-send-denied" ? 1 : 0, OfKind(21).Length);
                }
                if (scenario is "no-read" or "quota" or "retired-send" or "created-send-denied")
                {
                    Assert.Single(OfKind(6));
                    Assert.Single(OfKind(4)); // unaffected context completes
                }
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeMediumSharedMessageBudgetMatchesManagedAcrossTransports(bool designationFirst)
    {
        var integer = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        Guid from = Guid.Parse("01000000-0000-0000-0000-000000000000");
        Guid to = Guid.Parse("02000000-0000-0000-0000-000000000000");
        var a = integer.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(from));
        var b = integer.Designate(new Ubytec.Language.Syntax.TypeSystem.EntityDomain.CommonMedium(to));
        PortableTypedInstruction Push(ulong value) => new(PortableTypedOperation.Push, LiteralType: integer, LiteralBits: value);
        PortableTypedInstruction[] scalarSend = [Push(42), new(PortableTypedOperation.Send, 1)];
        PortableTypedInstruction[] designationSend = [new(PortableTypedOperation.SharedDesignate, 7, LiteralType: a),
            new(PortableTypedOperation.SendDesignation, 2, LiteralType: a)];
        PortableTypedInstruction[] delay = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 12).ToArray();
        var producer = new PortableTypedFunction([], 0, integer,
            [.. (designationFirst ? designationSend : scalarSend), .. (designationFirst ? scalarSend : designationSend),
                Push(0), new(PortableTypedOperation.Return)]);
        var scalar = new PortableTypedFunction([], 0, integer, designationFirst
            ? [.. delay, Push(99), new(PortableTypedOperation.Return)]
            : [.. delay, new(PortableTypedOperation.Receive, 0), new(PortableTypedOperation.Return)]);
        var designation = new PortableTypedFunction([], 0, integer, designationFirst
            ? [.. delay, new(PortableTypedOperation.ReceiveDesignation, 0, LiteralType: b),
                new(PortableTypedOperation.Evaluate), new(PortableTypedOperation.Return)]
            : [.. delay, Push(99), new(PortableTypedOperation.Return)]);
        var medium = new PortableTypedProcessMedium("M", [new("Value", 73)],
            [new(0, 7, 0, PortableSharedRights.Read, from), new(2, 99, 0, PortableSharedRights.Read, to)]);
        var plan = new PortableTypedBinaryPlan(-1, [producer, scalar, designation],
            Topology: new PortableTypedProcessTopology([new("Producer", 0), new("Scalar", 1), new("Designation", 2)],
                [new(0, 1), new(0, 2, from, to)], [medium]));
        byte[] bytes = PortableTypedBinary.EncodePayload(plan);
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] image = PortableTypedBinary.EncodeModule(ast, plan);
        byte[] binding = PortableTypedOpcodeCatalog.BindingFor(20).ToArray();
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(bytes.Length), trusted = Alloc(binding.Length), types = Alloc(128),
                functions = Alloc(128), topology = Alloc(32), header = Alloc(6), names = Alloc(2304),
                locations = Alloc(64), grants = Alloc(128), authorities = Alloc(128), relations = Alloc(128),
                designations = Alloc(128), table = Alloc(256), dynamicTable = Alloc(256), queue = Alloc(128),
                sites = Alloc(128), pool = Alloc(1024), scratch = Alloc(256), flow = Alloc(8192),
                work = Alloc(64), origins = Alloc(8192), effects = Alloc(128), digest = Alloc(4),
                hashScratch = Alloc(352), receipt = Alloc(18), run = Alloc(11),
                frames = Alloc(64), arenas = Alloc(128), loans = Alloc(128), operands = Alloc(3084),
                states = Alloc(33), scalarQueue = Alloc(64), effect = Alloc(24), events = Alloc(39 * 64);
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.Copy(binding, 0, trusted, binding.Length);
            Marshal.Copy(System.Security.Cryptography.SHA256.HashData(bytes), 0, digest, 32);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            void PrepareRun()
            {
                Assert.Equal(1L, Invoke("TemporalTypedAdmitMediumBatch", Address(input), bytes.Length.ToString(), Address(digest),
                    Address(hashScratch), "352", Address(types), "128", Address(functions), "128",
                    Address(topology), "32", Address(header), Address(names), "2304", Address(locations), "64",
                    Address(grants), "128", Address(authorities), "128", Address(relations), "128", Address(designations), "128",
                    Address(trusted), binding.Length.ToString(), Address(table), "256", Address(dynamicTable), "256",
                    Address(queue), "128", "4", "4", "2", Address(sites), "128", Address(pool), "1024", "64",
                    Address(scratch), "256", Address(work), "64", Address(flow), "8192", Address(origins), "8192",
                    Address(effects), "128", Address(receipt), "18"));
                Assert.Equal(3L, Invoke("TemporalTypedPrepareMediumBatch", Address(receipt), "18", Address(run), "11",
                    "2", "4", "4", Address(frames), "64", Address(arenas), "128", Address(loans), "128", Address(operands), "3084"));
            }
            PrepareRun();
            long Schedule(string budget) => Invoke("TemporalTypedScheduleMediumBudget", Address(run), "32",
                Address(states), "33", Address(scalarQueue), "64", "2", Address(effect), "24",
                Address(events), (39 * 64).ToString(), budget);
            Assert.Equal(0L, Schedule("3")); // insufficient physical backing for the shared quota
            Assert.Equal(1L, Marshal.ReadInt64(run));
            int count = checked((int)Schedule("1"));
            Assert.InRange(count, 1, 64);
            Assert.Equal(2L, Marshal.ReadInt64(run));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(scalarQueue, 3 * 8));
            long Event(int index, int field) => Marshal.ReadInt64(events, (index * 39 + field) * 8);
            int CountKind(long kind) => Enumerable.Range(0, count).Count(i => Event(i, 5) == kind);
            Assert.Equal(1, CountKind(6));
            Assert.Equal(designationFirst ? 1 : 0, CountKind(23));
            Assert.Equal(designationFirst ? 0 : 1, CountKind(16));
            Assert.Equal(3L, Marshal.ReadInt64(states));
            Assert.Equal(2L, Marshal.ReadInt64(states, 11 * 8));
            Assert.Equal(2L, Marshal.ReadInt64(states, 22 * 8));
            Assert.Equal(designationFirst ? 99L : 42L, Marshal.ReadInt64(states, 16 * 8));
            Assert.Equal(designationFirst ? 73L : 99L, Marshal.ReadInt64(states, 27 * 8));
            foreach (bool parallel in new[] { false, true })
            {
                var managed = PortableTypedTemporal.RunProcessModule(image, fuel: 32, maxDepth: 2, maxStack: 64,
                    parallel: parallel, maxMessages: 1, maxIndividuals: 4, maxLoans: 4);
                using var snapshot = managed.Snapshot;
                Assert.IsType<InvalidDataException>(managed.Results[0].Fault);
                Assert.Null(managed.Results[1].Fault);
                Assert.Null(managed.Results[2].Fault);
                Assert.Equal(designationFirst ? 99L : 42L, managed.Results[1].Value!.Value.Bits);
                Assert.Equal(designationFirst ? 73L : 99L, managed.Results[2].Value!.Value.Bits);
                var sent = Assert.Single(managed.Events, x => x.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
                var received = Assert.Single(managed.Events, x => x.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
                Assert.Contains(sent.Id, received.Effect!.Dependencies);
                for (int context = 0; context < 3; context++)
                    Assert.Equal((long)managed.Results[context].RemainingFuel,
                        Marshal.ReadInt64(states, (context * 11 + 1) * 8));
            }

            // Isolated structural restore with the actual admitted scalar
            // relation. The test deliberately constructs a two-send frontier
            // and reversed physical row order; causal evidence is separate.
            PrepareRun();
            nint checkpointControl = Alloc(20), frontier = Alloc(11), scalarHeader = Alloc(5),
                scalarRows = Alloc(14), scalarWork = Alloc(2);
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(checkpointControl), "20"));
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageBegin", Address(run), Address(checkpointControl), "20", "0"));
            Marshal.Copy(new long[] { 9, 2, 3, 0, 32, 33, 64, 2, 24, 3, 0 }, 0, frontier, 11);
            Assert.Equal(1L, Invoke("TemporalTypedMediumCheckpointStageFrontier", Address(run),
                Address(checkpointControl), "20", Address(frontier), "11", "9", "32",
                Address(states), "33", Address(scalarQueue), "64", "2", Address(effect), "24"));
            // Synthetic context frontier for the transport-only test.
            Marshal.WriteInt64(states, 0, 1);
            Marshal.WriteInt64(states, 3 * 8, 5);
            Marshal.WriteInt64(states, 10 * 8, 8);
            Marshal.WriteInt64(states, 11 * 8, 1);
            Marshal.Copy(new long[] { 1, 3, 2, 2, 8 }, 0, scalarHeader, 5);
            long StageScalar(int chunk, nint address, int cells) => Invoke("TemporalTypedMediumCheckpointStageScalarQueue",
                Address(run), Address(checkpointControl), "20", chunk.ToString(), Address(address), cells.ToString());
            long ProveScalar() => Invoke("TemporalTypedMediumCheckpointScalarQueueProof", Address(run),
                Address(checkpointControl), "20", Address(scalarWork), "2");
            Assert.Equal(1L, StageScalar(0, scalarHeader, 5));
            long[] reversed = [1, 1, 2, 10, 99, 5, 8, 1, 1, 2, 10, 42, 3, 5];
            Marshal.Copy(reversed, 0, scalarRows, 14);
            Assert.Equal(1L, StageScalar(1, scalarRows, 14));
            Assert.Equal(1L, ProveScalar());
            foreach (var mutation in new (int Cell, long Value)[] { (2, 3), (3, 1), (5, 6), (6, 9), (0, 0) })
            {
                Marshal.Copy(reversed, 0, scalarRows, 14);
                Marshal.WriteInt64(scalarRows, mutation.Cell * 8, mutation.Value);
                Assert.Equal(0L, StageScalar(1, scalarRows, 14));
                long[] actual = new long[14];
                Marshal.Copy(scalarQueue + 5 * 8, actual, 0, 14);
                Assert.Equal(reversed, actual);
            }
            Marshal.Copy(reversed, 0, scalarRows, 14);
            Marshal.WriteInt64(scalarRows, 13 * 8, 8);
            Assert.Equal(1L, StageScalar(1, scalarRows, 14));
            Assert.Equal(0L, ProveScalar()); // same send identity in two rows
            Marshal.Copy(reversed, 0, scalarRows, 14);
            Assert.Equal(1L, StageScalar(1, scalarRows, 14));
            Assert.Equal(1L, ProveScalar());
            Assert.Equal(0L, Marshal.ReadInt64(run));
            // The other transport shares the same commit identity space.
            // Use an admitted static edge and a synthetic pending frontier.
            Marshal.WriteInt64(states, 22 * 8, 1);
            nint designationHeader = Alloc(16), designationRows = Alloc(10), transportWork = Alloc(4);
            long[] headerImage = new long[16];
            Marshal.Copy(queue, headerImage, 0, 16);
            headerImage[1] = headerImage[2] = 0;
            headerImage[5] = 1;
            headerImage[6] = 7;
            Marshal.Copy(headerImage, 0, designationHeader, 16);
            long StageDesignation(int chunk, nint address, int cells) =>
                Invoke("TemporalTypedMediumCheckpointStageDesignationQueue", Address(run), Address(checkpointControl),
                    "20", chunk.ToString(), Address(address), cells.ToString());
            long ProveTransport() => Invoke("TemporalTypedMediumCheckpointTransportProof", Address(run),
                Address(checkpointControl), "20", Address(transportWork), "4");
            Marshal.WriteInt64(designationHeader, 8, table.ToInt64());
            Assert.Equal(0L, StageDesignation(0, designationHeader, 16));
            Marshal.Copy(headerImage, 0, designationHeader, 16);
            Marshal.WriteInt64(designationHeader, 15 * 8, 999);
            Assert.Equal(0L, StageDesignation(0, designationHeader, 16));
            Marshal.Copy(headerImage, 0, designationHeader, 16);
            Assert.Equal(1L, StageDesignation(0, designationHeader, 16));
            long[] pendingDesignation = [1, 1, 1, 4, 7, 0, 0, 0, 0, 0];
            Marshal.Copy(pendingDesignation, 0, designationRows, 10);
            Assert.Equal(1L, StageDesignation(1, designationRows, 10));
            Assert.Equal(1L, ProveTransport());
            foreach (var mutation in new (int Cell, long Value)[] { (1, 2), (2, 999), (3, 6), (4, 8), (7, 1) })
            {
                Marshal.Copy(pendingDesignation, 0, designationRows, 10);
                Marshal.WriteInt64(designationRows, mutation.Cell * 8, mutation.Value);
                Assert.Equal(0L, StageDesignation(1, designationRows, 10));
                long[] actual = new long[10];
                Marshal.Copy(queue + 16 * 8, actual, 0, 10);
                Assert.Equal(pendingDesignation, actual);
            }
            Marshal.Copy(pendingDesignation, 0, designationRows, 10);
            Marshal.WriteInt64(designationRows, 4 * 8, 5);
            Assert.Equal(1L, StageDesignation(1, designationRows, 10));
            Assert.Equal(0L, ProveTransport()); // duplicate across transports
            Marshal.Copy(pendingDesignation, 0, designationRows, 10);
            Assert.Equal(1L, StageDesignation(1, designationRows, 10));
            Assert.Equal(1L, ProveTransport());
            // Synthetic retired-in-transit row isolates historical payload
            // validation; the full restore proves retirement rights earlier.
            Marshal.WriteInt64(table, 5 * 8, 0);
            Marshal.WriteInt64(table, 8 * 8, 0);
            Marshal.WriteInt64(table, 10 * 8, 6);
            Assert.Equal(0L, StageDesignation(1, designationRows, 10)); // retired before send
            Marshal.WriteInt64(table, 10 * 8, 9);
            Assert.Equal(1L, StageDesignation(1, designationRows, 10)); // retired after send
            Assert.Equal(3L, Invoke("TemporalTypedDesignationPipeReceive", Address(queue), "1", "3", "10",
                headerImage[13].ToString(), headerImage[14].ToString(), "5", "10", Address(effect), "24"));
            Assert.Equal(7L, Marshal.ReadInt64(effect, 6 * 8));
            Assert.Equal(9L, Marshal.ReadInt64(effect, 7 * 8));
            Assert.Equal(0L, Marshal.ReadInt64(queue, 5 * 8));
            Assert.Equal(7L, Marshal.ReadInt64(queue, 6 * 8));
            Assert.Equal(1L, ProveTransport());
            Assert.Equal(0L, Marshal.ReadInt64(run));
            // Exercise the private receive kernel only, not the locked
            // scheduler: earliest commit is delivered first after restore.
            Assert.Equal(1L, Invoke("TemporalTypedPipeReceive", Address(scalarQueue), Address(relations),
                "1", "1", "2", "10", "1", "10", Address(effect), "24"));
            Assert.Equal(42L, Marshal.ReadInt64(effect));
            Assert.Equal(5L, Marshal.ReadInt64(effect, 16));
            Assert.Equal(8L, Marshal.ReadInt64(scalarQueue, 4 * 8));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void IncrementalProjectorsPreserveMidRoundPendingSend()
    {
        using var transport = new MediumCheckpointTransportHistory(2, 2, new ulong[] { 0 },
            ConfidentialPlaintextMemory.Guarded);
        using var scheduler = new MediumCheckpointContextHistory(2, 8, ConfidentialPlaintextMemory.Guarded);
        ulong[] frontier = [3, 1, 2, 1, 8, 22, 19, 2, 24, 2, 0];
        ulong[] contexts = [1, 7, 2, 2, 0, 0, 0, 0, 1, 0, 3,
                            1, 8, 1, 1, 0, 0, 0, 0, 1, 0, 2];
        ulong[] header = [1, 2, 2, 1, 3];
        ulong[] pending = [1, 1, 2, 10, 42, 2, 3, 0, 0, 0, 0, 0, 0, 0];
        var scalarHeader = new MediumCheckpointSection(MediumCheckpointSectionKind.ScalarQueue, 0, 5);
        var scalarPage = new MediumCheckpointSection(MediumCheckpointSectionKind.ScalarQueue, 1, 14);
        var designationHeader = new MediumCheckpointSection(MediumCheckpointSectionKind.DesignationQueue, 0, 1);
        scheduler.Seed(frontier, contexts);
        transport.BeginSeed(3, contexts);
        transport.SeedSection(scalarHeader, header);
        Assert.Throws<InvalidDataException>(() => transport.CompleteSeed());
        ulong[] receive = new ulong[39];
        receive[0] = 1; receive[1] = 2; receive[2] = 2; receive[3] = 3;
        receive[4] = 4; receive[5] = 17; receive[6] = 1; receive[9] = 7;
        receive[13] = 2; receive[15] = 514; receive[16] = 2; receive[17] = 1;
        receive[18] = 10; receive[19] = 42; receive[20] = 3;
        receive[21] = 3; receive[23] = 4; receive[25] = 3; receive[26] = 42; receive[28] = 3;
        Assert.Throws<InvalidDataException>(() => transport.Apply(receive));
        pending[13] = 1;
        Assert.Throws<InvalidDataException>(() => transport.SeedSection(scalarPage, pending));
        pending[13] = 0;
        transport.SeedSection(scalarPage, pending);
        transport.SeedSection(designationHeader, new ulong[] { 0 });
        transport.CompleteSeed();
        transport.RequireFrontier(3);
        transport.Compare(scalarPage, pending);
        scheduler.Compare(new(MediumCheckpointSectionKind.Frontier, 0, 11), frontier);
        scheduler.Compare(new(MediumCheckpointSectionKind.Contexts, 0, 22), contexts);
        // No access to ordinal 1: the only parents needed are retained
        // root 2 and the still-pending send 3.
        ulong[] requested = new ulong[3];
        int reads = 0;
        using var vectors = new MediumCheckpointVectorHistory(2, ConfidentialPlaintextMemory.Guarded,
            (ordinal, destination) =>
            {
                requested[reads++] = ordinal;
                destination.Clear();
                if (ordinal == 2) destination[1] = 1;
                else if (ordinal == 3) destination[0] = 2;
                else if (ordinal == 4) { destination[0] = 2; destination[1] = 2; }
                else throw new InvalidDataException("Unexpected historical lookup.");
            });
        vectors.Seed(3);
        scheduler.Apply(receive, transport, ordinal => ordinal == 3 ? 2UL : throw new InvalidDataException());
        vectors.Apply(receive);
        transport.Apply(receive);
        Assert.Equal(new ulong[] { 2, 3, 4 }, requested);
        vectors.RequireFrontier(4);
        transport.RequireFrontier(4);
        transport.Compare(scalarHeader, new ulong[] { 1, 2, 2, 0, 3 });
        transport.Compare(scalarPage, new ulong[14]);
        scheduler.Compare(new(MediumCheckpointSectionKind.Contexts, 0, 22),
            new ulong[] { 1, 7, 2, 2, 0, 0, 0, 0, 1, 0, 3,
                          1, 7, 2, 3, 0, 0, 0, 0, 1, 0, 4 });
        Assert.Throws<InvalidDataException>(() => scheduler.Seed(frontier, contexts));
        Assert.Throws<InvalidDataException>(() => vectors.Seed(3));
        Assert.Throws<InvalidDataException>(() => transport.BeginSeed(3, contexts));
    }

    [Fact]
    public void CheckpointVectorHistoryRejectsInventedOrOmittedCausalLanes()
    {
        // Public synthetic oracle: two genesis roots, one local send,
        // then a receive joining the two independent dimensions.
        ulong[][] vectors = [[1, 0], [0, 1], [2, 0], [2, 2]];
        using var proof = new MediumCheckpointVectorHistory(2, ConfidentialPlaintextMemory.Guarded,
            (ordinal, destination) => vectors[checked((int)ordinal - 1)].AsSpan().CopyTo(destination));
        ulong[] Row(ulong ordinal, ulong context, ulong sequence, ulong prior, ulong dependency)
        {
            var row = new ulong[39];
            row[1] = context; row[2] = sequence; row[4] = ordinal;
            row[13] = prior; row[21] = dependency;
            return row;
        }
        proof.Apply(Row(1, 1, 1, 0, 0));
        proof.Apply(Row(2, 2, 1, 0, 0));
        proof.Apply(Row(3, 1, 2, 1, 0));
        vectors[3][0] = 0;
        Assert.Throws<InvalidDataException>(() => proof.Apply(Row(4, 2, 2, 2, 3)));
        vectors[3][0] = 3;
        Assert.Throws<InvalidDataException>(() => proof.Apply(Row(4, 2, 2, 2, 3)));
        vectors[3][0] = 2;
        proof.Apply(Row(4, 2, 2, 2, 3));
        proof.RequireFrontier(4);
        ulong[] evidence = new ulong[6 + 4 + 39];
        evidence[0] = 4; evidence[5] = 2;
        evidence[6] = 1; evidence[7] = 2; evidence[8] = 2; evidence[9] = 2;
        proof.VerifyEvidence(evidence);
        evidence[7] = 1;
        Assert.Throws<InvalidDataException>(() => proof.VerifyEvidence(evidence));
    }

    [Fact]
    public void CheckpointContextHistoryChecksExactLocalPredecessorAndLamportClock()
    {
        using var transport = new MediumCheckpointTransportHistory(2, 2, new ulong[] { 0 },
            ConfidentialPlaintextMemory.Guarded);
        using var history = new MediumCheckpointContextHistory(2, 8, ConfidentialPlaintextMemory.Guarded);
        ulong[] Row(ulong ordinal, ulong context, ulong sequence, ulong clock, ulong kind,
            ulong round, ulong prior, ulong fuel)
        {
            var row = new ulong[39];
            row[0] = round; row[1] = context; row[2] = sequence; row[3] = clock;
            row[4] = ordinal; row[5] = kind; row[6] = 1; row[8] = kind == 8 ? uint.MaxValue : 0;
            row[9] = fuel; row[13] = prior;
            return row;
        }
        void Apply(ulong[] row)
        {
            history.Apply(row, transport, ordinal => ordinal is 1 or 2 ? 1UL : throw new InvalidDataException());
            transport.Apply(row);
        }
        Apply(Row(1, 1, 1, 1, 8, 0, 0, 8));
        Apply(Row(2, 2, 1, 1, 8, 0, 0, 8));
        Apply(Row(3, 1, 2, 2, 1, 1, 1, 7));
        Apply(Row(4, 2, 2, 2, 1, 1, 2, 7));
        history.Compare(new(MediumCheckpointSectionKind.Contexts, 0, 22),
            new ulong[] { 1, 7, 2, 2, 0, 0, 0, 0, 1, 0, 3,
                          1, 7, 2, 2, 0, 0, 0, 0, 1, 0, 4 });
        history.Compare(new(MediumCheckpointSectionKind.Frontier, 0, 11),
            new ulong[] { 4, 1, 2, 2, 8, 22, 19, 2, 24, 2, 0 });
        Assert.Throws<InvalidDataException>(() => history.Apply(Row(5, 1, 3, 3, 1, 2, 2, 6), transport, _ => 1));
        // Rejected predecessor precedes the freeze, so no projection
        // mutation occurred. All later-stage failures discard the set.
        Assert.Throws<InvalidDataException>(() => history.Apply(Row(5, 1, 3, 4, 1, 2, 3, 6), transport, _ => 1));
    }

    [Fact]
    public void CheckpointTransportHistoryRejectsConsumedOrReorderedMessages()
    {
        using var history = new MediumCheckpointTransportHistory(2, 2, new ulong[] { 0 },
            ConfidentialPlaintextMemory.Guarded);
        ulong[] Event(ulong ordinal, ulong context, ulong kind, ulong peer = 0, ulong bits = 0, ulong dependency = 0)
        {
            var row = new ulong[39];
            row[1] = context; row[2] = ordinal <= 2 ? 1UL : ordinal - 1; row[3] = ordinal;
            row[4] = ordinal; row[5] = kind;
            if (kind is 16 or 17)
            {
                row[15] = kind == 16 ? 512UL : 514UL;
                row[16] = kind - 15; row[17] = peer; row[18] = 10;
                row[19] = bits; row[20] = ordinal; row[21] = dependency; row[23] = ordinal;
                if (kind == 17) { row[25] = 3; row[26] = bits; row[28] = dependency; }
            }
            return row;
        }
        history.Apply(Event(1, 1, 8));
        history.Apply(Event(2, 2, 8));
        history.Apply(Event(3, 1, 16, 2, 42));
        history.Apply(Event(4, 1, 16, 2, 99));
        Assert.Throws<InvalidDataException>(() => history.Apply(Event(5, 2, 17, 1, 99, 4)));
        history.Apply(Event(5, 2, 17, 1, 42, 3));
        history.RequireFrontier(5);
        var header = new MediumCheckpointSection(MediumCheckpointSectionKind.ScalarQueue, 0, 5);
        var page = new MediumCheckpointSection(MediumCheckpointSectionKind.ScalarQueue, 1, 14);
        history.Compare(header, new ulong[] { 1, 2, 2, 1, 4 });
        history.Compare(page, new ulong[] { 1, 1, 2, 10, 99, 4, 4, 0, 0, 0, 0, 0, 0, 0 });
        Assert.Throws<InvalidDataException>(() => history.Compare(header, new ulong[] { 1, 2, 2, 2, 4 }));
        Assert.Throws<InvalidDataException>(() => history.Compare(page,
            new ulong[] { 1, 1, 2, 10, 42, 3, 3, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.Throws<InvalidDataException>(() => history.Apply(Event(6, 2, 17, 1, 42, 3)));
        history.Apply(Event(6, 2, 4));
        history.Compare(header, new ulong[] { 1, 2, 2, 0, 4 });
        history.Compare(page, new ulong[14]);
        Assert.Throws<InvalidDataException>(() => history.Apply(Event(7, 1, 16, 2, 123)));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(17)]
    [InlineData(39)]
    public void NativeJournalSparseCodecPreservesEveryCellAndRejectsMalformedRecords(int width)
    {
        var runtime = NativeRuntime.Value;
        nint row = Marshal.AllocHGlobal(40 * 8), packed = Marshal.AllocHGlobal(41 * 8),
            decoded = Marshal.AllocHGlobal(40 * 8);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Pack(int extent, nint output) => Invoke("TemporalTypedJournalPack", Address(row),
                width.ToString(), Address(output), extent.ToString());
            long Unpack(int extent, nint output) => Invoke("TemporalTypedJournalUnpack", Address(packed),
                extent.ToString(), Address(output), width.ToString());
            long[] sparse = Enumerable.Range(0, width).Select(i => i % 4 == 0 ? (long)(i + 1) : 0L).ToArray();
            sparse[^1] = -1; // all 64 bits survive, including sign bit
            long[][] vectors = [new long[width], sparse,
                Enumerable.Range(0, width).Select(i => long.MinValue + i).ToArray()];
            foreach (long[] values in vectors)
            {
                Marshal.Copy(values, 0, row, width);
                long mask = 0;
                var expected = new List<long> { 0 };
                for (int i = 0; i < width; i++)
                    if (values[i] != 0)
                    {
                        mask |= 1L << i;
                        expected.Add(values[i]);
                    }
                expected[0] = mask;
                int cells = expected.Count;
                Marshal.WriteInt64(packed, 0, 123456);
                Assert.Equal(0L, Pack(cells - 1, packed));
                Assert.Equal(123456L, Marshal.ReadInt64(packed));
                Assert.Equal(0L, Pack(41, row + 8));
                Marshal.WriteInt64(packed, cells * 8, 123456);
                Assert.Equal((long)cells, Invoke("TemporalTypedJournalPackedCells", Address(row), width.ToString()));
                Assert.Equal((long)cells, Pack(cells, packed));
                var actual = new long[cells];
                Marshal.Copy(packed, actual, 0, cells);
                Assert.Equal(expected.ToArray(), actual);
                Assert.Equal(123456L, Marshal.ReadInt64(packed, cells * 8));
                Marshal.WriteInt64(decoded, width * 8, 123456);
                Assert.Equal((long)width, Unpack(cells, decoded));
                var restored = new long[width];
                Marshal.Copy(decoded, restored, 0, width);
                Assert.Equal(values, restored);
                Assert.Equal(123456L, Marshal.ReadInt64(decoded, width * 8));

                void Reject(int extent)
                {
                    Marshal.Copy(Enumerable.Repeat(123456L, width).ToArray(), 0, decoded, width);
                    Assert.Equal(0L, Unpack(extent, decoded));
                    Marshal.Copy(decoded, restored, 0, width);
                    Assert.All(restored, value => Assert.Equal(123456L, value));
                }
                Reject(cells - 1);
                Reject(cells + 1);
                Marshal.WriteInt64(packed, mask | (1L << width));
                Reject(cells);
                Marshal.WriteInt64(packed, mask);
                if (cells > 1)
                {
                    Marshal.WriteInt64(packed, 8, 0);
                    Reject(cells);
                    Marshal.WriteInt64(packed, 8, expected[1]);
                }
                Assert.Equal(0L, Unpack(cells, packed));
                if (cells > 1)
                    Assert.Equal(0L, Unpack(cells, packed + 8));
            }
        }
        finally { Marshal.FreeHGlobal(row); Marshal.FreeHGlobal(packed); Marshal.FreeHGlobal(decoded); }
    }

    [Fact]
    public void NativeJournalProviderSealsCanonicalWindowAndRequiresExactPublishedReceipt()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        string directory = Directory.CreateTempSubdirectory("ubytec-native-provider-").FullName;
        try
        {
            nint control = Alloc(20), window = Alloc(78), segment = Alloc(87),
                request = Alloc(12), receipt = Alloc(12), scratch = Alloc(44);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInit", Address(control), "20"));
            // Trusted fixture models the status-5 root batch.
            Marshal.WriteInt64(control, 0, 5);
            Marshal.WriteInt64(control, 8, 2);
            Marshal.WriteInt64(control, 17 * 8, (long)window);
            Marshal.WriteInt64(control, 18 * 8, 2);
            long[] rows = new long[78];
            rows[3] = 1; rows[4] = 1; rows[38] = 17;
            rows[39 + 3] = 1; rows[39 + 4] = 2; rows[39 + 38] = 23;
            Marshal.Copy(rows, 0, window, rows.Length);
            long Prepare() => Invoke("TemporalTypedJournalProviderPrepare", Address(control), "20",
                Address(segment), "87", Address(request), "12", Address(scratch), "352");
            long Ack() => Invoke("TemporalTypedJournalProviderAcknowledge", Address(control), "20",
                Address(segment), "87", Address(request), "12", Address(receipt), "12", Address(scratch), "352");
            Assert.Equal(1L, Prepare());
            byte[] image = new byte[87 * 8];
            Marshal.Copy(segment, image, 0, image.Length);
            byte[] digest = System.Security.Cryptography.SHA256.HashData(image);
            Assert.Equal(1L, Marshal.ReadInt64(request));
            Assert.Equal(1L, Marshal.ReadInt64(request, 8));
            Assert.Equal(2L, Marshal.ReadInt64(request, 16));
            Assert.Equal(87L, Marshal.ReadInt64(request, 24));
            for (int i = 0; i < 8; i++)
                Assert.Equal((long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(digest.AsSpan(i * 4)),
                    Marshal.ReadInt64(request, (4 + i) * 8));
            var block = JournalStorageBlock.FromPublic(image);
            var reader = new PublicJournalSegment.Reader(block, 39, 1, 2);
            ulong[] decoded = new ulong[39];
            Assert.True(reader.TryRead(2, decoded));
            Assert.Equal(rows.Skip(39).Select(x => unchecked((ulong)x)).ToArray(), decoded);

            // The test provider publishes the very same sealed bytes, not
            // an independently re-encoded or unverified projection.
            var store = new FileJournalBlockStore(Path.Combine(directory, "blocks"), JournalStorageAccess.Buffered);
            using var heads = new FileJournalHeadStore(Path.Combine(directory, "heads"), store,
                Guid.NewGuid(), 39, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var predecessor = heads.Create();
            long[] requestWords = new long[12];
            Marshal.Copy(request, requestWords, 0, 12);
            requestWords[4] ^= 1;
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                NativePublicJournalProvider.Publish(heads, predecessor, image, requestWords));
            Assert.Null(heads.ReadNext(predecessor));
            requestWords[4] ^= 1;
            var (head, evidence) = NativePublicJournalProvider.Publish(heads, predecessor, image, requestWords);
            var retry = NativePublicJournalProvider.Publish(heads, predecessor, image, requestWords);
            Assert.Equal(head.Generation, retry.Checkpoint.Generation);
            Assert.Equal(head.LastOrdinal, retry.Checkpoint.LastOrdinal);
            Assert.Equal(head.Digest, retry.Checkpoint.Digest);
            Assert.Equal(head.Root.Digest, retry.Checkpoint.Root.Digest);
            Assert.Equal(evidence, retry.Receipt);
            var range = Assert.IsType<JournalRangeReference>(heads.FindRange(head, 2));
            Assert.Equal(block.Reference.Digest, range.Block.Digest);
            Assert.Null(heads.ReadNext(head));
            // A valid but different segment for the same predecessor is
            // not permitted to recover the existing published successor.
            Marshal.WriteInt64(window, 38 * 8, 18);
            Assert.Equal(1L, Prepare());
            byte[] changedImage = new byte[image.Length];
            long[] changedRequest = new long[12];
            Marshal.Copy(segment, changedImage, 0, changedImage.Length);
            Marshal.Copy(request, changedRequest, 0, 12);
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                NativePublicJournalProvider.Publish(heads, predecessor, changedImage, changedRequest));
            Marshal.Copy(rows, 0, window, rows.Length);
            Assert.Equal(1L, Prepare());
            evidence[4] ^= 1;
            Marshal.Copy(evidence, 0, receipt, 12);
            Assert.Equal(0L, Ack());
            Assert.Equal(5L, Marshal.ReadInt64(control));
            evidence[4] ^= 1;
            Marshal.Copy(evidence, 0, receipt, 12);
            Marshal.WriteInt64(window, 38 * 8, 18);
            Assert.Equal(0L, Ack());
            Assert.Equal(5L, Marshal.ReadInt64(control));
            Marshal.Copy(rows, 0, window, rows.Length);
            Assert.Equal(1L, Prepare());
            Assert.Equal(1L, Ack());
            Assert.Equal(1L, Marshal.ReadInt64(control));
            Assert.Equal(2L, Marshal.ReadInt64(control, 8));
            Assert.Equal(0L, Ack());
        }
        finally
        {
            foreach (nint p in buffers) Marshal.FreeHGlobal(p);
            Directory.Delete(directory, recursive: true);
        }
    }

    // Deterministic test doubles, never production KEM providers.
    private sealed class VectorTestSender : IConfidentialKemEncapsulator
    {
        public ConfidentialEncapsulation Encapsulate(ConfidentialRecipient recipient)
        {
            byte marker = recipient.ExportPublicKey()[0];
            return new(Enumerable.Repeat(marker, 1088).ToArray(),
                Enumerable.Repeat((byte)(marker + 10), 32).ToArray());
        }
    }

    private sealed class VectorTestReceiver : IConfidentialKemDecapsulator
    {
        internal int Calls;
        public byte[] Decapsulate(ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext)
        {
            Calls++;
            byte marker = authorization.Recipient.ExportPublicKey()[0];
            if (ciphertext.Span[0] != marker) throw new System.Security.Cryptography.CryptographicException();
            return Enumerable.Repeat((byte)(marker + 10), 32).ToArray();
        }
    }

    [Fact]
    public void ConfidentialVectorArchiveRecoversFixedCiphertextRangesAndExtendsSourcePin()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        var runtime = NativeRuntime.Value;
        int recordDecodes = 0;
        int failDecodeAt = -1;
        ulong Invoke(string entry, ReadOnlySpan<ulong> args)
        {
            if (entry == "TemporalTypedVectorSegmentRecordRead" && ++recordDecodes == failDecodeAt)
                return 0;
            return runtime.Image.Invoke(runtime.AuthorityEntries[entry], args);
        }
        string directory = Directory.CreateTempSubdirectory("ubytec-secret-vectors-").FullName;
        try
        {
            var blocks = new CachedJournalBlockStore(new FileJournalBlockStore(Path.Combine(directory, "blocks"), JournalStorageAccess.Buffered), 0);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var genesis = source.Create();
            Guid domain = Guid.NewGuid(), archiveId = Guid.NewGuid();
            var memory = ConfidentialPlaintextMemory.Guarded;
            var policy = new ConfidentialProtectionContext(new byte[32], ConfidentialProtectionProfile.SoftwareDual,
                new(Enumerable.Repeat((byte)1, 1184).ToArray()), new(Enumerable.Repeat((byte)2, 1184).ToArray()));
            var sender = new VectorTestSender();
            using var writer = new MixedJournalWriter(source, genesis, directory, JournalStorageAccess.Buffered, 59);
            ulong[] row = new ulong[39];
            row[1] = 1; row[2] = 1; row[3] = 1; row[4] = 1; row[5] = 8;
            writer.AppendPublic(row);
            var first = writer.Flush();
            row[0] = 1; row[2] = 2; row[3] = 2; row[4] = 2; row[5] = 1; row[13] = 1;
            var projection = row.ToArray();
            projection[5] = 0;
            writer.AppendSecret(projection, row, new ConfidentialJournalRoute(domain, policy, sender, memory, 1));
            var last = writer.Flush();
            bool permit = true;
            var device = new VectorTestReceiver();
            var authority = new VectorTestReceiver();
            var access = new ConfidentialMediumReplayAuthority(domain, policy, device, authority,
                _ => permit, (_, _) => true, memory);
            byte[] master = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string archivePath = Path.Combine(directory, "vectors");
            JournalHeadCheckpoint pin;
            using (var heads = ConfidentialMediumVectorArchive.OpenBound(archivePath, blocks, source, archiveId,
                genesis.Digest, domain, policy, 8, master))
            {
                var store = new ConfidentialMediumVectorArchive(source, first, heads, heads.Create(), access, Invoke, 8);
                pin = store.Extend(1, sender);
            }
            using var reopened = ConfidentialMediumVectorArchive.OpenBound(archivePath, blocks, source, archiveId,
                genesis.Digest, domain, policy, 8, master);
            var resumed = new ConfidentialMediumVectorArchive(source, last, reopened, pin, access, Invoke, 8);
            Assert.Equal(2UL, resumed.Extend(2, sender).LastOrdinal);
            var a = reopened.FindRange(resumed.Checkpoint, 1)!;
            var b = reopened.FindRange(resumed.Checkpoint, 2)!;
            Assert.Equal(JournalStorageKind.Confidential, a.Block.Kind);
            Assert.Equal(JournalStorageKind.Confidential, b.Block.Kind);
            Assert.Equal(a.Block.Length, b.Block.Length);
            using var vector = resumed.Read(2);
            Assert.Equal(1, vector.Count);
            Assert.Equal(1UL, vector.Cells[0]);
            Assert.Equal(2UL, vector.Cells[1]);
            int evidenceVisits = 0;
            MediumCheckpointCausalEvidence.VisitConfidential(source, last, resumed,
                new ulong[] { 2, 2, 1 }, memory, evidence =>
                {
                    Assert.Equal(22 + MediumCheckpointCausalEvidence.EventCells, evidence.Length);
                    Assert.Equal(1UL, MediumCheckpointCausalEvidence.Event(evidence)[5]); // not the redacted projection
                    Assert.Equal(2UL, evidence[0]);
                    Assert.Equal(2UL, evidence[1]);
                    Assert.Equal(1UL, evidence[3]);
                    Assert.Equal(2UL, evidence[4]);
                    Assert.Equal(1UL, evidence[5]);
                    Assert.True(MediumCheckpointCausalEvidence.Vector(evidence).SequenceEqual(vector.Cells));
                    evidenceVisits++;
                });
            Assert.Equal(1, evidenceVisits);
            Guid sparseId = Guid.NewGuid();
            string sparsePath = Path.Combine(directory, "sparse");
            JournalHeadCheckpoint sparsePin;
            using (var sparse = new MediumCheckpointEvidenceStore(sparsePath, blocks, sparseId,
                source.JournalId, last, resumed.Checkpoint, 8, 257, master, memory, access))
            {
                sparsePin = sparse.Build(visit => MediumCheckpointCausalEvidence.VisitConfidential(
                    source, last, resumed, new ulong[] { 2, 2, 1 }, memory, visit), sender);
                Assert.Equal(3UL, sparsePin.LastOrdinal); // two padded pages plus marker
            }
            using var sparseRead = new MediumCheckpointEvidenceStore(sparsePath, blocks, sparseId,
                source.JournalId, last, resumed.Checkpoint, 8, 257, master, memory, access);
            int sparseVisits = 0;
            Assert.True(sparseRead.TryVisit(sparsePin, 2, evidence =>
            {
                Assert.True(MediumCheckpointCausalEvidence.Vector(evidence).SequenceEqual(vector.Cells));
                sparseVisits++;
            }));
            Assert.False(sparseRead.TryVisit(sparsePin, 1, _ => sparseVisits++));
            Assert.Equal(1, sparseVisits);
            using (var abandoned = new MediumCheckpointEvidenceStore(Path.Combine(directory, "abandoned"), blocks,
                Guid.NewGuid(), source.JournalId, last, resumed.Checkpoint, 8, 1, master, memory, access))
                Assert.Throws<InvalidOperationException>(() => abandoned.Build(visit =>
                {
                    MediumCheckpointCausalEvidence.VisitConfidential(source, last, resumed,
                        new ulong[] { 2, 2, 1 }, memory, visit);
                    throw new InvalidOperationException("Interrupted enumeration.");
                }, sender));
            Assert.Throws<InvalidDataException>(() => MediumCheckpointCausalEvidence.VisitConfidential(
                source, first, resumed, new ulong[] { 1, 1, 1 }, memory, _ => evidenceVisits++));
            Assert.Throws<InvalidDataException>(() => MediumCheckpointCausalEvidence.VisitConfidential(
                source, last, resumed, new ulong[] { 2, 99, 1 }, memory, _ => evidenceVisits++));
            permit = false;
            int calls = device.Calls + authority.Calls;
            Assert.Throws<UnauthorizedAccessException>(() => sparseRead.TryVisit(sparsePin, 2, _ => sparseVisits++));
            Assert.Equal(1, sparseVisits);
            Assert.Equal(calls, device.Calls + authority.Calls);
            Assert.Throws<UnauthorizedAccessException>(() => MediumCheckpointCausalEvidence.VisitConfidential(
                source, last, resumed, new ulong[] { 2, 2, 1 }, memory, _ => evidenceVisits++));
            Assert.Equal(1, evidenceVisits);
            Assert.Equal(calls, device.Calls + authority.Calls);
            Assert.Throws<UnauthorizedAccessException>(() => resumed.Read(1));
            Assert.Equal(calls, device.Calls + authority.Calls);
            permit = true;
            Guid groupedId = Guid.NewGuid();
            using var groupedHeads = ConfidentialMediumVectorArchive.OpenBound(
                Path.Combine(directory, "grouped"), blocks, source, groupedId, genesis.Digest,
                domain, policy, 8, master, recordsPerSegment: 4);
            var grouped = new ConfidentialMediumVectorArchive(source, last, groupedHeads,
                groupedHeads.Create(), access, Invoke, 8, recordsPerSegment: 4);
            var groupedPin = grouped.Extend(2, sender);
            Assert.Equal(2UL, groupedPin.LastOrdinal);
            Assert.Equal(1UL, groupedPin.Generation);
            var range = groupedHeads.FindRange(groupedPin, 2)!;
            Assert.Equal(1UL, range.First);
            Assert.Equal(2UL, range.Last);
            Assert.Equal(JournalStorageKind.Confidential, range.Block.Kind);
            using var groupedVector = grouped.Read(2);
            Assert.True(groupedVector.Cells.SequenceEqual(vector.Cells));
            // A partial encrypted group has the same public extent as any
            // other group admitted under the same fixed capacity policy.
            Guid splitId = Guid.NewGuid();
            string splitPath = Path.Combine(directory, "split");
            JournalHeadCheckpoint splitGenesis, splitFirst, splitLast;
            using (var splitHeads = ConfidentialMediumVectorArchive.OpenBound(
                splitPath, blocks, source, splitId, genesis.Digest,
                domain, policy, 8, master, recordsPerSegment: 4))
            {
                splitGenesis = splitHeads.Create();
                var split = new ConfidentialMediumVectorArchive(source, first, splitHeads,
                    splitGenesis, access, Invoke, 8, recordsPerSegment: 4);
                splitFirst = split.Extend(1, sender);
            }
            using (var splitHeads = ConfidentialMediumVectorArchive.OpenBound(
                splitPath, blocks, source, splitId, genesis.Digest,
                domain, policy, 8, master, recordsPerSegment: 4))
            {
                Assert.Equal(splitFirst, splitHeads.ReadNext(splitGenesis));
                var split = ConfidentialMediumVectorArchive.Recover(source, last, splitHeads,
                    splitGenesis, access, Invoke, 8, recordsPerSegment: 4);
                Assert.Equal(splitFirst, split.Checkpoint);
                splitLast = split.Extend(2, sender);
                Assert.Equal(2UL, splitLast.Generation);
                Assert.Equal(2UL, splitLast.LastOrdinal);
                Assert.Equal(range.Block.Length, splitHeads.FindRange(splitLast, 1)!.Block.Length);
                Assert.Equal(range.Block.Length, splitHeads.FindRange(splitLast, 2)!.Block.Length);
                using var restored = split.Read(2);
                Assert.True(restored.Cells.SequenceEqual(vector.Cells));
                Assert.Equal(splitFirst, splitHeads.ReadNext(splitGenesis));
                Assert.Null(splitHeads.ReadNext(splitLast));
                var recoveredSplit = ConfidentialMediumVectorArchive.Recover(source, last, splitHeads,
                    splitGenesis, access, Invoke, 8, recordsPerSegment: 4);
                Assert.Equal(splitLast, recoveredSplit.Checkpoint);
                Assert.Throws<InvalidDataException>(() => ConfidentialMediumVectorArchive.Recover(
                    source, first, splitHeads, splitGenesis, access, Invoke, 8, recordsPerSegment: 4));
                calls = device.Calls + authority.Calls;
                var deniedRecovery = access with { AuthorizeOrdinal = ordinal => ordinal != 2 };
                Assert.Throws<UnauthorizedAccessException>(() => ConfidentialMediumVectorArchive.Recover(
                    source, last, splitHeads, splitGenesis, deniedRecovery, Invoke, 8, recordsPerSegment: 4));
                Assert.Equal(calls, device.Calls + authority.Calls);
                Assert.Equal(last, MediumJournalRecovery.RecoverLatest(source, genesis.Generation, genesis.Digest));
                // Clock evidence is not a restorable semantic checkpoint.
                Assert.Equal(0UL, MediumJournalRetention.RecoveryOnly.PlanRetireThrough(
                    last.LastOrdinal, durableStateThrough: 0, causalThrough: splitLast.LastOrdinal));
                var stale = new ConfidentialMediumVectorArchive(source, last, splitHeads,
                    splitFirst, access, Invoke, 8, recordsPerSegment: 4);
                Assert.Throws<InvalidOperationException>(() => stale.Extend(2, sender));
            }
            foreach (int wrongGrouping in new[] { 1, 2 })
            {
                using var wrong = ConfidentialMediumVectorArchive.OpenBound(
                    splitPath, blocks, source, splitId, genesis.Digest,
                    domain, policy, 8, master, recordsPerSegment: wrongGrouping);
                Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                    wrong.OpenCheckpoint(splitLast.Generation, splitLast.Digest));
            }

            // Singleton mode must retain the full original UVC1 capacity;
            // it does not reserve the extra UVS0 segment framing.
            int maxSingleton = (PortableConfidentialEnvelope.MaxPayloadBytes - 31 -
                ConfidentialJournalProtection.LengthBytes) / 20;
            _ = ConfidentialVectorBlock.BlockBytes(maxSingleton);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ConfidentialVectorSegment.BlockBytes(maxSingleton, 1));
            using var largeHeads = ConfidentialMediumVectorArchive.OpenBound(
                Path.Combine(directory, "large-singleton"), blocks, source, Guid.NewGuid(),
                genesis.Digest, domain, policy, maxSingleton, master);
            var large = new ConfidentialMediumVectorArchive(source, last, largeHeads,
                largeHeads.Create(), access, Invoke, maxSingleton);
            Assert.Equal(0UL, large.Checkpoint.LastOrdinal);

            var denied = access with { AuthorizeOrdinal = ordinal => ordinal == 2 };
            var restricted = new ConfidentialMediumVectorArchive(source, last, groupedHeads,
                groupedPin, denied, Invoke, 8, recordsPerSegment: 4);
            calls = device.Calls + authority.Calls;
            Assert.Throws<UnauthorizedAccessException>(() => restricted.Read(2));
            Assert.Equal(calls, device.Calls + authority.Calls);
            Assert.Equal(0, blocks.ResidentCount);
            Assert.Null(source.ReadNext(last));
            Assert.Throws<InvalidOperationException>(() =>
                new ConfidentialMediumVectorArchive(source, last, reopened, pin, access, Invoke, 8).Extend(2, sender));

            // Event three depends on both the latest record and an older
            // record within the uncommitted guarded UVS0 prefix.
            row[2] = 3; row[3] = 3; row[4] = 3; row[13] = 2; row[21] = 1; row[22] = 1;
            projection = row.ToArray();
            projection[5] = 0;
            writer.AppendSecret(projection, row, new ConfidentialJournalRoute(domain, policy, sender, memory, 1));
            var third = writer.Flush();
            using var streamedHeads = ConfidentialMediumVectorArchive.OpenBound(
                Path.Combine(directory, "streamed"), blocks, source, Guid.NewGuid(),
                genesis.Digest, domain, policy, 8, master, recordsPerSegment: 4);
            var streamed = new ConfidentialMediumVectorArchive(source, third, streamedHeads,
                streamedHeads.Create(), access, Invoke, 8, recordsPerSegment: 4);
            recordDecodes = 0;
            var streamedPin = streamed.Extend(3, sender);
            // The two older edge slots identify the same ordinal. Only
            // that record is decoded once; the latest is already resident.
            Assert.Equal(1, recordDecodes);
            Assert.Equal(1UL, streamedPin.Generation);
            Assert.Equal(3UL, streamedPin.LastOrdinal);
            using var streamedVector = streamed.Read(3);
            Assert.Equal(1, streamedVector.Count);
            Assert.Equal(1UL, streamedVector.Cells[0]);
            Assert.Equal(3UL, streamedVector.Cells[1]);
            Assert.Equal(range.Block.Length, streamedHeads.FindRange(streamedPin, 3)!.Block.Length);
            // Persisted reads must still check the entire encrypted segment,
            // even when the requested vector is the first record.
            recordDecodes = 0;
            using (var oldest = streamed.Read(1))
            {
                Assert.Equal(1UL, oldest.Cells[1]);
                Assert.Equal(3, recordDecodes);
            }
            recordDecodes = 0;
            failDecodeAt = 3;
            Assert.Throws<InvalidDataException>(() => streamed.Read(1));
            Assert.Equal(3, recordDecodes);
            failDecodeAt = -1;
            Assert.Equal(streamedPin, streamed.Checkpoint);
            using var recovered = streamed.Read(3);
            Assert.True(recovered.Cells.SequenceEqual(streamedVector.Cells));

            // Event four has two distinct committed parents from the same
            // encrypted range and one duplicate edge slot.
            row[2] = 4; row[3] = 4; row[4] = 4; row[13] = 3; row[21] = 1; row[22] = 1;
            projection = row.ToArray();
            projection[5] = 0;
            writer.AppendSecret(projection, row, new ConfidentialJournalRoute(domain, policy, sender, memory, 1));
            var fourth = writer.Flush();
            // Ordinal two is not an explicit dependency of event four, but
            // it is part of the same encrypted range and must be authorized.
            var missingRangePermission = access with { AuthorizeOrdinal = ordinal => ordinal != 2 };
            var deniedGroup = new ConfidentialMediumVectorArchive(source, fourth, streamedHeads,
                streamedPin, missingRangePermission, Invoke, 8, recordsPerSegment: 4);
            recordDecodes = 0;
            calls = device.Calls + authority.Calls;
            Assert.Throws<UnauthorizedAccessException>(() => deniedGroup.Extend(4, sender));
            Assert.Equal(0, recordDecodes);
            Assert.Equal(calls + 2, device.Calls + authority.Calls); // source row only
            Assert.Null(streamedHeads.ReadNext(streamedPin));

            var nextGroup = new ConfidentialMediumVectorArchive(source, fourth, streamedHeads,
                streamedPin, access, Invoke, 8, recordsPerSegment: 4);
            recordDecodes = 0;
            calls = device.Calls + authority.Calls;
            var fourthPin = nextGroup.Extend(4, sender);
            Assert.Equal(3, recordDecodes); // one scan of the three-record range
            Assert.Equal(calls + 4, device.Calls + authority.Calls); // source + one vector envelope
            Assert.Equal(2UL, fourthPin.Generation);
            using var fourthVector = nextGroup.Read(4);
            Assert.Equal(1, fourthVector.Count);
            Assert.Equal(1UL, fourthVector.Cells[0]);
            Assert.Equal(4UL, fourthVector.Cells[1]);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ProtectedNativeProjectionUsesGuardedPredecessorsAndFixedWorkspaces()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        var runtime = NativeRuntime.Value;
        ulong Invoke(string entry, ReadOnlySpan<ulong> args)
        {
            return runtime.Image.Invoke(runtime.AuthorityEntries[entry], args);
        }
        Guid session = Guid.NewGuid();
        var memory = ConfidentialPlaintextMemory.Guarded;
        using var root = new ConfidentialVectorLanes(session, 8, memory);
        root.WritableCells[0] = 1; root.WritableCells[1] = 1; root.Seal(1);
        using var remote = new ConfidentialVectorLanes(session, 8, memory);
        remote.WritableCells[0] = ulong.MaxValue; remote.WritableCells[1] = 9; remote.Seal(1);
        using var rowOwner = new ConfidentialPlaintextBuffer(39 * 8, memory);
        {
            var row = MemoryMarshal.Cast<byte, ulong>(rowOwner.Span);
            row.Clear();
            row[1] = 1; row[2] = 2; row[3] = 10; row[4] = 3;
            row[13] = 1; row[21] = 2;
        }
        rowOwner.SealReadOnly();
        ConfidentialVectorLanes?[] parents = [root, null, null, remote, null];
        ConfidentialVectorLanes Project(int capacity = 8) =>
            ConfidentialMediumVectorProjector.Project(Invoke, session,
                MemoryMarshal.Cast<byte, ulong>(rowOwner.ReadOnlySpan), parents, capacity, memory);
        using var actual = Project();
        Assert.Equal(2, actual.Count);
        Assert.Equal(1UL, actual.Cells[0]);
        Assert.Equal(2UL, actual.Cells[1]);
        Assert.Equal(ulong.MaxValue, actual.Cells[2]);
        Assert.Equal(9UL, actual.Cells[3]);
        foreach (ulong cell in actual.Cells[4..]) Assert.Equal(0UL, cell);
        Assert.Throws<InvalidOperationException>(() => { _ = actual.WritableCells.Length; });
        Assert.Throws<InvalidDataException>(() => Project(4));
        parents[3] = null;
        Assert.Throws<InvalidDataException>(() => Project());
        parents[3] = remote;
        using var future = new ConfidentialVectorLanes(session, 8, memory);
        future.WritableCells[0] = 1; future.WritableCells[1] = 2; future.Seal(1);
        parents[3] = future;
        Assert.Throws<InvalidDataException>(() => Project());
        Assert.Equal(1UL, root.Cells[1]);
        Assert.Equal(9UL, remote.Cells[1]);
    }

    [Fact]
    public void ProtectedNativeVectorsHideCodecAndLaneCountInFixedCiphertextExtent()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return;
        var runtime = NativeRuntime.Value;
        ulong Invoke(string entry, ReadOnlySpan<ulong> args)
        {
            return runtime.Image.Invoke(runtime.AuthorityEntries[entry], args);
        }
        var memory = ConfidentialPlaintextMemory.Guarded;
        Guid source = Guid.NewGuid(), archive = Guid.NewGuid(), domain = Guid.NewGuid();
        byte[] order = System.Security.Cryptography.SHA256.HashData("admitted source order"u8);
        var policy = new ConfidentialProtectionContext(new byte[32], ConfidentialProtectionProfile.SoftwareDual,
            new(Enumerable.Repeat((byte)1, 1184).ToArray()), new(Enumerable.Repeat((byte)2, 1184).ToArray()));
        using var small = new ConfidentialVectorLanes(source, 128, memory);
        small.WritableCells[0] = ulong.MaxValue; small.WritableCells[1] = ulong.MaxValue;
        small.Seal(1);
        using var dense = new ConfidentialVectorLanes(source, 128, memory);
        for (int i = 0; i < 128; i++)
        {
            dense.WritableCells[i * 2] = (ulong)i;
            dense.WritableCells[i * 2 + 1] = 1;
        }
        dense.Seal(128);
        var sender = new VectorTestSender();
        var a = ConfidentialVectorBlock.Seal(Invoke, small, archive, domain, 1, order, policy, sender);
        var b = ConfidentialVectorBlock.Seal(Invoke, dense, archive, domain, 2, order, policy, sender);
        Assert.Equal(JournalStorageKind.Confidential, a.Reference.Kind);
        Assert.Equal(a.Bytes.Length, b.Bytes.Length);
        Assert.NotEqual(a.Reference.Digest, b.Reference.Digest);
        var device = new VectorTestReceiver();
        var authority = new VectorTestReceiver();
        using var opened = ConfidentialVectorBlock.Open(Invoke, a, a.Reference, source, archive, domain, 1,
            128, order, policy, device, authority, (_, _) => true, memory);
        Assert.Equal(1, opened.Count);
        Assert.True(small.Cells.SequenceEqual(opened.Cells));
        using var openedDense = ConfidentialVectorBlock.Open(Invoke, b, b.Reference, source, archive, domain, 2,
            128, order, policy, device, authority, (_, _) => true, memory);
        Assert.Equal(128, openedDense.Count);
        Assert.True(dense.Cells.SequenceEqual(openedDense.Cells));
        Assert.Throws<InvalidOperationException>(() => { _ = opened.WritableCells.Length; });
        Assert.Throws<ArgumentException>(() => new ConfidentialVectorLanes(source, 128, ConfidentialPlaintextMemory.Managed));
        int calls = device.Calls + authority.Calls;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            ConfidentialVectorBlock.Open(Invoke, a, a.Reference, source, archive, domain, 1, 128,
                order, policy, device, authority, (_, _) => false, memory));
        Assert.Equal(calls, device.Calls + authority.Calls);
        Assert.ThrowsAny<Exception>(() => ConfidentialVectorBlock.Open(Invoke, a, a.Reference, source,
            archive, domain, 2, 128, order, policy, device, authority, (_, _) => true, memory));
        Assert.Equal(calls, device.Calls + authority.Calls);
        Assert.ThrowsAny<Exception>(() => ConfidentialVectorBlock.Open(Invoke, a, a.Reference, Guid.NewGuid(),
            archive, domain, 1, 128, order, policy, device, authority, (_, _) => true, memory));
        Assert.Equal(calls, device.Calls + authority.Calls);
    }

    [Fact]
    public void NativeHistoricalVectorProjectionPreservesAllFiveCausalEdges()
    {
        var runtime = NativeRuntime.Value;
        ulong Invoke(string entry, ReadOnlySpan<ulong> args)
        {
            return runtime.Image.Invoke(runtime.AuthorityEntries[entry], args);
        }
        Guid session = Guid.NewGuid();
        var zero = PortableVectorClock.Empty(session);
        var local = zero.Tick(1);
        var wait = zero.Tick(2);
        var closed = zero.Tick(3);
        var effectA = zero.Tick(ulong.MaxValue);
        var effectB = zero.Tick(5);
        PortableVectorClock?[] parents = [local, wait, closed, effectA, effectB];
        ulong[] row = new ulong[39];
        row[1] = 1; row[2] = 2; row[3] = 2; row[4] = 6;
        int[] fields = [13, 12, 14, 21, 22];
        for (int i = 0; i < fields.Length; i++) row[fields[i]] = (ulong)i + 1;
        var expected = PortableVectorClock.Commit(new(new(session, 1), 2), parents.OfType<PortableVectorClock>());
        var actual = NativeMediumVectorProjector.Project(Invoke, session, row, parents);
        Assert.Equal(expected.Components.ToArray(), actual.Components.ToArray());
        Assert.Equal(5, actual.Components.Length);
        ulong[] original = row.ToArray();
        // Missing and cross-session dependencies cannot be silently ignored.
        parents[2] = null;
        Assert.Throws<InvalidDataException>(() => NativeMediumVectorProjector.Project(Invoke, session, row, parents));
        parents[2] = PortableVectorClock.Empty(Guid.NewGuid()).Tick(3);
        Assert.Throws<InvalidDataException>(() => NativeMediumVectorProjector.Project(Invoke, session, row, parents));
        parents[2] = closed;
        // A remote dependency claiming an impossible future local tick.
        parents[4] = effectB.Tick(1).Tick(1);
        Assert.Throws<InvalidDataException>(() => NativeMediumVectorProjector.Project(Invoke, session, row, parents));
        parents[4] = effectB;
        Assert.Equal(original, row);
        ulong[] root = new ulong[39];
        root[1] = ulong.MaxValue; root[2] = 1; root[3] = 1; root[4] = 1;
        Assert.Equal(effectA.Components.ToArray(),
            NativeMediumVectorProjector.Project(Invoke, session, root, new PortableVectorClock?[5]).Components.ToArray());
    }

    [Fact]
    public void NativeMediumProjectionBorrowsValidatedSeedAcrossEveryEdgeSlot()
    {
        var runtime = NativeRuntime.Value;
        ulong Invoke(string entry, ReadOnlySpan<ulong> args) =>
            runtime.Image.Invoke(runtime.AuthorityEntries[entry], args);
        Guid session = Guid.NewGuid();
        var zero = PortableVectorClock.Empty(session);
        var dense = zero;
        for (ulong i = 1; i <= 96; ++i) dense = dense.Tick(i * 3);
        dense = dense.Tick(ulong.MaxValue);
        var local = dense.Tick(1);
        int[] fields = [13, 12, 14, 21, 22];
        // All 32 combinations of the five evidence slots. A local
        // predecessor determines whether this is a first or later tick.
        for (int mask = 0; mask < 32; ++mask)
        {
            ulong sequence = (mask & 1) != 0 ? 2UL : 1UL;
            ulong[] row = new ulong[39];
            row[1] = 1; row[2] = sequence; row[3] = 2; row[4] = 6;
            PortableVectorClock?[] parents = new PortableVectorClock?[5];
            for (int i = 0; i < fields.Length; ++i)
            {
                if ((mask & (1 << i)) == 0) continue;
                row[fields[i]] = (ulong)i + 1;
                parents[i] = i == 0 ? local : dense.Tick((ulong)(1000 + i));
            }
            var expected = PortableVectorClock.Commit(new(new(session, 1), sequence),
                parents.OfType<PortableVectorClock>());
            var actual = NativeMediumVectorProjector.Project(Invoke, session, row, parents);
            Assert.Equal(expected.Components.ToArray(), actual.Components.ToArray());
        }
    }

    [Fact]
    public void NativeVectorSegmentStreamsExactManagedRecords()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int bytes) { nint p = Marshal.AllocHGlobal(bytes); buffers.Add(p); return p; }
        try
        {
            Guid session = Guid.NewGuid();
            nint identity = Alloc(16), a = Alloc(4096), b = Alloc(4096), encoded = Alloc(4096), work = Alloc(4096);
            Marshal.Copy(session.ToByteArray(), 0, identity, 16);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            var empty = PortableVectorClock.Empty(session);
            var dense = empty;
            for (ulong i = 0; i < 128; i++) dense = dense.Tick(i);
            PortableVectorClock[] values = [dense, dense.Tick(0), dense.Tick(1), empty.Tick(7), empty.Tick(8)];
            byte[] expected = PortableVectorClock.Segment.Encode(session, 127, values);
            long[] Cells(PortableVectorClock clock)
            {
                var cells = new long[clock.Components.Length * 2];
                int index = 0;
                foreach (var lane in clock.Components)
                {
                    cells[index++] = unchecked((long)lane.Dimension);
                    cells[index++] = unchecked((long)lane.Counter);
                }
                return cells;
            }
            string count = values.Length.ToString();
            int offset = checked((int)Invoke("TemporalTypedVectorSegmentHeaderWrite", Address(identity), "127", count, Address(encoded), "4096"));
            Assert.True(offset > 0);
            nint previous = 0, current = a;
            int previousCount = 0;
            string[] Previous() => previous == 0 ? ["0", "0", "0"] : [Address(previous), "512", previousCount.ToString()];
            foreach (var value in values)
            {
                long[] cells = Cells(value);
                Marshal.Copy(cells, 0, current, cells.Length);
                long written = Invoke("TemporalTypedVectorSegmentRecordWrite", [.. Previous(), Address(current), "512",
                    value.Components.Length.ToString(), Address(identity), Address(encoded + offset), (4096 - offset).ToString(), Address(work), "4096"]);
                Assert.True(written > 0);
                offset += checked((int)written);
                previous = current; previousCount = value.Components.Length;
                current = current == a ? b : a;
            }
            byte[] actual = new byte[offset];
            Marshal.Copy(encoded, actual, 0, actual.Length);
            Assert.Equal(expected, actual);
            // The production host adapter must produce the identical
            // bytes with the same per-segment budget and no recoding.
            ulong CallEntry(string entry, ReadOnlySpan<ulong> args) =>
                unchecked((ulong)Invoke(entry, args.ToArray().Select(x => $"0x{x:X16}").ToArray()));
            string stagingPath = Directory.CreateTempSubdirectory("ubytec-vector-staging-").FullName;
            try
            {
                foreach (var access in new[] { JournalStorageAccess.Buffered, JournalStorageAccess.Mapped })
                {
                    using var nativeWriter = new NativeVectorSegmentWriter(CallEntry, session, 127, expected.Length, access, stagingPath);
                    foreach (var value in values) Assert.True(nativeWriter.TryAppend(value));
                    Assert.False(nativeWriter.TryAppend(dense));
                    Assert.Equal(values.Length, nativeWriter.Count);
                    Assert.Equal(expected, nativeWriter.Seal());
                }
                Assert.Empty(Directory.EnumerateFiles(stagingPath));
            }
            finally { Directory.Delete(stagingPath, recursive: true); }
            int length = offset;
            offset = checked((int)Invoke("TemporalTypedVectorSegmentHeaderRead", Address(encoded), length.ToString(), Address(identity), "127", count));
            Assert.True(offset > 0);
            previous = 0; previousCount = 0; current = a;
            for (int i = 0; i < values.Length; i++)
            {
                long finish = Invoke("TemporalTypedVectorSegmentRecordEnd", Address(encoded), length.ToString(), offset.ToString(), i.ToString(), count);
                Assert.True(finish > offset);
                long decoded = Invoke("TemporalTypedVectorSegmentRecordRead", Address(encoded), length.ToString(), offset.ToString(), i.ToString(), count,
                    Address(identity), Previous()[0], Previous()[1], Previous()[2], Address(current), "512", Address(work), "4096");
                Assert.Equal((long)values[i].Components.Length + 1, decoded);
                long[] cells = Cells(values[i]);
                for (int j = 0; j < cells.Length; j++) Assert.Equal(cells[j], Marshal.ReadInt64(current, j * 8));
                previous = current; previousCount = cells.Length / 2;
                current = current == a ? b : a;
                if (i == values.Length - 1)
                    Assert.Equal(0L, Invoke("TemporalTypedVectorSegmentRecordEnd", Address(encoded), (length + 1).ToString(), offset.ToString(), i.ToString(), count));
                offset = checked((int)finish);
            }
            Assert.Equal(length, offset);
            Assert.Equal(0L, Invoke("TemporalTypedVectorSegmentHeaderRead", Address(encoded), length.ToString(), Address(identity), "128", count));
            int start = checked((int)Invoke("TemporalTypedVectorSegmentHeaderRead", Address(encoded), length.ToString(), Address(identity), "127", count));
            // First record is full and cannot depend on an external basis.
            Assert.Equal(0L, Invoke("TemporalTypedVectorSegmentRecordRead", Address(encoded), length.ToString(), start.ToString(), "0", count,
                Address(identity), Address(b), "512", "1", Address(a), "512", Address(work), "4096"));
            Assert.Equal(0L, Invoke("TemporalTypedVectorSegmentRecordRead", Address(encoded), length.ToString(), start.ToString(), "0", count,
                Address(identity), "0", "0", "0", Address(a), "1", Address(work), "4096"));
            Marshal.WriteByte(encoded, start + 1, 1);
            Assert.Equal(0L, Invoke("TemporalTypedVectorSegmentRecordRead", Address(encoded), length.ToString(), start.ToString(), "0", count,
                Address(identity), "0", "0", "0", Address(a), "512", Address(work), "4096"));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeVectorDeltaFrameBindsExactManagedBasisAndOrdinals()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int bytes) { nint p = Marshal.AllocHGlobal(bytes); buffers.Add(p); return p; }
        try
        {
            Guid session = Guid.NewGuid();
            nint basis = Alloc(128), target = Alloc(128), output = Alloc(128), encoded = Alloc(256);
            nint identity = Alloc(16), staging = Alloc(256), scratch = Alloc(352);
            Marshal.Copy(session.ToByteArray(), 0, identity, 16);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            var empty = PortableVectorClock.Empty(session);
            var prior = empty.Tick(0).Tick(9);
            var next = empty.Tick(9).Tick(9).Tick(ulong.MaxValue);
            Marshal.Copy(new long[] { 0, 1, 9, 1 }, 0, basis, 4);
            Marshal.Copy(new long[] { 9, 2, -1, 1 }, 0, target, 4);
            const ulong first = 127, last = 16384;
            byte[] expected = next.EncodeDelta(prior, first, last, CausalDeltaMode.Signed);
            string[] args = [Address(basis), "16", "2", Address(target), "16", "2", "1", first.ToString(), last.ToString()];
            string[] work = [Address(staging), "256", Address(scratch), "352"];
            Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorDeltaFrameSize", args));
            Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorDeltaFrameEncode", [.. args, Address(identity), Address(encoded), "256", .. work]));
            byte[] actual = new byte[expected.Length];
            Marshal.Copy(encoded, actual, 0, actual.Length);
            Assert.Equal(expected, actual);
            string[] read = [Address(encoded), actual.Length.ToString(), Address(basis), "16", "2", "1", first.ToString(), last.ToString(), Address(identity), .. work];
            Assert.Equal(3L, Invoke("TemporalTypedVectorDeltaFrameReadSize", read));
            Assert.Equal(3L, Invoke("TemporalTypedVectorDeltaFrameDecode", [.. read, Address(output), "16"]));
            Assert.Equal(9L, Marshal.ReadInt64(output, 0));
            Assert.Equal(2L, Marshal.ReadInt64(output, 8));
            Assert.Equal(-1L, Marshal.ReadInt64(output, 16));
            Assert.Equal(1L, Marshal.ReadInt64(output, 24));
            void Reject()
            {
                Marshal.WriteInt64(output, 0, 987);
                Assert.Equal(0L, Invoke("TemporalTypedVectorDeltaFrameDecode", [.. read, Address(output), "16"]));
                Assert.Equal(987L, Marshal.ReadInt64(output));
            }
            Marshal.WriteInt64(basis, 8, 2);
            Reject();
            Marshal.WriteInt64(basis, 8, 1);
            // 21 + 1 + 3 = 25: first digest byte.
            Marshal.WriteByte(encoded, 25, (byte)(actual[25] ^ 1));
            Reject();
            Marshal.WriteByte(encoded, 25, actual[25]);
            Marshal.WriteByte(encoded, 21, 126);
            Reject();
            Marshal.WriteByte(encoded, 21, actual[21]);
            Marshal.WriteByte(identity, 0, (byte)(Marshal.ReadByte(identity) ^ 1));
            Reject();
            Marshal.Copy(session.ToByteArray(), 0, identity, 16);
            Assert.Equal(0L, Invoke("TemporalTypedVectorDeltaFrameDecode", [.. read, Address(staging), "16"]));
            Assert.Equal(0L, Invoke("TemporalTypedVectorDeltaFrameDecode", [.. read, Address(output), "2"]));
            Assert.Equal(3L, Invoke("TemporalTypedVectorDeltaFrameDecode", [.. read, Address(output), "16"]));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeVectorDeltaBodyMatchesManagedFullRangeZigZag()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int bytes) { nint p = Marshal.AllocHGlobal(bytes); buffers.Add(p); return p; }
        try
        {
            Guid session = Guid.NewGuid();
            nint basis = Alloc(128), target = Alloc(128), output = Alloc(128), encoded = Alloc(256);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long[] Cells(PortableVectorClock clock)
            {
                long[] cells = new long[clock.Components.Length * 2];
                int index = 0;
                foreach (var lane in clock.Components)
                {
                    cells[index++] = unchecked((long)lane.Dimension);
                    cells[index++] = unchecked((long)lane.Counter);
                }
                return cells;
            }
            var empty = PortableVectorClock.Empty(session);
            byte[] header = empty.Encode()[..20];
            var maximum = PortableVectorClock.Decode([.. header, 1, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 1], session);
            var mixed = maximum.Tick(ulong.MaxValue).Tick(5);
            foreach (var (prior, next, mode) in new[]
            {
                (empty, maximum, CausalDeltaMode.Monotonic),
                (empty, maximum, CausalDeltaMode.Signed),
                (maximum, empty, CausalDeltaMode.Signed),
                (mixed, empty.Tick(7), CausalDeltaMode.Signed),
                (mixed, mixed.Tick(5), CausalDeltaMode.Monotonic),
                (mixed, mixed, CausalDeltaMode.Monotonic)
            })
            {
                long[] left = Cells(prior), right = Cells(next);
                if (left.Length != 0) Marshal.Copy(left, 0, basis, left.Length);
                if (right.Length != 0) Marshal.Copy(right, 0, target, right.Length);
                string[] args = [Address(basis), "16", prior.Components.Length.ToString(), Address(target), "16", next.Components.Length.ToString(), ((int)mode).ToString()];
                // 21-byte header + two single-byte ordinals + 32-byte pin.
                byte[] expected = next.EncodeDelta(prior, 1, 2, mode)[55..];
                byte[] actual = new byte[expected.Length];
                Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorDeltaBodySize", args));
                Marshal.WriteByte(encoded, 0, 222);
                Assert.Equal(0L, Invoke("TemporalTypedVectorDeltaBodyEncode", [.. args, Address(encoded), (expected.Length - 1).ToString()]));
                Assert.Equal((byte)222, Marshal.ReadByte(encoded));
                Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorDeltaBodyEncode", [.. args, Address(encoded), "256"]));
                Marshal.Copy(encoded, actual, 0, actual.Length);
                Assert.Equal(expected, actual);
                string[] read = [Address(encoded), actual.Length.ToString(), Address(basis), "16", prior.Components.Length.ToString(), ((int)mode).ToString()];
                Assert.Equal((long)next.Components.Length + 1, Invoke("TemporalTypedVectorDeltaBodyReadSize", read));
                Assert.Equal((long)next.Components.Length + 1, Invoke("TemporalTypedVectorDeltaBodyDecode", [.. read, Address(output), "16"]));
                for (int i = 0; i < right.Length; i++)
                    Assert.Equal(right[i], Marshal.ReadInt64(output, i * 8));
                Marshal.WriteInt64(output, 0, 987);
                Assert.Equal(0L, Invoke("TemporalTypedVectorDeltaBodyDecode", Address(encoded), (actual.Length - 1).ToString(), Address(basis), "16", prior.Components.Length.ToString(), ((int)mode).ToString(), Address(output), "16"));
                Assert.Equal(987L, Marshal.ReadInt64(output));
            }
            Marshal.WriteInt64(basis, 0, 0);
            Marshal.WriteInt64(basis, 8, -1);
            Assert.Equal(0L, Invoke("TemporalTypedVectorDeltaBodySize", Address(basis), "16", "1", Address(target), "16", "0", "0"));
            foreach (byte[] bad in new[]
            {
                new byte[] { 1, 0, 0 }, new byte[] { 1, 0, 128, 0 },
                new byte[] { 2, 0, 2, 0, 2 }, new byte[] { 0, 1 },
                new byte[] { 1, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 3 },
                new byte[] { 1, 0, 2 } // add one to maximum
            })
            {
                Marshal.Copy(bad, 0, encoded, bad.Length);
                Marshal.WriteInt64(output, 0, 987);
                Assert.Equal(0L, Invoke("TemporalTypedVectorDeltaBodyDecode", Address(encoded), bad.Length.ToString(), Address(basis), "16", "1", "1", Address(output), "16"));
                Assert.Equal(987L, Marshal.ReadInt64(output));
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeAdaptiveVectorCodecMatchesAllManagedModes()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int bytes) { nint p = Marshal.AllocHGlobal(bytes); buffers.Add(p); return p; }
        try
        {
            Guid session = Guid.NewGuid();
            nint identity = Alloc(16), input = Alloc(4096), output = Alloc(4096), encoded = Alloc(4096);
            Marshal.Copy(session.ToByteArray(), 0, identity, 16);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            var empty = PortableVectorClock.Empty(session);
            var dense = empty;
            for (ulong i = 0; i < 128; i++) dense = dense.Tick(i);
            var bitmap = dense;
            for (int i = 0; i < 4096; i++) bitmap = bitmap.Tick(0);
            var narrow = empty.Tick(2).Tick(3).Tick(3).Tick(7);
            foreach (var value in new[] { empty, empty.Tick(0).Tick(ulong.MaxValue), dense, bitmap, narrow })
            {
                int count = value.Components.Length;
                long[] cells = new long[count * 2];
                int index = 0;
                foreach (var lane in value.Components)
                {
                    cells[index++] = unchecked((long)lane.Dimension);
                    cells[index++] = unchecked((long)lane.Counter);
                }
                Marshal.Copy(cells, 0, input, cells.Length);
                byte[] expected = value.EncodeAdaptive(), actual = new byte[expected.Length];
                string[] args = [Address(input), "512", count.ToString()];
                Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorAdaptivePlan", [.. args, "0"]));
                Assert.Equal((long)expected[20] + 1, Invoke("TemporalTypedVectorAdaptivePlan", [.. args, "1"]));
                Marshal.WriteByte(encoded, 0, 222);
                Assert.Equal(0L, Invoke("TemporalTypedVectorAdaptiveEncode", [.. args, Address(identity), Address(encoded), (expected.Length - 1).ToString()]));
                Assert.Equal((byte)222, Marshal.ReadByte(encoded));
                Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorAdaptiveEncode", [.. args, Address(identity), Address(encoded), "4096"]));
                Marshal.Copy(encoded, actual, 0, actual.Length);
                Assert.Equal(expected, actual);
                Assert.Equal((long)count + 1, Invoke("TemporalTypedVectorAdaptiveReadSize", Address(encoded), actual.Length.ToString(), Address(identity)));
                Assert.Equal((long)count + 1, Invoke("TemporalTypedVectorAdaptiveDecode", Address(encoded), actual.Length.ToString(), Address(identity), Address(output), "512"));
                for (int i = 0; i < cells.Length; i++)
                    Assert.Equal(cells[i], Marshal.ReadInt64(output, i * 8));
                Marshal.WriteInt64(output, 0, 987);
                Assert.Equal(0L, Invoke("TemporalTypedVectorAdaptiveDecode", Address(encoded), (actual.Length - 1).ToString(), Address(identity), Address(output), "512"));
                Assert.Equal(987L, Marshal.ReadInt64(output));
            }
            byte[] header = empty.EncodeAdaptive()[..20];
            foreach (byte[] bad in new[]
            {
                new byte[] { 255, 0 }, new byte[] { 0, 1, 0, 0 },
                new byte[] { 2, 8, 4, 1, 10 }, new byte[] { 2, 0, 1, 1, 129 },
                new byte[] { 1, 0, 1, 1, 0 }, new byte[] { 0, 0, 1 }
            })
            {
                byte[] malformed = [.. header, .. bad];
                Marshal.Copy(malformed, 0, encoded, malformed.Length);
                Marshal.WriteInt64(output, 0, 987);
                Assert.Equal(0L, Invoke("TemporalTypedVectorAdaptiveDecode", Address(encoded), malformed.Length.ToString(), Address(identity), Address(output), "512"));
                Assert.Equal(987L, Marshal.ReadInt64(output));
            }
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeSparseVectorCodecMatchesCanonicalManagedBytes()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int bytes) { nint p = Marshal.AllocHGlobal(bytes); buffers.Add(p); return p; }
        try
        {
            Guid session = Guid.NewGuid();
            nint identity = Alloc(16), input = Alloc(128), output = Alloc(128), encoded = Alloc(256);
            Marshal.Copy(session.ToByteArray(), 0, identity, 16);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            var empty = PortableVectorClock.Empty(session);
            byte[] header = empty.Encode()[..20];
            var maximum = PortableVectorClock.Decode([.. header, 1, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 1], session);
            foreach (var value in new[] { empty, empty.Tick(0), empty.Tick(127).Tick(128).Tick(ulong.MaxValue), maximum.Tick(ulong.MaxValue) })
            {
                int count = value.Components.Length;
                long[] cells = new long[16];
                int index = 0;
                foreach (var lane in value.Components)
                {
                    cells[index++] = unchecked((long)lane.Dimension);
                    cells[index++] = unchecked((long)lane.Counter);
                }
                Marshal.Copy(cells, 0, input, cells.Length);
                byte[] expected = value.Encode(), actual = new byte[expected.Length];
                string[] args = [Address(input), "16", count.ToString()];
                Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorSparseSize", args));
                Marshal.WriteByte(encoded, 0, 222);
                Assert.Equal(0L, Invoke("TemporalTypedVectorSparseEncode", [.. args, Address(identity), Address(encoded), (expected.Length - 1).ToString()]));
                Assert.Equal((byte)222, Marshal.ReadByte(encoded));
                Assert.Equal((long)expected.Length, Invoke("TemporalTypedVectorSparseEncode", [.. args, Address(identity), Address(encoded), "256"]));
                Marshal.Copy(encoded, actual, 0, actual.Length);
                Assert.Equal(expected, actual);
                Assert.Equal((long)count + 1, Invoke("TemporalTypedVectorSparseReadSize", Address(encoded), actual.Length.ToString(), Address(identity)));
                Assert.Equal((long)count + 1, Invoke("TemporalTypedVectorSparseDecode", Address(encoded), actual.Length.ToString(), Address(identity), Address(output), "16"));
                for (int i = 0; i < count * 2; i++)
                    Assert.Equal(cells[i], Marshal.ReadInt64(output, i * 8));
            }
            foreach (byte[] bad in new[]
            {
                new byte[] { 128, 0 }, new byte[] { 1, 0, 0 }, new byte[] { 2, 0, 1, 0, 1 },
                new byte[] { 0, 1 }, new byte[] { 1, 0, 128, 0 },
                new byte[] { 1, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 2 }
            })
            {
                byte[] malformed = [.. header, .. bad];
                Marshal.Copy(malformed, 0, encoded, malformed.Length);
                Marshal.WriteInt64(output, 0, 987);
                Assert.Equal(0L, Invoke("TemporalTypedVectorSparseDecode", Address(encoded), malformed.Length.ToString(), Address(identity), Address(output), "16"));
                Assert.Equal(987L, Marshal.ReadInt64(output));
            }
            byte[] valid = empty.Tick(1).Encode();
            Marshal.Copy(valid, 0, encoded, valid.Length);
            Assert.Equal(0L, Invoke("TemporalTypedVectorSparseDecode", Address(encoded), valid.Length.ToString(), Address(identity), Address(encoded), "16"));
            Assert.Equal(0L, Invoke("TemporalTypedVectorSparseDecode", Address(encoded), valid.Length.ToString(), Address(identity), Address(output), "1"));
            Marshal.WriteByte(identity, 0, (byte)(Marshal.ReadByte(identity) ^ 1));
            Assert.Equal(0L, Invoke("TemporalTypedVectorSparseReadSize", Address(encoded), valid.Length.ToString(), Address(identity)));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeMediumCompactAdaptiveDirectoryLearnsUnequalCycleIncrementsAcrossAffineRows()
    {
        const int extent = 4096, ownerExtent = 867 + 5 * 8;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), owner = Marshal.AllocHGlobal(ownerExtent * 8),
            row = Marshal.AllocHGlobal(39 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
            void Put(int i, ulong value) => Marshal.WriteInt64(row, i * 8, unchecked((long)value));
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(owner, i * 8));
            ulong[] heads = new ulong[4], ticks = new ulong[4];
            var history = new List<(ulong Context, ulong Tick)>();
            ulong Project(ulong context)
            {
                ulong ordinal = (ulong)history.Count + 1;
                for (int i = 0; i < 39; i++) Put(i, 0);
                Put(1, context); Put(2, ticks[context] + 1); Put(3, ordinal); Put(4, ordinal);
                Put(13, heads[context]);
                ulong result = Invoke("MediumCausalCompactProject", Addr(owner), ownerExtent, Addr(arena), extent, Addr(row), 39, Addr(scratch), 512);
                if (result != 0)
                {
                    heads[context] = ordinal; ticks[context]++;
                    history.Add((context, ticks[context]));
                }
                return result;
            }
            ulong Counter(ulong ordinal, ulong dimension) => Invoke("MediumCausalCompactCounter", Addr(owner), ownerExtent, Addr(arena), extent, ordinal, dimension, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("MediumCausalCompactAdaptiveInit", Addr(owner), ownerExtent, Addr(arena), extent, 8, 3));
            // First cycle has an affine A1,A2 interval, not two cold rows.
            for (int i = 0; i < 600; i++) Assert.NotEqual(0UL, Project(i % 3 == 2 ? 2UL : 1UL));
            Assert.Equal(3UL, Read(866));
            Assert.Equal(3UL + 512, Read(867 + 4));
            Assert.Equal(3UL + 32 + 512, Read(867 + 5 + 4));
            Assert.Equal(3UL + 64, Read(867 + 10 + 4));
            Assert.Equal(400UL, Counter(599, 1));
            Assert.Equal(200UL, Counter(600, 2));
            // Change to another pattern after the promoted segment.
            for (int i = 0; i < 300; i++) Assert.NotEqual(0UL, Project(i % 3 == 2 ? 1UL : 3UL));
            Assert.Equal(6UL, Read(866));
            Assert.Equal(2UL, Invoke("CausalHierarchyUsed", Addr(arena), extent));
            for (ulong i = 1; i <= (ulong)history.Count; i++)
            {
                var expected = history[(int)i - 1];
                for (ulong d = 1; d <= 3; d++) Assert.Equal(d == expected.Context ? expected.Tick : 0UL, Counter(i, d));
            }
            // Same promotion fits even at the three-row capacity limit.
            Assert.Equal(1UL, Invoke("MediumCausalCompactAdaptiveInit", Addr(owner), ownerExtent, Addr(arena), extent, 3, 3));
            Array.Clear(heads); Array.Clear(ticks); history.Clear();
            for (int i = 0; i < 90; i++) Assert.NotEqual(0UL, Project(i % 3 == 2 ? 2UL : 1UL));
            Assert.Equal(3UL, Read(866)); Assert.Equal(30UL, Counter(90, 2));
            Assert.Equal(0UL, Project(3));
            Assert.Equal(90UL, Read(2)); Assert.Equal(3UL, Read(866));
            Assert.Equal(2UL, Invoke("CausalHierarchyUsed", Addr(arena), extent));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(row); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeMediumCompactAdaptiveDirectoryLearnsAndChangesExactPeriods()
    {
        const int extent = 4096, ownerExtent = 867 + 5 * 10;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), owner = Marshal.AllocHGlobal(ownerExtent * 8),
            row = Marshal.AllocHGlobal(39 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
            void Put(int i, ulong value) => Marshal.WriteInt64(row, i * 8, unchecked((long)value));
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(owner, i * 8));
            ulong Used() => Invoke("CausalHierarchyUsed", Addr(arena), extent);
            ulong[] heads = new ulong[6], ticks = new ulong[6];
            var history = new List<(ulong Context, ulong Tick)>();
            ulong Project(ulong context)
            {
                ulong ordinal = (ulong)history.Count + 1;
                for (int i = 0; i < 39; i++) Put(i, 0);
                Put(1, context); Put(2, ticks[context] + 1); Put(3, ordinal); Put(4, ordinal);
                Put(13, heads[context]);
                ulong result = Invoke("MediumCausalCompactProject", Addr(owner), ownerExtent, Addr(arena), extent, Addr(row), 39, Addr(scratch), 512);
                if (result != 0)
                {
                    heads[context] = ordinal; ticks[context]++;
                    history.Add((context, ticks[context]));
                }
                return result;
            }
            ulong Counter(ulong ordinal, ulong dimension) => Invoke("MediumCausalCompactCounter", Addr(owner), ownerExtent, Addr(arena), extent, ordinal, dimension, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("MediumCausalCompactAdaptiveInit", Addr(owner), ownerExtent, Addr(arena), extent, 10, 3));
            for (int i = 0; i < 100; i++) Assert.NotEqual(0UL, Project(1));
            Assert.Equal(1UL, Read(866));
            for (int i = 0; i < 300; i++) Assert.NotEqual(0UL, Project((ulong)(i % 3 + 2)));
            Assert.Equal(4UL, Read(866)); Assert.Equal(3UL, Read(867 + 5 + 4));
            for (int i = 0; i < 200; i++) Assert.NotEqual(0UL, Project((ulong)(i % 2 + 1)));
            Assert.Equal(6UL, Read(866)); Assert.Equal(2UL, Read(867 + 4 * 5 + 4));
            Assert.Equal(2UL, Used());
            for (ulong i = 1; i <= (ulong)history.Count; i++)
            {
                var expected = history[(int)i - 1];
                for (ulong d = 1; d <= 4; d++) Assert.Equal(d == expected.Context ? expected.Tick : 0UL, Counter(i, d));
            }
            // Irregular tail and capacity failure preserve history.
            Assert.NotEqual(0UL, Project(5)); Assert.NotEqual(0UL, Project(4));
            Assert.NotEqual(0UL, Project(3)); Assert.NotEqual(0UL, Project(5));
            Assert.Equal(10UL, Read(866));
            Assert.Equal(0UL, Project(2));
            Assert.Equal(604UL, Read(2)); Assert.Equal(2UL, Used());
            Assert.NotEqual(0UL, Project(5)); // affine extension at capacity
            Assert.Equal(10UL, Read(866));
            Assert.Equal(3UL, Counter(605, 5));
            // Promotion may itself free capacity; incoming second cycle
            // need not reserve an extra descriptor before verification.
            Assert.Equal(1UL, Invoke("MediumCausalCompactAdaptiveInit", Addr(owner), ownerExtent, Addr(arena), extent, 3, 3));
            Array.Clear(heads); Array.Clear(ticks); history.Clear();
            for (int i = 0; i < 80; i++) Assert.NotEqual(0UL, Project((ulong)(i % 2 + 1)));
            Assert.Equal(2UL, Read(866)); Assert.Equal(40UL, Counter(80, 2));
            Assert.Equal(2UL, Used());
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(row); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeMediumCompactCausalPeriodicPhasesCompressInterleavedHistoryExactly()
    {
        const int extent = 4096, ownerExtent = 868 + 2 * 3 * 4;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), owner = Marshal.AllocHGlobal(ownerExtent * 8),
            row = Marshal.AllocHGlobal(39 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
            void Put(int i, ulong value) => Marshal.WriteInt64(row, i * 8, unchecked((long)value));
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(owner, i * 8));
            ulong Used() => Invoke("CausalHierarchyUsed", Addr(arena), extent);
            ulong Project(ulong ordinal, ulong context, ulong sequence, ulong prior, ulong remote = 0)
            {
                for (int i = 0; i < 39; i++) Put(i, 0);
                Put(1, context); Put(2, sequence); Put(3, ordinal); Put(4, ordinal);
                Put(13, prior); Put(12, remote);
                return Invoke("MediumCausalCompactProject", Addr(owner), ownerExtent, Addr(arena), extent, Addr(row), 39, Addr(scratch), 512);
            }
            ulong Counter(ulong ordinal, ulong dimension) => Invoke("MediumCausalCompactCounter", Addr(owner), ownerExtent, Addr(arena), extent, ordinal, dimension, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("MediumCausalCompactPeriodicInit", Addr(owner), ownerExtent, Addr(arena), extent, 2, 3, 3));
            for (ulong i = 1; i <= 300; i++) Assert.Equal(i, Project(i, (i - 1) % 3 + 1, (i - 1) / 3 + 1, i <= 3 ? 0 : i - 3));
            Assert.Equal(1UL, Read(866)); Assert.Equal(2UL, Used());
            Assert.Equal(301UL, Project(301, 1, 101, 298, 299));
            Assert.Equal(2UL, Read(866));
            ulong used = Used();
            Assert.Equal(302UL, Project(302, 2, 101, 299));
            Assert.Equal(303UL, Project(303, 3, 101, 300));
            Assert.Equal(304UL, Project(304, 1, 102, 301, 299));
            Assert.Equal(used, Used());
            // A changed base cannot repeat the current phase when the
            // segment directory is full. Provisional allocation rolls back.
            Assert.Equal(0UL, Project(305, 2, 102, 302, 304));
            Assert.Equal(304UL, Read(2)); Assert.Equal(2UL, Read(866)); Assert.Equal(used, Used());
            Assert.Equal(305UL, Project(305, 2, 102, 302));
            for (ulong i = 306; i <= 600; i++) Assert.Equal(i, Project(i, (i - 1) % 3 + 1, (i - 1) / 3 + 1, i - 3));
            Assert.Equal(2UL, Read(866)); Assert.Equal(used, Used());
            for (ulong i = 1; i <= 600; i++)
            {
                ulong context = (i - 1) % 3 + 1;
                for (ulong d = 1; d <= 3; d++)
                {
                    ulong expected = d == context ? (i - 1) / 3 + 1 : i >= 301 && context == 1 && d == 2 ? 100UL : 0UL;
                    Assert.Equal(expected, Counter(i, d));
                }
            }
            Assert.Equal(100UL, Invoke("MediumCausalCompactMeet", Addr(owner), ownerExtent, Addr(arena), extent, 301, 599, 2, Addr(scratch), 512));
            Assert.Equal(1UL, Invoke("MediumCausalCompactPeriodicInit", Addr(owner), ownerExtent, Addr(arena), extent, 2, 3, 3));
            Assert.Equal(0UL, Read(866)); Assert.Equal(2UL, Used()); Assert.Equal(0UL, Counter(600, 1));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(row); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeMediumCompactCausalIntervalsPreserveHistoryBeyondDescriptorCapacity()
    {
        const int extent = 4096, ownerExtent = 867 + 4 * 3;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), owner = Marshal.AllocHGlobal(ownerExtent * 8),
            row = Marshal.AllocHGlobal(39 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
            void Put(int i, ulong value) => Marshal.WriteInt64(row, i * 8, unchecked((long)value));
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(owner, i * 8));
            ulong Used() => Invoke("CausalHierarchyUsed", Addr(arena), extent);
            ulong Project(ulong ordinal, ulong context, ulong sequence, ulong prior, ulong remote = 0)
            {
                for (int i = 0; i < 39; i++) Put(i, 0);
                Put(1, context); Put(2, sequence); Put(3, ordinal); Put(4, ordinal);
                Put(13, prior); Put(12, remote);
                return Invoke("MediumCausalCompactProject", Addr(owner), ownerExtent, Addr(arena), extent, Addr(row), 39, Addr(scratch), 512);
            }
            ulong Counter(ulong ordinal, ulong dimension) => Invoke("MediumCausalCompactCounter", Addr(owner), ownerExtent, Addr(arena), extent, ordinal, dimension, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("MediumCausalCompactIntervalInit", Addr(owner), ownerExtent, Addr(arena), extent, 3, 3));
            for (ulong i = 1; i <= 1024; i++) Assert.Equal(i, Project(i, 1, i, i - 1));
            Assert.Equal(1UL, Read(866)); Assert.Equal(2UL, Used());
            Assert.Equal(1025UL, Project(1025, 2, 1, 0, 1000));
            ulong used = Used();
            for (ulong i = 1026; i <= 2048; i++) Assert.Equal(i, Project(i, 2, i - 1024, i - 1, 1000));
            Assert.Equal(2UL, Read(866)); Assert.Equal(used, Used());
            Assert.Equal(2049UL, Project(2049, 1, 1025, 1024, 2048));
            Assert.Equal(3UL, Read(866));
            used = Used();
            for (ulong i = 2050; i <= 2100; i++) Assert.Equal(i, Project(i, 1, i - 1024, i - 1));
            Assert.Equal(3UL, Read(866)); Assert.Equal(used, Used());
            for (ulong i = 1; i <= 2100; i++)
            {
                ulong a = i <= 1024 ? i : i <= 2048 ? 1000UL : i - 1024;
                ulong b = i <= 1024 ? 0UL : i <= 2048 ? i - 1024 : 1024UL;
                Assert.Equal(a, Counter(i, 1)); Assert.Equal(b, Counter(i, 2));
            }
            Assert.Equal(0UL, Project(2101, 3, 1, 0, 2100));
            Assert.Equal(2100UL, Read(2)); Assert.Equal(3UL, Read(866)); Assert.Equal(used, Used());
            Assert.Equal(2101UL, Project(2101, 1, 1077, 2100));
            Assert.Equal(3UL, Read(866)); Assert.Equal(used, Used());
            Assert.Equal(1077UL, Counter(2101, 1));
            Assert.Equal(1000UL, Invoke("MediumCausalCompactMeet", Addr(owner), ownerExtent, Addr(arena), extent, 2048, 2101, 1, Addr(scratch), 512));
            Assert.Equal(1024UL, Invoke("MediumCausalCompactMeet", Addr(owner), ownerExtent, Addr(arena), extent, 2048, 2101, 2, Addr(scratch), 512));
            Assert.Equal(1UL, Invoke("MediumCausalCompactIntervalInit", Addr(owner), ownerExtent, Addr(arena), extent, 3, 3));
            Assert.Equal(0UL, Read(866)); Assert.Equal(2UL, Used()); Assert.Equal(0UL, Counter(2101, 1));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(row); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeMediumCompactCausalCoalescesLocalTicksAndSealsOnlyRemoteResiduals()
    {
        const int extent = 4096, ownerExtent = 866 + 3 * 256;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), owner = Marshal.AllocHGlobal(ownerExtent * 8),
            row = Marshal.AllocHGlobal(39 * 8), scratch = Marshal.AllocHGlobal(512 * 8),
            control = Marshal.AllocHGlobal(20 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
            void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
            ulong Used() => Invoke("CausalHierarchyUsed", Addr(arena), extent);
            ulong Project(ulong ordinal, ulong context, ulong sequence, ulong prior, ulong remote = 0, ulong extra = 0)
            {
                for (int i = 0; i < 39; i++) Put(row, i, 0);
                Put(row, 1, context); Put(row, 2, sequence); Put(row, 3, ordinal); Put(row, 4, ordinal);
                Put(row, 13, prior); Put(row, 12, remote); Put(row, 14, extra);
                for (int i = 0; i < 20; i++) Put(control, i, 0);
                Put(control, 0, 5); Put(control, 1, ordinal); Put(control, 16, 1);
                Put(control, 17, Addr(row)); Put(control, 18, 1);
                return Invoke("MediumPagedCausalCompact", Addr(control), 20, 0, Addr(owner), ownerExtent, Addr(arena), extent, Addr(scratch), 512);
            }
            ulong Counter(ulong ordinal, ulong dimension) => Invoke("MediumCausalCompactCounter", Addr(owner), ownerExtent, Addr(arena), extent, ordinal, dimension, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("MediumCausalCompactInit", Addr(owner), ownerExtent, Addr(arena), extent, 256, 3));
            for (ulong i = 1; i <= 128; i++) Assert.Equal(i, Project(i, 1, i, i - 1));
            Assert.Equal(2UL, Used());
            for (ulong i = 1; i <= 128; i++) { Assert.Equal(i, Counter(i, 1)); Assert.Equal(0UL, Counter(i, 2)); }
            Assert.Equal(129UL, Project(129, 2, 1, 0, 128, 128));
            ulong sealedUsed = Used();
            Assert.True(sealedUsed > 2);
            for (ulong i = 130; i <= 200; i++) Assert.Equal(i, Project(i, 2, i - 128, i - 1, 128));
            Assert.Equal(sealedUsed, Used());
            Assert.Equal(128UL, Counter(200, 1)); Assert.Equal(72UL, Counter(200, 2));
            Assert.Equal(1UL, Counter(129, 2)); Assert.Equal(0UL, Counter(128, 2));
            Assert.Equal(0UL, Project(201, 1, 130, 128, 200));
            Assert.Equal(sealedUsed, Used());
            Assert.Equal(201UL, Project(201, 1, 129, 128, 200));
            Assert.Equal(129UL, Counter(201, 1)); Assert.Equal(72UL, Counter(201, 2));
            Assert.Equal(128UL, Invoke("MediumCausalCompactMeet", Addr(owner), ownerExtent, Addr(arena), extent, 200, 201, 1, Addr(scratch), 512));
            Assert.Equal(72UL, Invoke("MediumCausalCompactMeet", Addr(owner), ownerExtent, Addr(arena), extent, 200, 201, 2, Addr(scratch), 512));
            Assert.Equal(0UL, Invoke("MediumCausalCounter", Addr(owner), ownerExtent, Addr(arena), extent, 201, 1, Addr(scratch), 512));
            Assert.Equal(1UL, Invoke("MediumCausalCompactInit", Addr(owner), ownerExtent, Addr(arena), extent, 256, 3));
            Assert.Equal(2UL, Used()); Assert.Equal(0UL, Counter(201, 1));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(row); Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(control); }
    }

    [Fact]
    public void NativeMediumCausalOwnerProjectsResolvedEventsAndRollsBackRejectedHistory()
    {
        const int extent = 4096, ownerExtent = 882;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), owner = Marshal.AllocHGlobal(ownerExtent * 8),
            window = Marshal.AllocHGlobal(39 * 5 * 8), control = Marshal.AllocHGlobal(20 * 8),
            scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTyped" + name], args.AsSpan());
            void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            void Row(int index, ulong context, ulong sequence, ulong prior, ulong remote = 0)
            {
                for (int i = 0; i < 39; i++) Put(window, index * 39 + i, 0);
                Put(window, index * 39 + 1, context);
                Put(window, index * 39 + 2, sequence);
                Put(window, index * 39 + 3, (ulong)index + 1);
                Put(window, index * 39 + 4, (ulong)index + 1);
                Put(window, index * 39 + 13, prior);
                Put(window, index * 39 + 12, remote);
            }
            ulong Project(ulong index, ulong cells = 512) => Invoke("MediumPagedCausal", Addr(control), 20, index, Addr(owner), ownerExtent, Addr(arena), extent, Addr(scratch), cells);
            ulong Counter(ulong ordinal, ulong dimension) => Invoke("MediumCausalCounter", Addr(owner), ownerExtent, Addr(arena), extent, ordinal, dimension, Addr(scratch), 512);
            ulong Used() => Invoke("CausalHierarchyUsed", Addr(arena), extent);
            Assert.Equal(1UL, Invoke("MediumCausalOwnerInit", Addr(owner), ownerExtent, Addr(arena), extent, 16, 3));
            for (int i = 0; i < 20; i++) Put(control, i, 0);
            Put(control, 0, 5); Put(control, 1, 5); Put(control, 16, 1);
            Put(control, 17, Addr(window)); Put(control, 18, 5);
            Row(0, 1, 1, 0); Row(1, 2, 1, 0);
            Row(2, 1, 2, 1, 2); Row(3, 2, 2, 2, 3);
            Row(4, 1, 3, 3, 4);
            Assert.Equal(0UL, Project(1)); Assert.Equal(2UL, Used());
            for (ulong i = 0; i < 3; i++) Assert.NotEqual(0UL, Project(i));
            Assert.Equal(3UL, Read(owner, 2));
            Assert.Equal(1UL, Counter(1, 1)); Assert.Equal(0UL, Counter(1, 2));
            Assert.Equal(2UL, Counter(3, 1)); Assert.Equal(1UL, Counter(3, 2));
            ulong used = Used();
            // The local predecessor is valid, but the remote edge
            // refers to the current ordinal and must be rejected.
            Row(3, 2, 2, 2, 4);
            Assert.Equal(0UL, Project(3)); Assert.Equal(used, Used()); Assert.Equal(3UL, Read(owner, 2));
            Row(3, 2, 2, 2, 3);
            Assert.NotEqual(0UL, Project(3)); Assert.NotEqual(0UL, Project(4));
            Assert.Equal(3UL, Counter(5, 1)); Assert.Equal(2UL, Counter(5, 2));
            Assert.Equal(1UL, Counter(2, 2)); Assert.Equal(0UL, Counter(2, 1));
            Assert.Equal(2UL, Invoke("MediumCausalMeet", Addr(owner), ownerExtent, Addr(arena), extent, 3, 5, 1, Addr(scratch), 512));
            Assert.Equal(1UL, Invoke("MediumCausalMeet", Addr(owner), ownerExtent, Addr(arena), extent, 3, 5, 2, Addr(scratch), 512));
            Assert.Equal(5UL, Read(control, 0)); Assert.Equal(5UL, Read(control, 1));
            Assert.Equal(1UL, Read(control, 16)); Assert.Equal(5UL, Read(control, 18));
            Assert.Equal(1UL, Invoke("MediumCausalOwnerInit", Addr(owner), ownerExtent, Addr(arena), extent, 16, 3));
            Assert.Equal(0UL, Read(owner, 2)); Assert.Equal(2UL, Used());
            Assert.Equal(0UL, Counter(5, 1));
            Assert.Equal(0UL, Read(owner, 4)); Assert.Equal(0UL, Read(owner, 38 + 3));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(owner); Marshal.FreeHGlobal(window); Marshal.FreeHGlobal(control); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalTopologySharedMeetCatalogReusesPlansWithoutSharingLocalProfiles()
    {
        const int extent = 16384;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), catalog = Marshal.AllocHGlobal(34 * 8),
            input = Marshal.AllocHGlobal(16 * 8), scratch = Marshal.AllocHGlobal(128 * 8),
            first = Marshal.AllocHGlobal(95 * 8), second = Marshal.AllocHGlobal(95 * 8),
            shared = Marshal.AllocHGlobal(733 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Append(ulong origin, ulong factor, ulong spacing, ulong value, bool dense = false)
            {
                for (int i = 0; i < 4; i++)
                {
                    ulong lo = origin + (dense ? 0UL : (ulong)i * spacing * factor);
                    Write(i * 4, lo);
                    Write(i * 4 + 1, dense ? origin + 12 * factor : lo);
                    Write(i * 4 + 2, factor);
                    Write(i * 4 + 3, value + (ulong)i);
                }
                ulong root = Invoke("TopologyMemoAppend", Addr(arena), extent, 0, Addr(input), 16, 4, Addr(catalog), 34, Addr(scratch), 128);
                Assert.NotEqual(0UL, root);
                return root;
            }
            ulong Query(nint local, ulong lhs, ulong rhs, ulong d)
            {
                ulong expected = Invoke("HierarchyMeetCounter", Addr(arena), extent, lhs, rhs, d, Addr(scratch), 128);
                ulong actual = Invoke("TopologyMeetAdaptiveSharedCounter", Addr(arena), extent, lhs, rhs, d, Addr(local), 95, Addr(scratch), 128, Addr(shared), 733);
                Assert.Equal(expected, actual);
                return actual;
            }
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            Assert.Equal(1UL, Invoke("TopologyMeetSharedInit", Addr(shared), 733));
            Assert.Equal(1UL, Invoke("TopologyMeetAdaptiveInit", Addr(first), 95, 1));
            Assert.Equal(1UL, Invoke("TopologyMeetAdaptiveInit", Addr(second), 95, 2));
            ulong lhs = Append(100, 1, 4, 10), rhs = Append(100, 1, 6, 20);
            ulong a = Append(1000, 7, 4, 30), b = Append(1000, 7, 6, 40);
            ulong used = Invoke("HierarchyUsed", Addr(arena), extent);
            Assert.Equal(10UL, Query(first, lhs, rhs, 100));
            Assert.Equal(1UL, Read(shared, 2)); Assert.Equal(1UL, Read(shared, 3));
            Assert.Equal(30UL, Query(second, a, b, 1000));
            Assert.Equal(1UL, Read(second, 1)); Assert.Equal(0UL, Read(second, 4));
            Assert.Equal(0UL, Read(shared, 1));
            Assert.Equal(33UL, Query(second, a, b, 1084));
            Assert.Equal(1UL, Read(shared, 1)); Assert.Equal(1UL, Read(shared, 3));
            Assert.Equal(1UL, Read(second, 4)); Assert.Equal(2UL, Read(second, 1));
            Assert.Equal(1UL, Read(first, 1));
            Assert.Equal(used, Invoke("HierarchyUsed", Addr(arena), extent));
            ulong denseA = Append(0, 1, 1, 50, true), denseB = Append(0, 1, 1, 60, true);
            Assert.Equal(53UL, Query(first, denseA, denseB, 6));
            Assert.Equal(2UL, Read(first, 4));
            Assert.Equal(1UL, Invoke("TopologyMeetAdaptiveInit", Addr(first), 95, 1));
            Assert.Equal(53UL, Query(first, denseA, denseB, 6));
            Assert.Equal(2UL, Read(first, 4)); Assert.Equal(2UL, Read(shared, 1));
            Assert.Equal(2UL, Read(shared, 3));
            // Force replacement with distinct relative placements.
            for (ulong i = 1; i <= 8; i++)
            {
                ulong shifted = Append(100 + i, 1, 6, 20);
                Query(first, lhs, shifted, 112);
            }
            Assert.True(Read(shared, 4) > 0);
            ulong hits = Read(shared, 1), publications = Read(shared, 3);
            // The context-local copy survives eviction and index reset.
            Assert.Equal(33UL, Query(second, a, b, 1084));
            Assert.Equal(hits, Read(shared, 1)); Assert.Equal(publications, Read(shared, 3));
            Assert.Equal(1UL, Invoke("TopologyMeetSharedInit", Addr(shared), 733));
            Assert.Equal(30UL, Query(second, a, b, 1000));
            Assert.Equal(0UL, Read(shared, 3));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(catalog); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(first); Marshal.FreeHGlobal(second); Marshal.FreeHGlobal(shared); }
    }

    [Fact]
    public void NativeCausalTopologyAdaptiveMeetPromotesOncePerNormalizedKey()
    {
        const int extent = 8192;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), catalog = Marshal.AllocHGlobal(34 * 8),
            input = Marshal.AllocHGlobal(16 * 8), scratch = Marshal.AllocHGlobal(128 * 8),
            adaptive = Marshal.AllocHGlobal(95 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(adaptive, i * 8));
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Append(ulong origin, ulong factor, ulong spacing, ulong value, bool dense = false, ulong root = 0)
            {
                for (int i = 0; i < 4; i++)
                {
                    ulong first = origin + (dense ? 0UL : (ulong)i * spacing * factor);
                    Write(i * 4, first);
                    Write(i * 4 + 1, dense ? origin + 12 * factor : first);
                    Write(i * 4 + 2, factor);
                    Write(i * 4 + 3, value + (ulong)i);
                }
                ulong next = Invoke("TopologyMemoAppend", Addr(arena), extent, root, Addr(input), 16, 4, Addr(catalog), 34, Addr(scratch), 128);
                Assert.NotEqual(0UL, next);
                return next;
            }
            ulong Query(ulong lhs, ulong rhs, ulong d)
            {
                ulong expected = Invoke("HierarchyMeetCounter", Addr(arena), extent, lhs, rhs, d, Addr(scratch), 128);
                ulong actual = Invoke("TopologyMeetAdaptiveCounter", Addr(arena), extent, lhs, rhs, d, Addr(adaptive), 95, Addr(scratch), 128);
                Assert.Equal(expected, actual);
                return actual;
            }
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            Assert.Equal(1UL, Invoke("TopologyMeetAdaptiveInit", Addr(adaptive), 95, 3));
            ulong lhs = Append(100, 1, 4, 10), rhs = Append(100, 1, 6, 20);
            ulong a = Append(1000, 7, 4, 30), b = Append(1000, 7, 6, 40);
            ulong used = Invoke("HierarchyUsed", Addr(arena), extent);
            Assert.Equal(10UL, Query(lhs, rhs, 100));
            Assert.Equal(1UL, Read(1)); Assert.Equal(0UL, Read(2)); Assert.Equal(0UL, Read(4));
            Assert.Equal(30UL, Query(a, b, 1000));
            Assert.Equal(2UL, Read(1)); Assert.Equal(0UL, Read(2));
            Assert.Equal(13UL, Query(lhs, rhs, 112));
            Assert.Equal(3UL, Read(1)); Assert.Equal(1UL, Read(2)); Assert.Equal(1UL, Read(4));
            Assert.Equal(2UL, Read(11));
            for (ulong d = 990; d < 1140; d++) Query(a, b, d);
            Assert.Equal(3UL, Read(1)); Assert.Equal(1UL, Read(2));
            Assert.Equal(used, Invoke("HierarchyUsed", Addr(arena), extent));
            // An unsupported forest does not evict a prepared leaf key.
            ulong forest = Append(200, 1, 4, 70, root: lhs);
            Query(forest, rhs, 100);
            Assert.Equal(1UL, Read(4)); Assert.Equal(3UL, Read(1));
            // Changed relative placement resets the resident key.
            ulong shifted = Append(101, 1, 6, 20);
            for (int i = 0; i < 3; i++) Assert.Equal(0UL, Query(lhs, shifted, 112));
            Assert.Equal(1UL, Read(4)); Assert.Equal(0UL, Read(11));
            ulong denseA = Append(0, 1, 1, 50, true), denseB = Append(0, 1, 1, 60, true);
            for (int i = 0; i < 12; i++) Assert.Equal(53UL, Query(denseA, denseB, 6));
            Assert.Equal(3UL, Read(1)); Assert.Equal(1UL, Read(2)); Assert.Equal(2UL, Read(4));
            // The one-entry handle can learn a different key again.
            Assert.Equal(10UL, Query(lhs, rhs, 100));
            Assert.Equal(1UL, Read(1)); Assert.Equal(0UL, Read(2)); Assert.Equal(0UL, Read(4));
            Assert.Equal(1UL, Invoke("TopologyMeetAdaptiveInit", Addr(adaptive), 95, 1));
            Assert.Equal(10UL, Query(lhs, rhs, 100));
            Assert.Equal(1UL, Read(2)); Assert.Equal(1UL, Read(4));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            Assert.Equal(33UL, Query(a, b, 1084));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(catalog); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(adaptive); }
    }

    [Fact]
    public void NativeCausalTopologyPreparedMeetReusesSparseIntersectionsAcrossPlacements()
    {
        const int extent = 8192;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), catalog = Marshal.AllocHGlobal(34 * 8),
            input = Marshal.AllocHGlobal(16 * 8), scratch = Marshal.AllocHGlobal(128 * 8),
            prepared = Marshal.AllocHGlobal(91 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Append(ulong origin, ulong factor, ulong spacing, ulong value, bool dense = false)
            {
                for (int i = 0; i < 4; i++)
                {
                    ulong first = origin + (dense ? 0UL : (ulong)i * spacing * factor);
                    Write(i * 4, first);
                    Write(i * 4 + 1, dense ? origin + 12 * factor : first);
                    Write(i * 4 + 2, factor);
                    Write(i * 4 + 3, value + (ulong)i);
                }
                ulong root = Invoke("TopologyMemoAppend", Addr(arena), extent, 0, Addr(input), 16, 4, Addr(catalog), 34, Addr(scratch), 128);
                Assert.NotEqual(0UL, root);
                return root;
            }
            ulong Prepare(ulong lhs, ulong rhs) =>
                Invoke("TopologyMeetPrepare", Addr(arena), extent, lhs, rhs, Addr(prepared), 91);
            ulong Meet(ulong lhs, ulong rhs, ulong d) =>
                Invoke("TopologyMeetPreparedCounter", Addr(arena), extent, lhs, rhs, d, Addr(prepared), 91, Addr(scratch), 128);
            ulong Counter(ulong root, ulong d) =>
                Invoke("HierarchyCounter", Addr(arena), extent, root, d, Addr(scratch), 128);
            void Check(ulong lhs, ulong rhs, ulong end)
            {
                for (ulong d = 0; d < end; d++)
                    Assert.Equal(Math.Min(Counter(lhs, d), Counter(rhs, d)), Meet(lhs, rhs, d));
            }
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            ulong lhs = Append(100, 1, 4, 10), rhs = Append(100, 1, 6, 20);
            ulong used = Invoke("HierarchyUsed", Addr(arena), extent);
            Assert.Equal(1UL, Prepare(lhs, rhs));
            Assert.Equal(2UL, Read(prepared, 7));
            Assert.Equal(used, Invoke("HierarchyUsed", Addr(arena), extent));
            Check(lhs, rhs, 125);
            ulong a = Append(1000, 7, 4, 30), b = Append(1000, 7, 6, 40);
            Check(a, b, 1140);
            Assert.Equal(30UL, Meet(a, b, 1000));
            Assert.Equal(33UL, Meet(a, b, 1084));
            ulong shifted = Append(101, 1, 6, 20);
            Check(lhs, shifted, 125); // key mismatch uses fallback
            Assert.Equal(1UL, Prepare(lhs, shifted));
            Assert.Equal(0UL, Read(prepared, 7));
            Check(lhs, shifted, 125);
            ulong denseA = Append(0, 1, 1, 50, true), denseB = Append(0, 1, 1, 60, true);
            Assert.Equal(2UL, Prepare(denseA, denseB));
            Check(denseA, denseB, 20);
            Assert.Equal(53UL, Meet(denseA, denseB, 6));
            Assert.Equal(1UL, Prepare(lhs, rhs));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            Check(lhs, rhs, 125);
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(catalog); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(prepared); }
    }

    [Fact]
    public void NativeCausalHierarchyMeetSharesAlignedDagGeometryAndPreservesIndependentMaxima()
    {
        const int extent = 8192;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), catalog = Marshal.AllocHGlobal(34 * 8),
            input = Marshal.AllocHGlobal(16 * 8), scratch = Marshal.AllocHGlobal(128 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Read(nint p, ulong i) => unchecked((ulong)Marshal.ReadInt64(p, checked((int)i * 8)));
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Append(ulong root, ulong origin, bool high)
            {
                for (int i = 0; i < 4; i++)
                {
                    Write(i * 4, origin + (ulong)(i * 3));
                    Write(i * 4 + 1, origin + (ulong)(i * 3 + 12));
                    Write(i * 4 + 2, 3);
                    Write(i * 4 + 3, high ? 100UL - (ulong)i : 2UL + (ulong)i);
                }
                ulong next = Invoke("TopologyMemoAppend", Addr(arena), extent, root, Addr(input), 16, 4, Addr(catalog), 34, Addr(scratch), 128);
                Assert.NotEqual(0UL, next);
                return next;
            }
            ulong Tree(ulong root) => Read(arena, root + 1);
            ulong Counter(ulong root, ulong d) => Invoke("HierarchyCounter", Addr(arena), extent, root, d, Addr(scratch), 128);
            ulong Meet(ulong lhs, ulong rhs, ulong d, ulong cells = 128) =>
                Invoke("HierarchyMeetCounter", Addr(arena), extent, lhs, rhs, d, Addr(scratch), cells);
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            ulong lhs = Append(Append(0, 100, true), 106, false);
            ulong rhs = Append(Append(0, 100, false), 106, true);
            Assert.Equal(6UL, Read(arena, Tree(lhs)));
            Assert.Equal(1UL, Invoke("TopologyDagAligned", Addr(arena), Tree(lhs), Tree(rhs)));
            // At 106 the left and right maxima come from different
            // children. Pairwise min of corresponding rows is wrong.
            Assert.Equal(100UL, Meet(lhs, rhs, 106));
            ulong shifted = Append(Append(0, 101, true), 107, false);
            ulong forest = Append(lhs, 200, true);
            for (ulong d = 0; d < 250; d++)
            {
                ulong expected = Math.Min(Counter(lhs, d), Counter(rhs, d));
                Assert.Equal(expected, Meet(lhs, rhs, d));
                Assert.Equal(expected, Meet(rhs, lhs, d));
                Assert.Equal(expected, Meet(lhs, rhs, d, 64));
                Assert.Equal(Math.Min(Counter(lhs, d), Counter(shifted, d)), Meet(lhs, shifted, d));
                Assert.Equal(Math.Min(Counter(forest, d), Counter(rhs, d)), Meet(forest, rhs, d));
                Assert.Equal(Counter(lhs, d), Meet(lhs, lhs, d));
                Assert.Equal(0UL, Meet(0, rhs, d));
                Assert.Equal(Math.Min(Counter(lhs, d), 3UL), Invoke("HierarchyCounterLimit", Addr(arena), extent, lhs, d, Addr(scratch), 128, 3));
            }
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            Assert.Equal(100UL, Meet(lhs, rhs, 106));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(catalog); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalTopologyDagInternsRelativeBranchesAcrossHistoricalPlacements()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), catalog = Marshal.AllocHGlobal(34 * 8),
            input = Marshal.AllocHGlobal(16 * 8), scratch = Marshal.AllocHGlobal(128 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Read(nint p, ulong i) => unchecked((ulong)Marshal.ReadInt64(p, checked((int)i * 8)));
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Append(ulong root, ulong origin, ulong factor, ulong value)
            {
                for (int i = 0; i < 4; i++)
                {
                    Write(i * 4, origin + factor * (ulong)(i * 3));
                    Write(i * 4 + 1, origin + factor * (ulong)(i * 3 + 6));
                    Write(i * 4 + 2, factor * 3);
                    Write(i * 4 + 3, value + (ulong)i);
                }
                ulong next = Invoke("TopologyMemoAppend", Addr(arena), extent, root, Addr(input), 16, 4, Addr(catalog), 34, Addr(scratch), 128);
                Assert.NotEqual(0UL, next);
                return next;
            }
            ulong Tree(ulong root) => Read(arena, root + 1);
            ulong Counter(ulong root, ulong d) => Invoke("HierarchyCounter", Addr(arena), extent, root, d, Addr(scratch), 128);
            ulong Expected(ulong d, ulong origin, ulong factor, ulong value)
            {
                if (d < origin || (d - origin) % factor != 0) return 0;
                ulong q = (d - origin) / factor, v = 0;
                for (ulong i = 0; i < 4; i++)
                    if (q >= i * 3 && q <= i * 3 + 6 && (q - i * 3) % 3 == 0) v = Math.Max(v, value + i);
                return v;
            }
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            ulong a = Append(0, 100, 1, 10), lhs = Append(a, 130, 1, 20);
            ulong b = Append(0, 1000, 7, 30), rhs = Append(b, 1210, 7, 40);
            Assert.Equal(1UL, Read(catalog, 0));
            Assert.Equal(1UL, Read(catalog, 17));
            Assert.Equal(6UL, Read(arena, Tree(lhs)));
            Assert.Equal(6UL, Read(arena, Tree(rhs)));
            Assert.Equal(Read(arena, Tree(lhs) + 9), Read(arena, Tree(rhs) + 9));
            Assert.NotEqual(Tree(lhs), Tree(rhs));
            ulong higher = Append(Append(lhs, 200, 1, 50), 230, 1, 60);
            Assert.Equal(6UL, Read(arena, Tree(higher)));
            Assert.Equal(2UL, Read(catalog, 17));
            ulong merged = Invoke("HierarchyJoin", Addr(arena), extent, lhs, rhs, Addr(scratch), 128) - 1;
            Assert.Equal(4UL, Invoke("HierarchyBlocks", Addr(arena), merged));
            for (ulong d = 0; d < 1400; d++)
            {
                ulong l = Math.Max(Expected(d, 100, 1, 10), Expected(d, 130, 1, 20));
                ulong rr = Math.Max(Expected(d, 1000, 7, 30), Expected(d, 1210, 7, 40));
                Assert.Equal(l, Counter(lhs, d));
                Assert.Equal(rr, Counter(rhs, d));
                Assert.Equal(Math.Max(l, rr), Counter(merged, d));
                Assert.Equal(Math.Max(l, Math.Max(Expected(d, 200, 1, 50), Expected(d, 230, 1, 60))), Counter(higher, d));
            }
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 34));
            Assert.Equal(20UL, Counter(lhs, 130));
            Assert.Equal(40UL, Counter(rhs, 1210));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(catalog); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalTopologyMemoSharesGeometryButNotValuesPlacementOrLeafIdentity()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), catalog = Marshal.AllocHGlobal(17 * 8),
            input = Marshal.AllocHGlobal(16 * 8), scratch = Marshal.AllocHGlobal(128 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Read(nint p, ulong i) => unchecked((ulong)Marshal.ReadInt64(p, checked((int)i * 8)));
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Append(ulong root, ulong origin, ulong factor, bool reverse)
            {
                ulong[] geometry = [0, 12, 3, 2, 14, 4, 5, 5, 1, 6, 18, 6];
                for (int i = 0; i < 4; i++)
                {
                    int j = reverse ? 3 - i : i;
                    Write(i * 4, origin + factor * geometry[j * 3]);
                    Write(i * 4 + 1, origin + factor * geometry[j * 3 + 1]);
                    Write(i * 4 + 2, factor * geometry[j * 3 + 2]);
                    Write(i * 4 + 3, (ulong)j + (reverse ? 20UL : 1UL));
                }
                return Invoke("TopologyMemoAppend", Addr(arena), extent, root, Addr(input), 16, 4, Addr(catalog), 17, Addr(scratch), 128);
            }
            ulong Counter(ulong root, ulong d) => Invoke("HierarchyCounter", Addr(arena), extent, root, d, Addr(scratch), 128);
            ulong Used() => Invoke("HierarchyUsed", Addr(arena), extent);
            ulong Tree(ulong root) => Read(arena, root + 1);
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 17));
            ulong lhs = Append(0, 100, 1, false);
            Assert.NotEqual(0UL, lhs);
            ulong used = Used();
            ulong rhs = Append(0, 1000, 7, true);
            Assert.NotEqual(0UL, rhs);
            Assert.Equal(1UL, Read(catalog, 0));
            Assert.Equal(5UL, Read(arena, Tree(lhs)));
            Assert.Equal(5UL, Read(arena, Tree(rhs)));
            Assert.Equal(Read(arena, Tree(lhs) + 7), Read(arena, Tree(rhs) + 7));
            Assert.NotEqual(Tree(lhs), Tree(rhs));
            Assert.Equal(17UL, Used() - used); // fourteen leaf cells, three root cells
            ulong Expected(ulong d, ulong origin, ulong factor, ulong baseValue)
            {
                if (d < origin || (d - origin) % factor != 0) return 0;
                ulong q = (d - origin) / factor, v = 0;
                if (q <= 12 && q % 3 == 0) v = baseValue;
                if (q >= 2 && q <= 14 && (q - 2) % 4 == 0) v = Math.Max(v, baseValue + 1);
                if (q == 5) v = Math.Max(v, baseValue + 2);
                if (q >= 6 && q <= 18 && (q - 6) % 6 == 0) v = Math.Max(v, baseValue + 3);
                return v;
            }
            ulong merged = Invoke("HierarchyJoin", Addr(arena), extent, lhs, rhs, Addr(scratch), 128) - 1;
            Assert.Equal(2UL, Invoke("HierarchyBlocks", Addr(arena), merged));
            for (ulong d = 0; d < 1150; d++)
            {
                ulong a = Expected(d, 100, 1, 1), b = Expected(d, 1000, 7, 20);
                Assert.Equal(a, Counter(lhs, d));
                Assert.Equal(b, Counter(rhs, d));
                Assert.Equal(Math.Max(a, b), Counter(merged, d));
            }
            // Dropping the catalog index does not invalidate any root.
            Assert.Equal(1UL, Invoke("TopologyMemoInit", Addr(catalog), 17));
            Assert.Equal(4UL, Counter(lhs, 106));
            Assert.Equal(23UL, Counter(rhs, 1042));
            used = Used();
            Write(2, 0);
            Assert.Equal(0UL, Invoke("TopologyMemoAppend", Addr(arena), extent, 0, Addr(input), 16, 4, Addr(catalog), 17, Addr(scratch), 128));
            Assert.Equal(used, Used());
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(catalog); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalCollectiveGeneralCrtMatchesFiniteIntersectionsAndLargePeriods()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), state = Marshal.AllocHGlobal(410 * 8),
            input = Marshal.AllocHGlobal(48 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            void Put(ulong first, ulong last, ulong value)
            {
                Marshal.WriteInt64(input, unchecked((long)first));
                Marshal.WriteInt64(input, 8, unchecked((long)last));
                Marshal.WriteInt64(input, 16, unchecked((long)value));
            }
            ulong Add(ulong first, ulong last, ulong value, ulong stride, ulong residue)
            {
                Put(first, last, value);
                return Invoke("CompositeJoin", Addr(state), 410, Addr(arena), extent, Addr(input), 48, 1, stride, residue, Addr(scratch), 512);
            }
            ulong Proof(ulong first, ulong last, ulong value, ulong stride = 1, ulong residue = 0)
            {
                Put(first, last, value);
                return Invoke("CollectiveProve", Addr(state), 8, Addr(input), 1, stride, residue, 0, 0, 1, 0, Addr(scratch));
            }
            void Check(ulong a, ulong ae, ulong sa, ulong b, ulong be, ulong sb)
            {
                var expected = new PortableFiniteProgression(a, ae, sa).Intersect(new PortableFiniteProgression(b, be, sb));
                ulong result = Invoke("CollectiveIntersect", a, ae, sa, b, be, sb, Addr(scratch));
                Assert.Equal(expected.HasValue ? 1UL : 0UL, result);
                if (expected is { } hit)
                {
                    Assert.Equal(hit.First, Read(scratch, 0));
                    Assert.Equal(hit.Last, Read(scratch, 1));
                    Assert.Equal(hit.Step, Read(scratch, 2));
                }
            }
            var random = new Random(19834);
            for (int i = 0; i < 1024; i++)
            {
                ulong a = (ulong)random.Next(100), b = (ulong)random.Next(100);
                ulong sa = (ulong)random.Next(1, 300), sb = (ulong)random.Next(1, 300);
                Check(a, a + sa * (ulong)random.Next(0, 80), sa, b, b + sb * (ulong)random.Next(0, 80), sb);
            }
            Check(0, ulong.MaxValue, ulong.MaxValue, 0, ulong.MaxValue - 1, ulong.MaxValue - 1);
            Check(0, ulong.MaxValue, 1, ulong.MaxValue, ulong.MaxValue, 1);
            Check(1, ulong.MaxValue, ulong.MaxValue - 1, 2, ulong.MaxValue, ulong.MaxValue - 2);

            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 2, 8, 2, 0));
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 2, 9, 2, 1));
            // An overlapping progression inflates the combined period
            // above 64 without changing the exact covered union.
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 257, 10, 257, 0));
            Assert.Equal(1UL, Proof(0, ulong.MaxValue, 7));
            Assert.Equal(0UL, Proof(0, ulong.MaxValue, 9));
            Assert.Equal(1UL, Proof(0, 100000, 7));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, 100, 8, 2, 0));
            Assert.Equal(1UL, Add(0, 98, 9, 2, 1));
            Assert.Equal(1UL, Proof(0, 198, 7));
            Assert.Equal(0UL, Proof(0, 200, 7));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalCompositeCollectiveProvesPeriodicCoverageBeforeSealing()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), state = Marshal.AllocHGlobal(410 * 8),
            input = Marshal.AllocHGlobal(48 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            void Put(ulong first, ulong last, ulong value)
            {
                Marshal.WriteInt64(input, unchecked((long)first));
                Marshal.WriteInt64(input, 8, unchecked((long)last));
                Marshal.WriteInt64(input, 16, unchecked((long)value));
            }
            ulong Add(ulong first, ulong last, ulong value, ulong stride, ulong residue)
            {
                Put(first, last, value);
                return Invoke("CompositeJoin", Addr(state), 410, Addr(arena), extent, Addr(input), 48, 1, stride, residue, Addr(scratch), 512);
            }
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(state, i * 8));
            ulong Counter(ulong d) => Invoke("CompositeCounter", Addr(state), 410, Addr(arena), extent, d, Addr(scratch), 512);
            ulong Proof(ulong first, ulong last, ulong value, ulong stride = 1, ulong residue = 0)
            {
                Put(first, last, value);
                return Invoke("CompositeCollective", Addr(state), 8, Addr(input), 1, stride, residue, 0, 0, 1, 0);
            }
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 2, 8, 2, 0));
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 2, 9, 2, 1));
            Assert.Equal(1UL, Proof(0, ulong.MaxValue, 7));
            Assert.Equal(0UL, Proof(0, ulong.MaxValue, 9));
            Assert.Equal(1UL, Proof(ulong.MaxValue, ulong.MaxValue, 9));
            // Six unrelated, stronger long progressions keep eight slots
            // live, without dominating or fusing the two main components.
            for (ulong i = 0; i < 6; i++)
                Assert.Equal(1UL, Add(100, 140, 20 + i, 19, i));
            Assert.Equal(8UL, Read(1));
            Assert.Equal(1UL, Add(0, ulong.MaxValue, 7, 1, 0));
            Assert.Equal(8UL, Read(1)); Assert.Equal(2UL, Invoke("HierarchyUsed", Addr(arena), extent));
            Assert.Equal(8UL, Counter(0)); Assert.Equal(9UL, Counter(ulong.MaxValue));

            // Existing target becomes redundant only after admitting the
            // incoming odd progression: remove just that proven target.
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, 399, 7, 1, 0));
            Assert.Equal(1UL, Add(0, 199, 8, 2, 0));
            for (ulong i = 0; i < 6; i++)
                Assert.Equal(1UL, Add(100, 140, 20 + i, 19, i));
            Assert.Equal(8UL, Read(1));
            Assert.Equal(1UL, Add(0, 199, 9, 2, 1));
            Assert.Equal(8UL, Read(1)); Assert.Equal(2UL, Invoke("HierarchyUsed", Addr(arena), extent));
            for (ulong d = 0; d < 400; d++) Assert.Equal(d % 2 == 0 ? 8UL : 9UL, Counter(d));
            Assert.Equal(0UL, Counter(400));

            // Boundary partitioning must detect a missing last odd point.
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, 200, 8, 2, 0));
            Assert.Equal(1UL, Add(0, 198, 9, 2, 1));
            Assert.Equal(1UL, Proof(0, 398, 7));
            Assert.Equal(0UL, Proof(0, 400, 7));
            // A large unsupported period returns no proof, not coverage.
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, 100, 7, 257, 0));
            Assert.Equal(0UL, Proof(0, 20000, 7));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalCompositeBoundedRebasePreservesExactMaxAndRejectsExpansion()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), state = Marshal.AllocHGlobal(410 * 8),
            input = Marshal.AllocHGlobal(48 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Add(ulong stride, ulong residue, params ulong[] triples)
            {
                for (int i = 0; i < triples.Length; i++)
                    Marshal.WriteInt64(input, i * 8, unchecked((long)triples[i]));
                return Invoke("CompositeJoin", Addr(state), 410, Addr(arena), extent, Addr(input), 48, (ulong)triples.Length / 3, stride, residue, Addr(scratch), 512);
            }
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(state, i * 8));
            ulong Counter(ulong d) => Invoke("CompositeCounter", Addr(state), 410, Addr(arena), extent, d, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(4, 1, 0, 2, 7, 4, 5, 11));
            Assert.Equal(1UL, Add(6, 3, 0, 2, 9));
            Assert.Equal(1UL, Read(1));
            Assert.Equal(2UL, Read(3));
            Assert.Equal(1UL, Read(4));
            var session = Guid.NewGuid();
            var expected = PortableCausalBoundary.Empty(session)
                .JoinSymbolic(4, 1, [new(0, 3, 7), new(4, 6, 11)])
                .JoinSymbolic(6, 3, [new(0, 3, 9)]);
            for (ulong d = 0; d < 50; d++) Assert.Equal(expected.Counter(d), Counter(d));
            Assert.Equal(2UL, Invoke("HierarchyUsed", Addr(arena), extent));
            // A dense singleton lattice may rebase to a larger step.
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(1, 0, 1, 1, 4, 9, 9, 4));
            Assert.Equal(1UL, Add(3, 2, 1, 1, 6));
            Assert.Equal(1UL, Read(1));
            Assert.Equal(4UL, Read(3));
            Assert.Equal(4UL, Counter(1)); Assert.Equal(6UL, Counter(5)); Assert.Equal(4UL, Counter(9));
            Assert.Equal(0UL, Counter(3));
            // Seventeen separated points exceed the intermediate budget;
            // both operands must remain intact, not a truncated surface.
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(2, 0, 0, 16, 7));
            Assert.Equal(1UL, Add(2, 1, 0, 16, 8));
            Assert.Equal(2UL, Read(1));
            for (ulong d = 0; d < 36; d++) Assert.Equal(d < 34 ? d % 2 == 0 ? 7UL : 8UL : 0UL, Counter(d));
            // UInt64 endpoint, no exclusive bound or overflow.
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(1, 0, ulong.MaxValue - 8, ulong.MaxValue - 8, 3, ulong.MaxValue, ulong.MaxValue, 3));
            Assert.Equal(1UL, Add(4, 3, ulong.MaxValue / 4 - 1, ulong.MaxValue / 4 - 1, 5));
            Assert.Equal(1UL, Read(1));
            Assert.Equal(3UL, Counter(ulong.MaxValue));
            Assert.Equal(5UL, Counter(ulong.MaxValue - 4));
            Assert.Equal(0UL, Counter(ulong.MaxValue - 1));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalCompositeCardinalityFusionPreservesExactFiniteAndFullDomainUnions()
    {
        const int extent = 1024;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), state = Marshal.AllocHGlobal(410 * 8),
            input = Marshal.AllocHGlobal(48 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Add(ulong first, ulong last, ulong value, ulong stride, ulong residue)
            {
                Marshal.WriteInt64(input, unchecked((long)first));
                Marshal.WriteInt64(input, 8, unchecked((long)last));
                Marshal.WriteInt64(input, 16, unchecked((long)value));
                return Invoke("CompositeJoin", Addr(state), 410, Addr(arena), extent, Addr(input), 48, 1, stride, residue, Addr(scratch), 512);
            }
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(state, i * 8));
            ulong Counter(ulong d) => Invoke("CompositeCounter", Addr(state), 410, Addr(arena), extent, d, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            foreach (ulong residue in new ulong[] { 0, 2, 1, 3 })
                Assert.Equal(1UL, Add(0, 999, 13, 4, residue));
            Assert.Equal(1UL, Read(1));
            Assert.Equal(1UL, Read(3)); // stride of first component
            Assert.Equal(3999UL, Read(6));
            Assert.Equal(2UL, Invoke("HierarchyUsed", Addr(arena), extent));
            for (ulong d = 0; d < 4010; d++) Assert.Equal(d < 4000 ? 13UL : 0UL, Counter(d));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 2, 7, 2, 0));
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 2, 7, 2, 1));
            Assert.Equal(1UL, Read(1));
            Assert.Equal(ulong.MaxValue, Read(6));
            Assert.Equal(7UL, Counter(0)); Assert.Equal(7UL, Counter(ulong.MaxValue));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            Assert.Equal(1UL, Add(0, 100, 4, 2, 0));
            Assert.Equal(1UL, Add(0, 100, 5, 2, 1));
            Assert.Equal(2UL, Read(1)); // different counters cannot flatten
            Assert.Equal(4UL, Counter(200)); Assert.Equal(5UL, Counter(201));
            Assert.Equal(0UL, Invoke("CompositeFusionStep", 0, 20, 2, 3, 19, 2)); // missing endpoints
            Assert.Equal(0UL, Invoke("CompositeFusionStep", 0, 20, 2, 4, 24, 2)); // overlap
            var random = new Random(41631);
            int proven = 0;
            for (int i = 0; i < 1024; i++)
            {
                ulong a = (ulong)random.Next(30), b = (ulong)random.Next(30);
                ulong sa = (ulong)random.Next(1, 10), sb = (ulong)random.Next(1, 10);
                ulong ae = a + sa * (ulong)random.Next(0, 15), be = b + sb * (ulong)random.Next(0, 15);
                ulong step = Invoke("CompositeFusionStep", a, ae, sa, b, be, sb);
                if (step == 0) continue; // conservative disjointness proof
                proven++;
                ulong first = Math.Min(a, b), last = Math.Max(ae, be);
                for (ulong d = 0; d <= last + 1; d++)
                {
                    bool expected = (d >= a && d <= ae && (d - a) % sa == 0) ||
                        (d >= b && d <= be && (d - b) % sb == 0);
                    Assert.Equal(expected, d >= first && d <= last && (d - first) % step == 0);
                }
            }
            Assert.True(proven > 0);
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalCompositeDominancePrunesOnlyProvenCoveredLattices()
    {
        const int extent = 1024;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), state = Marshal.AllocHGlobal(410 * 8),
            input = Marshal.AllocHGlobal(48 * 8), scratch = Marshal.AllocHGlobal(512 * 8),
            other = Marshal.AllocHGlobal(48 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            void Put(nint p, int i, ulong value) => Marshal.WriteInt64(p, i * 8, unchecked((long)value));
            ulong Add(ulong first, ulong last, ulong value, ulong stride, ulong residue)
            {
                Put(input, 0, first); Put(input, 1, last); Put(input, 2, value);
                return Invoke("CompositeJoin", Addr(state), 410, Addr(arena), extent, Addr(input), 48, 1, stride, residue, Addr(scratch), 512);
            }
            ulong Parts() => unchecked((ulong)Marshal.ReadInt64(state, 8));
            ulong Counter(ulong d) => Invoke("CompositeCounter", Addr(state), 410, Addr(arena), extent, d, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            for (ulong i = 0; i < 8; i++) Assert.Equal(1UL, Add(0, 40, i + 1, 8, i));
            Assert.Equal(8UL, Parts());
            Assert.Equal(1UL, Add(0, 327, 9, 1, 0));
            Assert.Equal(1UL, Parts());
            Assert.Equal(1UL, Add(1, 20, 8, 8, 3));
            Assert.Equal(1UL, Parts());
            Assert.Equal(1UL, Add(1, 20, 10, 8, 3));
            Assert.Equal(2UL, Parts());
            Assert.Equal(2UL, Invoke("HierarchyUsed", Addr(arena), extent));
            for (ulong d = 0; d < 340; d++)
                Assert.Equal(d >= 11 && d <= 163 && d % 8 == 3 ? 10UL : d <= 327 ? 9UL : 0UL, Counter(d));
            Assert.Equal(1UL, Add(0, ulong.MaxValue, 11, 1, 0));
            Assert.Equal(1UL, Parts());
            Assert.Equal(11UL, Counter(ulong.MaxValue));
            Assert.Equal(1UL, Add(0, ulong.MaxValue / 2, 10, 2, 1));
            Assert.Equal(1UL, Parts());

            // Gaps in the covering surface are allowed only if none of
            // the requested progression's points fall inside them.
            ulong[] available = [0, 3, 5, 6, 9, 6];
            for (int i = 0; i < available.Length; i++) Put(input, i, available[i]);
            Put(other, 0, 0); Put(other, 1, 3); Put(other, 2, 5);
            Assert.Equal(1UL, Invoke("CompositeCoversCore", Addr(input), 2, 1, 0, Addr(other), 1, 3, 0));
            Assert.Equal(0UL, Invoke("CompositeCoversCore", Addr(input), 2, 1, 0, Addr(other), 1, 2, 0));
            Put(other, 2, 6);
            Assert.Equal(0UL, Invoke("CompositeCoversCore", Addr(input), 2, 1, 0, Addr(other), 1, 3, 0));
            var random = new Random(9327);
            for (int trial = 0; trial < 512; trial++)
            {
                ulong aStep = (ulong)random.Next(1, 10), bStep = (ulong)random.Next(1, 10);
                ulong aResidue = (ulong)random.Next((int)aStep), bResidue = (ulong)random.Next((int)bStep);
                ulong aFirst = (ulong)random.Next(0, 8), bFirst = (ulong)random.Next(0, 8);
                ulong aLast = aFirst + (ulong)random.Next(0, 12), bLast = bFirst + (ulong)random.Next(0, 12);
                ulong aValue = (ulong)random.Next(1, 8), bValue = (ulong)random.Next(1, 8);
                Put(input, 0, aFirst); Put(input, 1, aLast); Put(input, 2, aValue);
                Put(other, 0, bFirst); Put(other, 1, bLast); Put(other, 2, bValue);
                bool expected = aValue >= bValue;
                for (ulong q = bFirst; q <= bLast && expected; q++)
                {
                    ulong d = q * bStep + bResidue;
                    expected = d % aStep == aResidue && d / aStep >= aFirst && d / aStep <= aLast;
                }
                Assert.Equal(expected ? 1UL : 0UL, Invoke("CompositeCoversCore", Addr(input), 1, aStep, aResidue, Addr(other), 1, bStep, bResidue));
            }
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); Marshal.FreeHGlobal(other); }
    }

    [Fact]
    public void NativeCausalCompositeCoalescesEightLatticesAndSealsOneLeaf()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), state = Marshal.AllocHGlobal(410 * 8),
            input = Marshal.AllocHGlobal(48 * 8), scratch = Marshal.AllocHGlobal(512 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Used(int size = extent) => Invoke("HierarchyUsed", Addr(arena), (ulong)size);
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(state, i * 8));
            ulong Add(ulong first, ulong last, ulong value, ulong stride, ulong residue, int size = extent, int cells = 512)
            {
                Marshal.WriteInt64(input, unchecked((long)first));
                Marshal.WriteInt64(input, 8, unchecked((long)last));
                Marshal.WriteInt64(input, 16, unchecked((long)value));
                return Invoke("CompositeJoin", Addr(state), 410, Addr(arena), (ulong)size, Addr(input), 48, 1, stride, residue, Addr(scratch), (ulong)cells);
            }
            ulong Counter(ulong d) => Invoke("CompositeCounter", Addr(state), 410, Addr(arena), extent, d, Addr(scratch), 512);
            ulong Historical(ulong root, ulong d) => Invoke("HierarchyCounter", Addr(arena), extent, root, d, Addr(scratch), 512);
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, 0));
            var session = Guid.NewGuid();
            var expected = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 8; i++)
            {
                Assert.Equal(1UL, Add(0, 40, i + 1, 11, i));
                expected = expected.JoinSymbolic(11, i, [new(0, 41, i + 1)]);
            }
            Assert.Equal(8UL, Read(1)); Assert.Equal(2UL, Used());
            Assert.Equal(1UL, Add(20, 60, 99, 11, 3));
            expected = expected.JoinSymbolic(11, 3, [new(20, 61, 99)]);
            Assert.Equal(8UL, Read(1)); Assert.Equal(2UL, Used());
            for (ulong d = 0; d < 700; d++) Assert.Equal(expected.Counter(d), Counter(d));
            Assert.Equal(0UL, Add(1, 4, 17, 7, 2, cells: 4));
            Assert.Equal(2UL, Used()); Assert.Equal(8UL, Read(1));
            Assert.Equal(2UL, Add(1, 4, 17, 7, 2));
            ulong snapshot = Read(0);
            Assert.Equal(1UL, Invoke("HierarchyBlocks", Addr(arena), snapshot));
            Assert.Equal(1UL, Read(1));
            var after = expected.JoinSymbolic(7, 2, [new(1, 5, 17)]);
            for (ulong d = 0; d < 700; d++)
            {
                Assert.Equal(after.Counter(d), Counter(d));
                Assert.Equal(expected.Counter(d), Historical(snapshot, d));
            }
            ulong sealedRoot = Invoke("CompositeSeal", Addr(state), 410, Addr(arena), extent, Addr(scratch), 512) - 1;
            Assert.Equal(2UL, Invoke("HierarchyBlocks", Addr(arena), sealedRoot));
            // Mixed packed/ordinary leaves participate in identity union.
            ulong fork = Invoke("HierarchyAppendPacked", Addr(arena), extent, snapshot, Addr(input), 48, 0);
            Assert.Equal(0UL, fork);
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), extent, snapshot));
            Assert.Equal(1UL, Add(ulong.MaxValue, ulong.MaxValue, 123, 1, 0));
            fork = Invoke("CompositeSeal", Addr(state), 410, Addr(arena), extent, Addr(scratch), 512) - 1;
            ulong merged = Invoke("HierarchyJoin", Addr(arena), extent, sealedRoot, fork, Addr(scratch), 512) - 1;
            Assert.Equal(3UL, Invoke("HierarchyBlocks", Addr(arena), merged));
            Assert.Equal(123UL, Historical(merged, ulong.MaxValue));
            for (ulong d = 0; d < 700; d++) Assert.Equal(after.Counter(d), Historical(merged, d));
            // Insufficient arena capacity cannot destroy a composite cursor.
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), 16));
            Assert.Equal(1UL, Invoke("CompositeInit", Addr(state), 410, Addr(arena), 16, 0));
            Assert.Equal(1UL, Add(0, 20, 7, 2, 0, 16));
            Assert.Equal(1UL, Add(0, 20, 8, 2, 1, 16));
            Assert.Equal(0UL, Invoke("CompositeSeal", Addr(state), 410, Addr(arena), 16, Addr(scratch), 512));
            Assert.Equal(2UL, Used(16)); Assert.Equal(2UL, Read(1)); Assert.Equal(0UL, Read(0));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalActiveCoalescesBeforeSealingAndPreservesHistoricalRoots()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), state = Marshal.AllocHGlobal(52 * 8),
            input = Marshal.AllocHGlobal(51 * 8), scratch = Marshal.AllocHGlobal(64 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausal" + name], args.AsSpan());
            ulong Used(int size = extent) => Invoke("HierarchyUsed", Addr(arena), (ulong)size);
            ulong Read(int i) => unchecked((ulong)Marshal.ReadInt64(state, i * 8));
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Add(ulong first, ulong last, ulong value, ulong stride = 1, ulong residue = 0, int size = extent)
            {
                Write(0, first); Write(1, last); Write(2, value);
                return Invoke("ActiveJoin", Addr(state), 52, Addr(arena), (ulong)size, Addr(input), 51, 1, stride, residue, Addr(scratch), 64);
            }
            ulong Counter(ulong dimension, int size = extent) =>
                Invoke("ActiveCounter", Addr(state), 52, Addr(arena), (ulong)size, dimension, Addr(scratch), 64);
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), extent));
            Assert.Equal(1UL, Invoke("ActiveInit", Addr(state), 52, Addr(arena), extent, 0));
            var session = Guid.NewGuid();
            var expected = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 128; i++)
            {
                Assert.Equal(1UL, Add(i, i, 7));
                expected = expected.JoinSymbolic(1, 0, [new(i, (UInt128)i + 1, 7)]);
            }
            Assert.Equal(2UL, Used());
            Assert.Equal(1UL, Read(1));
            Assert.Equal(1UL, Add(40, 80, 11));
            expected = expected.JoinSymbolic(1, 0, [new(40, 81, 11)]);
            Assert.Equal(3UL, Read(1));
            for (ulong d = 0; d < 140; d++) Assert.Equal(expected.Counter(d), Counter(d));
            ulong snapshot = Invoke("ActiveSeal", Addr(state), 52, Addr(arena), extent);
            Assert.True(snapshot > 1);
            ulong sealedUsed = Used();
            Assert.Equal(1UL, Add(2, 10, 20, 3, 1));
            Assert.Equal(2UL, Add(8, 12, 30, 2, 0));
            var after = expected.JoinSymbolic(3, 1, [new(2, 11, 20)]).JoinSymbolic(2, 0, [new(8, 13, 30)]);
            Assert.True(Used() > sealedUsed);
            for (ulong d = 0; d < 140; d++)
            {
                Assert.Equal(after.Counter(d), Counter(d));
                Assert.Equal(expected.Counter(d), Invoke("HierarchyCounter", Addr(arena), extent, snapshot - 1, d, Addr(scratch), 64));
            }
            // Seventeen nonadjacent runs trigger exactly one rotation.
            Assert.Equal(1UL, Invoke("ActiveInit", Addr(state), 52, Addr(arena), extent, 0));
            for (ulong i = 0; i < 16; i++) Assert.Equal(1UL, Add(i * 2, i * 2, 1));
            Assert.Equal(16UL, Read(1));
            Assert.Equal(2UL, Add(32, 32, 1));
            Assert.Equal(1UL, Read(1));
            for (ulong d = 0; d <= 33; d++) Assert.Equal(d <= 32 && d % 2 == 0 ? 1UL : 0UL, Counter(d));
            // An oversized valid input requests an exact fallback without
            // changing the active block or arena.
            for (int i = 0; i < 17; i++) { Write(i * 3, (ulong)i * 2); Write(i * 3 + 1, (ulong)i * 2); Write(i * 3 + 2, 1); }
            ulong used = Used(), root = Read(0);
            Assert.Equal(3UL, Invoke("ActiveJoin", Addr(state), 52, Addr(arena), extent, Addr(input), 51, 17, 1, 0, Addr(scratch), 64));
            Assert.Equal(used, Used()); Assert.Equal(root, Read(0)); Assert.Equal(1UL, Read(1));
            // Capacity failure while rotating must not erase the active data.
            Assert.Equal(1UL, Invoke("HierarchyInit", Addr(arena), 16));
            Assert.Equal(1UL, Invoke("ActiveInit", Addr(state), 52, Addr(arena), 16, 0));
            Assert.Equal(1UL, Add(0, 9, 7, size: 16));
            Assert.Equal(0UL, Add(0, 1, 5, 2, 1, 16));
            Assert.Equal(2UL, Used(16)); Assert.Equal(0UL, Read(0)); Assert.Equal(1UL, Read(1));
            Assert.Equal(7UL, Counter(5, 16));
            Assert.Equal(0UL, Add(ulong.MaxValue, ulong.MaxValue, 9, 2, 1, 16));
            Assert.Equal(7UL, Counter(5, 16));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(state); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalHierarchyResiduesAndFiniteHullsAreExact()
    {
        const int extent = 1024;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), input = Marshal.AllocHGlobal(9 * 8),
            scratch = Marshal.AllocHGlobal(64 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalHierarchy" + name], args.AsSpan());
            ulong Read(ulong cell) => unchecked((ulong)Marshal.ReadInt64(arena, checked((int)cell * 8)));
            void Write(int cell, ulong value) => Marshal.WriteInt64(input, cell * 8, unchecked((long)value));
            var random = new Random(71065);
            for (int i = 0; i < 256; i++)
            {
                ulong stride = (ulong)random.Next(1, 150), residue = (ulong)random.Next((int)stride);
                ulong first = (ulong)random.Next(100), length = (ulong)random.Next(1, 180);
                ulong expected = 0;
                for (ulong j = 0; j < length; j++)
                    expected |= 1UL << (int)(((first + j) * stride + residue) & 63);
                Assert.Equal(expected, Invoke("RunMask", first, first + length - 1, stride, residue));
            }
            Assert.Equal(ulong.MaxValue, Invoke("RunMask", 0, ulong.MaxValue, 1, 0));
            Assert.Equal(1UL << 63, Invoke("RunMask", ulong.MaxValue, ulong.MaxValue, 1, 0));
            Assert.Equal(1UL, Invoke("Init", Addr(arena), extent));
            ulong[] triples = [1, 1, 7, 258, 258, 9, 515, 515, 11];
            for (int i = 0; i < triples.Length; i++) Write(i, triples[i]);
            ulong root = Invoke("Append", Addr(arena), extent, 0, Addr(input), 9, 3, 1, 0);
            Assert.NotEqual(0UL, root);
            ulong leaf = Read(root + 1);
            Assert.Equal(257UL, Read(leaf + 5));
            Assert.Equal((1UL << 1) | (1UL << 2) | (1UL << 3), Read(leaf + 8));
            for (ulong d = 0; d < 600; d++)
            {
                ulong expected = d == 1 ? 7UL : d == 258 ? 9UL : d == 515 ? 11UL : 0UL;
                Assert.Equal(expected, Invoke("Counter", Addr(arena), extent, root, d, Addr(scratch), 64));
            }
            Write(0, ulong.MaxValue); Write(1, ulong.MaxValue); Write(2, 19);
            ulong joined = Invoke("Append", Addr(arena), extent, root, Addr(input), 9, 1, 1, 0);
            Assert.NotEqual(0UL, joined);
            ulong branch = Read(joined + 1);
            Assert.Equal(Read(leaf + 8) | (1UL << 63), Read(branch + 8));
            Assert.Equal(19UL, Invoke("Counter", Addr(arena), extent, joined, ulong.MaxValue, Addr(scratch), 64));
            Assert.Equal(0UL, Invoke("Counter", Addr(arena), extent, root, ulong.MaxValue, Addr(scratch), 64));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalHierarchyProvesPersistentPrefixesAcrossCarries()
    {
        const int extent = 32768, count = 129, scratchCells = 1024;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), input = Marshal.AllocHGlobal(24),
            scratch = Marshal.AllocHGlobal(scratchCells * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalHierarchy" + name], args.AsSpan());
            ulong Used() => Invoke("Used", Addr(arena), extent);
            ulong Append(ulong root, ulong dimension, ulong tick)
            {
                Marshal.WriteInt64(input, unchecked((long)dimension));
                Marshal.WriteInt64(input, 8, unchecked((long)dimension));
                Marshal.WriteInt64(input, 16, unchecked((long)tick));
                return Invoke("Append", Addr(arena), extent, root, Addr(input), 3, 1, 1, 0);
            }
            ulong Join(ulong lhs, ulong rhs, ulong cells = 0) =>
                Invoke("Join", Addr(arena), extent, lhs, rhs, Addr(scratch), cells);
            Assert.Equal(1UL, Invoke("Init", Addr(arena), extent));
            var roots = new ulong[count + 1];
            for (int i = 1; i <= count; i++)
            {
                roots[i] = Append(roots[i - 1], (ulong)(i % 7 + 1), (ulong)i);
                Assert.NotEqual(0UL, roots[i]);
            }
            ulong used = Used();
            for (int i = 0; i <= count; i++)
            for (int j = i; j <= count; j++)
            {
                Assert.Equal(roots[j] + 1, Join(roots[i], roots[j]));
                Assert.Equal(roots[j] + 1, Join(roots[j], roots[i]));
            }
            Assert.Equal(used, Used());
            // Same length and identical counter geometry do not prove
            // node identity. Different branch: fall back, never guess.
            ulong fork = Append(roots[127], 3, 128);
            Assert.NotEqual(roots[128], fork);
            used = Used();
            Assert.Equal(0UL, Join(fork, roots[129]));
            Assert.Equal(used, Used());
            ulong joined = Join(fork, roots[129], scratchCells);
            Assert.NotEqual(0UL, joined);
            ulong Counter(ulong root, ulong dimension) => Invoke("Counter",
                Addr(arena), extent, root, dimension, Addr(scratch), 64);
            for (ulong d = 1; d <= 7; d++)
                Assert.Equal(Math.Max(Counter(fork, d), Counter(roots[129], d)), Counter(joined - 1, d));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalHierarchyJoinsDivergentRootsWithoutCopyingSharedLeaves()
    {
        const int extent = 8192, scratchCells = 1024;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), input = Marshal.AllocHGlobal(3 * 8),
            scratch = Marshal.AllocHGlobal(scratchCells * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalHierarchy" + name], args.AsSpan());
            ulong Used(int size = extent) => Invoke("Used", Addr(arena), (ulong)size);
            ulong Append(ulong root, ulong dimension, ulong counter, int size = extent)
            {
                Marshal.WriteInt64(input, unchecked((long)dimension));
                Marshal.WriteInt64(input, 8, unchecked((long)dimension));
                Marshal.WriteInt64(input, 16, unchecked((long)counter));
                return Invoke("Append", Addr(arena), (ulong)size, root, Addr(input), 3, 1, 1, 0);
            }
            ulong Join(ulong lhs, ulong rhs, int size = extent, int cells = scratchCells) =>
                Invoke("Join", Addr(arena), (ulong)size, lhs, rhs, Addr(scratch), (ulong)cells);
            ulong Counter(ulong root, ulong d) => Invoke("Counter", Addr(arena), extent, root, d, Addr(scratch), 64);
            ulong Blocks(ulong root) => Invoke("Blocks", Addr(arena), root);
            foreach (int commonCount in new[] { 31, 32, 63, 64 })
            {
                Assert.Equal(1UL, Invoke("Init", Addr(arena), extent));
                Assert.Equal(1UL, Join(0, 0));
                ulong common = 0;
                var session = Guid.NewGuid();
                var baseline = PortableCausalBoundary.Empty(session);
                for (int i = 0; i < commonCount; i++)
                {
                    common = Append(common, (ulong)i, (ulong)i + 1);
                    Assert.NotEqual(0UL, common);
                    baseline = baseline.JoinSymbolic(1, 0, [new((ulong)i, (UInt128)i + 1, (ulong)i + 1)]);
                }
                ulong left = common, right = common;
                var lhs = baseline; var rhs = baseline;
                for (int i = 0; i < 3; i++)
                {
                    ulong dimension = (ulong)(100 + i);
                    left = Append(left, dimension, (ulong)i + 20);
                    lhs = lhs.JoinSymbolic(1, 0, [new(dimension, (UInt128)dimension + 1, (ulong)i + 20)]);
                    dimension = (ulong)(101 + i);
                    right = Append(right, dimension, (ulong)i + 30);
                    rhs = rhs.JoinSymbolic(1, 0, [new(dimension, (UInt128)dimension + 1, (ulong)i + 30)]);
                }
                ulong used = Used();
                Assert.Equal(left + 1, Join(left, left, cells: 0));
                Assert.Equal(left + 1, Join(0, left, cells: 0));
                Assert.Equal(0UL, Join(left, right, cells: 65));
                Assert.Equal(used, Used());
                ulong joined = Join(left, right);
                Assert.NotEqual(0UL, joined);
                ulong merged = joined - 1;
                Assert.Equal((ulong)commonCount + 6, Blocks(merged));
                Assert.InRange(Used() - used, 9UL, 9UL + 9UL * 8);
                var expected = lhs.Join(rhs);
                foreach (ulong dimension in Enumerable.Range(0, 160).Select(i => (ulong)i))
                {
                    Assert.Equal(expected.Counter(dimension), Counter(merged, dimension));
                    Assert.Equal(lhs.Counter(dimension), Counter(left, dimension));
                    Assert.Equal(rhs.Counter(dimension), Counter(right, dimension));
                }
                used = Used();
                Assert.Equal(joined, Join(merged, right));
                Assert.Equal(used, Used());
                ulong reverse = Join(right, left);
                Assert.NotEqual(0UL, reverse);
                Assert.Equal(Blocks(merged), Blocks(reverse - 1));
                for (ulong d = 0; d < 160; d++)
                    Assert.Equal(Counter(merged, d), Counter(reverse - 1, d));
            }
            // Two independent leaves occupy 32 cells. Their union needs
            // an additional branch and root descriptor, so must fail closed.
            Assert.Equal(1UL, Invoke("Init", Addr(arena), 32));
            ulong a = Append(0, 10, 1, 32), b = Append(0, 20, 2, 32);
            Assert.NotEqual(0UL, a); Assert.NotEqual(0UL, b);
            Assert.Equal(32UL, Used(32));
            Assert.Equal(0UL, Join(a, b, 32));
            Assert.Equal(32UL, Used(32));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativeCausalHierarchyPersistsCarryRootsAndMatchesManagedLattices()
    {
        const int extent = 4096;
        var runtime = NativeRuntime.Value;
        nint arena = Marshal.AllocHGlobal(extent * 8), input = Marshal.AllocHGlobal(6 * 8),
            scratch = Marshal.AllocHGlobal(64 * 8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            void Write(int i, ulong value) => Marshal.WriteInt64(input, i * 8, unchecked((long)value));
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalHierarchy" + name], args.AsSpan());
            ulong Used() => Invoke("Used", Addr(arena), extent);
            ulong Append(ulong root, ulong stride, ulong residue, ulong first, ulong last, ulong value)
            {
                Write(0, first); Write(1, last); Write(2, value);
                return Invoke("Append", Addr(arena), extent, root, Addr(input), 6, 1, stride, residue);
            }
            ulong Counter(ulong root, ulong d) => Invoke("Counter", Addr(arena), extent, root, d, Addr(scratch), 64);
            Assert.Equal(1UL, Invoke("Init", Addr(arena), extent));
            Assert.Equal(0UL, Counter(0, ulong.MaxValue));
            var session = Guid.NewGuid();
            var states = new List<(ulong Root, PortableCausalBoundary Surface)> { (0, PortableCausalBoundary.Empty(session)) };
            for (int i = 0; i < 65; i++)
            {
                ulong stride = (ulong)(i % 7 + 1), residue = (ulong)i % stride;
                ulong first = (ulong)(i % 13), last = first + 12, value = (ulong)(i + 1);
                var previous = states[^1];
                ulong root = Append(previous.Root, stride, residue, first, last, value);
                Assert.NotEqual(0UL, root);
                var expected = previous.Surface.JoinSymbolic(stride, residue, [new(first, (UInt128)last + 1, value)]);
                states.Add((root, expected));
            }
            // Branch from an older root after later carries have allocated.
            var fork = states[13];
            ulong forkRoot = Append(fork.Root, 1, 0, ulong.MaxValue - 3, ulong.MaxValue, ulong.MaxValue);
            Assert.NotEqual(0UL, forkRoot);
            states.Add((forkRoot, fork.Surface.JoinSymbolic(1, 0, [new(ulong.MaxValue - 3, (UInt128)ulong.MaxValue + 1, ulong.MaxValue)])));
            foreach (var state in states)
                foreach (ulong dimension in Enumerable.Range(0, 256).Select(x => (ulong)x).Concat(new[] { ulong.MaxValue - 4, ulong.MaxValue - 3, ulong.MaxValue }))
                    Assert.Equal(state.Surface.Counter(dimension), Counter(state.Root, dimension));
            // Exact two-strip leaf and input ownership: overwrite source afterwards.
            Write(0, 0); Write(1, 1); Write(2, 17); Write(3, 5); Write(4, 6); Write(5, 23);
            ulong multi = Invoke("Append", Addr(arena), extent, 0, Addr(input), 6, 2, 3, 2);
            Assert.NotEqual(0UL, multi);
            Write(2, 99);
            Assert.Equal(17UL, Counter(multi, 5));
            Assert.Equal(0UL, Counter(multi, 8));
            Assert.Equal(23UL, Counter(multi, 17));
            ulong used = Used();
            Assert.Equal(0UL, Append(multi, 2, 1, ulong.MaxValue, ulong.MaxValue, 1));
            Assert.Equal(0UL, Append(multi, 0, 0, 0, 0, 1));
            Assert.Equal(used, Used());
            // Exactly one leaf fits; the next carry must fail without mutation.
            Assert.Equal(1UL, Invoke("Init", Addr(arena), 17));
            Write(0, 1); Write(1, 2); Write(2, 7);
            ulong small = Invoke("Append", Addr(arena), 17, 0, Addr(input), 6, 1, 1, 0);
            Assert.NotEqual(0UL, small);
            Assert.Equal(17UL, Invoke("Used", Addr(arena), 17));
            Assert.Equal(0UL, Invoke("Append", Addr(arena), 17, small, Addr(input), 6, 1, 1, 0));
            Assert.Equal(17UL, Invoke("Used", Addr(arena), 17));
            Assert.Equal(7UL, Invoke("Counter", Addr(arena), 17, small, 2, Addr(scratch), 64));
        }
        finally { Marshal.FreeHGlobal(arena); Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(scratch); }
    }

    [Fact]
    public void NativePeriodicStripsFitAllPhasesAndMatchManagedRadix()
    {
        const int count = 97, period = 3, strips = 2, extent = count * strips * 3;
        const int modelCells = 3 + period * strips * 8;
        var runtime = NativeRuntime.Value;
        nint input = Marshal.AllocHGlobal(extent * 8), model = Marshal.AllocHGlobal((modelCells+1)*8);
        try
        {
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            void Write(nint p, int i, ulong value) => Marshal.WriteInt64(p,i*8,unchecked((long)value));
            ulong Read(nint p,int i) => unchecked((ulong)Marshal.ReadInt64(p,i*8));
            ulong Invoke(string name,params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalPeriodic"+name],args.AsSpan());
            var session = Guid.NewGuid();
            var roots = new PortableCausalBoundary[count];
            for(int i=0;i<count;i++)
            {
                ulong phase=(ulong)(i%period), cycle=(ulong)(i/period);
                ulong first=phase*100+cycle, end=first+4+cycle;
                ulong far=ulong.MaxValue-100-cycle;
                PortableCausalBoundary.UniformInterval[] row=[
                    new(first,(UInt128)end,phase+1+cycle),
                    new(far,(UInt128)ulong.MaxValue+1,100-cycle)];
                roots[i]=PortableCausalBoundary.FromUniformIntervals(session,row);
                for(int s=0;s<strips;s++)
                {
                    Write(input,(i*strips+s)*3,(ulong)row[s].Start);
                    Write(input,(i*strips+s)*3+1,(ulong)(row[s].End-1));
                    Write(input,(i*strips+s)*3+2,row[s].Counter);
                }
            }
            Write(model,modelCells,0xABCDEF);
            Assert.Equal((ulong)modelCells,Invoke("Fit",Addr(input),extent,count,period,strips,Addr(model),modelCells));
            Assert.Equal(1UL,Invoke("Validate",Addr(model),modelCells));
            Assert.Equal(0xABCDEFUL,Read(model,modelCells));
            for(int i=0;i<count;i++)
            {
                var dimensions=Enumerable.Range(0,250).Select(x=>(ulong)x)
                    .Concat(new[]{ulong.MaxValue,ulong.MaxValue-110,ulong.MaxValue-140});
                foreach(ulong d in dimensions)
                    Assert.Equal(roots[i].Counter(d),Invoke("CounterCore",Addr(model),(ulong)i,d));
            }
            Assert.Equal(0UL,Invoke("CounterCore",Addr(model),count,ulong.MaxValue));
            var saved=Enumerable.Range(0,modelCells+1).Select(i=>Read(model,i)).ToArray();
            int bad=(91*strips+1)*3+2;
            Write(input,bad,Read(input,bad)+1);
            Assert.Equal(0UL,Invoke("Fit",Addr(input),extent,count,period,strips,Addr(model),modelCells));
            Assert.Equal(saved,Enumerable.Range(0,modelCells+1).Select(i=>Read(model,i)).ToArray());
            Write(input,bad,Read(input,bad)-1);
            Assert.Equal(0UL,Invoke("Fit",Addr(input),extent,count,1,strips,Addr(model),modelCells));
            Assert.Equal(0UL,Invoke("Fit",Addr(input),extent,count,period,strips,Addr(model),modelCells-1));
            Assert.Equal(saved,Enumerable.Range(0,modelCells+1).Select(i=>Read(model,i)).ToArray());
            Write(model,3+8+1,0); // overlapping second strip in phase zero
            Assert.Equal(0UL,Invoke("Validate",Addr(model),modelCells));
        }
        finally { Marshal.FreeHGlobal(input); Marshal.FreeHGlobal(model); }
    }

    [Fact]
    public void NativeAffineSurfaceFitsEveryRowAndQueriesExactU64Coordinates()
    {
        const int rows = 128, extent = rows * 3;
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint input = Alloc(extent), model = Alloc(9), output = Alloc(4);
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            void Write(nint p, int index, ulong bits) => Marshal.WriteInt64(p, index * 8, unchecked((long)bits));
            ulong Read(nint p, int index) => unchecked((ulong)Marshal.ReadInt64(p, index * 8));
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalAffine" + name], args.AsSpan());
            var session = Guid.NewGuid();
            Int128 end = (Int128)1 << 64;
            var surfaces = new MediumJournalBoundaryArchive.AffineSurface[] {
                new(1,2,1,0,1,0), // triangular history
                new(1000,2000,1000,-2,-3,-5),
                new(0,end,ulong.MaxValue,0,0,-1),
                new(0,1000,1,2,-1,3)
            };
            foreach (var surface in surfaces)
            {
                var roots = new PortableCausalBoundary[rows];
                for (int i = 0; i < rows; ++i)
                {
                    var r = surface.Row((ulong)i);
                    Write(input,i*3,(ulong)r.Start);
                    Write(input,i*3+1,(ulong)(r.End-1));
                    Write(input,i*3+2,r.Counter);
                    roots[i] = PortableCausalBoundary.FromUniformInterval(session,r);
                }
                Assert.Equal(surface, MediumJournalBoundaryArchive.FitAffineSurface(roots));
                Write(model,8,12345);
                Assert.Equal(1UL,Invoke("Fit",Addr(input),extent,rows,Addr(model),8));
                Assert.Equal(1UL,Invoke("Validate",Addr(model),8));
                Assert.Equal(12345UL,Read(model,8));
                for (int i = 0; i < rows; ++i)
                {
                    var r = surface.Row((ulong)i);
                    Assert.Equal(1UL,Invoke("Row",Addr(model),8,(ulong)i,Addr(output),3));
                    Assert.Equal(r.Start,(UInt128)Read(output,0));
                    Assert.Equal(r.End,(UInt128)Read(output,1)+1);
                    Assert.Equal(r.Counter,Read(output,2));
                    foreach (ulong dimension in new[] {0UL,(ulong)r.Start,(ulong)(r.End-1),ulong.MaxValue})
                        Assert.Equal(roots[i].Counter(dimension),Invoke("CounterCore",Addr(model),(ulong)i,dimension));
                }
                var saved = Enumerable.Range(0,9).Select(i=>Read(model,i)).ToArray();
                Write(input,3*79+2,Read(input,3*79+2)^1);
                Assert.Equal(0UL,Invoke("Fit",Addr(input),extent,rows,Addr(model),8));
                Assert.Equal(saved,Enumerable.Range(0,9).Select(i=>Read(model,i)).ToArray());
                Assert.Equal(0UL,Invoke("Row",Addr(model),8,rows,Addr(output),3));
            }
            // One finite descriptor may represent ulong.MaxValue rows.
            // This is a checked synthetic model, not an observed fit.
            ulong[] huge = [ulong.MaxValue,0,0,1,0,0,1,0];
            for(int i=0;i<huge.Length;i++) Write(model,i,huge[i]);
            Assert.Equal(1UL,Invoke("Validate",Addr(model),8));
            Assert.Equal(1UL,Invoke("CounterCore",Addr(model),ulong.MaxValue-1,ulong.MaxValue-1));
            Assert.Equal(0UL,Invoke("CounterCore",Addr(model),ulong.MaxValue-1,ulong.MaxValue));
            Write(model,6,2); // endpoint multiplication would overflow
            Assert.Equal(0UL,Invoke("Validate",Addr(model),8));
            Write(output,0,9876);
            Assert.Equal(0UL,Invoke("Row",Addr(model),8,0,Addr(output),3));
            Assert.Equal(9876UL,Read(output,0));
        }
        finally { foreach(nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeGeometricStripsMatchManagedRadixWithoutExpandingDimensions()
    {
        const int extent = 384;
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc() { nint p = Marshal.AllocHGlobal(extent * 8); buffers.Add(p); return p; }
        try
        {
            var session = Guid.NewGuid();
            nint lhs = Alloc(), rhs = Alloc(), output = Alloc();
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalStrips" + name], args.AsSpan());
            var rng = new Random(55071);
            PortableCausalBoundary.UniformInterval[] Strips(ulong[] values)
            {
                var runs = new List<PortableCausalBoundary.UniformInterval>();
                for (int i = 0; i < values.Length;)
                {
                    int first = i++;
                    ulong value = values[first];
                    while (i < values.Length && values[i] == value) i++;
                    if (value != 0) runs.Add(new((UInt128)first, (UInt128)i, value));
                }
                return runs.ToArray();
            }
            void Write(nint p, PortableCausalBoundary.UniformInterval[] strips)
            {
                for (int i = 0; i < strips.Length; ++i)
                {
                    Marshal.WriteInt64(p, i * 24, unchecked((long)(ulong)strips[i].Start));
                    Marshal.WriteInt64(p, i * 24 + 8, unchecked((long)(ulong)(strips[i].End - 1)));
                    Marshal.WriteInt64(p, i * 24 + 16, unchecked((long)strips[i].Counter));
                }
            }
            void Check(PortableCausalBoundary.UniformInterval[] a, PortableCausalBoundary.UniformInterval[] b,
                IEnumerable<ulong> dimensions)
            {
                Write(lhs, a); Write(rhs, b);
                var left = PortableCausalBoundary.FromUniformIntervals(session, a);
                var right = PortableCausalBoundary.FromUniformIntervals(session, b);
                var joined = left.Join(right);
                ulong[] args = [Addr(lhs), extent, (ulong)a.Length, Addr(rhs), extent, (ulong)b.Length];
                ulong relation = left.Compare(right) switch {
                    CausalRelation.Equal => 1UL, CausalRelation.Before => 2UL,
                    CausalRelation.After => 3UL, CausalRelation.Concurrent => 4UL,
                    _ => throw new InvalidOperationException()
                };
                Assert.Equal(relation, Invoke("Compare", args));
                var expected = joined.TryUniformIntervals(extent / 3)!;
                Assert.NotNull(expected);
                Assert.Equal((ulong)expected.Length + 1, Invoke("JoinSize", args));
                Assert.Equal((ulong)expected.Length + 1, Invoke("Join", [..args, Addr(output), extent]));
                Assert.Equal(1UL, Invoke("Validate", Addr(output), extent, (ulong)expected.Length));
                for (int i = 0; i < expected.Length; ++i)
                {
                    Assert.Equal(expected[i].Start, (UInt128)Read(output, i * 3));
                    Assert.Equal(expected[i].End, (UInt128)Read(output, i * 3 + 1) + 1);
                    Assert.Equal(expected[i].Counter, Read(output, i * 3 + 2));
                }
                foreach (ulong dimension in dimensions)
                    Assert.Equal(joined.Counter(dimension), Invoke("CounterCore", Addr(output), (ulong)expected.Length, dimension));
                Assert.Equal(0UL, Invoke("Join", [..args, Addr(lhs), extent]));
            }
            for (int trial = 0; trial < 96; ++trial)
            {
                ulong[] a = new ulong[48], b = new ulong[48];
                for (int i = 0; i < a.Length; ++i)
                {
                    a[i] = i % 4 == 0 ? (ulong)rng.Next(5) : i == 0 ? 0 : a[i-1];
                    b[i] = i % 3 == 0 ? (ulong)rng.Next(5) : i == 0 ? 0 : b[i-1];
                }
                Check(Strips(a), Strips(b), Enumerable.Range(0,49).Select(i => (ulong)i));
            }
            UInt128 end = (UInt128)1 << 64;
            Check([], [], [0UL,ulong.MaxValue]);
            Check([new(0,end,7)], [new(1,end-1,9)], [0UL,1UL,1UL<<63,ulong.MaxValue-1,ulong.MaxValue]);
            Check([new(0,1,7)], [new(end-1,end,7)], [0UL,1UL,ulong.MaxValue]);
            Check([new(0,end/2,1)], [new(end/2,end,1)], [0UL,1UL<<63,ulong.MaxValue]);
            // Rejected extent or noncanonical adjacent equal runs cannot
            // mutate the output, including its untouched guard cell.
            Write(lhs, [new(0,1,1),new(1,2,1)]);
            Marshal.WriteInt64(output, 0, 1234567);
            Assert.Equal(0UL, Invoke("Join", Addr(lhs), extent, 2, Addr(rhs), extent, 0, Addr(output), extent));
            Assert.Equal(1234567UL, Read(output, 0));
            Write(lhs, [new(0,end,1)]);
            Assert.Equal(0UL, Invoke("Join", Addr(lhs), extent, 1, Addr(rhs), extent, 0, Addr(output), 2));
            Assert.Equal(1234567UL, Read(output, 0));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeCausalFrontierMatchesManagedAntichainAtEveryAdmittedPrefix()
    {
        const int lanes = 40, extent = 3 + 2 * lanes, edgeExtent = 12;
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint native = Alloc(extent + 1), edges = Alloc(edgeExtent), output = Alloc(lanes * 2);
            ulong Invoke(string name, params ulong[] args) =>
                runtime.Image.Invoke(runtime.AuthorityEntries["TemporalTypedCausalFrontier" + name], args.AsSpan());
            ulong Addr(nint p) => unchecked((ulong)(nuint)p);
            ulong Read(nint p, int i) => unchecked((ulong)Marshal.ReadInt64(p, i * 8));
            ulong[] Image(nint p, int n) => Enumerable.Range(0,n).Select(i => Read(p,i)).ToArray();
            Marshal.WriteInt64(native, extent * 8, 1234567);
            Assert.Equal(1UL, Invoke("Init", Addr(native), extent, lanes));
            Assert.Equal(1UL, Invoke("Snapshot", Addr(native), extent, Addr(output), lanes*2));
            Guid session = Guid.NewGuid();
            var oracle = new PortableCausalFrontier(session);
            var ids = new List<PortableRuntimeEventId>();
            var seq = new ulong[lanes];
            var rng = new Random(55070);
            ulong commit = 0;
            void Check()
            {
                var expected = oracle.Snapshot();
                Assert.Equal(commit, Read(native, 1));
                Assert.Equal((ulong)expected.Length, Read(native, 2));
                Assert.Equal((ulong)expected.Length+1, Invoke("Snapshot", Addr(native), extent, Addr(output), lanes*2));
                for (int i = 0; i < expected.Length; ++i)
                {
                    Assert.Equal(expected[i].Context.Ordinal, Read(output, i*2));
                    Assert.Equal(expected[i].Sequence, Read(output, i*2+1));
                    Assert.Equal(1UL, Invoke("Contains", Addr(native), extent, expected[i].Context.Ordinal, expected[i].Sequence));
                }
                Assert.Equal(1234567UL, Read(native, extent));
            }
            void Advance(int lane, PortableRuntimeEventId[] incoming)
            {
                var id = new PortableRuntimeEventId(new(session, (ulong)lane), ++seq[lane]);
                for (int i = 0; i < incoming.Length; ++i)
                {
                    Marshal.WriteInt64(edges, i*16, (long)incoming[i].Context.Ordinal);
                    Marshal.WriteInt64(edges, i*16+8, (long)incoming[i].Sequence);
                }
                Assert.Equal(1UL, Invoke("Advance", Addr(native), extent, (ulong)lane, id.Sequence,
                    ++commit, Addr(edges), edgeExtent, (ulong)incoming.Length));
                PortableRuntimeEventId? local = id.Sequence == 1 ? null :
                    new PortableRuntimeEventId(id.Context, id.Sequence - 1);
                oracle.AdvanceAdmitted(id, local, incoming);
                ids.Add(id);
                Check();
            }
            for (int i = 0; i < 512; i++)
            {
                int lane = rng.Next(lanes);
                PortableRuntimeEventId[] incoming = i == 0 || i % 3 == 0 ? [] :
                    [ids[rng.Next(ids.Count)], ids[rng.Next(ids.Count)]];
                Advance(lane, incoming);
            }
            // Local interval with a predecessor already dominated by another lane.
            Advance(0, []);
            Advance(1, [ids[^1]]);
            var previous = new PortableRuntimeEventId(new(session, 0), seq[0]);
            var first = new PortableRuntimeEventId(previous.Context, previous.Sequence + 1);
            Assert.False(oracle.Contains(previous));
            const ulong count = 1000000;
            Assert.Equal(1UL, Invoke("AdvanceLocalInterval", Addr(native), extent, 0, first.Sequence, commit+1, count));
            oracle.AdvanceAdmittedLocalInterval(first, previous, (int)count);
            seq[0] += count;
            commit += count;
            Check();
            var before = Image(native, extent);
            // Reject gaps, future parents, duplicate commits, alias and overflow.
            Assert.Equal(0UL, Invoke("AdvanceLocalInterval", Addr(native), extent, 0, seq[0]+2, commit+1, 5));
            Assert.Equal(0UL, Invoke("AdvanceLocalInterval", Addr(native), extent, 0, seq[0]+1, commit+1, ulong.MaxValue));
            Assert.Equal(0UL, Invoke("Advance", Addr(native), extent, 0, seq[0]+1, commit, Addr(edges), edgeExtent, 0));
            Marshal.WriteInt64(edges, 0, 0);
            Marshal.WriteInt64(edges, 8, (long)seq[0]+1);
            Assert.Equal(0UL, Invoke("Advance", Addr(native), extent, 0, seq[0]+1, commit+1, Addr(edges), edgeExtent, 1));
            Assert.Equal(0UL, Invoke("Advance", Addr(native), extent, 0, seq[0]+1, commit+1, Addr(native), extent, 1));
            Assert.Equal(before, Image(native, extent));
            Assert.Equal(0UL, Invoke("Snapshot", Addr(native), extent, Addr(native), extent));
            Assert.Equal(before, Image(native, extent));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeSparseVectorAlgebraMatchesManagedReference()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            var session = Guid.NewGuid();
            var empty = PortableVectorClock.Empty(session);
            var left = empty.Tick(0).Tick(3).Tick(3).Tick(ulong.MaxValue);
            var right = empty.Tick(3).Tick(9).Tick(9);
            nint a = Alloc(16), b = Alloc(16), result = Alloc(16);
            void Write(nint p, PortableVectorClock clock)
            {
                long[] cells = new long[16];
                int index = 0;
                foreach (var lane in clock.Components)
                {
                    cells[index++] = unchecked((long)lane.Dimension);
                    cells[index++] = unchecked((long)lane.Counter);
                }
                Marshal.Copy(cells, 0, p, cells.Length);
            }
            void Check(PortableVectorClock clock)
            {
                int i = 0;
                foreach (var lane in clock.Components)
                {
                    Assert.Equal(lane.Dimension, unchecked((ulong)Marshal.ReadInt64(result, i++ * 8)));
                    Assert.Equal(lane.Counter, unchecked((ulong)Marshal.ReadInt64(result, i++ * 8)));
                }
            }
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Write(a, left); Write(b, right);
            string[] pair = [Address(a), "16", "3", Address(b), "16", "2"];
            Assert.Equal(4L, Invoke("TemporalTypedVectorCompare", pair));
            var joined = left.Join(right);
            Assert.Equal(5L, Invoke("TemporalTypedVectorJoinSize", pair));
            Marshal.WriteInt64(result, 0, 12345);
            Assert.Equal(0L, Invoke("TemporalTypedVectorJoin", [.. pair, Address(result), "6"]));
            Assert.Equal(12345L, Marshal.ReadInt64(result));
            Assert.Equal(0L, Invoke("TemporalTypedVectorJoin", [.. pair, Address(a), "16"]));
            Assert.Equal(5L, Invoke("TemporalTypedVectorJoin", [.. pair, Address(result), "16"]));
            Check(joined);
            Write(b, joined);
            Assert.Equal(2L, Invoke("TemporalTypedVectorCompare", Address(a), "16", "3", Address(b), "16", "4"));
            Assert.Equal(3L, Invoke("TemporalTypedVectorCompare", Address(b), "16", "4", Address(a), "16", "3"));
            Assert.Equal(1L, Invoke("TemporalTypedVectorCompare", Address(a), "16", "3", Address(a), "16", "3"));
            foreach (ulong dimension in new[] { 0UL, 2UL, 3UL, 10UL, ulong.MaxValue })
            {
                var tick = left.Tick(dimension);
                Assert.Equal((long)tick.Components.Length + 1, Invoke("TemporalTypedVectorTick",
                    Address(a), "16", "3", $"0x{dimension:X16}", Address(result), "16"));
                Check(tick);
            }
            // Invalid ordering, zero and overflow must not write output.
            Marshal.WriteInt64(result, 0, 456);
            Marshal.WriteInt64(a, 8, -1);
            Assert.Equal(0L, Invoke("TemporalTypedVectorTick", Address(a), "16", "3", "0", Address(result), "16"));
            Assert.Equal(456L, Marshal.ReadInt64(result));
            Marshal.WriteInt64(a, 8, 0);
            Assert.Equal(0L, Invoke("TemporalTypedVectorJoin", [.. pair, Address(result), "16"]));
            Assert.Equal(456L, Marshal.ReadInt64(result));
            Write(a, left);
            Marshal.WriteInt64(a, 16, 0);
            Assert.Equal(0L, Invoke("TemporalTypedVectorValidate", Address(a), "16", "3"));
            Assert.Equal(0L, Invoke("TemporalTypedVectorValidate", Address(a), "16", "9"));
            Assert.Equal(1L, Invoke("TemporalTypedVectorJoin", Address(a), "16", "0", Address(b), "16", "0", Address(result), "16"));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativePagedReplayCannotPublishOrResumeAfterDivergence(bool confidential)
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint control = Alloc(20), window = Alloc(39), expected = Alloc(39),
                run = Alloc(11), receipt = Alloc(18);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke(confidential ? "TemporalTypedMediumPagedInitConfidentialReplay" : "TemporalTypedMediumPagedInitReplay", Address(control), "20"));
            void Pending(long ordinal)
            {
                Marshal.WriteInt64(control, 0, 5);
                Marshal.WriteInt64(control, 8, ordinal);
                Marshal.WriteInt64(control, 5 * 8, (long)run);
                Marshal.WriteInt64(control, 14 * 8, (long)receipt);
                Marshal.WriteInt64(control, 17 * 8, (long)window);
                Marshal.WriteInt64(control, 18 * 8, 1);
                long[] row = new long[39]; row[3] = ordinal; row[4] = ordinal;
                Marshal.Copy(row, 0, window, row.Length);
                Marshal.Copy(row, 0, expected, row.Length);
                Marshal.WriteInt64(run, 0, 1); Marshal.WriteInt64(receipt, 0, 1);
            }
            long Match(nint evidence, string last) => Invoke("TemporalTypedMediumPagedReplayMatch",
                Address(control), "20", Address(evidence), "39", last);
            Pending(1);
            Assert.Equal(0L, Invoke("TemporalTypedMediumPagedAcknowledge", Address(control), "20", "1"));
            Assert.Equal(0L, Invoke("TemporalTypedJournalProviderRoute", Address(control), "20"));
            Assert.Equal(0L, Match(window, "1"));
            Assert.Equal(1L, Match(expected, "1"));
            Pending(2);
            Marshal.WriteInt64(expected, 38 * 8, 99);
            Assert.Equal(3L, Match(expected, "2"));
            Assert.Equal(3L, Marshal.ReadInt64(control));
            Assert.Equal(0L, Marshal.ReadInt64(run));
            Assert.Equal(0L, Marshal.ReadInt64(receipt));
            Assert.Equal(0L, Match(expected, "2"));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeConfidentialPublicationPolicyRejectsPublicSerializationOfExecutionTurns()
    {
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint p = Marshal.AllocHGlobal(cells * 8); buffers.Add(p); return p; }
        try
        {
            nint control = Alloc(20), window = Alloc(39), segment = Alloc(47),
                request = Alloc(12), scratch = Alloc(44);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInitConfidential", Address(control), "20"));
            Marshal.WriteInt64(control, 0, 5);
            Marshal.WriteInt64(control, 8, 1);
            Marshal.WriteInt64(control, 15 * 8, 1);
            Marshal.WriteInt64(control, 17 * 8, (long)window);
            Marshal.WriteInt64(control, 18 * 8, 1);
            long[] root = new long[39];
            root[1] = 1; root[2] = 1; root[3] = 1; root[4] = 1; root[5] = 8;
            Marshal.Copy(root, 0, window, root.Length);
            long Route() => Invoke("TemporalTypedJournalProviderRoute", Address(control), "20");
            long Prepare() => Invoke("TemporalTypedJournalProviderPrepare", Address(control), "20",
                Address(segment), "47", Address(request), "12", Address(scratch), "352");
            Assert.Equal(1L, Route());
            Assert.Equal(1L, Prepare());
            Marshal.WriteInt64(window, 5 * 8, 7);
            Assert.Equal(0L, Route());
            Assert.Equal(0L, Prepare());
            Marshal.WriteInt64(control, 2 * 8, 1);
            Marshal.WriteInt64(control, 8, 2);
            root[0] = 1; root[4] = 2; root[38] = 1234567;
            Marshal.Copy(root, 0, window, root.Length);
            Assert.Equal(2L, Route());
            Marshal.WriteInt64(segment, 0, 99);
            Marshal.WriteInt64(request, 0, 99);
            Assert.Equal(0L, Prepare());
            Assert.Equal(99L, Marshal.ReadInt64(segment));
            Assert.Equal(99L, Marshal.ReadInt64(request));
        }
        finally { foreach (nint p in buffers) Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void NativeSecretJournalAcknowledgementRequiresIndependentExactPrivateRow()
    {
        var runtime = NativeRuntime.Value;
        nint control = Marshal.AllocHGlobal(20 * 8), window = Marshal.AllocHGlobal(39 * 8),
            frozen = Marshal.AllocHGlobal(39 * 8);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            Assert.Equal(1L, Invoke("TemporalTypedMediumPagedInitConfidential", Address(control), "20"));
            Marshal.WriteInt64(control, 0, 5);
            Marshal.WriteInt64(control, 8, 2);
            Marshal.WriteInt64(control, 2 * 8, 1);
            Marshal.WriteInt64(control, 17 * 8, (long)window);
            Marshal.WriteInt64(control, 18 * 8, 1);
            long[] row = new long[39];
            row[0] = 1; row[3] = 4; row[4] = 2; row[5] = 16; row[38] = 1234567;
            Marshal.Copy(row, 0, window, row.Length);
            Marshal.Copy(row, 0, frozen, row.Length);
            long Ack(nint evidence, string extent = "39", string ordinal = "2") =>
                Invoke("TemporalTypedJournalProviderAcknowledgeSecret", Address(control), "20",
                    Address(evidence), extent, ordinal);
            Assert.Equal(2L, Invoke("TemporalTypedJournalProviderRoute", Address(control), "20"));
            // Even a root-looking kind cannot make an execution turn public.
            Marshal.WriteInt64(window, 5 * 8, 8);
            Assert.Equal(2L, Invoke("TemporalTypedJournalProviderRoute", Address(control), "20"));
            Marshal.WriteInt64(window, 5 * 8, row[5]);
            Marshal.WriteInt64(control, 19 * 8, 7);
            Assert.Equal(0L, Invoke("TemporalTypedJournalProviderRoute", Address(control), "20"));
            Assert.Equal(0L, Ack(frozen));
            Marshal.WriteInt64(control, 19 * 8, 1);
            Assert.Equal(0L, Ack(window)); // alias is not independent evidence
            Assert.Equal(0L, Ack(frozen, "38"));
            Assert.Equal(0L, Ack(frozen, ordinal: "1"));
            Marshal.WriteInt64(control, 18 * 8, 2);
            Assert.Equal(0L, Ack(frozen)); // secret singleton only
            Marshal.WriteInt64(control, 18 * 8, 1);
            for (int i = 0; i < row.Length; i++)
            {
                Marshal.WriteInt64(window, i * 8, row[i] ^ 1);
                Assert.Equal(0L, Ack(frozen));
                Assert.Equal(5L, Marshal.ReadInt64(control));
                Marshal.WriteInt64(window, i * 8, row[i]);
            }
            Assert.Equal(1L, Ack(frozen));
            Assert.Equal(1L, Marshal.ReadInt64(control));
            Assert.Equal(0L, Marshal.ReadInt64(control, 17 * 8));
            Assert.Equal(0L, Ack(frozen));
        }
        finally
        {
            Marshal.FreeHGlobal(frozen); Marshal.FreeHGlobal(window); Marshal.FreeHGlobal(control);
        }
    }

    [Fact]
    public void NativeJournalSegmentRotatesAndReadsAcrossSparseIndexWithoutLosingRows()
    {
        var runtime = NativeRuntime.Value;
        const int width = 39, extent = 59; // 17 records of 3 cells, 2 index cells, 6 header cells
        nint segment = Marshal.AllocHGlobal(extent * 8), next = Marshal.AllocHGlobal(extent * 8),
            row = Marshal.AllocHGlobal(width * 8), decoded = Marshal.AllocHGlobal(width * 8);
        try
        {
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Init(nint chunk, ulong first) => Invoke("TemporalTypedJournalSegmentInit", Address(chunk),
                extent.ToString(), width.ToString(), first.ToString());
            long Append(nint chunk) => Invoke("TemporalTypedJournalSegmentAppend", Address(chunk),
                extent.ToString(), Address(row), width.ToString());
            long Read(nint chunk, ulong ordinal) => Invoke("TemporalTypedJournalSegmentRead", Address(chunk),
                extent.ToString(), ordinal.ToString(), Address(decoded), width.ToString());
            long Validate(nint chunk) => Invoke("TemporalTypedJournalSegmentValidate", Address(chunk), extent.ToString());
            long Seal(nint chunk) => Invoke("TemporalTypedJournalSegmentSeal", Address(chunk), extent.ToString());
            long[] Vector(ulong ordinal)
            {
                long[] cells = new long[width];
                cells[4] = unchecked((long)ordinal);
                cells[38] = unchecked((long)(ordinal ^ ulong.MaxValue));
                return cells;
            }
            Assert.Equal(1L, Init(segment, 100));
            for (ulong ordinal = 100; ordinal < 117; ordinal++)
            {
                Marshal.Copy(Vector(ordinal), 0, row, width);
                Assert.Equal(1L, Append(segment));
            }
            Assert.Equal(17L, Marshal.ReadInt64(segment, 3 * 8));
            Assert.Equal(57L, Marshal.ReadInt64(segment, 4 * 8));
            Assert.Equal(6L, Marshal.ReadInt64(segment, (extent - 1) * 8));
            Assert.Equal(54L, Marshal.ReadInt64(segment, (extent - 2) * 8));
            Marshal.Copy(Vector(117), 0, row, width);
            long[] before = new long[extent], after = new long[extent];
            Marshal.Copy(segment, before, 0, extent);
            Assert.Equal(2L, Append(segment));
            Marshal.Copy(segment, after, 0, extent);
            Assert.Equal(before, after);
            Assert.Equal(1L, Seal(segment));
            Assert.Equal(3L, Append(segment));
            Assert.Equal(1L, Init(next, 117));
            Assert.Equal(1L, Append(next));
            Assert.Equal(1L, Validate(next));
            foreach (ulong ordinal in new ulong[] { 116, 100, 115, 108, 101, 117 })
            {
                Assert.Equal((long)width, Read(ordinal == 117 ? next : segment, ordinal));
                var restored = new long[width];
                Marshal.Copy(decoded, restored, 0, width);
                Assert.Equal(Vector(ordinal), restored);
            }
            Assert.Equal(0L, Read(segment, 99));
            Assert.Equal(0L, Read(segment, 117));
            Marshal.WriteInt64(segment, (extent - 2) * 8, 6); // index points to wrong ordinal
            Marshal.WriteInt64(decoded, 0, 123456);
            Assert.Equal(0L, Read(segment, 116));
            Assert.Equal(123456L, Marshal.ReadInt64(decoded));
            Assert.Equal(0L, Validate(segment));
            Marshal.WriteInt64(segment, (extent - 2) * 8, 54);
            Assert.Equal(1L, Validate(segment));
            Assert.Equal(1L, Init(next, ulong.MaxValue));
            Marshal.Copy(Vector(ulong.MaxValue), 0, row, width);
            Assert.Equal(1L, Append(next));
            Assert.Equal((long)width, Read(next, ulong.MaxValue));
            Assert.Equal(0L, Append(next)); // no ordinal wrap
            Assert.Equal(1L, Seal(next));
        }
        finally
        {
            Marshal.FreeHGlobal(segment); Marshal.FreeHGlobal(next);
            Marshal.FreeHGlobal(row); Marshal.FreeHGlobal(decoded);
        }
    }

    [Fact]
    public void NativeJournalCatalogPagesPreserveRangesAcrossRelocatedChunks()
    {
        const int width = 39, chunkExtent = 64, pageExtent = 12;
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint address = Marshal.AllocHGlobal(cells * 8); buffers.Add(address); return address; }
        try
        {
            nint chunk = Alloc(chunkExtent), relocated = Alloc(chunkExtent), row = Alloc(width),
                page = Alloc(pageExtent), next = Alloc(pageExtent), descriptor = Alloc(3);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long Init(nint catalog, ulong first) => Invoke("TemporalTypedJournalCatalogInit", Address(catalog),
                pageExtent.ToString(), width.ToString(), first.ToString());
            long Add(nint catalog) => Invoke("TemporalTypedJournalCatalogAppend", Address(catalog),
                pageExtent.ToString(), Address(chunk), chunkExtent.ToString());
            long Validate(nint catalog) => Invoke("TemporalTypedJournalCatalogValidate", Address(catalog), pageExtent.ToString());
            long Seal(nint catalog) => Invoke("TemporalTypedJournalCatalogSeal", Address(catalog), pageExtent.ToString());
            long Find(nint catalog, ulong ordinal) => Invoke("TemporalTypedJournalCatalogFind", Address(catalog),
                pageExtent.ToString(), ordinal.ToString(), Address(descriptor), "3");
            long Match(nint candidate) => Invoke("TemporalTypedJournalCatalogMatch", Address(descriptor),
                Address(candidate), chunkExtent.ToString(), width.ToString());
            long[] Snapshot(nint address, int cells)
            {
                var values = new long[cells];
                Marshal.Copy(address, values, 0, cells);
                return values;
            }
            void Build(ulong first, int count)
            {
                Assert.Equal(1L, Invoke("TemporalTypedJournalSegmentInit", Address(chunk),
                    chunkExtent.ToString(), width.ToString(), first.ToString()));
                for (int i = 0; i < count; i++)
                {
                    var cells = new long[width];
                    cells[4] = unchecked((long)(first + (ulong)i));
                    cells[38] = 123 + i;
                    Marshal.Copy(cells, 0, row, width);
                    Assert.Equal(1L, Invoke("TemporalTypedJournalSegmentAppend", Address(chunk),
                        chunkExtent.ToString(), Address(row), width.ToString()));
                }
                Assert.Equal(1L, Invoke("TemporalTypedJournalSegmentSeal", Address(chunk), chunkExtent.ToString()));
            }
            Assert.Equal(1L, Init(page, 100));
            Assert.Equal(0L, Seal(page)); // no empty catalog pages
            Build(100, 2);
            Marshal.Copy(Snapshot(chunk, chunkExtent), 0, relocated, chunkExtent);
            Assert.Equal(1L, Add(page));
            Assert.Equal(0L, Add(page)); // duplicate range
            Build(103, 1);
            Assert.Equal(0L, Add(page)); // gap
            Build(102, 3);
            Assert.Equal(1L, Add(page));
            Assert.Equal(1L, Validate(page));
            Assert.Equal(1L, Find(page, 101));
            Assert.Equal(new long[] { 100, 2, chunkExtent }, Snapshot(descriptor, 3));
            Assert.Equal(1L, Match(relocated)); // same bytes, different address
            Assert.Equal(0L, Match(chunk)); // valid chunk, wrong range
            Assert.Equal(1L, Find(page, 104));
            Assert.Equal(new long[] { 102, 3, chunkExtent }, Snapshot(descriptor, 3));
            Assert.Equal(1L, Match(chunk));
            Assert.Equal(0L, Find(page, 99));
            Assert.Equal(0L, Find(page, 105));
            Assert.Equal(new long[] { 102, 3, chunkExtent }, Snapshot(descriptor, 3));

            Build(105, 1);
            long[] before = Snapshot(page, pageExtent);
            Assert.Equal(2L, Add(page)); // catalog rotation, not event loss
            Assert.Equal(before, Snapshot(page, pageExtent));
            Assert.Equal(1L, Seal(page));
            Assert.Equal(3L, Add(page));
            Assert.Equal(1L, Init(next, 105));
            Assert.Equal(1L, Add(next));
            Assert.Equal(1L, Find(next, 105));
            Assert.Equal(1L, Match(chunk));
            Assert.Equal(1L, Seal(next));
            Marshal.WriteInt64(page, 9 * 8, 103); // corrupt second range
            Assert.Equal(0L, Validate(page));
            Marshal.WriteInt64(page, 9 * 8, 102);
            Assert.Equal(1L, Validate(page));

            Assert.Equal(1L, Init(next, ulong.MaxValue));
            Build(ulong.MaxValue, 1);
            Assert.Equal(1L, Add(next));
            Assert.Equal(1L, Find(next, ulong.MaxValue));
            Assert.Equal(1L, Match(chunk));
            Assert.Equal(0L, Add(next)); // no wrapped successor
            Assert.Equal(1L, Seal(next));
        }
        finally { foreach (nint address in buffers) Marshal.FreeHGlobal(address); }
    }

    [Fact]
    public void NativeJournalDirectoryDescendsLevelsAndRotatesWithoutResidentPointers()
    {
        const int width = 39, chunkExtent = 64, pageExtent = 9, nodeExtent = 13;
        var runtime = NativeRuntime.Value;
        var buffers = new List<nint>();
        nint Alloc(int cells) { nint address = Marshal.AllocHGlobal(cells * 8); buffers.Add(address); return address; }
        try
        {
            nint chunk = Alloc(chunkExtent), row = Alloc(width), restored = Alloc(width),
                p1 = Alloc(pageExtent), p2 = Alloc(pageExtent), p3 = Alloc(pageExtent),
                left = Alloc(nodeExtent), right = Alloc(nodeExtent), root = Alloc(nodeExtent),
                moved = Alloc(nodeExtent), childRef = Alloc(4), descriptor = Alloc(3);
            long Invoke(string name, params string[] args)
            {
                return unchecked((long)runtime.Image.Invoke(runtime.AuthorityEntries[name], args));
            }
            long[] Snapshot(nint address, int cells)
            {
                var values = new long[cells];
                Marshal.Copy(address, values, 0, cells);
                return values;
            }
            void BuildPage(nint page, ulong first)
            {
                Assert.Equal(1L, Invoke("TemporalTypedJournalSegmentInit", Address(chunk),
                    chunkExtent.ToString(), width.ToString(), first.ToString()));
                var values = new long[width];
                values[4] = unchecked((long)first);
                values[38] = 123;
                Marshal.Copy(values, 0, row, width);
                Assert.Equal(1L, Invoke("TemporalTypedJournalSegmentAppend", Address(chunk),
                    chunkExtent.ToString(), Address(row), width.ToString()));
                Assert.Equal(1L, Invoke("TemporalTypedJournalSegmentSeal", Address(chunk), chunkExtent.ToString()));
                Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogInit", Address(page),
                    pageExtent.ToString(), width.ToString(), first.ToString()));
                Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogAppend", Address(page),
                    pageExtent.ToString(), Address(chunk), chunkExtent.ToString()));
                Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogSeal", Address(page), pageExtent.ToString()));
            }
            long Init(nint node, int level, ulong first) => Invoke("TemporalTypedJournalDirectoryInit", Address(node),
                nodeExtent.ToString(), width.ToString(), level.ToString(), first.ToString());
            long Add(nint node, nint child, int extent) => Invoke("TemporalTypedJournalDirectoryAppend", Address(node),
                nodeExtent.ToString(), Address(child), extent.ToString());
            long Seal(nint node) => Invoke("TemporalTypedJournalDirectorySeal", Address(node), nodeExtent.ToString());
            long Validate(nint node) => Invoke("TemporalTypedJournalDirectoryValidate", Address(node), nodeExtent.ToString());
            long Find(nint node, ulong ordinal) => Invoke("TemporalTypedJournalDirectoryFind", Address(node),
                nodeExtent.ToString(), ordinal.ToString(), Address(childRef), "4");
            long Match(nint child, int extent) => Invoke("TemporalTypedJournalDirectoryMatch", Address(childRef),
                Address(child), extent.ToString(), width.ToString());

            BuildPage(p1, 100);
            BuildPage(p2, 101);
            BuildPage(p3, 102);
            Assert.Equal(1L, Init(left, 1, 100));
            Assert.Equal(0L, Add(left, p2, pageExtent)); // gap
            Assert.Equal(1L, Add(left, p1, pageExtent));
            Assert.Equal(0L, Add(left, p1, pageExtent)); // duplicate
            Assert.Equal(1L, Add(left, p2, pageExtent));
            long[] before = Snapshot(left, nodeExtent);
            Assert.Equal(2L, Add(left, p3, pageExtent));
            Assert.Equal(before, Snapshot(left, nodeExtent));
            Assert.Equal(1L, Seal(left));
            Assert.Equal(3L, Add(left, p3, pageExtent));
            Assert.Equal(1L, Init(right, 1, 102));
            Assert.Equal(1L, Add(right, p3, pageExtent));
            Assert.Equal(1L, Seal(right));
            Assert.Equal(1L, Init(root, 2, 100));
            Assert.Equal(0L, Add(root, p1, pageExtent)); // wrong level
            Assert.Equal(1L, Add(root, left, nodeExtent));
            Assert.Equal(1L, Add(root, right, nodeExtent));
            Assert.Equal(1L, Seal(root));
            Marshal.Copy(Snapshot(right, nodeExtent), 0, moved, nodeExtent);
            Assert.Equal(1L, Find(root, 102));
            Assert.Equal(new long[] { 1, 102, 102, nodeExtent }, Snapshot(childRef, 4));
            Assert.Equal(0L, Match(left, nodeExtent));
            Assert.Equal(1L, Match(moved, nodeExtent));
            Assert.Equal(1L, Find(moved, 102));
            Assert.Equal(new long[] { 0, 102, 102, pageExtent }, Snapshot(childRef, 4));
            Assert.Equal(0L, Match(p2, pageExtent));
            Assert.Equal(1L, Match(p3, pageExtent));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogFind", Address(p3), pageExtent.ToString(),
                "102", Address(descriptor), "3"));
            Assert.Equal(1L, Invoke("TemporalTypedJournalCatalogMatch", Address(descriptor), Address(chunk),
                chunkExtent.ToString(), width.ToString()));
            Assert.Equal((long)width, Invoke("TemporalTypedJournalSegmentRead", Address(chunk),
                chunkExtent.ToString(), "102", Address(restored), width.ToString()));
            Assert.Equal(Snapshot(row, width), Snapshot(restored, width));
            Assert.Equal(0L, Find(root, 103));
            Assert.Equal(0L, Find(root, 99));
            Assert.Equal(1L, Find(root, 100));
            Assert.Equal(new long[] { 1, 100, 101, nodeExtent }, Snapshot(childRef, 4));
            Marshal.WriteInt64(root, 10 * 8, 103);
            Assert.Equal(0L, Validate(root)); // corrupt range
            Marshal.WriteInt64(root, 10 * 8, 102);
            Assert.Equal(1L, Validate(root));

            BuildPage(p3, ulong.MaxValue);
            Assert.Equal(1L, Init(right, 1, ulong.MaxValue));
            Assert.Equal(1L, Add(right, p3, pageExtent));
            Assert.Equal(0L, Add(right, p3, pageExtent)); // no wrap
            Assert.Equal(1L, Seal(right));
            Assert.Equal(1L, Find(right, ulong.MaxValue));
            Assert.Equal(1L, Match(p3, pageExtent));
        }
        finally { foreach (nint address in buffers) Marshal.FreeHGlobal(address); }
    }

    private sealed record RuntimeCompilation(NativeStack.Resident Image, int RawEntry, int ModuleEntry, int AdmissionEntry,
        IReadOnlyDictionary<string, int> AuthorityEntries);

    private static readonly Lazy<RuntimeCompilation> NativeRuntime = new(() =>
    {
        string source = TemporalRuntimeSource.Compose(Path.Combine(AppContext.BaseDirectory, "temporal-runtime"));
        var cache = NativeRuntimeTestCache.Open(source);
        NativeRuntimeTestCache.Artifact Build()
        {
            var compiled = SourceCompiler.CompileSemantic(source, processImage: false);
            var functions = compiled.Module.Functions.ToArray();
            Assert.All(functions, f =>
            {
                Assert.Empty(f.Locals?.Functions ?? []);
                Assert.Empty(f.Locals?.Actions ?? []);
            });
            string[] names = functions.Select(f => f.Name).ToArray();
            byte[] runtime = PortableModuleFormat.Encode(compiled.Module,
                contractManifest: null, includeIndexedExecutable: true, portableContracts: compiled.PortableContracts,
                executionProfile: PortableExecutionProfile.UnsafeCells, omitSyntaxTokens: true);
            Assert.InRange(runtime.Length, 1, PortableModuleFormat.MaxModuleBytes);
            var native = TemporalRuntimeSource.CompileWithAffineForm(runtime, Entry(names, "TemporalTypedAffinePoweredFormNative"));
            Assert.Contains("; certified affine dynamic form; trusted runtime helper", native.Assembly);
            return new NativeRuntimeTestCache.Artifact(names, NativeStack.Resident.Assemble(native,
                minimalAssemblyOptimization: true, assembler: cache?.Assembler));
        }
        static int Entry(string[] names, string name)
        {
            int index = Array.IndexOf(names, name);
            Assert.True(index >= 0, $"Missing runtime entry '{name}'.");
            return index;
        }
        var artifact = cache is null ? Build() : cache.GetOrBuild(Build);
        var authorityEntries = artifact.FunctionNames.Select((name, index) => (name, index))
            .Where(f => f.name.StartsWith("TemporalAuthority", StringComparison.Ordinal) || f.name.StartsWith("Sha", StringComparison.Ordinal) || f.name.StartsWith("TemporalTyped", StringComparison.Ordinal) || f.name == "TemporalRunPreparedOwned")
            .ToDictionary(f => f.name, f => f.index, StringComparer.Ordinal);
        // Only immutable RX code is shared. Each invocation retains the original
        // caller-owned state and stack ABI; fresh CI runs never read this cache.
        int raw = Entry(artifact.FunctionNames, "TemporalRun");
        int module = Entry(artifact.FunctionNames, "TemporalRunModule");
        int admission = Entry(artifact.FunctionNames, "TemporalAdmit");
        return new RuntimeCompilation(new NativeStack.Resident(artifact.Code, artifact.FunctionNames.Length),
            raw, module, admission, authorityEntries);
    });

    [Theory]
    [InlineData("push 1;\npush 2;\n2dup;\nreturn;", 2)]
    [InlineData("push 1;\npush 2;\npush 3;\npush 4;\n2swap;\nreturn;", 2)]
    [InlineData("push 1;\npush 2;\npush 3;\npush 4;\npush 5;\npush 6;\n2rot;\nreturn;", 2)]
    [InlineData("push 1;\npush 2;\npush 3;\npush 4;\n2over;\nreturn;", 2)]
    [InlineData("push 18;\npush 1;\npush 56;\nshl;\npush16 7;\nreturn;", 4609)]
    [InlineData("push 1;\npush 2;\npush 3;\nroll16 2;\nreturn;", 1)]
    [InlineData("push 1;\npush 2;\npush 3;\ndrop16 1;\nadd;\nreturn;", 4)]
    public void ExplicitStackVectorsMatchBothReferences(string body, long expected)
    {
        byte[] image = Image(body);
        var managed = PortableTemporalScalarReference.Run(image, [0], quantum: 2);
        Assert.Equal((ulong)expected, Assert.Single(managed.Results));
        ulong[] rows = RunNative(image, 1, 2, 128, module: true);
        Assert.NotEmpty(rows);
        Assert.Equal((ulong)expected, rows[^10]); // result in penultimate row (RETURN)
        var native = PortableX64Backend.Compile(image);
        Assert.Equal(expected, Assert.Single(NativeStack.Run($"call {native.GetFunctionLabel(0)}\npush rax", 1, native.Assembly)));
    }

    private static string Address(nint address) => $"0x{unchecked((ulong)(nuint)address):X16}";
}
