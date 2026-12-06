using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using Xunit;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Tests;

public class ControlFlowTests
{
    private static string Source(string body) =>
        "module (name:\"flow\", version:\"0.1\", author:\"Ubytec\")\n{\nfunc Main() -> t_int64\n{\n" + body + "\n}\n}\n";
    private static long Execute(string body)
    {
        var compiled = SourceCompiler.Compile(Source(body));
        return Assert.Single(NativeStack.Run($"call {compiled.EntryLabel}\n push rax", 1, compiled.Assembly));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(6, 6)]
    public void WhileConsumesAndReplenishesStackCondition(int count, int expected)
    {
        Assert.Equal(expected, Execute($"t_int64 n {count};\nt_int64 sum 0;\nload n;\nwhile;\nload sum;\ninc;\nstore sum;\nload n;\ndec;\nstore n;\nload n;\nend;\nload sum;\nreturn;"));
    }

    [Theory]
    [InlineData("local t_int64 n 0x1_0000\nreturn @n;", 65536L)]
    [InlineData("t_int64 n 0B1_0000_0000;\nreturn @n;", 256L)]
    [InlineData("push 0x1_0000_0000;\nreturn;", 4294967296L)]
    [InlineData("push 0b1_0000_0000;\nreturn;", 256L)]
    [InlineData("push 42UL;\nreturn;", 42L)]
    [InlineData("push -0x2A;\nreturn;", -42L)]
    [InlineData("return 1_000 + 0X2A + 0B10;", 1044L)]
    [InlineData("return -9_223_372_036_854_775_808L;", long.MinValue)]
    [InlineData("return 18_446_744_073_709_551_615UL / 3UL;", 6148914691236517205L)]
    [InlineData("if 0xFFFF_FFFF_FFFF_FFFFUL > 0;\nreturn 42;\nend;\nreturn 0;", 42L)]
    [InlineData("local t_char16 c 'A'\nreturn @c + 1;", 66L)]
    [InlineData("return ' ' + '\\n';", 42L)]
    [InlineData("push '\\n';\nreturn;", 10L)]
    public void ScalarLiteralSyntaxIsSharedAcrossConsumers(string body, long expected)
    {
        var compiled = SourceCompiler.Compile(Source(body));
        Assert.Equal(expected, Assert.Single(NativeStack.Run($"call {compiled.EntryLabel}\npush rax", 1, compiled.Assembly)));
        byte[] bytes = Ubytec.Language.Portable.PortableModuleFormat.Encode(compiled.Module,
            includeIndexedExecutable: true, portableContracts: compiled.PortableContracts,
            executionProfile: Ubytec.Language.Portable.PortableExecutionProfile.DirectOnly);
        var reference = Ubytec.Language.Portable.PortableTemporalScalarReference.Run(bytes, [0], quantum: 1);
        Assert.Equal(unchecked((ulong)expected), Assert.Single(reference.Results));
        var portable = Ubytec.Language.Portable.PortableX64Backend.Compile(bytes);
        Assert.Equal(expected, Assert.Single(NativeStack.Run($"call {portable.GetFunctionLabel(0)}\npush rax", 1, portable.Assembly)));
    }

