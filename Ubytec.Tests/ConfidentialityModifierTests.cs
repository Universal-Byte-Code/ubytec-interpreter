using Ubytec.Language.AST;
using Ubytec.Language.HighLevel;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.Scopes;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialityModifierTests
{
    private const string Source = """
        module (name:"secret-test", version:"1", author:"Ubytec")
        {
            public secret func Hidden() -> t_int64
            {
                push 42;
                return;
            }
        }
        """;

    [Fact]
    public void SecretIsIndependentOfVisibilityButNotSupportedInClearOutput()
    {
        var module = SourceCompiler.ParseReferenceDeclarations(Source);
        Assert.Equal(TypeModifiers.Public | TypeModifiers.Secret, Assert.Single(module.Functions).Modifiers);
        Assert.Throws<InvalidDataException>(() => SourceCompiler.CompileSemantic(Source, processImage: false));
        Assert.Throws<InvalidDataException>(() => SourceCompiler.Compile(Source, emitProcessEntryPoint: false));
        Assert.Throws<InvalidDataException>(() => PortableModuleFormat.Encode(module));
        Assert.Throws<InvalidDataException>(() => module.Compile(new CompilationScopes()));
    }

    [Fact]
    public void VisibilityRulesDoNotInterpretSecretAsAnAccessGrant()
    {
        ContextAccessFacts foreign = new(SameModule: false, SameOwner: false, DerivedOwner: false);
        Assert.Equal(ContextAccessDecision.Allowed, ContextualAccess.EvaluateVisibility(TypeModifiers.Public | TypeModifiers.Secret, foreign));
        Assert.Equal(ContextAccessDecision.Denied, ContextualAccess.EvaluateVisibility(TypeModifiers.Secret, foreign));
        Assert.Equal(ContextAccessDecision.Denied, ContextualAccess.EvaluateVisibility(TypeModifiers.Private | TypeModifiers.Secret, foreign));
        Assert.Equal(ContextAccessDecision.Allowed, ContextualAccess.EvaluateVisibility(TypeModifiers.Internal, new(SameModule: true)));
        Assert.Equal(ContextAccessDecision.Allowed, ContextualAccess.EvaluateVisibility(TypeModifiers.Protected, new(DerivedOwner: true)));
        Assert.Equal(ContextAccessDecision.Unestablished, ContextualAccess.EvaluateVisibility(TypeModifiers.Protected, default));
        Assert.Equal(ContextAccessDecision.Denied, ContextualAccess.EvaluateVisibility(TypeModifiers.Private | TypeModifiers.Public, default));
    }

    [Fact]
    public void RawAstGuardRejectsNestedFlags()
    {
        Assert.Throws<InvalidDataException>(() => ConfidentialityGuard.RequireClearAst(
            """{"Functions":[{"Modifiers":272}]}"""u8));
        ConfidentialityGuard.RequireClearAst("""{"Functions":[{"Modifiers":16}]}"""u8);
    }
}
