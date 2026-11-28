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
    [InlineData("local t_int64 x 1\nglobal field t_int64 y 2")]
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
        var module = Parse(kind + " C\n{\nglobal field t_int64 y 2\nlocal t_int64 x 1\nglobal field t_int64 z 3\n}");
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
    public void GlobalShorthandAdmitsAccessModifiersAndProperties()
    {
        var module = Parse("global private field t_int64 x 0\nglobal t_int64 P");
        Assert.Equal(TypeModifiers.Private, Assert.Single(module.GlobalContext!.Value.Fields).Modifiers);
        Assert.Equal("P", Assert.Single(module.GlobalContext.Value.Properties).Name);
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
        Assert.Equal(expected, Assert.Single(module.GlobalContext!.Value.Fields).Type.Modifiers);
        var tokens = LexicalAnalyst.Tokenize(type + " x 0");
        var declaration = Assert.IsType<Ubytec.Language.Operations.CoreOperations.VAR>(Assert.Single(ASTCompiler.Parse([.. tokens])));
        Assert.Equal(expected, declaration.Variable.Type.Modifiers);
    }

    [Fact]
    public void DuplicateContextMemberIsRejected() =>
        Assert.ThrowsAny<Exception>(() => Parse("local t_int64 x 0\nlocal { t_int64 x 1 }"));
}
