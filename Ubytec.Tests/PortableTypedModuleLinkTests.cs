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
    private static byte[] Image(params PortableTypedFunction[] functions)
    {
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        return PortableTypedBinary.EncodeModule(ast, new(0, functions));
    }

    private static PortableTypedLinkInput Consumer(PortableLoanAccess access, int[]? origins = null) =>
        new(new("consumer", Image(
            new([I()], 0, I(), [Push(42), new(Op.Initialize, 0), new(Op.Designate, 0),
                new(Op.Call, 1), new(Op.Evaluate), new(Op.Return)]), Stub())),
            [new(1, "provider", "change", new([access], origins ?? [0]))], []);

    private static PortableTypedLinkInput Provider(bool write = true, bool export = true) =>
        new(new("provider", Image(Entry(),
            new([I(1)], 1, I(1), write
                ? [new(Op.Designate, 0), new(Op.Evaluate), Push(73), new(Op.Store),
                   new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]
                : [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]))),
            [], export ? [new("change", 1)] : []);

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
    public void LinkRejectsWrongProviderSignatureEvenWhenNameMatches()
    {
        var provider = new PortableTypedLinkInput(new("provider", Image(Entry())), [], [new("change", 0)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link(
            [Consumer(PortableLoanAccess.Read), provider], "consumer"));
    }
}
