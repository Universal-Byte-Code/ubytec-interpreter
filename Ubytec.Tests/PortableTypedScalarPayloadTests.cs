using Ubytec.Language.Portable;
using Ubytec.Language.Operations;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedScalarPayloadTests
{
    [Theory]
    [InlineData(PrimitiveType.Bool, 3UL, 1UL)]
    [InlineData(PrimitiveType.Int16, 65535UL, ulong.MaxValue)]
    [InlineData(PrimitiveType.UInt16, 65537UL, 1UL)]
    [InlineData(PrimitiveType.Char8, 65UL, 65UL)]
    [InlineData(PrimitiveType.UInt64, ulong.MaxValue, ulong.MaxValue)]
    public void ContractCanonicalizesValueWithoutChangingItsType(PrimitiveType type, ulong bits, ulong expected)
    {
        var t = new PortableEntityTypeEntry(type, TypeModifiers.None, 0);
        var sender = new PortableTypedFunction([], 0, t, [new(Op.Push, LiteralType: t, LiteralBits: bits),
            new(Op.Send, 1, PipeType: type), new(Op.Push, LiteralType: t, LiteralBits: 0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, t,
            [new(Op.Receive, 0, PipeType: type), new(Op.Return)]);
        var result = PortableTypedTemporal.Run([sender, receiver], [0, 1],
            pipes: [new(0, 1, PayloadType: type)], parallel: true);
        using var snapshot = result.Snapshot;
        Assert.All(result.Results, x => Assert.Null(x.Fault));
        Assert.Equal(type, result.Results[1].Value!.Value.Type);
        Assert.Equal(expected, result.Results[1].Value!.Value.UnsignedBits);
        Assert.Equal(expected, Assert.Single(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend).Effect!.Message!.Payload);
    }

    [Fact]
    public void DifferentScalarContractIsNotAConversion()
    {
        var i = new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 0);
        var sender = new PortableTypedFunction([], 0, i,
            [new(Op.Push, LiteralType: i, LiteralBits: 1), new(Op.Send, 1, PipeType: PrimitiveType.Int64),
             new(Op.Push, LiteralType: i, LiteralBits: 0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, i, [new(Op.Receive, 0, PipeType: PrimitiveType.Int64), new(Op.Return)]);
        var result = PortableTypedTemporal.Run([sender, receiver], [0, 1], pipes: [new(0, 1)]);
        using var snapshot = result.Snapshot;
        Assert.All(result.Results, x => Assert.IsType<InvalidDataException>(x.Fault));
        Assert.DoesNotContain(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var invalid = sender with { Code = [new(Op.Push, LiteralType: i, LiteralBits: 1), new(Op.Send, 1),
            new(Op.Push, LiteralType: i, LiteralBits: 0), new(Op.Return)] };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(0, [invalid])));
    }
}
