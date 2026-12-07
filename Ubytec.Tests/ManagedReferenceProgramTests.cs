using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Xunit;

namespace Ubytec.Tests;

public class ManagedReferenceProgramTests
{
    private static ManagedReferenceProgram Compile(string body, string helpers = "", string result = "t_int64") =>
        ManagedReferenceProgram.Compile(
            "module (name:\"managed-refs\",version:\"0.1\",author:\"Ubytec\")\n{\n" +
            helpers + "\nfunc Main() -> " + result + "\n{\n" + body + "\n}\n}");

    [Fact]
    public void SourceDeclarationsAndRepeatedEvaluationExecute()
    {
        var program = Compile("""
            t_int64 x 42;
            t_int64& ref = x;
            t_int64&& outer = ref;
            @@outer = 73;
            return @@@outer;
            """);
        Assert.Equal(73, program.Run().Bits);
        Assert.Equal(73, program.Run().Bits);
    }

    [Theory]
    [InlineData("@@ref + 2 * 3", 48)]
    [InlineData("(@@ref - 40) ^ 5", 32)]
    [InlineData("@@ref / 5", 8)]
    [InlineData("@@ref % 5", 2)]
    [InlineData("@@ref & 15", 10)]
    [InlineData("@@ref | 15", 47)]
    [InlineData("(@@ref | 2) | 2", 42)]
    [InlineData("@@ref | 2 & 1", 42)]
    [InlineData("@@ref << 1", 84)]
    [InlineData("@@ref >> 1", 21)]
    [InlineData("-@@ref", -42)]
    public void OrdinaryScalarOperationsComposeWithIndirectEvaluation(string expression, long expected)
    {
        var program = Compile("t_int64 x 42;\nt_int64& ref = x;\nreturn " + expression + ";");
        Assert.Equal(expected, program.Run().Bits);
    }

    [Fact]
    public void IncrementAndDecrementConsumeComputedDesignationsOnce()
    {
        var program = Compile("""
            t_int64 x 42;
            t_int64& ref = x;
            t_int64 before = (@ref)++;
            ++@ref;
            return @before + @@ref;
            """);
        Assert.Equal(86, program.Run().Bits);
    }

    [Theory]
    [InlineData("false && ((@ref = 1) == 1)", 42)]
    [InlineData("true || ((@ref = 1) == 1)", 42)]
    [InlineData("true && ((@ref = 1) == 1)", 1)]
    public void LogicalOperatorsPreserveShortCircuitEffects(string expression, long expected)
    {
        var program = Compile("t_int64 x 42;\nt_int64& ref = x;\nt_bool flag = " +
            expression + ";\nreturn @x;");
        Assert.Equal(expected, program.Run().Bits);
    }

    [Fact]
    public void UnsignedDivisionUsesTheSameCellArithmetic()
    {
        var program = Compile("""
            t_uint64 x 18446744073709551615u;
            t_uint64& ref = x;
            return @@ref / 2u;
            """, result: "t_uint64");
        Assert.Equal(long.MaxValue, program.Run().Bits);
    }

    [Fact]
    public void IntegerTrapAndDesignationArithmeticAreRejected()
    {
        var trap = Compile("t_int64 x 42;\nt_int64& ref = x;\nreturn @@ref / 0;");
        Assert.Contains("arithmetic trap", Assert.Throws<SyntaxException>(() => trap.Run()).Message);
        Assert.Throws<SyntaxException>(() => Compile("t_int64 x 42;\nreturn x + 1;"));
    }

    [Fact]
    public void WhileAndIndirectMutationUseTheSameEntityAcrossIterations()
    {
        var program = Compile("""
            t_int64 x 0;
            t_int64& ref = x;
            while @@ref < 7;
                ++@ref;
            end;
            return @x;
            """);
        Assert.Equal(7, program.Run().Bits);
    }

    [Fact]
    public void NestedLoopTransfersAndIdentityPredicates()
    {
        var program = Compile("""
            t_int64 x 0;
            t_int64& ref = x;
            loop;
                ++@ref;
                if @@ref < 3;
                    continue;
                end;
                loop;
                    if x == @ref;
                        break;
                    end;
                end;
                break;
            end;
            return @x;
            """);
        Assert.Equal(3, program.Run().Bits);
    }

