using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Model;
using Xunit;
using Operand = Ubytec.Language.Operations.EntityOperand<int, long>;

namespace Ubytec.Tests;

public class EntityEvaluationTests
{
    private sealed class Environment
    {
        internal readonly Dictionary<int, Operand> Cells = new()
        {
            [1] = new Operand.Value(42),
            [2] = new Operand.Designation(1),
            [3] = new Operand.Value(42),
            [4] = new Operand.Designation(2)
        };
        internal readonly List<int> Reads = [];
        internal readonly List<int> Writes = [];
        internal int Calls;

        internal EntityEvaluation<int, long> Evaluator => new(
            name => name switch { "x" => 1, "ref" => 2, "y" => 3, "outer" => 4,
                "alias" => 1, _ => throw new InvalidOperationException() },
            id => { Reads.Add(id); return Cells[id]; },
            (id, value) =>
            {
                if (Cells[id].Kind != value.Kind) throw new InvalidOperationException("Type mismatch.");
                Writes.Add(id);
                return Cells[id] = value;
            },
            long.Parse, b => b ? 1 : 0, (a, b) => a == b, (a, b) => a == b,
            call: (_, _) => { Calls++; return new Operand.Designation(1); });

        internal Operand Eval(string text) => Evaluator.Evaluate(
            ScalarExpressions.Parse([new SyntaxToken(text, 1, 0, text.Length, [])]));
    }

    [Fact]
    public void ContinuationSuspendsAndResumesWithoutReplayingPreparedTarget()
    {
        var env = new Environment();
        var evaluator = env.Evaluator;
        const string source = "@ref = Pick()";
        var pending = evaluator.Begin(ScalarExpressions.Parse(
            [new SyntaxToken(source, 1, 0, source.Length, [])]));
        pending.Advance(evaluator);
        Assert.Equal("Pick", pending.PendingCall!.Function);
        Assert.Equal(new[] { 2 }, env.Reads);
        Assert.Empty(env.Writes);
        Assert.Equal(0, env.Calls);
        Assert.Throws<SyntaxException>(() => pending.Advance(evaluator));
        env.Cells[2] = new Operand.Designation(3);
        pending.Resume(new Operand.Value(73));
        pending.Advance(evaluator);
        Assert.True(pending.Complete);
        Assert.Equal(new Operand.Value(73), pending.Result);
        Assert.Equal(new Operand.Value(73), env.Cells[1]);
        Assert.Equal(new Operand.Value(42), env.Cells[3]);
        Assert.Equal(new[] { 2 }, env.Reads);
        Assert.Throws<SyntaxException>(() => pending.Resume(new Operand.Value(1)));
    }

    [Fact]
    public void ForkedExpressionResumesInIndependentEnvironmentsWithoutReplayingTarget()
    {
        var original = new Environment();
        const string source = "@ref = Pick()";
        var pending = original.Evaluator.Begin(ScalarExpressions.Parse(
            [new SyntaxToken(source, 1, 0, source.Length, [])]));
        pending.Advance(original.Evaluator);
        Assert.Equal("Pick", pending.PendingCall!.Function);
        Assert.Equal(new[] { 2 }, original.Reads);
        var left = pending.Fork();
        var right = pending.Fork();
        var a = new Environment();
        var b = new Environment();
        a.Cells[2] = new Operand.Designation(3);
        b.Cells[2] = new Operand.Designation(3);
        left.Resume(new Operand.Value(73));
        right.Resume(new Operand.Value(91));
        left.Advance(a.Evaluator);
        right.Advance(b.Evaluator);
        Assert.Equal(new Operand.Value(73), left.Result);
        Assert.Equal(new Operand.Value(91), right.Result);
        Assert.Equal(new Operand.Value(73), a.Cells[1]);
        Assert.Equal(new Operand.Value(91), b.Cells[1]);
        Assert.Equal(new Operand.Value(42), original.Cells[1]);
        Assert.Empty(a.Reads);
        Assert.Empty(b.Reads);
        Assert.Empty(original.Writes);
        Assert.Equal("Pick", pending.PendingCall!.Function);
        Assert.False(pending.Complete);
    }

    [Fact]
    public void EvaluationCanProduceAnotherDesignation()
    {
        var env = new Environment();
        Assert.Equal(new Operand.Designation(2), env.Eval("ref"));
        Assert.Equal(new Operand.Designation(1), env.Eval("@ref"));
        Assert.Equal(new Operand.Value(42), env.Eval("@@ref"));
        Assert.Equal(new Operand.Value(42), env.Eval("@@@outer"));
        Assert.Equal(new Operand.Value(42), env.Eval("@Pick()"));
        Assert.Equal(1, env.Calls);
    }

    [Fact]
    public void MutationAndEqualityDispatchByResultCategory()
    {
        var env = new Environment();
        Assert.Equal(new Operand.Value(1), env.Eval("x == @ref"));
        Assert.Equal(new Operand.Value(1), env.Eval("x == alias"));
        Assert.Equal(new Operand.Value(0), env.Eval("x == y"));
        Assert.Equal(new Operand.Value(1), env.Eval("@x == @y"));
        Assert.Equal(new Operand.Value(50), env.Eval("@ref = 50"));
        Assert.Equal(new Operand.Value(50), env.Cells[1]);
        Assert.Equal(new Operand.Designation(1), env.Cells[2]);
        Assert.Equal(new Operand.Designation(3), env.Eval("ref = y"));
        Assert.Equal(new Operand.Value(1), env.Eval("y == @ref"));
        Assert.Equal(new Operand.Value(60), env.Eval("Pick() = 60"));
        Assert.Equal(1, env.Calls);
        Assert.Equal(new[] { 1, 2, 1 }, env.Writes);
    }

    [Fact]
    public void NamedMemoryOperandsUseTheSameEvaluationContract()
    {
        var env = new Environment();
        Assert.Equal(new Operand.Designation(1), env.Evaluator.Load(env.Eval("ref")));
        Assert.Equal(new Operand.Value(42), env.Evaluator.Load(env.Eval("@ref")));
        env.Evaluator.Store(env.Eval("@ref"), new Operand.Value(70));
        Assert.Equal(new Operand.Value(70), env.Cells[1]);
        Assert.Throws<SyntaxException>(() => env.Evaluator.Load(env.Eval("@x")));
        Assert.Throws<SyntaxException>(() => env.Eval("@x = 1"));
        Assert.Throws<SyntaxException>(() => env.Eval("x == @x"));
        Assert.Throws<SyntaxException>(() => env.Eval("@@x"));
    }

    [Fact]
    public void IndirectMutationSelectsBeforeEvaluatingRightSide()
    {
        var env = new Environment();
        Assert.Equal(new Operand.Value(55), env.Eval("@ref = ((ref = y) = 55)"));
        Assert.Equal(new Operand.Value(55), env.Cells[1]);
        Assert.Equal(new Operand.Value(55), env.Cells[3]);
        Assert.Equal(new[] { 2, 3, 1 }, env.Writes);
    }
}
