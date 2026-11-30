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