    [Theory]
    [InlineData("true", 42)]
    [InlineData("false", 73)]
    public void BranchesCanMergeDesignationOperands(string condition, int expected)
    {
        var program = Compile("t_int64 x 42;\nt_int64 y 73;\nt_int64& ref = x;\nif " +
            condition + ";\npush x;\nelse;\npush y;\nend;\nstore ref;\nreturn @@ref;");
        Assert.Equal(expected, program.Run().Bits);
    }

    [Theory]
    [InlineData("if true;\npush x;\nelse;\nload x;\nend;\nreturn;")]
    [InlineData("while @x < 2;\npush x;\nend;\nreturn @x;")]
    [InlineData("loop;\npush x;\nbreak;\nend;\nreturn @x;")]
    [InlineData("if x;\nreturn @x;\nend;\nreturn @x;")]
    [InlineData("if true;\nreturn @x;\nend;")]
    [InlineData("break;\nreturn @x;")]
    [InlineData("loop;\nt_int64 inner 0;\nbreak;\nend;\nreturn @inner;")]
    public void IncompatibleControlFlowIsRejected(string body) =>
        Assert.Throws<SyntaxException>(() => Compile("t_int64 x 0;\n" + body));

    [Fact]
    public void IterationsCreateFreshIndividualsEvenWhenValuesAreEqual()
    {
        var program = Compile("""
            t_int64 x 0;
            t_int64 seed 42;
            t_int64& ref = seed;
            t_bool distinct false;
            while @x < 2;
                t_int64 inner 42;
                if @x == 0;
                    ref = inner;
                else;
                    distinct = inner != @ref;
                end;
                ++x;
            end;
            return @distinct;
            """, result: "t_bool");
        Assert.Equal(1, program.Run().Bits);
    }

    [Theory]
    [InlineData("break;")]
    [InlineData("continue;")]
    [InlineData("nop;")]
    public void LeavingIterationDestroysItsIndividual(string transfer)
    {
        var program = Compile("t_int64 x 0;\nt_int64 seed 42;\nt_int64& ref = seed;\nwhile @x < 1;\n" +
            "t_int64 inner 42;\nref = inner;\n++x;\n" + transfer +
            "\nend;\nreturn @@ref;");
        Assert.Contains("not live", Assert.Throws<SyntaxException>(() => program.Run()).Message);
    }

    [Fact]
    public void ExitingConditionalBranchDestroysItsLocal()
    {
        var program = Compile("""
            t_int64 seed 42;
            t_int64& ref = seed;
            if true;
                t_int64 inner 42;
                ref = inner;
            end;
            return @@ref;
            """);
        Assert.Contains("not live", Assert.Throws<SyntaxException>(() => program.Run()).Message);
    }

    [Theory]
    [InlineData("t_int64 x = @x;\nreturn @x;")]
    [InlineData("if true;\nt_int64 inner 42;\nelse;\nreturn @inner;\nend;\nreturn 0;")]
    [InlineData("t_int64 before = @later;\nt_int64 later 42;\nreturn @before;")]
    public void ScopeAndDeclarationOrderConstrainVisibility(string body) =>
        Assert.Throws<SyntaxException>(() => Compile(body));

    [Fact]
    public void ReturningBlockLocalCannotEscapeItsActivation()
    {
        var program = Compile("t_int64& ref = Escape();\nreturn @@ref;", """
            func Escape() -> t_int64&
            {
                loop;
                    t_int64 inner 42;
                    return inner;
                end;
            }
            """);
        Assert.Contains("activation-owned", Assert.Throws<SyntaxException>(() => program.Run()).Message);
    }

    [Fact]
    public void SuspendedExpressionRetainsDestinationAndEffectsAcrossCalls()
    {
        var program = Compile("""
            t_int64 x 10;
            t_int64 y 20;
            t_int64& ref = x;
            @ref = Redirect(ref, y) + 2;
            return @x * 100 + @y;
            """, """
            func Redirect(t_int64&& slot, t_int64& target) -> t_int64
            {
                @slot = @target;
                return 40;
            }
            """);
        Assert.Equal(4220, program.Run().Bits);
    }

