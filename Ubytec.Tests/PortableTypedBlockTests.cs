using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedBlockTests
{
    private static PortableEntityTypeEntry I => new(PrimitiveType.Int64, TypeModifiers.None, 0);
    private static PortableTypedInstruction Push(ulong bits) => new(Op.Push, LiteralType: I, LiteralBits: bits);
    private static PortableTypedFunction Plan(PortableTypedInstruction body) => new([], 0, I,
        [Push(42), new(Op.EnterBlock, Block: new RuntimeBlockContract([], PrimitiveType.Void, false)),
         body, new(Op.Jump, 4, CompleteBlock: 1), new(Op.Return)],
        new PortableTypedLexicalLayout(new int[][] { [-1], [-1], [-1,2], [-1,2], [-1] }, [], []));

    [Theory]
    [InlineData(0x12)]
    [InlineData(0x13)]
    [InlineData(0x0D)]
    public void ProtectedPrefixCannotBeConsumedCopiedOrCleared(int opcode)
    {
        var function = Plan(new(Op.Stack, Opcode: (byte)opcode));
        Assert.Throws<InvalidDataException>(() => PortableTypedFlow.Verify([function], 0));
    }

    [Fact]
    public void CannotEnterBlockWithoutInputContractOrBypassResultContract()
    {
        var valid = Plan(new(Op.Nop));
        Assert.Equal(42L, PortableTypedReference.Run([valid]).Value!.Value.Bits);
        var bypassEntry = valid.Code.ToArray();
        bypassEntry[0] = new(Op.Jump, 2);
        Assert.Throws<InvalidDataException>(() => PortableTypedFlow.Verify([valid with { Code = bypassEntry }], 0));
        var bypassResult = valid.Code.ToArray();
        bypassResult[3] = new(Op.Jump, 4);
        Assert.Throws<InvalidDataException>(() => PortableTypedFlow.Verify([valid with { Code = bypassResult }], 0));
        var wrongOwner = valid.Code.ToArray();
        wrongOwner[3] = new(Op.Jump, 4, CompleteBlock: 0);
        Assert.Throws<InvalidDataException>(() => PortableTypedFlow.Verify([valid with { Code = wrongOwner }], 0));
    }
}