    [Theory]
    [InlineData("return 1__2;")]
    [InlineData("return 0b102;")]
    [InlineData("return 18446744073709551616UL;")]
    [InlineData("return 9223372036854775808L;")]
    [InlineData("return -1U;")]
    public void InvalidIntegerLiteralsAreRejected(string body) =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.CompileSemantic(Source(body)));

    [Fact]
    public void WhileReadsUpdatedNamedValuesAndContinueRechecksCondition() =>
        Assert.Equal(5, Execute("t_int64 n 0;\nwhile @n < 5;\nload n;\ninc;\nstore n;\ncontinue;\nend;\nload n;\nreturn;"));

    [Fact]
    public void LoopBreakInsideIfPreservesLexicalScopes() =>
        Assert.Equal(4, Execute("t_int64 n 0;\nloop;\nload n;\ninc;\nstore n;\nif @n == 4;\nbreak;\nend;\nend;\nload n;\nreturn;"));

    [Fact]
    public void NestedLoopBreakOnlyExitsInnermostLoop() =>
        Assert.Equal(6, Execute("t_int64 n 0;\nt_int64 outer 0;\nwhile @outer < 3;\nloop;\nload n;\npush 2;\nadd;\nstore n;\nbreak;\nend;\nload outer;\ninc;\nstore outer;\nend;\nload n;\nreturn;"));

    [Fact]
    public void ContinueFromNestedIfSkipsRemainingIterationBody() =>
        Assert.Equal(30, Execute("t_int64 n 0;\nt_int64 sum 0;\nwhile @n < 5;\nload n;\ninc;\nstore n;\nif @n <= 2;\ncontinue;\nend;\nload sum;\npush 10;\nadd;\nstore sum;\nend;\nload sum;\nreturn;"));

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 99)]
    public void SwitchSelectsOneBranchOrDefault(int selector, int expected) =>
        Assert.Equal(expected, Execute($"t_int64 result 0;\npush {selector};\nswitch;\nbranch 1;\npush 10;\nstore result;\nend;\nbranch 2;\npush 20;\nstore result;\nend;\ndefault;\npush 99;\nstore result;\nend;\nload result;\nreturn;"));

    [Fact]
    public void SwitchWithoutMatchPreservesCallerEvaluationStack() =>
        Assert.Equal(42, Execute("push 42;\npush 3;\nswitch;\nbranch 1;\nnop;\nend;\nend;\nreturn;"));

    [Fact]
    public void BreakInSwitchBranchSkipsRemainingCases() =>
        Assert.Equal(7, Execute("t_int64 result 0;\npush 1;\nswitch;\nbranch 1;\npush 7;\nstore result;\nbreak;\npush 99;\nstore result;\nend;\ndefault;\npush 100;\nstore result;\nend;\nload result;\nreturn;"));

    [Theory]
    [InlineData("break;")]
    [InlineData("continue;")]
    [InlineData("loop;\npush 1;\nend;")]
    [InlineData("push 1;\nwhile;\nnop;\nend;")]
    [InlineData("loop;\npush 1;\nbreak;\nend;")]
    [InlineData("push 1;\nswitch;\nbranch 1;\npush 2;\nend;\nend;")]
    [InlineData("push 1;\nswitch;\npop;\nend;")]
    public void RejectsInvalidControlTargetsAndStackPaths(string body) =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(Source(body + "\npush 0;\nreturn;")));

    [Fact]
    public void ScopeLookupDoesNotReorderScopes()
    {
        var scopes = new CompilationScopes();
        var outer = new ScopeContext { StartLabel = "loop_outer", DeclaredByKeyword = "loop" };
        var inner = new ScopeContext { StartLabel = "if_inner", DeclaredByKeyword = "if" };
        scopes.Push(outer); scopes.Push(inner);
        Assert.Same(outer, scopes.Find(x => x.IsLoop));
        Assert.Same(inner, scopes.Peek());
        Assert.Equal(2, scopes.FinalizersCount);
        new END().Compile(scopes);
        Assert.Same(outer, scopes.Peek());
        Assert.Equal(1, scopes.FinalizersCount);
    }

    [Theory]
    [InlineData(0, 1, 42)]
    [InlineData(0, 0, 7)]
    [InlineData(1, 1, 7)]
    [InlineData(1, 0, 7)]
    public void NamedConjunctionUsesComparisonFragments(int a, int b, int expected)
    {
        Assert.Equal(expected, Execute($"t_int64 a {a};\nt_int64 b {b};\nif @a == 0 && @b != 0;\npush 42;\nelse;\npush 7;\nend;\nreturn;"));
    }

    [Fact]
    public void NamedConjunctionWhileRechecksAllFragments() =>
        Assert.Equal(3, Execute("t_uint64 i 0;\nwhile @i < 5 && @i != 3;\nload i;\ninc;\nstore i;\nend;\nload i;\nreturn;"));

    [Theory]
    [InlineData("@a == 0 &&")]
    [InlineData("&& @a == 0")]
    [InlineData("@a == 0 && && @a != 1")]
    [InlineData("@a == 0 ||")]
    [InlineData("(@a == 0")]
    [InlineData("@a == 0)")]
    [InlineData("() && @a == 0")]
    public void MalformedLogicalConditionsAreRejected(string condition) =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(Source($"t_int64 a 0;\nif {condition};\nnop;\nend;\npush 0;\nreturn;")));

    [Theory]
    [InlineData("@a == 0 || @b != 0 && @c == 1", 42)]
    [InlineData("(@a == 0 || @b != 0) && @c == 1", 7)]
    [InlineData("@a != 0 || (@b == 0 && @c != 1)", 42)]
    [InlineData("@a != 0 || @b != 0 || @c == 1", 7)]
    [InlineData("(@a == 0 && @b == 0) || (@b != 0 && @c == 1)", 42)]
    public void NamedLogicalConditionsRespectPrecedence(string condition, int expected) =>
        Assert.Equal(expected, Execute($"t_int64 a 0;\nt_int64 b 0;\nt_int64 c 0;\nif {condition};\npush 42;\nelse;\npush 7;\nend;\nreturn;"));

    [Fact]
    public void NamedDisjunctionWhileRechecksAlternatives() =>
        Assert.Equal(4, Execute("t_uint64 i 0;\nwhile @i < 2 || (@i >= 2 && @i < 4);\nload i;\ninc;\nstore i;\nend;\nload i;\nreturn;"));

    [Theory]
    [InlineData("1", 42)]
    [InlineData("0", 7)]
    [InlineData("@a", 42)]
    [InlineData("@finished", 7)]
    [InlineData("(@a + @b * 2) >= 10 && !@finished", 42)]
    [InlineData("@a-2 == 2 && @b / 2 == 1", 42)]
    [InlineData("(@a << 2) == 16 && (@b & 1) == 1", 42)]
    [InlineData("!(@a == 4 && @b == 3)", 7)]
    [InlineData("!(@a == 0 && (1 / 0) == 1)", 42)]
    [InlineData("@a == 4 || (1 / 0) == 1", 42)]
    [InlineData("-@a + 4 == 0 && +@b % 2 == 1", 42)]
    [InlineData("(0x8000000000000000 >>> 63) == 1 && (1 <<< 4) == 16", 42)]
    [InlineData("(0x8000000000000000 >> 63) == -1", 42)]
    public void ScalarConditionExpressions(string condition, int expected) =>
        Assert.Equal(expected, Execute($"t_int64 a 4;\nt_int64 b 3;\nt_bool finished false;\nif {condition};\npush 42;\nelse;\npush 7;\nend;\nreturn;"));

    [Theory]
    [InlineData("@a +")]
    [InlineData("(@a + 1)++")]
    [InlineData("@a ^")]
    [InlineData("(@a + 2")]
    [InlineData("@a + * 2")]
    public void InvalidOrUnimplementedScalarSyntaxIsRejected(string condition) =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(Source($"t_int64 a 1;\nif {condition};\nnop;\nend;\npush 0;\nreturn;")));

    [Theory]
    [InlineData("t_int64 a 6;\nt_int64 b 7;\nt_int64 c = @a * @b;\nreturn @c;", 42)]
    [InlineData("t_int64 a 6;\nt_int64 b 7;\nt_int64 c (@a * @b);\nreturn @c;", 42)]
    [InlineData("t_int64 a 6;\nt_int64 b 7;\npush (@a * @b);\nreturn;", 42)]
    [InlineData("t_int64 a 6;\nt_int64 b 7;\nreturn (@a * @b);", 42)]
    [InlineData("t_int64 a 1;\na = 40;\n++a;\na++;\nreturn @a;", 42)]
    [InlineData("t_int64 a 3;\npush a++;\npush ++a;\nadd;\nreturn;", 8)]
    [InlineData("t_int16 a 32767;\nreturn ++a;", -32768)]
    [InlineData("t_int64 a 2;\nt_int64 b 3;\nreturn (@a ^ @b ^ 2);", 512)]
    [InlineData("return (0 ^ 0);", 1)]
    [InlineData("t_int64 a 0;\nif true || ++a;\nnop;\nend;\nreturn @a;", 0)]
    [InlineData("t_int64 a 42;\nt_int64 b 42;\nreturn a == b;", 0)]
    [InlineData("t_int64 a 42;\nt_int64 b 42;\nreturn @a == @b;", 1)]
    [InlineData("t_int64 a 42;\nreturn a == a;", 1)]
    [InlineData("t_int64 a 42;\nt_int64 b 42;\nreturn a != b;", 1)]
    public void ScalarValueAndMutationExpressions(string body, int expected) =>
        Assert.Equal(expected, Execute(body));

    [Fact]
    public void SwitchSelectorExpressionDoesNotConsumeExistingStackPrefix() =>
        Assert.Equal(42, Execute("t_int64 i 3;\npush 40;\nswitch (@i - 1);\nbranch 2;\npush 2;\nadd;\nend;\ndefault;\nnop;\nend;\nreturn;"));

    [Fact]
    public void SignedLocalInitializersUseCommonDeclarationSyntax() =>
        Assert.Equal(-42, Execute("local t_int64 a -42\nreturn @a;"));

    [Fact]
    public void RepeatedSingleLocalDeclarationsMatchGroupedLocalContext()
    {
        Assert.Equal(42, Execute("local t_int64 a 19\nlocal t_int64 b 23\nreturn (@a + @b);"));
        Assert.Equal(42, Execute("local { t_int64 a 19 t_int64 b 23 }\nreturn (@a + @b);"));
        Assert.ThrowsAny<Exception>(() => Execute("local t_int64 a 19\nlocal { t_int64 a 23 }\nreturn @a;"));
    }

    [Fact]
    public void SingleLocalCallableMatchesGroupedCallable() =>
        Assert.Equal(42, Execute("local func Inner() -> t_int64 => 42;\ncall Inner;\nreturn;"));

    [Fact]
    public void CallArgumentsEvaluateLeftToRightAndUseExistingAbi()
    {
        string source = """
            module (name:"flow", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    local t_int64 i 3
                    call Combine(i++, ++i);
                    return;
                }
                func Combine(t_int64 a, t_int64 b) -> t_int64
                {
                    return (@a * 10 + @b);
                }
            }
            """;
        var compiled = SourceCompiler.Compile(source);
        Assert.Equal(35, Assert.Single(NativeStack.Run($"call {compiled.EntryLabel}\npush rax", 1, compiled.Assembly)));
        var portable = Ubytec.Language.Portable.PortableModuleFormat.Encode(compiled.Module,
            includeIndexedExecutable: true, portableContracts: compiled.PortableContracts,
            executionProfile: Ubytec.Language.Portable.PortableExecutionProfile.DirectOnly);
        var reference = Ubytec.Language.Portable.PortableTemporalScalarReference.Run(portable, [0], quantum: 1);
        Assert.Equal(35UL, Assert.Single(reference.Results));
    }

    [Theory]
    [InlineData("t_int64 result = Combine(4, Twice(1));\nreturn @result;", 42)]
    [InlineData("local t_int64 result 0\nresult = Combine(4, Twice(1));\nreturn @result;", 42)]
    [InlineData("push 40;\npush Twice(1);\nadd;\nreturn;", 42)]
    [InlineData("return Combine(4, Twice(1));", 42)]
    [InlineData("if Twice(2) == 4 && Constant() == 42;\nreturn Constant();\nend;\nreturn 0;", 42)]
    [InlineData("if 1 || Fault();\nreturn 42;\nend;\nreturn 0;", 42)]
    [InlineData("local t_int64 i 3\nreturn Combine(i++, ++i);", 35)]
    [InlineData("call Combine(4, Twice(1));\nreturn;", 42)]
    [InlineData("switch Twice(1);\nbranch 2;\nreturn 42;\nend;\ndefault;\nreturn 0;\nend;", 42)]
    public void CallsComposeAsScalarSubexpressions(string body, int expected)
    {
        string source = """
            module (name:"call-expressions", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    BODY
                }
                func Combine(t_int64 a, t_int64 b) -> t_int64 => @a * 10 + @b;
                func Twice(t_int64 n) -> t_int64 => @n * 2;
                func Constant() -> t_int64 => 42;
                func Fault() -> t_int64 { 
                    trap;
                }
            }
            """.Replace("BODY", body, StringComparison.Ordinal);
        var compiled = SourceCompiler.Compile(source);
        Assert.Equal(expected, Assert.Single(NativeStack.Run($"call {compiled.EntryLabel}\npush rax", 1, compiled.Assembly)));
        byte[] bytes = Ubytec.Language.Portable.PortableModuleFormat.Encode(compiled.Module,
            includeIndexedExecutable: true, portableContracts: compiled.PortableContracts,
            executionProfile: Ubytec.Language.Portable.PortableExecutionProfile.DirectOnly);
        var reference = Ubytec.Language.Portable.PortableTemporalScalarReference.Run(bytes, [0], quantum: 1);
        Assert.Equal((ulong)expected, Assert.Single(reference.Results));
        var portable = Ubytec.Language.Portable.PortableX64Backend.Compile(bytes);
        Assert.Equal(expected, Assert.Single(NativeStack.Run($"call {portable.GetFunctionLabel(0)}\npush rax", 1, portable.Assembly)));
    }

    [Theory]
    [InlineData("return Missing();")]
    [InlineData("return Twice();")]
    [InlineData("return Twice(1, 2);")]
    [InlineData("return Twice(1,);")]
    [InlineData("return Twice(,1);")]
    [InlineData("return NoValue();")]
    public void InvalidExpressionCallsAreRejected(string body)
    {
        string source = """
            module (name:"bad-call", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64 {
                    BODY
                }
                func Twice(t_int64 n) -> t_int64 => @n * 2;
                func NoValue() -> t_void {
                    return;
                }
            }
            """.Replace("BODY", body, StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => SourceCompiler.CompileSemantic(source));
    }

    [Fact]
    public void InlineReturnExpressionIntroducesFunctionBody()
    {
        var compiled = SourceCompiler.Compile("module (name:\"flow\", version:\"0.1\", author:\"Ubytec\")\n{\nfunc Main() -> t_int64 => 6 * 7;\n}\n");
        Assert.Equal(42, Assert.Single(NativeStack.Run($"call {compiled.EntryLabel}\npush rax", 1, compiled.Assembly)));
    }

    [Fact]
    public void NamedConditionHandlesFullWidthLiterals() =>
        Assert.Equal(42, Execute("if 9223372036854775807 > 4294967296;\npush 42;\nelse;\npush 0;\nend;\nreturn;"));

    [Theory]
    [InlineData("t_bool flag 256;\nload flag;\nreturn;")]
    [InlineData("t_bool flag 0;\npush 256;\nstore flag;\nload flag;\nreturn;")]
    public void BooleanFrameValuesAreCanonical(string body) => Assert.Equal(1, Execute(body));

    [Fact]
    public void LabeledBreakFindsOuterSwitchThroughInnerLoop() =>
        Assert.Equal(42, Execute("push 1;\nswitch 7;\nbranch 1;\nloop;\nbreak 7;\nend;\nend;\nend;\npush 42;\nreturn;"));

    [Fact]
    public void NestedSwitchesUseIndependentSelectorSlots() =>
        Assert.Equal(42, Execute("t_int64 result 0;\npush 1;\nswitch;\nbranch 1;\npush 2;\nswitch;\nbranch 2;\npush 42;\nstore result;\nend;\nend;\nend;\nend;\nload result;\nreturn;"));

    [Theory]
    [InlineData("while @missing < 3;\nbreak;\nend;")]
    [InlineData("if @missing < 3;\nnop;\nend;")]
    [InlineData("if @n <;\nnop;\nend;")]
    [InlineData("loop;\nbreak 999;\nend;")]
    public void RejectsUnknownConditionSymbolsAndLabels(string body) =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(Source(body + "\npush 0;\nreturn;")));

    [Fact]
    public void MissingModuleBraceIsRejected() =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(Source("push 0;\nreturn;").TrimEnd()[..^1]));

    [Fact]
    public void CompleteControlFlowExampleReturns42()
    {
        var compiled = SourceCompiler.Compile(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "control-flow.ubc")));
        Assert.Equal(42, Assert.Single(NativeStack.Run($"call {compiled.EntryLabel}\n push rax", 1, compiled.Assembly)));
    }

    [Fact]
    public void UntypedBlockMayProduceAValue() => Assert.Equal(42, Execute("block;\npush 42;\nend;\nreturn;"));

    [Fact]
    public void TypedBlockProducesAndNarrowsItsResult() => Assert.Equal(-1, Execute("block t_int16;\npush 65535;\nend;\nreturn;"));

    [Fact]
    public void TypedBlockWithoutResultIsRejected() =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(Source("block t_int16;\nnop;\nend;\npush 0;\nreturn;")));

    [Theory]
    [InlineData("t_uint64 left 18446744073709551615;\nt_uint64 right 1;\nif @left > @right;\npush 42;\nelse;\npush 0;\nend;\nreturn;")]
    [InlineData("if t_uint64 18446744073709551615 > 1;\npush 42;\nelse;\npush 0;\nend;\nreturn;")]
    public void UnsignedConditionsRespectDeclaredOrdering(string body) => Assert.Equal(42, Execute(body));

    [Fact]
    public void WideningRulesRejectUnsignedToSameWidthSigned()
    {
        Assert.False(Ubytec.Language.Syntax.TypeSystem.Types.ValidateImplicitCast(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64));
        Assert.False(Ubytec.Language.Syntax.TypeSystem.Types.ValidateImplicitCast(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt32, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int32));
        Assert.True(Ubytec.Language.Syntax.TypeSystem.Types.ValidateImplicitCast(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt32, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64));
    }

    [Fact]
    public void NumericConditionFactoryRetainsDefaultTypeCompatibility()
    {
        var scopes = new CompilationScopes();
        var condition = IF.CreateInstruction([], [], 1, (byte)'<', (byte)0, 2);
        string assembly = condition.Compile(scopes) + "\n push 42\n" +
            new ELSE().Compile(scopes) + "\n push 0\n" + new END().Compile(scopes);
        Assert.Equal(42, Assert.Single(NativeStack.Run(assembly, 1)));
        Assert.Equal(0, scopes.Count);
        Assert.Equal(0, scopes.FinalizersCount);
    }

    [Fact]
    public void FinalizerLookupPreservesOrder()
    {
        var scopes = new CompilationScopes();
        scopes.Push(new ScopeContext());
        var outer = scopes.PeekFinalizers();
        scopes.Push(new ScopeContext());
        var inner = scopes.PeekFinalizers();
        Assert.Same(outer, scopes.FindFinalizers(x => x == outer));
        Assert.Same(inner, scopes.PeekFinalizers());
    }

    [Fact]
    public void RemovingMatchedScopeKeepsRemainingPairsInOrder()
    {
        var scopes = new CompilationScopes();
        var outer = new ScopeContext();
        var middle = new ScopeContext();
        var inner = new ScopeContext();
        scopes.Push(outer);
        var outerFinalizers = scopes.PeekFinalizers();
        scopes.Push(middle);
        scopes.Push(inner);
        var innerFinalizers = scopes.PeekFinalizers();
        Assert.Same(middle, scopes.TryPopUntil(x => x == middle));
        Assert.Same(inner, scopes.Peek());
        Assert.Same(innerFinalizers, scopes.Pop().finalizers);
        Assert.Same(outer, scopes.Peek());
        Assert.Same(outerFinalizers, scopes.PeekFinalizers());
    }

    [Theory]
    [InlineData(1, 42)]
    [InlineData(2, 7)]
    public void SwitchCanReturnOnEveryPath(int selector, int expected) =>
        Assert.Equal(expected, Execute($"push {selector};\nswitch;\nbranch 1;\npush 42;\nreturn;\nend;\ndefault;\npush 7;\nreturn;\nend;"));

    [Fact]
    public void FunctionCanReturnDirectlyFromAnUnconditionalLoop() =>
        Assert.Equal(42, Execute("loop;\npush 42;\nreturn;\nend;"));

    [Fact]
    public void ReturnAfterBreakDoesNotHideFunctionFallthrough() =>
        Assert.ThrowsAny<Exception>(() => SourceCompiler.Compile(Source("push 1;\nswitch;\nbranch 1;\nbreak;\npush 42;\nreturn;\nend;\ndefault;\npush 7;\nreturn;\nend;")));
}
