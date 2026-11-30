using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Xunit;

namespace Ubytec.Tests;

public sealed class TypedSourceLoweringTests
{
    private static ManagedReferenceProgram Compile(string body, string helpers = "", string result = "t_int64") =>
        ManagedReferenceProgram.Compile("module (name:\"typed-source\",version:\"0.1\",author:\"Ubytec\")\n{\n" +
            helpers + "\nfunc Main() -> " + result + "\n{\n" + body + "\n}\n}");

    [Theory]
    [InlineData("t_int64 x 42\nt_int64& ref = x\nt_int64&& outer = ref\n@@outer = 73\nreturn @@@outer", 73)]
    [InlineData("t_int64 x 42\nt_int64& ref = x\nt_int64 before = (@ref)++\n++@ref\nreturn @before + @@ref", 86)]
    [InlineData("t_int64 x 0\nt_int64& ref = x\nwhile @@ref < 7\n++@ref\nend\nreturn @x", 7)]
    [InlineData("t_int64 x 42\nt_int64& ref = x\nt_bool flag = false && ((@ref = 1) == 1)\nreturn @x", 42)]
    [InlineData("t_int64 x 42\nt_int64& ref = x\nt_bool flag = true && ((@ref = 1) == 1)\nreturn @x", 1)]
    [InlineData("t_int64 x 42\nt_int64 y 73\nt_int64& ref = x\nif false\npush x\nelse\npush y\nend\nstore ref\nreturn @@ref", 73)]
    public void SourceAndTypedOracleAgree(string body, long expected)
    {
        var program = Compile(body);
        Assert.Equal(expected, program.Run().Bits);
        Assert.Equal(expected, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void CallsPreserveBorrowedIdentityAcrossRepresentations()
    {
        var program = Compile("t_int64 x 42\nt_int64& ref = Change(x)\nreturn @@ref", """
            func Change(t_int64& target) -> t_int64&
            {
                @target = 55
                return @target
            }
            """);
        Assert.Equal(program.Run().Bits, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void AssignmentExpressionReturnsCanonicalStoredNarrowValue()
    {
        var program = Compile("t_sbyte x 127\nreturn ++x", result: "t_sbyte");
        Assert.Equal(-128L, program.Run().Bits);
        Assert.Equal(-128L, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void UnsupportedExpressionIsNotSilentlyReinterpreted()
    {
        var program = Compile("return 2 ^ 5");
        Assert.Equal(32L, program.Run().Bits);
        Assert.Throws<SyntaxException>(() => program.LowerTyped());
    }
}