    [Fact]
    public void ResumableCallsDoNotRepeatEarlierOperands()
    {
        var program = Compile("""
            t_int64 x 1;
            t_int64 result = Bump(x) * 10 + Bump(x);
            return @result * 10 + @x;
            """, """
            func Bump(t_int64& target) -> t_int64
            {
                ++@target;
                return @@target;
            }
            """);
        Assert.Equal(233, program.Run().Bits);
    }

    [Theory]
    [InlineData("push 42;", 42L)]
    [InlineData("push -1;", -1L)]
    [InlineData("push 0x100;", 256L)]
    [InlineData("push (6 * 7);", 42L)]
    public void ImmediateAndExpressionPushShareTheAdmittedOperandStack(string push, long expected)
    {
        Assert.Equal(expected, Compile(push + "\nreturn;").Run().Bits);
    }

    [Fact]
    public void ExplicitScalarStackOpcodesUseTheSameTypedSemanticsAsExpressions()
    {
        Assert.Equal(42, Compile("push 6;\npush 7;\nmul;\nreturn;").Run().Bits);
        Assert.Equal(1, Compile("push 7;\npush 6;\ngt;\nreturn;", result: "t_bool").Run().Bits);
        Assert.Contains("arithmetic trap", Assert.Throws<SyntaxException>(() =>
            Compile("push 1;\npush 0;\ndiv;\nreturn;").Run()).Message);
        Assert.Throws<SyntaxException>(() => Compile("t_int64 x 1;\npush x;\npush 1;\nadd;\nreturn;"));
    }

    [Fact]
    public void GenericStackInstructionsPreserveDesignationIdentityAndType()
    {
        var program = Compile("""
            t_int64 x 42;
            t_int64 y 73;
            t_int64& ref = y;
            push x;
            dup;
            push y;
            swap;
            store ref;
            pop;
            pop;
            return @@ref;
            """);
        Assert.Equal(42, program.Run().Bits);
        Assert.Throws<SyntaxException>(() => Compile("dup;\nreturn 1;"));
    }

    [Fact]
    public void ContextsAdvanceInSharedRoundsWithoutSharingPrivateBindings()
    {
        var program = Compile("""
            t_int64 x 0;
            t_int64& ref = x;
            while @x < 3;
                ++@ref;
            end;
            return @@ref;
            """);
        var first = program.RunContexts(["Main", "Main"], quantum: 1);
        var second = program.RunContexts(["Main", "Main"], quantum: 1, parallelPreparation: true);
        Assert.All(first.Results, result => { Assert.Null(result.Fault); Assert.Equal(3, result.Result!.Value.Bits); });
        Assert.Equal(first.Snapshot.Trace, second.Snapshot.Trace);
        var events = first.Events.Where(e => e.Id.Context.Ordinal != 0).ToArray();
        Assert.All(events.GroupBy(e => e.Effect!.Round), round =>
        {
            Assert.Equal(round.Count(), round.Select(e => e.Id.Context).Distinct().Count());
            Assert.Equal(round.Select(e => e.Id.Context.Ordinal).Order(), round.Select(e => e.Id.Context.Ordinal));
        });
        Assert.Contains(events, e => e.Effect!.Kind ==
            Ubytec.Language.Portable.PortableTemporalEffectKind.SourceExpression && e.Effect.Value == 1);
    }

    [Theory]
    [InlineData("nop;")]
    [InlineData("continue;")]
    public void StackWhileConsumesAndReplenishesConditionWithFreshIterations(string transfer)
    {
        var program = Compile("t_int64 count 3;\nload count;\nwhile;\nt_int64 localValue 42;\n" +
            "load count;\ndec;\ndup;\nstore count;\n" + transfer + "\nend;\nreturn @count;");
        var observed = program.RunObserved();
        Assert.Equal(0, observed.Result.Bits);
        var enters = observed.Events.Where(e => e.Effect?.Kind ==
            Ubytec.Language.Portable.PortableTemporalEffectKind.ScopeEnter).ToArray();
        Assert.Equal(4, enters.Length); // root and three distinct iterations
        Assert.Equal(4, enters.Select(e => e.Effect!.Value).Distinct().Count());
    }

