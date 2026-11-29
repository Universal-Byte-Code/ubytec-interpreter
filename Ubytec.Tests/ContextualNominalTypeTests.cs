using Ubytec.Language.AST;
using Ubytec.Language.Exceptions;
using Xunit;

namespace Ubytec.Tests;

public class ContextualNominalTypeTests
{
    [Fact]
    public void ForwardAndSelfReferencesUseNormalizedDeclarationIds()
    {
        const string source = """
            module (name:"nominal",version:"1",author:"Ubytec")
            {
                field t_Vector Value
                struct Vector
                {
                    field t_Vector Next
                }
            }
            """;
        var module = SourceCompiler.ParseReferenceDeclarations(source);
        var type = Assert.Single(module.Structs);
        Assert.Equal(type.ID, Assert.Single(module.Fields).Type.ID);
        Assert.Equal(type.ID, Assert.Single(type.Fields).Type.ID);
        Assert.Equal(type.ID, Assert.Single(SourceCompiler.ParseReferenceDeclarations(source).Structs).ID);
    }

    [Fact]
    public void NestedTypeShadowsParentWithoutLeakingIntoSiblingScopes()
    {
        const string source = """
            module (name:"nominal-shadow",version:"1",author:"Ubytec")
            {
                struct Vector
                {
                }
                class Container
                {
                    field t_Vector LocalValue
                    struct Vector
                    {
                    }
                }
                field t_Vector OuterValue
                class Sibling
                {
                    field t_Vector ParentValue
                }
            }
            """;
        var module = SourceCompiler.ParseReferenceDeclarations(source);
        var outer = Assert.Single(module.Structs);
        var container = module.Classes[0];
        var inner = Assert.Single(container.Structs);
        Assert.NotEqual(outer.ID, inner.ID);
        Assert.Equal(inner.ID, Assert.Single(container.Fields).Type.ID);
        Assert.Equal(outer.ID, Assert.Single(module.Fields).Type.ID);
        Assert.Equal(outer.ID, Assert.Single(module.Classes[1].Fields).Type.ID);
    }

    [Fact]
    public void NamesAreNotRetainedAcrossCompilations()
    {
        _ = SourceCompiler.ParseReferenceDeclarations("""
            module (name:"first",version:"1",author:"Ubytec")
            {
                struct Vector
                {
                }
            }
            """);
        Assert.Throws<SyntaxException>(() => SourceCompiler.ParseReferenceDeclarations("""
            module (name:"second",version:"1",author:"Ubytec")
            {
                field t_Vector Missing
            }
            """));
    }
}
