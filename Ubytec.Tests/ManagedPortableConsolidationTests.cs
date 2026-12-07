using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

/// <summary>Cross-representation evidence for the explicitly shared scalar
/// subset. Source statements and lowered wire instructions are not equivalent
/// temporal units; compare causal lifecycle shape per context, not raw PCs,
/// fuel, event count, logical timestamps or inter-context round schedules.</summary>
public sealed class ManagedPortableConsolidationTests
{
    private static string Module(string body, string result = "t_int64", string helpers = "") =>
        "module (name:\"shared-runtime\", version:\"0.1\", author:\"Ubytec\")\n{\n" +
        "func Main() -> " + result + "\n{\n" + body + "\n}\n" + helpers + "\n}";

    private static byte[] Image(string source)
    {
        var compiled = SourceCompiler.Compile(source, emitProcessEntryPoint: false);
        return PortableModuleFormat.Encode(compiled.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: compiled.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
    }

    private static IEnumerable<string> Lifetimes(IEnumerable<PortablePublishedEvent> events)
    {
        foreach (var e in events)
        {
            if (e.Lifecycle is { } lifecycle)
            {
                yield return $"activation:{lifecycle.Kind}:{lifecycle.Activation.Ordinal}";
                continue;
            }
            if (e.Effect is not { } effect) continue;
            switch (effect.Kind)
            {
                case PortableTemporalEffectKind.SourceActivationEnter:
                    yield return $"activation:Enter:{effect.Value}"; break;
                case PortableTemporalEffectKind.SourceActivationLeave:
                    yield return $"activation:Leave:{effect.Value}"; break;
                case PortableTemporalEffectKind.SourceActivationAbort:
                    yield return $"activation:Abort:{effect.Value}"; break;
                case PortableTemporalEffectKind.ScopeEnter:
                case PortableTemporalEffectKind.ScopeLeave:
                    yield return $"scope:{effect.Kind}:{effect.Value}:{effect.Auxiliary}"; break;
                case PortableTemporalEffectKind.ContextTerminated:
                case PortableTemporalEffectKind.ContextCancelled:
                    yield return effect.Kind.ToString(); break;
            }
        }
    }

    private static void Compare(string source, ulong expected)
    {
        var program = ManagedReferenceProgram.Compile(source);
        byte[] image = Image(source);
        foreach (bool parallel in new[] { false, true })
        {
            using var semantic = program.RunContexts(["Main", "Main"], quantum: 1,
                parallelPreparation: parallel);
            using var wire = PortableTemporalScalarReference.Run(image, [0, 0], quantum: 1, parallel: parallel);
            Assert.Equal(new ulong?[] { expected, expected }, wire.Results.ToArray());
            Assert.All(semantic.Results, result =>
            {
                Assert.Null(result.Fault);
                Assert.Equal(expected, result.Result!.Value.UnsignedBits);
            });
            for (int i = 0; i < 2; i++)
            {
                ulong context = semantic.Results[i].Context.Ordinal;
                Assert.Equal(Lifetimes(semantic.Events.Where(e => e.Id.Context.Ordinal == context)).ToArray(),
                    Lifetimes(wire.PublicTimeline.Where(e => e.Id.Context.Ordinal == context)
                        .Select(e => e.PublicEvent!)).ToArray());
            }
        }
    }

    [Theory]
    [InlineData("push 40;\npush 2;\nadd;\nreturn;", "t_int64", 42L)]
    [InlineData("t_int64 x 40;\nload x;\npush 2;\nadd;\nstore x;\nload x;\nreturn;", "t_int64", 42L)]
    [InlineData("t_int16 x 65535;\nreturn @x;", "t_int16", -1L)]
    public void SharedScalarProgramsAgree(string body, string result, long expected) =>
        Compare(Module(body, result), unchecked((ulong)expected));

    [Fact]
    public void NestedDirectCallsShareActivationAndScopeLifetimes() =>
        Compare(Module("push 40;\npush 2;\ncall SumPair;\nreturn;", helpers: """
            func SumPair(t_int64 a, t_int64 b) -> t_int64
            {
                load a;
                load b;
                add;
                return;
            }
            """), 42);

    [Fact]
    public void SourceObservationOwnsSnapshotAfterCoordinatorRetirement()
    {
        var program = ManagedReferenceProgram.Compile(Module("return 42;"));
        var observed = program.RunObserved();
        Assert.Equal(42L, observed.Result.Bits);
        Assert.NotEmpty(observed.Snapshot.Trace);
        Assert.NotEmpty(observed.Events);
        observed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => observed.Snapshot.Trace.ToArray());
        // Plain public event copies are independent of the retired owner.
        Assert.NotEmpty(observed.Events);
        Assert.Equal(42L, program.Run().Bits);
    }
}