    [Fact]
    public void StackWhileBreakPreservesPrefixWithoutReplenishingCondition()
    {
        Assert.Equal(42, Compile("push 42;\npush 1;\nwhile;\nbreak;\nend;\nreturn;").Run().Bits);
        Assert.Equal(42, Compile("push 42;\npush 0;\nwhile;\ntrap;\nend;\nreturn;").Run().Bits);
        Assert.Throws<SyntaxException>(() => Compile("push 1;\nwhile;\nend;\nreturn 42;"));
        Assert.Throws<SyntaxException>(() => Compile("push 1;\nwhile;\ncontinue;\nend;\nreturn 42;"));
        Assert.Throws<SyntaxException>(() => Compile("t_int64 x 1;\npush x;\nwhile;\nbreak;\nend;\nreturn 42;"));
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 30)]
    public void SwitchSelectsFirstMatchingBranchOrDefault(int selector, int expected)
    {
        var body = "push " + selector + ";\nswitch;\nbranch 1;\npush 10;\nend;\nbranch 2;\npush 20;\nend;\n" +
            "branch 2;\npush 99;\nend;\ndefault;\npush 30;\nend;\nreturn;";
        Assert.Equal(expected, Compile(body).Run().Bits);
    }

    [Fact]
    public void SwitchEvaluatesSelectorOnceAndBreakRetiresCase()
    {
        var program = Compile("""
            t_int64 x 0;
            switch (++x);
                branch 1;
                    t_int64 localValue 42;
                    break;
                end;
                default;
                    trap;
            end;
            return @x;
            """);
        Assert.Equal(1, program.Run().Bits);
        Assert.Equal(42, Compile("push 42;\npush 9;\nswitch;\nbranch 1;\nnop;\nend;\nend;\nreturn;").Run().Bits);
        Assert.Equal(1, Compile("default;\nreturn;").Run().Bits);
        Assert.Throws<SyntaxException>(() => Compile("push 1;\nswitch;\nbranch 1;\npush 2;\nend;\nend;\nreturn 42;"));
        Assert.Throws<SyntaxException>(() => Compile("push 1;\nswitch;\ndefault;\ndefault;\nend;\nreturn 42;"));
    }

    [Theory]
    [InlineData("end;", "")]
    [InlineData("break;", "end;")]
    public void BlockContractsConvertAndPreservePrefix(string exit, string suffix)
    {
        var body = "push 100;\npush 2;\npush 40;\nblock checked (t_int64, t_int64) -> t_int16;\nadd;\n" +
            exit + "\n" + suffix + "\nblock (t_int16) -> t_int64;\nend;\nadd;\nreturn;";
        Assert.Equal(142, Compile(body).Run().Bits);
    }

    [Theory]
    [InlineData("switch 7;", "branch 1;")]
    [InlineData("switch;", "branch 1 7;")]
    public void LabeledBreakResolvesThroughNestedLoop(string selection, string branch)
    {
        var program = Compile("push 1;\n" + selection + "\n" + branch +
            "\nloop;\nt_int64 inner 42;\nbreak 7;\nend;\nend;\nend;\nreturn 42;");
        var observed = program.RunObserved();
        Assert.Equal(42, observed.Result.Bits);
        var scopes = observed.Events.Where(e => e.Effect?.Kind ==
            Ubytec.Language.Portable.PortableTemporalEffectKind.ScopeLeave).ToArray();
        Assert.Equal(4, scopes.Length); // loop, branch, switch, root
    }

    [Fact]
    public void NonlocalBreakCompletesOnlyDestinationContract()
    {
        var body = """
            block checked 9 () -> t_int64;
                block checked () -> t_int16;
                    t_int64 inner 1;
                    push 65535;
                    break 9;
                end;
            end;
            return;
            """;
        Assert.Equal(65535, Compile(body).Run().Bits);
        Assert.Throws<SyntaxException>(() => Compile("block () -> t_void;\ncontinue;\nend;\nreturn 42;"));
        Assert.Throws<SyntaxException>(() => Compile("loop;\nbreak 999;\nend;\nreturn 42;"));
        Assert.Throws<SyntaxException>(() => Compile("block 9;\nbreak 9;\nend;\nreturn 42;"));
    }

    [Fact]
    public void ContinueCanAbandonIntermediateContractWithoutCompletingIt()
    {
        var program = Compile("""
            t_int64 count 0;
            while @count < 3;
                block checked () -> t_int16;
                    ++count;
                    continue;
                end;
            end;
            return @count;
            """);
        Assert.Equal(3, program.Run().Bits);
    }

    [Fact]
    public void BlockContractChecksInputsResultsAndProtectedPrefix()
    {
        Assert.Equal(-1, Compile("block t_int16;\npush 65535;\nend;\nblock (t_int16) -> t_int64;\nend;\nreturn;").Run().Bits);
        Assert.Equal(42, Compile("push 42;\nblock () -> t_void;\npush 1;\npop;\nend;\nreturn;").Run().Bits);
        Assert.Equal(42, Compile("block;\npush 42;\nend;\nreturn;").Run().Bits);
        Assert.Contains("input conversion", Assert.Throws<SyntaxException>(() =>
            Compile("push 65535;\nblock checked (t_int16) -> t_void;\npop;\nend;\nreturn 42;").Run()).Message);
        Assert.Contains("result conversion", Assert.Throws<SyntaxException>(() =>
            Compile("block checked () -> t_int16;\npush 65535;\nend;\npop;\nreturn 42;").Run()).Message);
        foreach (string op in new[] { "pop;\npop;", "pick 1;", "clear;", "add;" })
            Assert.Throws<SyntaxException>(() => Compile("push 100;\npush 42;\nblock (t_int64) -> t_void;\n" +
                op + "\nend;\nreturn;"));
        Assert.Throws<SyntaxException>(() => Compile("t_int64 x 1;\npush x;\nblock (t_int64) -> t_void;\npop;\nend;\nreturn 42;"));
    }

    [Fact]
    public void ExplicitTrapIsTerminalAndUnwindsOnlyItsContext()
    {
        var program = Compile("return 42;", """
            func Faulty() -> t_int64
            {
                loop;
                    t_int64 inner 1;
                    trap;
                end;
            }
            """);
        var serial = program.RunContexts(["Faulty", "Main"], quantum: 2);
        var parallel = program.RunContexts(["Faulty", "Main"], quantum: 2, parallelPreparation: true);
        Assert.Contains("Explicit trap", serial.Results[0].Fault!.Message);
        Assert.Null(serial.Results[0].Result);
        Assert.Equal(42, serial.Results[1].Result!.Value.Bits);
        Assert.Equal(serial.Snapshot.Trace, parallel.Snapshot.Trace);
        var effects = serial.Events.Where(e => e.Id.Context == serial.Results[0].Context)
            .Select(e => e.Effect!.Kind.ToString()).ToArray();
        Assert.Equal(new[] { "SourceStatement", "SourceFault", "ScopeLeave", "ScopeLeave",
            "SourceActivationAbort", "ContextCancelled" }, effects.TakeLast(6));
        Assert.Contains("Explicit trap", Assert.Throws<SyntaxException>(() => Compile("trap;").Run()).Message);
    }

    [Fact]
    public void FaultUnwindsOneContextWithoutStoppingAnother()
    {
        var program = Compile("return 42;", """
            func Faulty() -> t_int64
            {
                loop;
                    t_int64 inner 1;
                    return @inner / 0;
                end;
            }
            """);
        var session = program.RunContexts(["Faulty", "Main"], quantum: 2);
        Assert.Contains("arithmetic trap", session.Results[0].Fault!.Message);
        Assert.Equal(42, session.Results[1].Result!.Value.Bits);
        var failed = session.Events.Where(e => e.Id.Context == session.Results[0].Context)
            .Select(e => e.Effect!.Kind.ToString()).ToArray();
        Assert.Equal(new[] { "SourceFault", "ScopeLeave", "ScopeLeave", "SourceActivationAbort", "ContextCancelled" },
            failed.TakeLast(5));
    }

    [Fact]
    public void NestedCallsPublishScopesBeforeReturningToCaller()
    {
        var program = Compile("t_int64 x 42;\nreturn ReadTarget(x);", """
            func ReadTarget(t_int64& target) -> t_int64
            {
                return @@target;
            }
            """);
        var observed = program.RunObserved();
        Assert.Equal(42, observed.Result.Bits);
        var lifecycle = observed.Events.Where(e => e.Effect?.Kind is
            Ubytec.Language.Portable.PortableTemporalEffectKind.SourceActivationEnter or
            Ubytec.Language.Portable.PortableTemporalEffectKind.SourceActivationLeave or
            Ubytec.Language.Portable.PortableTemporalEffectKind.ScopeEnter or
            Ubytec.Language.Portable.PortableTemporalEffectKind.ScopeLeave)
            .Select(e => (e.Effect!.Kind.ToString(), e.Effect.Value)).ToArray();
        Assert.Equal(new (string, ulong)[]
        {
            ("SourceActivationEnter", 1), ("ScopeEnter", 1),
            ("SourceActivationEnter", 2), ("ScopeEnter", 2),
            ("ScopeLeave", 2), ("SourceActivationLeave", 2),
            ("ScopeLeave", 1), ("SourceActivationLeave", 1)
        }, lifecycle);
    }

    [Fact]
    public void SourceScopesShareTheTemporalLedgerAndReplayLocalOrder()
    {
        var program = Compile("""
            t_int64 x 0;
            while @x < 2;
                t_int64 inner 42;
                ++x;
            end;
            return @x;
            """);
        var first = program.RunObserved();
        var second = program.RunObserved();
        Assert.Equal(2, first.Result.Bits);
        Assert.Equal(first.Snapshot.Trace, second.Snapshot.Trace);
        Assert.Equal(first.Snapshot.Round, second.Snapshot.Round);
        Assert.NotEqual(first.Events[0].Id.Context.Session, second.Events[0].Id.Context.Session);
        var enters = first.Events.Where(e => e.Effect?.Kind ==
            Ubytec.Language.Portable.PortableTemporalEffectKind.ScopeEnter).ToArray();
        var exits = first.Events.Where(e => e.Effect?.Kind ==
            Ubytec.Language.Portable.PortableTemporalEffectKind.ScopeLeave).ToArray();
        Assert.Equal(3, enters.Length);
        Assert.Equal(3, exits.Length);
        Assert.Equal(new ulong[] { 1, 2, 3 }, enters.Select(e => e.Effect!.Value));
        Assert.Equal(new ulong[] { 2, 3, 1 }, exits.Select(e => e.Effect!.Value));
        Assert.All(first.Events, e => Assert.Equal(Ubytec.Language.Portable.PortableEventDomain.Semantic, e.Domain));
        Assert.All(first.Events, e => Assert.Null(e.Instruction));
        Assert.Equal(Ubytec.Language.Portable.PortableTemporalEffectKind.ContextTerminated, first.Events[^1].Effect!.Kind);
        var local = first.Events.Where(e => e.Id.Context.Ordinal != 0).ToArray();
        Assert.Equal(Enumerable.Range(1, local.Length).Select(i => (ulong)i), local.Select(e => e.Id.Sequence));
        Assert.True(local.Zip(local.Skip(1)).All(pair => pair.First.LogicalTime < pair.Second.LogicalTime));
    }

    [Fact]
    public void InfiniteControlFlowConsumesFuel()
    {
        var program = Compile("loop;\nnop;\nend;");
        Assert.Contains("fuel exhausted", Assert.Throws<SyntaxException>(() => program.Run(fuel: 10)).Message);
    }

    [Fact]
    public void ComputedMemoryOperandsExecuteThroughTheTypedStack()
    {
        var program = Compile("""
            t_int64 x 42;
            t_int64 y 73;
            t_int64& ref = x;
            load y;
            store @ref;
            load @ref;
            return;
            """);
        Assert.Equal(73, program.Run().Bits);
    }

    [Fact]
    public void StackPreservesDesignationsWithoutIntegerEncoding()
    {
        var program = Compile("""
            t_int64 x 42;
            t_int64 y 73;
            t_int64& ref = x;
            t_int64& other = y;
            load ref;
            store other;
            load @other;
            return;
            """);
        Assert.Equal(42, program.Run().Bits);
    }

    [Theory]
    [InlineData("load @x;")]
    [InlineData("load;")]
    [InlineData("load t_int64;")]
    [InlineData("store ref;")]
    [InlineData("load x;\nstore ref;")]
    [InlineData("load ref;\nstore x;")]
    [InlineData("load x;")]
    public void InvalidMemoryAndStackContractsAreRejected(string operation) =>
        Assert.Throws<SyntaxException>(() => Compile(
            "t_int64 x 42;\nt_int64& ref = x;\n" + operation + "\nreturn @x;"));

    [Fact]
    public void ExplicitReferenceArgumentLendsExistingAuthority()
    {
        const string helpers = """
            func Change(t_int64& target) -> t_int64&
            {
                @target = 55;
                return @target;
            }
            """;
        var program = Compile("""
            t_int64 x 42;
            t_int64& ref = Change(x);
            return @@ref;
            """, helpers);
        Assert.Equal(55, program.Run().Bits);
    }

    [Theory]
    [InlineData("x == @ref", 1)]
    [InlineData("x == y", 0)]
    [InlineData("@x == @y", 1)]
    public void IdentityAndOrdinaryEqualityRemainDistinct(string expression, int expected)
    {
        var program = Compile("t_int64 x 42;\nt_int64 y 42;\nt_int64& ref = x;\nreturn " + expression + ";",
            result: "t_bool");
        Assert.Equal(expected, program.Run().Bits);
    }

    [Fact]
    public void LoanDoesNotTransitivelyGrantAuthorityToReferencedEntity()
    {
        const string helpers = """
            func Inspect(t_int64&& target) -> t_int64
            {
                return @@@target;
            }
            """;
        var program = Compile("t_int64 x 42;\nt_int64& ref = x;\nreturn Inspect(ref);", helpers);
        Assert.Contains("not authorized", Assert.Throws<SyntaxException>(() => program.Run()).Message);
    }

    [Fact]
    public void OwnedDesignationCannotEscapeThroughReturn()
    {
        const string helpers = """
            func Escape() -> t_int64&
            {
                t_int64 x 42;
                return x;
            }
            """;
        var program = Compile("t_int64& ref = Escape();\nreturn @@ref;", helpers);
        Assert.Contains("activation-owned", Assert.Throws<SyntaxException>(() => program.Run()).Message);
    }

    [Fact]
    public void InvalidUnusedFunctionIsRejectedBeforeExecution()
    {
        const string helpers = """
            func Bad(t_int64 x) -> t_int64&
            {
                return @x;
            }
            """;
        Assert.Throws<SyntaxException>(() => Compile("return 1;", helpers));
    }

    [Theory]
    [InlineData("t_int64& ref;\nreturn 1;")]
    [InlineData("t_int64 x 42;\nt_int64& ref = @x;\nreturn 1;")]
    [InlineData("t_int64 x 42;\nreturn @@x;")]
    [InlineData("push 1;\nreturn 1;")]
    public void UnsupportedOrIllTypedProgramsFailAdmission(string body) =>
        Assert.Throws<SyntaxException>(() => Compile(body));

    [Theory]
    [InlineData("call Mutate(x);")]
    [InlineData("push x;\ncall Mutate;")]
    public void VoidCallsBorrowAuthorityAndProduceNoStackValue(string call)
    {
        var program = Compile("t_int64 x 41;\n" + call + "\nreturn @x;", """
            func Mutate(t_int64& target) -> t_void
            {
                ++@target;
            }
            """);
        Assert.Equal(42, program.Run().Bits);
    }

    [Fact]
    public void ExplicitAndImplicitVoidReturnsHaveNoResult()
    {
        var program = Compile("call Explicit();\ncall Implicit;\nreturn 42;", """
            func Explicit() -> t_void
            {
                return;
            }
            func Implicit() -> t_void
            {
                nop;
            }
            """);
        Assert.Equal(42, program.Run().Bits);
        var result = program.RunContexts(["Explicit", "Implicit", "Main"], parallelPreparation: true);
        Assert.Null(result.Results[0].Result);
        Assert.Null(result.Results[0].Fault);
        Assert.Null(result.Results[1].Result);
        Assert.Null(result.Results[1].Fault);
        Assert.Equal(42, result.Results[2].Result!.Value.Bits);
        Assert.Throws<SyntaxException>(() => Compile("return 42;", result: "t_void"));
        Assert.Throws<SyntaxException>(() => Compile("push 42;", result: "t_void"));
        Assert.Throws<SyntaxException>(() => Compile("nop;"));
        Assert.Throws<SyntaxException>(() => Compile("return NoValue();", "func NoValue() -> t_void { return; }"));
    }

    [Theory]
    [InlineData("call SumPair(2, 40);")]
    [InlineData("push 2;\npush 40;\ncall SumPair;")]
    public void DirectValueCallsUseTheSameContinuationAndArgumentOrder(string call)
    {
        Assert.Equal(42, Compile(call + "\nreturn;", """
            func SumPair(t_int64 a, t_int64 b) -> t_int64
            {
                return @a + @b;
            }
            """).Run().Bits);
    }

    [Theory]
    [InlineData("t_byte", "256", 0L)]
    [InlineData("t_sbyte", "255", -1L)]
    [InlineData("t_int16", "65535", -1L)]
    [InlineData("t_uint16", "65536", 0L)]
    [InlineData("t_int32", "4294967295", -1L)]
    [InlineData("t_uint32", "4294967296", 0L)]
    [InlineData("t_char8", "257", 1L)]
    [InlineData("t_char16", "65537", 1L)]
    public void NarrowScalarBindingsCanonicalizeAtStorage(string type, string literal, long expected)
    {
        Assert.Equal(expected, Compile(type + " x " + literal + ";\nreturn @x;", result: type).Run().Bits);
    }

    [Fact]
    public void NarrowScalarsPreserveDesignationsAndCanonicalizeMutationAndReturn()
    {
        Assert.Equal(-128, Compile("t_sbyte x 127;\nt_sbyte& ref = x;\n++@ref;\nreturn @@ref;",
            result: "t_sbyte").Run().Bits);
        Assert.Equal(-128, Compile("t_sbyte x 127;\nt_sbyte y 1;\nreturn @x + @y;",
            result: "t_sbyte").Run().Bits);
        Assert.Equal(1, Compile("t_uint32 a 4294967295;\nt_uint32 b 1;\nreturn @a > @b;",
            result: "t_bool").Run().Bits);
        Assert.Equal(42, Compile("t_byte x 42;\nload x;\nblock (t_byte) -> t_int64;\nend;\nreturn;").Run().Bits);
        Assert.Throws<SyntaxException>(() => Compile("t_int16 x 1;\nt_int64& ref = x;\nreturn 42;"));
    }

    [Fact]
    public void SourceLiteralProvenanceSurvivesImmediatePush()
    {
        var unsigned = Compile("push 1u;\nreturn;", result: "t_uint64").Run();
        Assert.Equal(1, unsigned.Bits);
        Assert.Equal(Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64, unsigned.Type);
        Assert.Equal(1, Compile("push true;\nreturn;", result: "t_bool").Run().Bits);
        Assert.Equal(65, Compile("push 'A';\nreturn;", result: "t_char16").Run().Bits);
    }

    [Fact]
    public void RecursionIsBounded()
    {
        const string helpers = """
            func Recur(t_int64& target) -> t_int64
            {
                return Recur(@target);
            }
            """;
        var program = Compile("t_int64 x 42;\nreturn Recur(x);", helpers);
        Assert.Throws<SyntaxException>(() => program.Run(maxDepth: 4));
        Assert.Throws<SyntaxException>(() => program.Run(fuel: 2));
    }
}
