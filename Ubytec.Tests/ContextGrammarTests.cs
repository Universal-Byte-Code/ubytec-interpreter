using Ubytec.Language.AST;
using Ubytec.Language.Grammar;
using Ubytec.Language.HighLevel;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class ContextGrammarTests
{
    private static Module Parse(string body)
    {
        // Use the semantic compiler to serialize access to the shared lexicon.
        // These cases concern declaration shape, not execution of global data.
        string source = "module (name:\"contexts\", version:\"0.1\", author:\"Ubytec\")\n{\n" +
            body + "\nfunc Main() -> t_int64 => 0;\n}\n";
        return SourceCompiler.CompileSemantic(source).Module;
    }

    [Theory]
    [InlineData("local t_int64 x 1\nglobal { field t_int64 y 2 }")]
    [InlineData("global { field t_int64 y 2 }\nlocal { t_int64 x 1 }")]
    public void ModuleContextsHaveIdenticalMemberKinds(string declarations)
    {
        var module = Parse(declarations);
        Assert.Equal("x", Assert.Single(module.LocalContext!.Value.Variables).Name);
        Assert.Equal("y", Assert.Single(module.GlobalContext!.Value.Fields).Name);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("struct")]
    [InlineData("record")]
    public void AggregateOwnersAdmitBothContextsInEitherOrder(string kind)
    {
        var module = Parse(kind + " C\n{\nglobal { field t_int64 y 2 }\nlocal t_int64 x 1\nglobal { field t_int64 z 3 }\n}");
        (LocalContext? local, GlobalContext? global) = kind switch
        {
            "class" => (module.Classes[0].Locals, module.Classes[0].Globals),
            "struct" => (module.Structs[0].Locals, module.Structs[0].Globals),
            _ => (module.Records[0].Locals, module.Records[0].Globals)
        };
        Assert.Equal("x", Assert.Single(local!.Value.Variables).Name);
        Assert.Equal(new[] { "y", "z" }, global!.Value.Fields.Select(field => field.Name).ToArray());
    }

    [Fact]
    public void GlobalModifiersAreOrderIndependentAndDistinctFromContextMembership()
    {
        var module = Parse("global private field t_int64 x 0\nprivate global field t_int64 y 0\nglobal t_int64 P\nglobal func A() -> t_int64 => 1;\npublic global func B() -> t_int64 => 2;");
        Assert.Null(module.GlobalContext);
        Assert.All(module.Fields, field => Assert.Equal(TypeModifiers.Private | TypeModifiers.Global, field.Modifiers));
        Assert.Equal(TypeModifiers.Global, Assert.Single(module.Properties).Modifiers);
        Assert.Equal(TypeModifiers.Global, module.Functions.Single(function => function.Name == "A").Modifiers);
        Assert.Equal(TypeModifiers.Public | TypeModifiers.Global, module.Functions.Single(function => function.Name == "B").Modifiers);
    }

    [Theory]
    [InlineData("t_int64?", TypeModifiers.Nullable)]
    [InlineData("[t_int64]", TypeModifiers.IsArray)]
    [InlineData("[t_int64?]", TypeModifiers.IsArray | TypeModifiers.NullableItems)]
    [InlineData("[t_int64]?", TypeModifiers.IsArray | TypeModifiers.NullableArray)]
    [InlineData("[t_int64?]?", TypeModifiers.IsArray | TypeModifiers.NullableItems | TypeModifiers.NullableArray)]
    public void TypeShapeIsSharedBetweenHighLevelAndInlineDeclarations(string type, TypeModifiers expected)
    {
        var module = Parse("global field " + type + " y");
        Assert.Equal(expected, Assert.Single(module.Fields).Type.Modifiers);
        var tokens = LexicalAnalyst.Tokenize(type + " x 0;");
        var declaration = Assert.IsType<Ubytec.Language.Operations.CoreOperations.VAR>(Assert.Single(ASTCompiler.Parse([.. tokens])));
        Assert.Equal(expected, declaration.Variable.Type.Modifiers);
    }

    [Fact]
    public void ConcurrentBundledInitializationAndTokenizationRemainConsistent()
    {
        Parallel.For(0, 12, _ =>
        {
            LexicalAnalyst.InitializeGrammar();
            var tokens = LexicalAnalyst.Tokenize("t_int64? x 0");
            Assert.Contains(tokens, token => token.Source == "t_int64?");
        });
    }

    [Theory]
    [InlineData("<<", "operator.left-shift.ubytec")]
    [InlineData(">>", "operator.right-shift.ubytec")]
    [InlineData("<<<", "operator.unsigned-left-shift.ubytec")]
    [InlineData(">>>", "operator.unsigned-right-shift.ubytec")]
    public void BalancedExpressionsDoNotAccumulateLexicalScopes(string op, string scope)
    {
        LexicalAnalyst.InitializeGrammar();
        string line = "call F(@x); return (@x) " + op + " (@y);";
        string source = string.Join("\n", Enumerable.Repeat(line, 256)) + "\nsentinel";
        var tokens = LexicalAnalyst.Tokenize(source);
        var shifts = tokens.Where(token => token.Source == op).ToArray();
        Assert.Equal(256, shifts.Length);
        Assert.All(shifts, token => Assert.Contains(scope, token.Scopes.DataSource));
        var sentinel = Assert.Single(tokens, token => token.Source == "sentinel");
        Assert.DoesNotContain("meta.grouping.ubytec", sentinel.Scopes.DataSource);
        Assert.DoesNotContain("meta.angle.grouping.ubytec", sentinel.Scopes.DataSource);
        Assert.Equal(tokens.First(token => token.Line == 0 && token.Source == "call").Scopes.DataSource.ToArray(),
            tokens.First(token => token.Line == 255 && token.Source == "call").Scopes.DataSource.ToArray());
    }

    [Fact]
    public void DuplicateContextMemberIsRejected() =>
        Assert.ThrowsAny<Exception>(() => Parse("local t_int64 x 0\nlocal { t_int64 x 1 }"));
}
