using Ubytec.Language.AST;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class DesignationDeclarationTests
{
    private static UType Parse(string spelling) =>
        SourceTypeSyntax.Resolve(new SyntaxToken(spelling, 1, 0, spelling.Length, []));

    [Theory]
    [InlineData("t_int64", 0, false)]
    [InlineData("t_int64&", 1, false)]
    [InlineData("t_int64&&", 2, false)]
    [InlineData("[t_int64]&", 1, true)]
    [InlineData("[t_int64?]?&&", 2, true)]
    public void SourceTypePreservesOuterDesignationLayers(string spelling, int depth, bool array)
    {
        var type = Parse(spelling);
        Assert.Equal(PrimitiveType.Int64, type.Type);
        Assert.Equal(depth, type.DesignationDepth);
        Assert.Equal(array, type.IsArray);
        Assert.Equal(depth == 0 && !array, FunctionCode.IsCellType(type));
        var semantic = EntityType.FromDeclared(type);
        for (int i = 0; i < depth; i++)
            semantic = Assert.IsType<EntityType.Designation>(semantic).Content;
        Assert.Equal(array, Assert.IsType<EntityType.Ordinary>(semantic).Type.IsArray);
    }

    [Theory]
    [InlineData("t_void&")]
    [InlineData("t_default&")]
    [InlineData("t_unknown&")]
    public void InvalidTargetTypesAreRejected(string spelling) =>
        Assert.Throws<SyntaxException>(() => Parse(spelling));

    [Fact]
    public void DeclarationShapeDoesNotBecomeAnIntegerStorageLayout()
    {
        Assert.Throws<SyntaxException>(() => StaticStorageLayout.Scalar(Parse("t_int64&"), 8));
        Assert.NotEqual(EntityType.FromDeclared(Parse("t_int64&")),
            EntityType.FromDeclared(Parse("t_int64&&")));
    }

    [Fact]
    public void CompleteDeclarationParserPreservesReferenceTypes()
    {
        const string source = """
            module (name:"refs",version:"0.1",author:"Ubytec")
            {
                field [t_int64]?& values
                func Forward(t_int64&& sourceRef) -> t_int64&
                {
                    t_int64& localRef = @sourceRef;
                    return @localRef;
                }
            }
            """;
        var module = SourceCompiler.ParseReferenceDeclarations(source);
        var field = Assert.Single(module.Fields);
        Assert.Equal(1, field.Type.DesignationDepth);
        Assert.True(field.Type.IsNullableArray);
        var function = Assert.Single(module.Functions);
        Assert.Equal(2, Assert.Single(function.Arguments).Type.DesignationDepth);
        Assert.Equal(1, function.ReturnType.DesignationDepth);
        var binding = Assert.Single(FunctionEmitter.Instructions(function.Definition!)
            .OfType<CoreOperations.VAR>());
        Assert.Equal(1, binding.Variable.Type.DesignationDepth);
        Assert.NotNull(binding.Expression);
        var bindings = FrameBindingLayout.Collect(function.Arguments, function.Locals, function.Definition!);
        Assert.Equal(new[] { 2, 1 }, bindings.Select(value => value.Type.DesignationDepth));
    }

    [Fact]
    public void CellExecutionRejectsReferenceDeclarationsExplicitly()
    {
        const string source = """
            module (name:"refs",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    t_int64 x 42;
                    t_int64& ref = x;
                    return @@ref;
                }
            }
            """;
        var error = Assert.Throws<SyntaxException>(() => SourceCompiler.CompileSemantic(source));
        Assert.Contains("reference-capable", error.Message);
    }
}
