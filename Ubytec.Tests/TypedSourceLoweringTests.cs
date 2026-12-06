using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class TypedSourceLoweringTests
{
    private static ManagedReferenceProgram Compile(string body, string helpers = "", string result = "t_int64") =>
        ManagedReferenceProgram.Compile("module (name:\"typed-source\",version:\"0.1\",author:\"Ubytec\")\n{\n" +
            helpers + "\nfunc Main() -> " + result + "\n{\n" + body + "\n}\n}");

    [Theory]
    [InlineData("return 6 | 3;", 7)]
    [InlineData("return 1 | 6 & 2;", 3)]
    [InlineData("return (1 | 6) & 2;", 2)]
    [InlineData("return 1 | 2 << 3;", 17)]
    [InlineData("return 1 | 2 | 4;", 7)]
    [InlineData("t_int64 x 0;\nt_int64 result = 1 | (x = 2);\nreturn @result + @x;", 5)]
    [InlineData("t_int64 x 42;\nt_int64& ref = x;\nt_int64&& outer = ref;\n@@outer = 73;\nreturn @@@outer;", 73)]
    [InlineData("t_int64 x 42;\nt_int64& ref = x;\nt_int64 before = (@ref)++;\n++@ref;\nreturn @before + @@ref;", 86)]
    [InlineData("t_int64 x 0;\nt_int64& ref = x;\nwhile @@ref < 7;\n++@ref;\nend;\nreturn @x;", 7)]
    [InlineData("t_int64 x 42;\nt_int64& ref = x;\nt_bool flag = false && ((@ref = 1) == 1);\nreturn @x;", 42)]
    [InlineData("t_int64 x 42;\nt_int64& ref = x;\nt_bool flag = true && ((@ref = 1) == 1);\nreturn @x;", 1)]
    [InlineData("t_int64 x 42;\nt_int64 y 73;\nt_int64& ref = x;\nif false;\npush x;\nelse;\npush y;\nend;\nstore ref;\nreturn @@ref;", 73)]
    public void SourceAndTypedOracleAgree(string body, long expected)
    {
        var program = Compile(body);
        Assert.Equal(expected, program.Run().Bits);
        Assert.Equal(expected, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void CallsPreserveBorrowedIdentityAcrossRepresentations()
    {
        var program = Compile("t_int64 x 42;\nt_int64& ref = Change(x);\nreturn @@ref;", """
            func Change(t_int64& target) -> t_int64&
            {
                @target = 55;
                return @target;
            }
            """);
        Assert.Equal(program.Run().Bits, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void AssignmentExpressionReturnsCanonicalStoredNarrowValue()
    {
        var program = Compile("t_sbyte x 127;\nreturn ++x;", result: "t_sbyte");
        Assert.Equal(-128L, program.Run().Bits);
        Assert.Equal(-128L, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void PowerUsesSharedScalarSemantics()
    {
        var program = Compile("return 2 ^ 5;");
        Assert.Equal(32L, program.Run().Bits);
        Assert.Equal(32L, program.RunTyped().Value!.Value.Bits);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 30)]
    public void SwitchPreservesFirstMatchAndDefault(int selector, long expected)
    {
        var program = Compile("push " + selector + ";\nswitch;\nbranch 1;\npush 10;\nend;\n" +
            "branch 2;\npush 20;\nend;\nbranch 2;\npush 99;\nend;\ndefault;\npush 30;\nend;\nreturn;");
        Assert.Equal(expected, program.Run().Bits);
        Assert.Equal(expected, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void SwitchEvaluatesMutationOnceAndRetiresBranch()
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
        Assert.Equal(1L, program.RunTyped().Value!.Value.Bits);
        var fallback = Compile("push 42;\npush 9;\nswitch;\nbranch 1;\nnop;\nend;\nend;\nreturn;");
        Assert.Equal(42L, fallback.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void BlockContractConvertsAndProtectsPrefix()
    {
        var program = Compile("push 100;\npush 2;\npush 40;\nblock checked (t_int64, t_int64) -> t_int16;\nadd;\nend;\n" +
            "block (t_int16) -> t_int64;\nend;\nadd;\nreturn;");
        Assert.Equal(142L, program.Run().Bits);
        Assert.Equal(142L, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void NonlocalBlockExitConvertsOnlyDestination()
    {
        var program = Compile("""
            block checked 9 () -> t_int64;
                block checked () -> t_int16;
                    t_int64 inner 1;
                    push 65535;
                    break 9;
                end;
            end;
            return;
            """);
        Assert.Equal(65535L, program.Run().Bits);
        Assert.Equal(65535L, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void CheckedBlockConversionTrapsRatherThanTruncates()
    {
        var program = Compile("block checked () -> t_int16;\npush 65535;\nend;\nreturn;", result: "t_int16");
        Assert.Throws<SyntaxException>(() => program.Run());
        Assert.Throws<InvalidDataException>(() => program.RunTyped());
    }

    [Fact]
    public void FixedArraySourceLowersToTypedValuesAndContextualLoans()
    {
        var program = Compile("""
            [t_int64:2] x = pack(12, 42);
            [t_int64:2] y = Copy(@x);
            call Change(x);
            return project(@x, 1) - project(@y, 1);
            """, """
            func Copy([t_int64:2] sourceValue) -> [t_int64:2]
            {
                return @sourceValue;
            }
            func Change([t_int64:2]& target) -> t_void
            {
                @target = pack(12, 99);
                return;
            }
            """);
        Assert.Equal(57L, program.RunTyped().Value!.Value.Bits);
        Assert.Throws<SyntaxException>(() => program.Run());
    }

    [Theory]
    [InlineData("[t_int64:2] x = pack(1, 2, 3);\nreturn 0;")]
    [InlineData("[t_int64:2] x = pack(1, true);\nreturn 0;")]
    [InlineData("[t_int64:2] x = pack(1, 2);\nreturn project(@x, 2);")]
    [InlineData("[t_int64:2] x = pack(1, 2);\nt_int64 i 1;\nreturn project(@x, @i);")]
    public void InvalidAggregateSourceIsRejected(string body)
    {
        Assert.Throws<SyntaxException>(() => Compile(body));
    }

    [Fact]
    public void IndexedPlacesPreserveParentIdentityAndSupportWrites()
    {
        var program = Compile("""
            [t_int64:2] x = pack(12, 42);
            [t_int64:2] y = pack(12, 42);
            if x[0] == y[0];
                return -1;
            end;
            if x[0] == x[1];
                return -2;
            end;
            if x[0] != x[0];
                return -3;
            end;
            x[1] = 99;
            return @x[1] - @y[1];
            """);
        Assert.Equal(57L, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void IndexedPlaceCanModifyThroughAggregateLoan()
    {
        var program = Compile("""
            [t_int64:2] x = pack(12, 42);
            call Change(x);
            return @x[1];
            """, """
            func Change([t_int64:2]& target) -> t_void
            {
                (@target)[1] = 99;
                return;
            }
            """);
        Assert.Equal(99L, program.RunTyped().Value!.Value.Bits);
    }


    [Fact]
    public void ComponentDesignationCanBeStoredAndForwardedWithoutWideningAuthority()
    {
        var program = Compile("""
            [t_int64:2] x = pack(12, 42);
            t_int64& d = x[1];
            call Change(@d);
            t_int64& forwarded = Forward(@d);
            x = pack(12, 101);
            return @@forwarded - @x[0];
            """, """
            func Change(t_int64& target) -> t_void
            {
                @target = 99;
                return;
            }
            func Forward(t_int64& target) -> t_int64&
            {
                return @target;
            }
            """);
        Assert.Equal(89L, program.RunTyped().Value!.Value.Bits);
    }

    [Fact]
    public void NewlyDerivedComponentHasSeparateVerifiedReturnOrigin()
    {
        var program = Compile("[t_int64:2] x = pack(12, 42);\nreturn @SelectLeaf(x);",
            """
            func SelectLeaf([t_int64:2]& target) -> t_int64&
            {
                return (@target)[1];
            }
            """);
        var functions = program.LowerTyped();
        var summary = Assert.Single(PortableDesignationProvenance.InferModule(functions), s => s.DerivedReturns.Count != 0);
        Assert.Empty(summary.ReturnArguments);
        Assert.Equal(0, Assert.Single(summary.DerivedReturns));
        Assert.Equal(42L, program.RunTyped().Value!.Value.Bits);
        Assert.Throws<SyntaxException>(() => Compile("[t_int64:2] x = pack(12, 42);\nreturn @x[2];"));
    }

    [Fact]
    public void DynamicIndexCapturesIdentityRatherThanIndexVariable()
    {
        var program = Compile("""
            [t_int64:2] x = pack(12, 42);
            t_int64 i 1;
            t_int64& d = x[@i];
            i = 0;
            @d = 99;
            return @x[@i] + @@d;
            """);
        Assert.Equal(111L, program.RunTyped().Value!.Value.Bits);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("2")]
    [InlineData("9223372036854775807")]
    public void DynamicIndexTrapsOutsideArray(string index)
    {
        var program = Compile("[t_int64:2] x = pack(12, 42);\nt_int64 i " + index + ";\nreturn @x[@i];");
        Assert.Throws<InvalidDataException>(() => program.RunTyped());
    }
}
