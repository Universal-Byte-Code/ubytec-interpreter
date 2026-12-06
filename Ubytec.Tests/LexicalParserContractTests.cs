using Ubytec.Language.AST;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public class LexicalParserContractTests
{
    [Fact]
    public void MalformedDeclarationFailsAtFirstRequiredToken()
    {
        const string source = """
module (name:"strict-consume", version:"0.1", author:"Ubytec")
{
    func
    {
    }
}
""";

        var error = Assert.Throws<FormatException>(() =>
            SourceCompiler.CompileSemantic(source, processImage: false));

        Assert.Contains("Expected", error.Message, StringComparison.Ordinal);
        Assert.Contains("found '{'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FieldNamesAreRecognizedAfterEverySupportedNullableArrayShape()
    {
        const string source = """
module (name:"typed-names", version:"0.1", author:"Ubytec")
{
    field t_int32 Scalar
    field t_int32? NullableScalar
    field [t_int32] Array
    field [t_int32]? NullableArray
    field [t_int32?] NullableItems
    field [t_int32?]? NullableArrayAndItems
}
""";

        var module = SourceCompiler.CompileSemantic(source, processImage: false).Module;

        Assert.Equal(
            ["Scalar", "NullableScalar", "Array", "NullableArray", "NullableItems", "NullableArrayAndItems"],
            module.Fields.Select(field => field.Name).ToArray());
    }

    [Fact]
    public void DomainIndexedTypesRecognizeNamesInFieldsAndFunctionSignatures()
    {
        const string source = """
module (name:"domain-typed-names", version:"0.1", author:"Ubytec")
{
    field t_uint64&[M] Shared
    field t_uint64&[M]&[N]& Nested

    func Select(t_uint64&[M] arg0, t_uint64&[M]& arg1) -> t_uint64&[M]
    {
        trap
    }
}
""";
        var module = SourceCompiler.ParseReferenceDeclarations(source);
        Assert.Equal(new[] { "Shared", "Nested" }, module.Fields.Select(f => f.Name));
        var function = Assert.Single(module.Functions);
        Assert.Equal(new[] { "arg0", "arg1" }, function.Arguments.Select(a => a.Name));
        Assert.Equal(1, function.ReturnType.DesignationDepth);
        Assert.NotNull(function.ReturnType.DesignationDomains);
        Assert.Equal(2, function.Arguments[1].Type.DesignationDepth);
        Assert.Equal(3, module.Fields[1].Type.DesignationDepth);
        Assert.Equal(Ubytec.Language.Syntax.TypeSystem.EntityDomain.SourceBinder("M"),
            function.Arguments[0].Type.DesignationDomains!.Binder);
    }

    [Fact]
    public void GlobalContextAndGlobalModifierRemainDistinctProductions()
    {
        const string source = """
module (name:"global-dispatch", version:"0.1", author:"Ubytec")
{
    global func Flagged()
    {
        return
    }

    global
    {
        func Contextual()
        {
            return
        }
    }
}
""";

        var module = SourceCompiler.CompileSemantic(source, processImage: false).Module;

        var flagged = Assert.Single(module.Functions);
        Assert.Equal("Flagged", flagged.Name);
        Assert.True((flagged.Modifiers & TypeModifiers.Global) != 0);

        var globalContext = Assert.IsType<Ubytec.Language.HighLevel.GlobalContext>(module.GlobalContext);
        Assert.Equal("Contextual", Assert.Single(globalContext.Functions).Name);
    }

    [Fact]
    public void MultilineExpressionsCompileWithPhysicalSourceCoordinates()
    {
        const string source = """
module (name:"multiline", version:"0.1", author:"Ubytec")
{
    func Add(t_uint64 a, t_uint64 b) -> t_uint64
    {
        return @a + @b
    }

    func Main() -> t_uint64
    {
        t_uint64 value = Add(
            20, // a comment does not terminate an open call

            22)
        value = @value +
            1
        return (@value
            + 2)
    }

    func Inline() -> t_uint64 => Add(
        20,
        22)
}
""";

        var module = SourceCompiler.CompileSemantic(source, processImage: false, requireStatementTerminators: false).Module;
        Assert.Equal(new[] { "Add", "Main", "Inline" },
            module.Functions.Select(function => function.Name));
    }

    [Fact]
    public void StrictStatementsIgnorePhysicalNewlines()
    {
        const string source = """
module (name:"strict-multiline", version:"0.1", author:"Ubytec")
{
    func Main() -> t_uint64
    {
        t_uint64 value = 20
            + 22;
        value = @value + 1; return @value;
    }

    func Inline() -> t_uint64 => 20
        + 22;
}
""";
        var module = SourceCompiler.CompileSemantic(source, processImage: false,
            requireStatementTerminators: true).Module;
        Assert.Equal(new[] { "Main", "Inline" }, module.Functions.Select(f => f.Name));
    }

    [Theory]
    [InlineData("func Main() -> t_uint64 { return 42 }")]
    [InlineData("func Main() -> t_uint64 => 42")]
    public void StrictStatementsRejectMissingSemicolon(string function)
    {
        string source = "module (name:\"strict-missing\", version:\"0.1\", author:\"Ubytec\")\n{\n" + function + "\n}";
        var error = Assert.Throws<FormatException>(() =>
            SourceCompiler.CompileSemantic(source, processImage: false, requireStatementTerminators: true));
        Assert.Contains("Expected ';'", error.Message);
    }

    [Fact]
    public void TerminatorMigrationPreservesCommentsAndIsIdempotent()
    {
        const string source = """
module (name:"migration", version:"0.1", author:"Ubytec")
{
    func Main() -> t_uint64
    {
        t_uint64 value = (20
            + 22) // preserve this comment
        return @value
    }

    func Inline() -> t_uint64 => 42;
}
""";
        string migrated = SourceCompiler.MigrateStatementTerminators(source);
        Assert.Contains("+ 22); // preserve this comment", migrated);
        Assert.Contains("return @value;", migrated);
        Assert.Equal(migrated, SourceCompiler.MigrateStatementTerminators(migrated));
        Assert.Equal(new[] { "Main", "Inline" },
            SourceCompiler.CompileSemantic(migrated, processImage: false,
                requireStatementTerminators: true).Module.Functions.Select(f => f.Name));
    }

    [Fact]
    public void MigratesCallableFragmentWithoutAddingModuleWrapper()
    {
        const string source = """
func Bench() -> t_uint64
{
    push 42
    return
}
""";
        string migrated = SourceCompiler.MigrateStatementTerminators(source);
        Assert.StartsWith("func Bench()", migrated);
        Assert.Contains("push 42;", migrated);
        Assert.Contains("return;", migrated);
        Assert.Equal(migrated, SourceCompiler.MigrateStatementTerminators(migrated));
    }

    [Fact]
    public void DefaultSemanticCompilationRequiresSemicolons()
    {
        const string source = """
module (name:"strict-default",version:"0.1",author:"Ubytec")
{
    func Main() -> t_uint64
    {
        return 42
    }
}
""";
        var error = Assert.Throws<FormatException>(() =>
            SourceCompiler.CompileSemantic(source, processImage: false));
        Assert.Contains("Expected ';'", error.Message);
        Assert.Single(SourceCompiler.CompileSemantic(source.Replace("return 42", "return 42;"),
            processImage: false).Module.Functions);
    }
}
