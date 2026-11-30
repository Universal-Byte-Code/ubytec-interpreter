using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedModuleLinkTests
{
    private static PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
    private static PortableTypedInstruction Push(ulong bits) => new(Op.Push, LiteralType: I(), LiteralBits: bits);
    private static PortableTypedFunction Stub() => new([I(1)], 1, I(1), [new(Op.Trap)]);
    private static PortableTypedFunction Entry() => new([], 0, I(), [Push(0), new(Op.Return)]);
    private static byte[] Image(PortableTypedBinaryPlan plan)
    {
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        return PortableTypedBinary.EncodeModule(ast, plan);
    }

    private static PortableLinkInput Consumer(PortableLoanAccess access, int[]? origins = null) =>
        new("consumer", Image(new(0, [
            new([I()], 0, I(), [Push(42), new(Op.Initialize, 0), new(Op.Designate, 0),
                new(Op.Call, 1), new(Op.Evaluate), new(Op.Return)]), Stub()],
            [new(1, "provider", "change", new([access], origins ?? [0]))], [])));

    private static PortableLinkInput Provider(bool write = true, bool export = true) =>
        new("provider", Image(new(0, [Entry(),
            new([I(1)], 1, I(1), write
                ? [new(Op.Designate, 0), new(Op.Evaluate), Push(73), new(Op.Store),
                   new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]
                : [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)])],
            [], export ? [new("change", 1)] : [])));

    [Fact]
    public void LinkedProviderMutatesAndReturnsSameBorrowedIndividual()
    {
        var consumer = Consumer(PortableLoanAccess.Read | PortableLoanAccess.Write);
        var provider = Provider();
        var result = PortableTypedModuleLinker.Link([provider, consumer], "consumer");
        var reverse = PortableTypedModuleLinker.Link([consumer, provider], "consumer");
        Assert.Equal(PortableTypedBinary.EncodePayload(result.Plan), PortableTypedBinary.EncodePayload(reverse.Plan));
        Assert.Equal(73L, PortableTypedReference.Run(result.Plan.Functions, result.Plan.Entry).Value!.Value.Bits);
        Assert.Equal(new[] { "consumer", "provider" }, result.Maps.Select(m => m.Module));
    }

    [Fact]
    public void SeparateResidencesPreserveLocalFunctionAndBorrowedIdentity()
    {
        var consumer = Consumer(PortableLoanAccess.Read | PortableLoanAccess.Write);
        var provider = Provider();
        var result = PortableTypedReference.RunModules([provider, consumer], "consumer");
        Assert.Equal(73L, result.Value!.Value.Bits);
        Assert.Equal(2, result.Residences.Count);
        var c = result.Residences.Single(x => x.Module == "consumer");
        var p = result.Residences.Single(x => x.Module == "provider");
        Assert.NotEqual(c.Instance, p.Instance);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(provider.Image)), p.SourceDigest);
        var entered = result.Activations.Where(x => x.Kind == PortableLifecycleKind.Enter).ToArray();
        Assert.Equal(2, entered.Length);
        Assert.Equal(c.Instance, entered[0].Instance);
        Assert.Equal(0u, entered[0].FunctionIndex);
        Assert.Equal(p.Instance, entered[1].Instance);
        Assert.Equal(1u, entered[1].FunctionIndex);
        Assert.Equal(entered[0].Activation.Context, entered[1].Activation.Context);
        Assert.Equal(new[] { c.Instance, p.Instance }, result.Scopes.Where(s => s.Enter).Select(s => s.Instance));
        Assert.Equal(new[] { p.Instance, c.Instance }, result.Activations
            .Where(x => x.Kind == PortableLifecycleKind.Leave).Select(x => x.Instance));
        var again = PortableTypedReference.RunModules([consumer, provider], "consumer");
        Assert.NotEqual(c.Instance.Session, again.Residences[0].Instance.Session);
        Assert.Equal(result.Activations.Select(a => (a.Instance.Ordinal, a.FunctionIndex, a.Kind)),
            again.Activations.Select(a => (a.Instance.Ordinal, a.FunctionIndex, a.Kind)));
    }

    [Fact]
    public void ResidentCallsKeepLocalOperandsAndResolveThroughExplicitSlots()
    {
        var c = Consumer(PortableLoanAccess.Read | PortableLoanAccess.Write);
        // Provider's local helper has index 0, while its global analysis
        // index is 2. The imported function has local index 1, global 3.
        var provider = new PortableLinkInput("provider", Image(new(PortableTypedBinary.NoEntry,
            [new([I(1)], 1, I(1), [new(Op.Designate, 0), new(Op.Evaluate), Push(73),
                 new(Op.Store), new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]),
             new([I(1)], 1, I(1), [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Call, 0), new(Op.Return)])],
            [], [new("change", 1)])));
        var link = PortableTypedModuleLinker.Link([provider, c], "consumer");
        Assert.Equal(new PortableTypedLocalFunction(0, 0), link.Entry);
        Assert.Equal(new PortableTypedLocalFunction(1, 1), link.Modules[0].Imports[1]);
        Assert.Equal(1, link.Modules[0].Functions[0].Code.Single(i => i.Operation == Op.Call).Argument);
        Assert.Equal(0, link.Modules[1].Functions[1].Code.Single(i => i.Operation == Op.Call).Argument);
        Assert.Equal(3, link.Plan.Functions[0].Code.Single(i => i.Operation == Op.Call).Argument);
        Assert.Equal(2, link.Plan.Functions[3].Code.Single(i => i.Operation == Op.Call).Argument);
        var execution = PortableTypedReference.RunModules([provider, c], "consumer");
        Assert.Equal(73L, execution.Value!.Value.Bits);
        Assert.Equal(new uint[] { 0, 1, 0 }, execution.Activations
            .Where(a => a.Kind == PortableLifecycleKind.Enter).Select(a => a.FunctionIndex));
        Assert.Equal(new ulong[] { 1, 2, 2 }, execution.Activations
            .Where(a => a.Kind == PortableLifecycleKind.Enter).Select(a => a.Instance.Ordinal));
    }

    [Fact]
    public void TemporalResidentDispatchPreservesLocalIndicesAcrossParallelContexts()
    {
        var c = Consumer(PortableLoanAccess.Read | PortableLoanAccess.Write);
        var p = Provider();
        var result = PortableTypedTemporal.RunModules([p, c], "consumer", contexts: 2, parallel: true);
        using var trace = result.Snapshot;
        Assert.All(result.Results, item =>
        {
            Assert.Null(item.Fault);
            Assert.Equal(73L, item.Value!.Value.Bits);
            Assert.Equal(2, item.Residences.Count);
            var entries = item.Activations.Where(a => a.Kind == PortableLifecycleKind.Enter).ToArray();
            Assert.Equal(new uint[] { 0, 1 }, entries.Select(a => a.FunctionIndex));
            Assert.NotEqual(entries[0].Instance, entries[1].Instance);
            Assert.Equal(entries[0].Activation.Context, entries[1].Activation.Context);
        });
        Assert.NotEqual(result.Results[0].Activations[0].Activation.Context,
            result.Results[1].Activations[0].Activation.Context);
        var calls = result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.TypedCall).ToArray();
        Assert.Equal(2, calls.Length);
        foreach (var call in calls)
        {
            var typed = call.Effect!.Typed!;
            Assert.Equal(0u, typed.Activation.FunctionIndex);
            Assert.Equal(3, typed.Instruction!.InstructionOrdinal);
            Assert.Equal("60", typed.Instruction.Opcode);
            Assert.Equal(1u, typed.Callee!.FunctionIndex);
            Assert.NotEqual(typed.Activation.InstanceOrdinal, typed.Callee.InstanceOrdinal);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(c.Image)),
                typed.Activation.ArtifactDigest);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(p.Image)),
                typed.Callee.ArtifactDigest);
            Assert.Contains(result.Events, e => e.Id.Context == call.Id.Context &&
                e.Effect?.Typed?.Instruction is { Opcode: "51" } site &&
                site.Activation == typed.Callee);
        }
        Assert.DoesNotContain(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SourceStatement);
        var serial = PortableTypedTemporal.RunModules([c, p], "consumer", contexts: 2);
        using var serialTrace = serial.Snapshot;
        Assert.Equal(trace.Trace.ToArray(), serialTrace.Trace.ToArray());
    }

    [Fact]
    public void PersistentTemporalSessionKeepsLedgerAndResidenceIdentityAcrossBatches()
    {
        using var session = new PortableTypedReference.Session(temporalExecution: true);
        var c = Consumer(PortableLoanAccess.Read | PortableLoanAccess.Write);
        var p = Provider();
        var consumer = session.Load(c.Module, c.Image);
        var provider = session.Load(p.Module, p.Image);
        var first = session.RunTemporal("consumer");
        using var firstTrace = first.Snapshot;
        Assert.Null(first.Results[0].Fault);
        var second = session.RunTemporal("consumer", contexts: 2, parallel: true);
        using var secondTrace = second.Snapshot;
        Assert.All(second.Results, item => Assert.Equal(73L, item.Value!.Value.Bits));
        Assert.True(secondTrace.Round > firstTrace.Round);
        Assert.Equal(first.Events.ToArray(), second.Events.Take(first.Events.Count).ToArray());
        Assert.Equal(consumer.Instance, second.Results[0].Activations[0].Instance);
        Assert.NotEqual(first.Results[0].Activations[0].Activation.Context,
            second.Results[0].Activations[0].Activation.Context);
        session.Unload(provider);
        Assert.Throws<InvalidDataException>(() => session.RunTemporal("consumer"));
        var replacement = session.Load(p.Module, p.Image);
        var third = session.RunTemporal("consumer");
        using var thirdTrace = third.Snapshot;
        Assert.Equal(73L, third.Results[0].Value!.Value.Bits);
        Assert.True(replacement.Instance.Ordinal > provider.Instance.Ordinal);
        Assert.Contains(third.Results[0].Activations, a => a.Instance == replacement.Instance);
        var rebound = third.Events.Skip(second.Events.Count).Single(e => e.Effect?.Kind == PortableTemporalEffectKind.TypedCall);
        Assert.Equal(replacement.Instance.Ordinal, rebound.Effect!.Typed!.Callee!.InstanceOrdinal);
        Assert.DoesNotContain(third.Results[0].Activations, a => a.Instance == provider.Instance);
        Assert.True(thirdTrace.Round > secondTrace.Round);
    }

    [Fact]
    public void PersistentSessionPreservesResidenceButNotContextAndRebindsAfterReload()
    {
        using var session = new PortableTypedReference.Session();
        var c = Consumer(PortableLoanAccess.Read | PortableLoanAccess.Write);
        var p = Provider();
        var consumer = session.Load(c.Module, c.Image);
        var provider = session.Load(p.Module, p.Image);
        var first = session.Run("consumer");
        var second = session.Run("consumer");
        Assert.Equal(73L, first.Value!.Value.Bits);
        Assert.Equal(73L, second.Value!.Value.Bits);
        Assert.Equal(first.Residences.ToArray(), second.Residences.ToArray());
        Assert.Equal(consumer.Instance.Session, second.Activations[0].Activation.Context.Session);
        Assert.NotEqual(first.Activations[0].Activation.Context, second.Activations[0].Activation.Context);
        session.Unload(provider);
        Assert.Throws<InvalidDataException>(() => session.Run("consumer"));
        var reloaded = session.Load(p.Module, p.Image);
        Assert.Equal(provider.SourceDigest, reloaded.SourceDigest);
        Assert.Equal(provider.Instance.Session, reloaded.Instance.Session);
        Assert.True(reloaded.Instance.Ordinal > provider.Instance.Ordinal);
        Assert.Throws<InvalidOperationException>(() => session.Unload(provider));
        var third = session.Run("consumer");
        Assert.Equal(73L, third.Value!.Value.Bits);
        Assert.Equal(reloaded.Instance, third.Activations.First(a => a.Instance != consumer.Instance).Instance);
    }

    [Fact]
    public void PersistentSessionOwnsImageAndLinksOnlyRootDependencyClosure()
    {
        using var session = new PortableTypedReference.Session();
        var c = Consumer(PortableLoanAccess.Read);
        var p = Provider(false);
        var unrelated = session.Load("unrelated", c.Image);
        var provider = session.Load(p.Module, p.Image);
        var consumer = session.Load(c.Module, c.Image);
        Assert.Throws<InvalidDataException>(() => session.Load(c.Module, c.Image));
        // Original caller arrays may be changed without mutating residency.
        Array.Fill(c.Image, (byte)0);
        Array.Fill(p.Image, (byte)0);
        var result = session.Run("consumer");
        Assert.Equal(42L, result.Value!.Value.Bits);
        Assert.DoesNotContain(result.Residences, r => r.Instance == unrelated.Instance);
        Assert.Equal(3, session.Residences.Count);
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.Run("consumer"));
        Assert.Throws<ObjectDisposedException>(() => session.Unload(provider));
    }

    [Fact]
    public void PersistentSessionDoesNotGrantAuthorityToReplacementProvider()
    {
        using var session = new PortableTypedReference.Session();
        var c = Consumer(PortableLoanAccess.Read);
        var p = Provider(false);
        session.Load(c.Module, c.Image);
        var original = session.Load(p.Module, p.Image);
        Assert.Equal(42L, session.Run("consumer").Value!.Value.Bits);
        session.Unload(original);
        var writing = Provider();
        session.Load(writing.Module, writing.Image);
        Assert.Throws<InvalidDataException>(() => session.Run("consumer"));
    }

    [Fact]
    public void IndependentResidenceExecutionStillRequiresContractAdmission()
    {
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.RunModules(
            [Consumer(PortableLoanAccess.Read), Provider()], "consumer"));
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.RunModules(
            [Consumer(PortableLoanAccess.Read)], "consumer"));
    }

    [Fact]
    public void ProviderCannotExceedDeclaredAccessOrReturnOrigins()
    {
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(
            [Consumer(PortableLoanAccess.Read), Provider()], "consumer"));
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(
            [Consumer(PortableLoanAccess.Read, []), Provider(false)], "consumer"));
        var result = PortableTypedModuleLinker.Link(
            [Consumer(PortableLoanAccess.Read), Provider(false)], "consumer");
        Assert.Equal(42L, PortableTypedReference.Run(result.Plan.Functions, result.Plan.Entry).Value!.Value.Bits);
    }

    [Fact]
    public void LinkRejectsUnresolvedPrivateAndDuplicateModuleIdentities()
    {
        var c = Consumer(PortableLoanAccess.Read);
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link([c], "consumer"));
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link([c, Provider(false, false)], "consumer"));
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link([c, c], "consumer"));
    }

    [Fact]
    public void WireContractsRoundTripAndUnresolvedModuleCannotRun()
    {
        var consumer = Consumer(PortableLoanAccess.Read | PortableLoanAccess.Write);
        var plan = PortableTypedBinary.DecodeModule(consumer.Image);
        Assert.Single(plan.Imports!);
        Assert.Equal("provider", plan.Imports![0].Module);
        Assert.Equal(new[] { 0 }, plan.Imports[0].Limit.ReturnArguments);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(consumer.Image));
        var payload = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(payload)));
        var linked = PortableTypedModuleLinker.Link([consumer, Provider()], "consumer");
        Assert.Null(linked.Plan.Imports);
        var closed = Image(linked.Plan);
        Assert.Equal(73L, PortableTypedBinary.RunModule(closed).Value!.Value.Bits);
    }

    [Fact]
    public void WireContractsRejectExportOfStubAndInvalidLoanFlags()
    {
        var plan = PortableTypedBinary.DecodeModule(Consumer(PortableLoanAccess.Read).Image);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(
            plan with { Exports = [new("stub", 1)] }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(
            plan with { Imports = [new(1, "provider", "change", new([(PortableLoanAccess)255], [0]))] }));
    }

    [Fact]
    public void LinkRejectsWrongProviderSignatureEvenWhenNameMatches()
    {
        var provider = new PortableLinkInput("provider", Image(new(0, [Entry()], [], [new("change", 0)])));
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(
            [Consumer(PortableLoanAccess.Read), provider], "consumer"));
    }
}
