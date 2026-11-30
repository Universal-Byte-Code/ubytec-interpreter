using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedPipeTests
{
    private static PortableEntityTypeEntry U(int depth = 0) => new(PrimitiveType.UInt64, TypeModifiers.None, depth);
    private static PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: U(), LiteralBits: value);
    private static PortableTypedFunction Sender() => new([], 0, U(),
        [Push(73), new(Op.Send, 1), Push(0), new(Op.Return)]);
    private static PortableTypedFunction Receiver() => new([], 0, U(),
        [new(Op.TryReceive, 0), new(Op.BranchFalse, 3), new(Op.Return),
         new(Op.Stack, Opcode: 0x12), new(Op.Jump, 0)]);

    [Fact]
    public void TypedPipeCarriesScalarAndPreservesCausalityAcrossParallelPreparation()
    {
        PortableTypedFunction[] functions = [Sender(), Receiver()];
        var bytes = PortableTypedBinary.EncodePayload(new(0, functions));
        var plan = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(plan));
        var result = PortableTypedTemporal.Run(plan.Functions, [0, 1], parallel: true, pipes: [new(0, 1)]);
        using var trace = result.Snapshot;
        Assert.All(result.Results, x => Assert.Null(x.Fault));
        Assert.Equal(73L, result.Results[1].Value!.Value.Bits);
        var send = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend));
        var receive = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive));
        Assert.Contains(send.Id, receive.Effect!.Dependencies);
        Assert.True(receive.LogicalTime > send.LogicalTime);
        Assert.Equal(73UL, receive.Effect.Message!.Payload);
        Assert.NotNull(send.Effect!.Typed!.Instruction);
        Assert.NotNull(receive.Effect.Typed!.Instruction);
        Assert.Contains(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveEmpty);
        var serial = PortableTypedTemporal.Run(plan.Functions, [0, 1], pipes: [new(0, 1)]);
        using var serialTrace = serial.Snapshot;
        Assert.Equal(trace.Trace.ToArray(), serialTrace.Trace.ToArray());
    }

    [Fact]
    public void MissingGrantAndDesignationPayloadFailClosed()
    {
        var result = PortableTypedTemporal.Run([Sender(), Receiver()], [0, 1]);
        using var trace = result.Snapshot;
        Assert.All(result.Results, x => Assert.IsType<InvalidDataException>(x.Fault));
        Assert.DoesNotContain(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var invalid = new PortableTypedFunction([U()], 0, U(),
            [Push(1), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Send, 1), Push(0), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(0, [invalid])));
    }
}
