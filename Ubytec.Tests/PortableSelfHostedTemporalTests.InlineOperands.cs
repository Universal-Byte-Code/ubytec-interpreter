using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    [Theory]
    [InlineData("t_int64 x 20;\nt_int64 y 22;\nadd @x, @y;\nreturn;", 42L)]
    [InlineData("t_int64 x 20;\nadd (@x * 2), 2;\nreturn;", 42L)]
    [InlineData("t_int64 x 1;\nsub (x = 44), (x = @x - 2);\npush @x;\nadd;\nreturn;", 44L)]
    [InlineData("push 100;\nblock () -> t_int64;\nadd\n    20, // continue logical statement\n    22;\nend;\nadd;\nreturn;", 142L)]
    public void ScalarInlineExpressionsPreserveEvaluationOrder(string body, long expected)
    {
        GeneratedScalarStack(body, expected);
        var managed = ManagedReferenceProgram.Compile(DifferentialSource(body));
        Assert.Equal(expected, managed.Run().Bits);
        Assert.Equal(expected, managed.RunTyped().Value!.Value.Bits);
    }

    [Theory]
    [InlineData("add 1, 2, 3;")]
    [InlineData("neg 1, 2;")]
    [InlineData("add 1,;")]
    [InlineData("add , 1;")]
    [InlineData("add (1, 2;")]
    [InlineData("add 1 2;")]
    public void ScalarInlineMalformedOperandsReject(string body)
    {
        Assert.ThrowsAny<Exception>(() => SourceCompiler.CompileSemantic(DifferentialSource(body + "\nreturn;")));
    }

    [Fact]
    public void ScalarInlineArithmeticFaultMatchesLedger()
    {
        string source = DifferentialSource("div 1, 0;\nreturn;");
        AssertCommonFault(source, DifferentialImage(source), "arithmetic trap");
    }

    [Fact]
    public void ScalarInlineTypedOracleRetainsDesignationSemantics()
    {
        var program = ManagedReferenceProgram.Compile(DifferentialSource(
            "t_int64 x 20;\nt_int64& target = x;\nadd @@target, 22;\nreturn;"));
        Assert.Equal(42L, program.RunTyped().Value!.Value.Bits);
        Assert.ThrowsAny<Exception>(() => ManagedReferenceProgram.Compile(DifferentialSource(
            "t_int64 x 20;\nadd x, 22;\nreturn;")).RunTyped());
    }
}
