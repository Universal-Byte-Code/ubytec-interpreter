using Ubytec.Language.AST;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public class PortableX64BackendTests
{
    private const string LocalCallSource = """
        export Main as Execute (t_int64) -> t_int64
        module (name:"portable-x64", version:"0.1", author:"Ubytec")
        {
            func Twice(t_int64 value) -> t_int64
            {
                load value;
                push 2;
                mul;
                return;
            }

            func Main(t_int64 value) -> t_int64
            {
                load value;
                call Twice;
                push 1;
                add;
                return;
            }
        }
        """;

    private const string ImportSource = """
        import Remote from math.Twice (t_int64) -> t_int64
        export Main as Execute (t_int64) -> t_int64
        module (name:"portable-import", version:"0.1", author:"Ubytec")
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

    [Fact]
    public void PortableBinaryBackendMatchesSourceBackendForLocalCall()
    {
        SourceCompilation source = SourceCompiler.Compile(LocalCallSource, emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        PortableBinaryModule binary = PortableBinaryCodec.Decode(bytes);
        PortableExecutableExport export = Assert.Single(binary.Executable!.Exports);

        PortableX64Compilation portable = PortableX64Backend.Compile(bytes);
        string portableLabel = portable.GetFunctionLabel(checked((int)export.FunctionIndex));

        long sourceResult = RunOneArgument(source.Assembly, source.GetFunctionLabel("Main"), 41);
        long portableResult = RunOneArgument(portable.Assembly, portableLabel, 41);

        Assert.Equal(83, sourceResult);
        Assert.Equal(sourceResult, portableResult);
    }

    [Theory]
    [InlineData("push 10;\npush 3;\nswap;\nsub;\npush 2;\nmul;\nreturn;", -14L)]
    [InlineData("t_int64 value 5;\nload value;\npush 7;\nadd;\nstore value;\nload value;\nreturn;", 12L)]
    [InlineData("readonly local t_int64 a 19;\nlocal t_int64 b 23;\nt_int64 c = @a + @b;\nreturn @c;", 42L)]
    [InlineData("local readonly t_int64 a 19;\nlocal t_int64 b 23;\nt_int64 c = @a + @b;\nreturn @c;", 42L)]
    [InlineData("push 11;\npush 22;\npush 33;\npick 2;\nadd;\nroll 2;\nsub;\nreturn;", 33L)]
    public void PortableBinaryBackendMatchesSourceForStackAndFrameSemantics(string body, long expected)
    {
        string sourceText = ExportedMain(body);
        SourceCompilation source = SourceCompiler.Compile(sourceText, emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        PortableX64Compilation portable = PortableX64Backend.Compile(bytes);
        PortableExecutableExport export = Assert.Single(PortableBinaryCodec.Decode(bytes).Executable!.Exports);

        long sourceResult = RunNoArguments(source.Assembly, source.GetFunctionLabel("Main"));
        long portableResult = RunNoArguments(
            portable.Assembly,
            portable.GetFunctionLabel(checked((int)export.FunctionIndex)));

        Assert.Equal(expected, sourceResult);
        Assert.Equal(sourceResult, portableResult);
    }

    [Theory]
    [InlineData("push 2;\nswitch;\nbranch 1;\npush 10;\nend;\nbranch 2;\npush 42;\nend;\ndefault;\npush 99;\nend;\nreturn;", 42L)]
    [InlineData("push 3;\nswitch;\nbranch 1;\npush 10;\nend;\ndefault;\npush 99;\nend;\nreturn;", 99L)]
    [InlineData("push 2;\nswitch;\nbranch 2;\npush 3;\nswitch;\nbranch 3;\npush 42;\nend;\ndefault;\npush 0;\nend;\nend;\ndefault;\npush 99;\nend;\nreturn;", 42L)]
    [InlineData("push 42;\npush 1;\nswitch;\nbranch 1;\nbreak;\nend;\nbranch 1;\npop;\npush 99;\nend;\nend;\nreturn;", 42L)]
    [InlineData("push 42;\npush 9;\nswitch;\nbranch 1;\npop;\npush 99;\nend;\nend;\nreturn;", 42L)]
    public void PortableSwitchMatchesLegacy(string body, long expected)
    {
        SourceCompilation source = SourceCompiler.Compile(ExportedMain(body), emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        PortableBinaryVerifier.Verify(bytes);
        Assert.Equal(bytes, PortableBinaryCodec.Encode(PortableBinaryCodec.Decode(bytes)));
        PortableX64Compilation portable = PortableX64Backend.Compile(bytes);
        Assert.Equal(expected, RunNoArguments(source.Assembly, source.GetFunctionLabel("Main")));
        Assert.Equal(expected, RunNoArguments(portable.Assembly, portable.GetFunctionLabel(0)));
    }

    [Theory]
    [InlineData(0x11, 0, 42L)]
    [InlineData(0x18, 1, 42L)]
    [InlineData(0x1D, 1, 7L)]
    [InlineData(0x1E, 1, 7L)]
    public void PortableExtendedStackWireRoundTripsAndExecutes(int opcode, int index, long expected)
    {
        SourceCompilation source = SourceCompiler.Compile(ExportedMain("push 42;\nreturn;"), emitProcessEntryPoint: false);
        PortableBinaryModule binary = PortableBinaryCodec.Decode(EncodeIndexed(source));
        PortableExecutableModule executable = binary.Executable!;
        PortableInstruction[] initial = opcode == 0x11
            ? [new PortablePushInstruction([42])]
            : [new PortablePushInstruction([7]), new PortablePushInstruction([42])];
        PortableInstruction[] code = [.. initial,
            new PortableExtendedStackInstruction((byte)opcode, (ushort)index),
            new PortableReturnInstruction(null)];
        var functions = executable.Functions.ToArray();
        functions[0] = functions[0] with { Instructions = code };
        byte[] bytes = PortableBinaryCodec.Encode(binary with { Executable = executable with { Functions = functions } });
        PortableBinaryVerifier.Verify(bytes);
        Assert.Equal(bytes, PortableBinaryCodec.Encode(PortableBinaryCodec.Decode(bytes)));
        PortableX64Compilation portable = PortableX64Backend.Compile(bytes);
        Assert.Equal(expected, RunNoArguments(portable.Assembly, portable.GetFunctionLabel(0)));
    }

    [Theory]
    [InlineData(0x11, 7)]
    [InlineData(0x18, 1)]
    [InlineData(0x1D, 1)]
    [InlineData(0x1E, 1)]
    public void IndependentVerifierRejectsExtendedAccessOutsideEvaluationStack(int opcode, int index)
    {
        SourceCompilation source = SourceCompiler.Compile(ExportedMain("push 42;\nreturn;"), emitProcessEntryPoint: false);
        PortableBinaryModule binary = PortableBinaryCodec.Decode(EncodeIndexed(source));
        PortableExecutableModule executable = binary.Executable!;
        var functions = executable.Functions.ToArray();
        functions[0] = functions[0] with
        {
            Instructions = [new PortablePushInstruction([42]),
                new PortableExtendedStackInstruction((byte)opcode, (ushort)index),
                new PortableReturnInstruction(null)]
        };
        byte[] bytes = PortableBinaryCodec.Encode(binary with { Executable = executable with { Functions = functions } });
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(bytes));
        Assert.Throws<InvalidDataException>(() => PortableX64Backend.Compile(bytes));
    }

    [Fact]
    public void PortableBinaryBackendMatchesSourceForFunctionAddressAndIndirectCall()
    {
        const string sourceText = """
            export Main as Execute () -> t_int64
            module (name:"portable-calli", version:"0.1", author:"Ubytec")
            {
                func Difference(t_int64 left, t_int64 right) -> t_int64
                {
                    load left;
                    load right;
                    sub;
                    return;
                }

                func Main() -> t_int64
                {
                    push 20;
                    push 3;
                    fnaddr Difference;
                    calli 2 t_int64;
                    return;
                }
            }
            """;
        SourceCompilation source = SourceCompiler.Compile(sourceText, emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        PortableExecutableExport export = Assert.Single(PortableBinaryCodec.Decode(bytes).Executable!.Exports);
        PortableX64Compilation portable = PortableX64Backend.Compile(bytes);

        long sourceResult = RunNoArguments(source.Assembly, source.GetFunctionLabel("Main"));
        long portableResult = RunNoArguments(
            portable.Assembly,
            portable.GetFunctionLabel(checked((int)export.FunctionIndex)));

        Assert.Equal(17, sourceResult);
        Assert.Equal(sourceResult, portableResult);
    }

    [Fact]
    public void PortableBinaryBackendUsesOnlyIndexDerivedNativeIdentity()
    {
        SourceCompilation source = SourceCompiler.Compile(LocalCallSource, emitProcessEntryPoint: false);
        PortableX64Compilation portable = PortableX64Backend.Compile(EncodeIndexed(source));

        Assert.DoesNotContain("Main", portable.Assembly);
        Assert.DoesNotContain("Twice", portable.Assembly);
        Assert.DoesNotContain("Execute", portable.Assembly);
        Assert.Contains("ubytec_binary_f_", portable.Assembly);
        Assert.Contains("ubytec_binary_export_0", portable.Assembly);
    }

    [Fact]
    public void PortableImportsRemainUnresolvedIndexSlots()
    {
        SourceCompilation source = SourceCompiler.Compile(
            ImportSource,
            emitProcessEntryPoint: false,
            enableModuleCalls: true);
        PortableX64Compilation portable = PortableX64Backend.Compile(EncodeIndexed(source));

        string import = Assert.Single(portable.ImportLabels);
        Assert.Equal("ubytec_binary_import_0", import);
        Assert.Contains("extern ubytec_binary_import_0", portable.Assembly);
        Assert.Contains("call ubytec_binary_import_0", portable.Assembly);
        Assert.DoesNotContain("math", portable.Assembly);
        Assert.DoesNotContain("Remote", portable.Assembly);
    }

    [Fact]
    public void TypedPortableInputStillPassesIndependentVerifier()
    {
        SourceCompilation source = SourceCompiler.Compile(LocalCallSource, emitProcessEntryPoint: false);
        PortableBinaryModule binary = PortableBinaryCodec.Decode(EncodeIndexed(source));
        PortableExecutableModule executable = binary.Executable!;
        PortableExecutableType[] types = executable.Types.ToArray();
        types[0] = types[0] with
        {
            Modifiers = types[0].Modifiers | (TypeModifiers)unchecked((int)0x80000000u)
        };
        PortableBinaryModule malformed = binary with
        {
            Executable = executable with { Types = types }
        };

        Assert.Throws<InvalidDataException>(() => PortableX64Backend.Compile(malformed));
    }

    [Fact]
    public void PortableBinaryBackendRejectsAstOnlyModules()
    {
        const string sourceText = """
            module (name:"ast-only-x64", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    push 42;
                    return;
                }
            }
            """;
        SourceCompilation source = SourceCompiler.Compile(sourceText, emitProcessEntryPoint: false);
        byte[] bytes = PortableModuleFormat.Encode(source.Module);

        Assert.Throws<NotSupportedException>(() => PortableX64Backend.Compile(bytes));
    }

    [Fact]
    public void ScalarValueGraphPreservesNonCommutativeDataDependencies()
    {
        SourceCompilation source = SourceCompiler.Compile(
            ExportedMain("push 10;\npush 3;\nsub;\npush 2;\nmul;\nreturn;"),
            emitProcessEntryPoint: false);
        var region = Assert.Single(PortableScalarValueGraph.Analyze(EncodeIndexed(source)));
        Assert.Empty(region.LiveIns);
        Assert.Equal(5, region.InstructionCount);
        var nodes = region.Nodes;
        Assert.Equal(PortableScalarValueKind.Constant, nodes[0].Kind);
        Assert.Equal(0x21, (int)nodes[2].Opcode);
        Assert.Equal(new[] { nodes[0].Result!.Value, nodes[1].Result!.Value }, nodes[2].Inputs);
        Assert.Equal(new[] { nodes[2].Result!.Value, nodes[3].Result!.Value }, nodes[4].Inputs);
        Assert.Equal(nodes[4].Result!.Value, Assert.Single(region.LiveOuts));
        Assert.Equal(5, nodes.Select(node => node.Result).Distinct().Count());
    }

    [Fact]
    public void ScalarValueGraphSeparatesCallsAndRepresentsLiveInStackValues()
    {
        SourceCompilation source = SourceCompiler.Compile(LocalCallSource, emitProcessEntryPoint: false);
        var regions = PortableScalarValueGraph.Analyze(EncodeIndexed(source))
            .Where(region => region.FunctionIndex == 1).ToArray();
        Assert.Equal(2, regions.Length);
        Assert.Equal(PortableScalarValueKind.FrameRead, Assert.Single(regions[0].Nodes).Kind);
        var after = regions[1];
        int liveIn = Assert.Single(after.LiveIns);
        Assert.Equal(2, after.Nodes.Count);
        Assert.Equal(new[] { liveIn, after.Nodes[0].Result!.Value }, after.Nodes[1].Inputs);
        Assert.Equal(after.Nodes[1].Result!.Value, Assert.Single(after.LiveOuts));
        Assert.True(after.StartInstruction > regions[0].StartInstruction + regions[0].InstructionCount);
    }

    [Fact]
    public void ScalarValueGraphRetainsOrderedFrameWrites()
    {
        SourceCompilation source = SourceCompiler.Compile(
            ExportedMain("t_int64 value 5;\nload value;\npush 7;\nadd;\nstore value;\nload value;\nreturn;"),
            emitProcessEntryPoint: false);
        var regions = PortableScalarValueGraph.Analyze(EncodeIndexed(source));
        var region = Assert.Single(regions.Where(r => r.Nodes.Any(n => n.Kind == PortableScalarValueKind.FrameWrite)));
        var write = Assert.Single(region.Nodes.Where(n => n.Kind == PortableScalarValueKind.FrameWrite));
        Assert.Null(write.Result);
        Assert.Single(write.Inputs);
        var reads = region.Nodes.Where(n => n.Kind == PortableScalarValueKind.FrameRead).ToArray();
        Assert.Equal(2, reads.Length);
        Assert.Equal(write.BindingIndex, reads[0].BindingIndex);
        Assert.Equal(write.BindingIndex, reads[1].BindingIndex);
        Assert.True(reads[0].InstructionIndex < write.InstructionIndex);
        Assert.True(write.InstructionIndex < reads[1].InstructionIndex);
        Assert.NotEqual(reads[0].Result, reads[1].Result);
    }

    [Theory]
    [InlineData("push 10;\npush 3;\nsub;\npush 2;\nmul;\nreturn;", 14L)]
    [InlineData("t_int64 value 5;\nload value;\npush 7;\nadd;\nstore value;\nload value;\nreturn;", 12L)]
    [InlineData("push 3;\npush 10;\nsub;\nreturn;", -7L)]
    [InlineData("push 11;\npush 22;\npush 33;\nadd;\nadd;\nreturn;", 66L)]
    [InlineData("push 10;\npush 3;\ngt;\nreturn;", 1L)]
    public void ScalarRegionLoweringMatchesOriginal(string body, long expected)
    {
        var source = SourceCompiler.Compile(ExportedMain(body), emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        var original = PortableX64Backend.Compile(bytes);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarRegions: true);
        Assert.Equal(expected, RunNoArguments(original.Assembly, original.GetFunctionLabel(0)));
        Assert.Equal(expected, RunNoArguments(optimized.Assembly, optimized.GetFunctionLabel(0)));
        if (body.StartsWith("push 10;\npush 3;\nsub;", StringComparison.Ordinal))
        {
            Assert.Contains("sub rax, rcx", optimized.Assembly);
            Assert.True(optimized.Assembly.Split("push ").Length < original.Assembly.Split("push ").Length);
        }
    }

    [Fact]
    public void ScalarRegionsDoNotLowerFunctionsWithCalls()
    {
        var source = SourceCompiler.Compile(LocalCallSource, emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        var original = PortableX64Backend.Compile(bytes);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarRegions: true);
        Assert.Equal(83L, RunOneArgument(optimized.Assembly, optimized.GetFunctionLabel(1), 41));
        string originalCaller = original.Assembly[original.Assembly.IndexOf(original.GetFunctionLabel(1) + ":", StringComparison.Ordinal)..];
        string optimizedCaller = optimized.Assembly[optimized.Assembly.IndexOf(optimized.GetFunctionLabel(1) + ":", StringComparison.Ordinal)..];
        Assert.Equal(originalCaller, optimizedCaller);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(17L)]
    [InlineData(1000L)]
    public void ScalarRegionLoweringAdmitsNormalizedWhileAndIncrement(long count)
    {
        const string sourceText = """
            export Main as Execute (t_uint64) -> t_uint64
            module (name:"scalar-loop",version:"0.1",author:"Ubytec")
            {
                func Main(t_uint64 count) -> t_uint64
                {
                    local
                    {
                        t_uint64 i 0
                        t_uint64 x 0
                    }
                    x = 123;
                    while @i < @count;
                        x = (@x * 33 + @i) & 1048575;
                        ++i;
                    end;
                    return @x;
                }
            }
            """;
        var source = SourceCompiler.Compile(sourceText, emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        var original = PortableX64Backend.Compile(bytes);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarRegions: true);
        long expected = 123;
        for (long i = 0; i < count; i++) expected = (expected * 33 + i) & 1048575;
        Assert.Equal(expected, RunOneArgument(original.Assembly, original.GetFunctionLabel(0), count));
        Assert.Equal(expected, RunOneArgument(optimized.Assembly, optimized.GetFunctionLabel(0), count));
        Assert.Contains("; scalar-region f0 ", optimized.Assembly);
        Assert.True(optimized.Assembly.Split("push ").Length < original.Assembly.Split("push ").Length);
    }

    [Fact]
    public void ScalarRegionLoweringKeepsPermutationBoundariesAndUsesThirdRegister()
    {
        const string body = "push 10;\npush 20;\npush 30;\nadd;\nadd;\ndup;\nadd;\nreturn;";
        var source = SourceCompiler.Compile(ExportedMain(body), emitProcessEntryPoint: false);
        byte[] bytes = EncodeIndexed(source);
        var original = PortableX64Backend.Compile(bytes);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarRegions: true);
        Assert.Equal(120L, RunNoArguments(original.Assembly, original.GetFunctionLabel(0)));
        Assert.Equal(120L, RunNoArguments(optimized.Assembly, optimized.GetFunctionLabel(0)));
        Assert.Contains("mov rdx,", optimized.Assembly);
        Assert.Contains("; scalar-region f0 ", optimized.Assembly);
        Assert.True(optimized.Assembly.Split("push ").Length < original.Assembly.Split("push ").Length);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(17L)]
    [InlineData(1000L)]
    public void ScalarFrameRegistersPreserveLoopValuesAndCallerRegisters(long count)
    {
        const string sourceText = """
            export Main as Execute (t_uint64) -> t_uint64
            module (name:"scalar-frame-loop",version:"0.1",author:"Ubytec")
            {
                func Main(t_uint64 count) -> t_uint64
                {
                    local
                    {
                        t_uint64 i 0
                        t_uint64 x 0
                    }
                    x = 123;
                    while @i < @count;
                        x = (@x * 33 + @i) & 1048575;
                        ++i;
                    end;
                    return @x;
                }
            }
            """;
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(sourceText, emitProcessEntryPoint: false));
        var original = PortableX64Backend.Compile(bytes, optimizeScalarRegions: true);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarFrameRegisters: true);
        long expected = RunOneArgument(original.Assembly, original.GetFunctionLabel(0), count);
        Assert.Equal(expected, RunOneArgument(optimized.Assembly, optimized.GetFunctionLabel(0), count));
        Assert.Contains("; scalar-frame f0 ", optimized.Assembly);
        Assert.Contains("r12", optimized.Assembly);
        Assert.Contains("r13", optimized.Assembly);
        string body = $"mov r12, 12345\nmov r13, 67890\nmov rax, {count}\npush rax\ncall {optimized.GetFunctionLabel(0)}\nadd rsp, 8\npush rax\npush r12\npush r13";
        var result = NativeStack.Run(body, 3, optimized.Assembly);
        Assert.Contains(expected, result);
        Assert.Contains(12345L, result);
        Assert.Contains(67890L, result);
    }

    [Theory]
    [InlineData("push 123;\npush 33;\nmul;\nreturn;", 4059L, true)]
    [InlineData("push 123;\npush 3;\nsub;\nreturn;", 120L, true)]
    [InlineData("push 123;\npush 2147483647;\nand;\nreturn;", 123L, true)]
    [InlineData("push 1;\npush 2147483648;\nadd;\nreturn;", 2147483649L, false)]
    [InlineData("push 1;\npush 4294967295;\nadd;\nreturn;", 4294967296L, false)]
    [InlineData("push 123;\npush 123;\neq;\nreturn;", 1L, true)]
    public void ScalarImmediateLoweringPreservesExactCellBits(string body, long expected, bool usesImmediate)
    {
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(ExportedMain(body), emitProcessEntryPoint: false));
        var original = PortableX64Backend.Compile(bytes, optimizeScalarRegions: true);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarImmediates: true);
        Assert.Equal(expected, RunNoArguments(original.Assembly, original.GetFunctionLabel(0)));
        Assert.Equal(expected, RunNoArguments(optimized.Assembly, optimized.GetFunctionLabel(0)));
        Assert.Equal(usesImmediate, optimized.Assembly.Contains("; scalar-immediate", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("push 3;\npush 5;\nlt;", 11L)]
    [InlineData("push 5;\npush 3;\nlt;", 22L)]
    [InlineData("push 3;\npush 5;\nlt;\npush 0;\neq;", 22L)]
    [InlineData("push 5;\npush 3;\nlt;\npush 0;\neq;", 11L)]
    [InlineData("push 3;\npush 5;\nlt;\npush 0;\nneq;", 11L)]
    [InlineData("push 5;\npush 3;\nlt;\npush 0;\nneq;", 22L)]
    [InlineData("push 0;\npush 1;\nsub;\npush 1;\nlt;", 11L)]
    [InlineData("push 0;\npush 1;\nsub;\npush 1;\nult;", 22L)]
    public void ScalarBranchLoweringPreservesSignedUnsignedAndInvertedPredicates(string condition, long expected)
    {
        string body = condition + "\nif;\npush 11;\nelse;\npush 22;\nend;\nreturn;";
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(ExportedMain(body), emitProcessEntryPoint: false));
        var original = PortableX64Backend.Compile(bytes, optimizeScalarImmediates: true);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarImmediates: true, optimizeScalarBranches: true);
        Assert.Equal(expected, RunNoArguments(original.Assembly, original.GetFunctionLabel(0)));
        Assert.Equal(expected, RunNoArguments(optimized.Assembly, optimized.GetFunctionLabel(0)));
        Assert.Contains("; scalar-branch", optimized.Assembly);
        Assert.DoesNotContain("setl ", optimized.Assembly);
        Assert.DoesNotContain("setb ", optimized.Assembly);
    }

    [Theory]
    [InlineData("load x;\npush 33;\nmul;\npush 7;\nadd;\nstore x;\nreturn @x;", 172L, true)]
    [InlineData("load x;\nload x;\nadd;\nstore x;\nreturn @x;", 10L, false)]
    [InlineData("push 11;\nload x;\nsub;\nstore x;\nreturn @x;", 6L, false)]
    public void ScalarCoalescingRetainsBindingDependencies(string body, long expected, bool eligible)
    {
        // Put a control boundary between the write and the final read so
        // the first region can have exactly one read and one write.
        string split = body.Replace("return @x", "nop;\nreturn @x", StringComparison.Ordinal);
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(
            ExportedMain("local\n{\nt_int64 x 5\n}\n" + split), emitProcessEntryPoint: false));
        var original = PortableX64Backend.Compile(bytes, optimizeScalarFrameRegisters: true,
            optimizeScalarImmediates: true);
        var optimized = PortableX64Backend.Compile(bytes, optimizeScalarImmediates: true,
            optimizeScalarCoalescing: true);
        Assert.Equal(expected, RunNoArguments(original.Assembly, original.GetFunctionLabel(0)));
        Assert.Equal(expected, RunNoArguments(optimized.Assembly, optimized.GetFunctionLabel(0)));
        Assert.Equal(eligible, optimized.Assembly.Contains("; scalar-coalesced", StringComparison.Ordinal));
        if (eligible) Assert.Contains("imul r12, r12, 33", optimized.Assembly);
    }

    [Fact]
    public void ScalarCoalescingAdmitsPostStoreReadButNotInterveningRead()
    {
        const string prefix = "local\n{\nt_int64 x 5\n}\n";
        string[] bodies =
        [
            "load x;\npush 33;\nmul;\nstore x;\nload x;\nreturn;",
            "load x;\npush 33;\nmul;\nload x;\nadd;\nstore x;\nload x;\nreturn;"
        ];
        long[] expected = [165, 170];
        for (int i = 0; i < bodies.Length; i++)
        {
            byte[] bytes = EncodeIndexed(SourceCompiler.Compile(ExportedMain(prefix + bodies[i]),
                emitProcessEntryPoint: false));
            var original = PortableX64Backend.Compile(bytes, optimizeScalarFrameRegisters: true,
                optimizeScalarImmediates: true);
            var optimized = PortableX64Backend.Compile(bytes, optimizeScalarImmediates: true,
                optimizeScalarCoalescing: true);
            Assert.Equal(expected[i], RunNoArguments(original.Assembly, original.GetFunctionLabel(0)));
            Assert.Equal(expected[i], RunNoArguments(optimized.Assembly, optimized.GetFunctionLabel(0)));
            Assert.Equal(i == 0, optimized.Assembly.Contains("; scalar-coalesced", StringComparison.Ordinal));
        }
    }

    private const string PortableByteSumSource = """
        export Sum as Execute (t_uint64,t_uint64) -> t_uint64
        module (name:"portable-byte-reduction",version:"0.1",author:"Ubytec")
        {
            func Sum(t_uint64 data,t_uint64 count) -> t_uint64
            {
                local { t_uint64 i 0 t_uint64 sum 0 }
                while @i < @count;
                    load sum;
                    load data;
                    load i;
                    add;
                    load t_byte;
                    add;
                    store sum;
                    ++i;
                end;
                return @sum;
            }
        }
        """;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 17)]
    [InlineData(15, 4097)]
    [InlineData(0, 8193)]
    public void PortableByteReductionMatchesCanonicalAcrossPages(int offset, int count)
    {
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(PortableByteSumSource, emitProcessEntryPoint: false));
        var original = PortableX64Backend.Compile(bytes);
        var optimized = PortableX64Backend.Compile(bytes, optimizeByteReductions: true);
        Assert.Contains("; portable-byte-reduction:", optimized.Assembly);
        Assert.Contains("psadbw", optimized.Assembly);
        long[] Run(PortableX64Compilation compilation) => NativeStack.Run(
            $"lea rax, [rel fixture+{offset}]\npush rax\npush {count}\ncall {compilation.GetFunctionLabel(0)}\nadd rsp, 16\npush rax",
            1, compilation.Assembly + "\nalign 4096\nfixture: times 8256 db 255\n");
        Assert.Equal(new long[] { count * 255L }, Run(original));
        Assert.Equal(Run(original), Run(optimized));
    }

    [Fact]
    public void PortableByteReductionFallsBackForFrameAliasesAndRejectsChangedEffects()
    {
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(PortableByteSumSource, emitProcessEntryPoint: false));
        var original = PortableX64Backend.Compile(bytes);
        var optimized = PortableX64Backend.Compile(bytes, optimizeByteReductions: true);
        long[] Run(PortableX64Compilation compilation) => NativeStack.Run(
            $"lea rax, [rsp - 16]\npush rax\npush 1\ncall {compilation.GetFunctionLabel(0)}\nadd rsp, 16\npush rax",
            1, compilation.Assembly);
        Assert.Equal(new long[] { 1 }, Run(original));
        Assert.Equal(Run(original), Run(optimized));
        byte[] changed = EncodeIndexed(SourceCompiler.Compile(
            PortableByteSumSource.Replace("return @sum", "return @sum + 1", StringComparison.Ordinal),
            emitProcessEntryPoint: false));
        Assert.DoesNotContain("; portable-byte-reduction:",
            PortableX64Backend.Compile(changed, optimizeByteReductions: true).Assembly);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(16, 16)]
    [InlineData(16, 32)]
    [InlineData(3, 17)]
    [InlineData(15, 4097)]
    [InlineData(0, 8193)]
    public void AdaptivePortableByteReductionPreservesResultsAndRbx(int offset, int count)
    {
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(PortableByteSumSource, emitProcessEntryPoint: false));
        var sse2 = PortableX64Backend.Compile(bytes, optimizeByteReductions: true);
        var adaptive = PortableX64Backend.Compile(bytes, optimizeAdaptiveByteReductions: true);
        Assert.Contains("cpuid", adaptive.Assembly);
        Assert.Contains("xgetbv", adaptive.Assembly);
        Assert.Contains("vpsadbw", adaptive.Assembly);
        Assert.Contains("vzeroupper", adaptive.Assembly);
        Assert.Contains("psadbw xmm", adaptive.Assembly);
        Assert.DoesNotContain("ymm", sse2.Assembly);
        long[] Run(PortableX64Compilation compilation) => NativeStack.Run(
            $"mov rbx, 1234567\nlea rax, [rel fixture+{offset}]\npush rax\npush {count}\ncall {compilation.GetFunctionLabel(0)}\nadd rsp, 16\npush rax\npush rbx",
            2, compilation.Assembly + "\nalign 4096\nfixture: times 8256 db 255\n");
        var expected = Run(sse2);
        Assert.Contains(count * 255L, expected);
        Assert.Contains(1234567L, expected);
        Assert.Equal(expected, Run(adaptive));
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 1, 0, 0)]
    [InlineData(0, 17, 0, 0)]
    [InlineData(16, 32, 0, 0)]
    [InlineData(15, 4097, 2, 7)]
    [InlineData(0, 8193, 3, -1)]
    public void PortableByteReductionsRetainCanonicalFrameAndEvaluationLedger(
        int offset, int count, int initialIndex, long initialSum)
    {
        string source = PortableByteSumSource
            .Replace("t_uint64 i 0", $"t_uint64 i {initialIndex}", StringComparison.Ordinal)
            .Replace("t_uint64 sum 0", $"t_uint64 sum {unchecked((ulong)initialSum)}", StringComparison.Ordinal);
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(source, emitProcessEntryPoint: false));
        var original = PortableX64Backend.Compile(bytes);
        var sse = PortableX64Backend.Compile(bytes, optimizeByteReductions: true);
        var adaptive = PortableX64Backend.Compile(bytes, optimizeAdaptiveByteReductions: true);
        Assert.Contains("; portable-byte-reduction:", sse.Assembly);
        Assert.Contains("; portable-byte-dispatch:", adaptive.Assembly);
        // Caller base B after reserving 48 bytes: arguments B-8/B-16,
        // return B-24, saved RBP B-32, locals B-40/B-48, evaluation
        // cells B-56/B-64/B-72. Seed all five ledger cells so an empty
        // loop must preserve any byte not written by the canonical path.
        long[] Run(PortableX64Compilation compilation)
        {
            string body = "sub rsp, 48\n" +
                "mov qword [rsp-40], 101\nmov qword [rsp-48], 102\n" +
                "mov qword [rsp-56], 103\nmov qword [rsp-64], 104\nmov qword [rsp-72], 105\n" +
                $"lea rax, [rel fixture+{offset}]\npush rax\npush {count}\n" +
                $"call {compilation.GetFunctionLabel(0)}\nadd rsp, 16\nmov [rsp], rax\n" +
                "mov rax, [rsp-40]\nmov [rsp+8], rax\nmov rax, [rsp-48]\nmov [rsp+16], rax\n" +
                "mov rax, [rsp-56]\nmov [rsp+24], rax\nmov rax, [rsp-64]\nmov [rsp+32], rax\n" +
                "mov rax, [rsp-72]\nmov [rsp+40], rax";
            return NativeStack.Run(body, 6, compilation.Assembly +
                "\nalign 4096\nfixture: times 8256 db 255\n");
        }
        var expected = Run(original);
        long value = unchecked(initialSum + Math.Max(0, count - initialIndex) * 255L);
        Assert.Contains(value, expected);
        Assert.Equal(expected, Run(sse));
        Assert.Equal(expected, Run(adaptive));
    }

    [Theory]
    [InlineData(0, 1048575, 0)]
    [InlineData(0, 1048576, 0)]
    [InlineData(1, 1048577, 0)]
    [InlineData(15, 1048577, 2)]
    [InlineData(16, 1048578, 2)]
    public void AdaptivePortableByteReductionThresholdUsesRemainingLength(int offset, int count, int initialIndex)
    {
        string source = PortableByteSumSource.Replace("t_uint64 i 0",
            $"t_uint64 i {initialIndex}", StringComparison.Ordinal);
        byte[] bytes = EncodeIndexed(SourceCompiler.Compile(source, emitProcessEntryPoint: false));
        var sse = PortableX64Backend.Compile(bytes, optimizeByteReductions: true);
        var adaptive = PortableX64Backend.Compile(bytes, optimizeAdaptiveByteReductions: true);
        Assert.Contains("cmp rax, 1048576", adaptive.Assembly);
        Assert.True(adaptive.Assembly.IndexOf("cmp rax, 1048576", StringComparison.Ordinal) <
            adaptive.Assembly.IndexOf("cpuid", StringComparison.Ordinal));
        long[] Run(PortableX64Compilation compilation) => NativeStack.Run(
            $"mov rbx, 1234567\nlea rax, [rel fixture+{offset}]\npush rax\npush {count}\ncall {compilation.GetFunctionLabel(0)}\nadd rsp, 16\npush rax\npush rbx",
            2, compilation.Assembly + "\nalign 4096\nfixture: times 1052672 db 255\n");
        var expected = Run(sse);
        Assert.Contains((count - initialIndex) * 255L, expected);
        Assert.Contains(1234567L, expected);
        Assert.Equal(expected, Run(adaptive));
    }

    private static string ExportedMain(string body) => $$"""
        export Main as Execute () -> t_int64
        module (name:"portable-differential", version:"0.1", author:"Ubytec")
        {
            func Main() -> t_int64
            {
                {{body}}
            }
        }
        """;

    private static byte[] EncodeIndexed(SourceCompilation source) =>
        PortableModuleFormat.Encode(
            source.Module,
            contractManifest: null,
            includeIndexedExecutable: true,
            portableContracts: source.PortableContracts);

    private static long RunOneArgument(string assembly, string label, long argument)
    {
        string body = $"mov rax, 0x{unchecked((ulong)argument):X16}\npush rax\n" +
            $"call {label}\nadd rsp, 8\npush rax";
        return Assert.Single(NativeStack.Run(body, 1, assembly));
    }

    private static long RunNoArguments(string assembly, string label) =>
        Assert.Single(NativeStack.Run($"call {label}\npush rax", 1, assembly));
}
