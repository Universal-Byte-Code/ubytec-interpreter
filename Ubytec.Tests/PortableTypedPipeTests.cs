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
    public void BlockingReceiveSuspendsUntilSendAndCommitsOneDelivery()
    {
        var receiver = new PortableTypedFunction([], 0, U(), [new(Op.Receive, 0), new(Op.Return)]);
        // Ensure receiver waits several rounds while source progresses.
        var sender = Sender() with { Code = [new(Op.Nop), new(Op.Nop), new(Op.Nop),
            Push(73), new(Op.Send, 1), Push(0), new(Op.Return)] };
        var result = PortableTypedTemporal.Run([sender, receiver], [0, 1], parallel: true, pipes: [new(0, 1)]);
        using var trace = result.Snapshot;
        Assert.All(result.Results, item => Assert.Null(item.Fault));
        Assert.Equal(73L, result.Results[1].Value!.Value.Bits);
        var wait = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveWait));
        var send = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend));
        var receive = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive));
        Assert.True(wait.Effect!.Round < send.Effect!.Round);
        Assert.True(send.Effect.Round < receive.Effect!.Round);
        Assert.Contains(wait.Id, receive.Effect.Dependencies);
        Assert.Contains(send.Id, receive.Effect.Dependencies);
        Assert.Equal(wait.Effect.Typed!.Instruction, receive.Effect.Typed!.Instruction);
        Assert.DoesNotContain(result.Events, e => e.Id.Context == wait.Id.Context &&
            e.CommitSequence > wait.CommitSequence && e.CommitSequence < receive.CommitSequence);
        var serial = PortableTypedTemporal.Run([sender, receiver], [0, 1], pipes: [new(0, 1)]);
        using var serialTrace = serial.Snapshot;
        Assert.Equal(trace.Trace.ToArray(), serialTrace.Trace.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BlockingWaitDoesNotConsumeAdditionalExecutionFuel(bool parallel)
    {
        var sender = Sender() with { Code = [new(Op.Nop), new(Op.Nop), new(Op.Nop),
            Push(73), new(Op.Send, 1), Push(0), new(Op.Return)] };
        PortableTypedInstruction[] padding = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 12).ToArray();
        var ready = new PortableTypedFunction([], 0, U(),
            [.. padding, new(Op.Receive, 0), new(Op.Return)]);
        var waiting = ready with { Code = [new(Op.Receive, 0), .. padding, new(Op.Return)] };

        // The same instructions have the same total charge regardless
        // of whether the receive suspends before delivery.
        int minimumFuel = 0;
        for (int candidate = 1; candidate <= 32; candidate++)
        {
            var result = PortableTypedTemporal.Run([sender, ready], [0, 1],
                fuel: candidate, parallel: parallel, pipes: [new(0, 1)]);
            using var snapshot = result.Snapshot;
            if (result.Results.Any(x => x.Fault is not null)) continue;
            Assert.DoesNotContain(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveWait);
            Assert.Equal(73L, result.Results[1].Value!.Value.Bits);
            minimumFuel = candidate;
            break;
        }
        Assert.Equal(14, minimumFuel);
        var suspended = PortableTypedTemporal.Run([sender, waiting], [0, 1],
            fuel: minimumFuel, parallel: parallel, pipes: [new(0, 1)]);
        using var suspendedSnapshot = suspended.Snapshot;
        Assert.All(suspended.Results, x => Assert.Null(x.Fault));
        Assert.Equal(73L, suspended.Results[1].Value!.Value.Bits);
        Assert.Equal(0, suspended.Results[1].RemainingFuel);
        var wait = Assert.Single(suspended.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveWait);
        var delivery = Assert.Single(suspended.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Contains(wait.Id, delivery.Effect!.Dependencies);
        var exhausted = PortableTypedTemporal.Run([sender, waiting], [0, 1],
            fuel: minimumFuel - 1, parallel: parallel, pipes: [new(0, 1)]);
        using var exhaustedSnapshot = exhausted.Snapshot;
        Assert.IsType<InvalidDataException>(exhausted.Results[1].Fault);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedReceiveCanDeliverWithZeroFuelButNextInstructionCannot(bool parallel)
    {
        // Receiver has the earlier ordinal and waits during the round
        // in which the sender commits its second instruction.
        var receiver = new PortableTypedFunction([], 0, U(),
            [new(Op.Nop), new(Op.Receive, 1), new(Op.Return)]);
        var sender = new PortableTypedFunction([], 0, U(),
            [Push(73), new(Op.Send, 0), Push(0), new(Op.Return)]);
        var result = PortableTypedTemporal.Run([receiver, sender], [0, 1],
            fuel: 2, parallel: parallel, pipes: [new(1, 0)]);
        using var snapshot = result.Snapshot;
        Assert.All(result.Results, r =>
        {
            Assert.IsType<InvalidDataException>(r.Fault);
            Assert.Equal(0, r.RemainingFuel);
        });
        var wait = Assert.Single(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveWait);
        var delivery = Assert.Single(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Contains(wait.Id, delivery.Effect!.Dependencies);
        Assert.Equal(73UL, delivery.Effect.Message!.Payload);
    }

    [Fact]
    public void ClosedBatchDeadlockFaultsAndUnwindsInsteadOfSpinning()
    {
        var a = new PortableTypedFunction([], 0, U(), [new(Op.Receive, 1), new(Op.Return)]);
        var b = new PortableTypedFunction([], 0, U(), [new(Op.Receive, 0), new(Op.Return)]);
        var result = PortableTypedTemporal.Run([a, b], [0, 1], pipes: [new(0, 1), new(1, 0)]);
        using var trace = result.Snapshot;
        Assert.All(result.Results, x =>
        {
            Assert.IsType<InvalidDataException>(x.Fault);
            Assert.Contains(x.Activations, activation => activation.Kind == PortableLifecycleKind.Abort);
        });
        Assert.Equal(2, result.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveWait));
        Assert.Equal(2, result.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.ContextCancelled));
    }

    [Fact]
    public void RetiredSourceWithEmptyQueueFaultsButQueuedMessageRemainsReceivable()
    {
        var source = new PortableTypedFunction([], 0, U(), [Push(0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, U(), [new(Op.Receive, 0), new(Op.Return)]);
        var result = PortableTypedTemporal.Run([source, receiver], [0, 1], pipes: [new(0, 1)]);
        using var trace = result.Snapshot;
        Assert.Null(result.Results[0].Fault);
        Assert.IsType<InvalidDataException>(result.Results[1].Fault);
        var delayed = receiver with { Code = [.. Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 12),
            new(Op.Receive, 0), new(Op.Return)] };
        var queued = PortableTypedTemporal.Run([Sender(), delayed], [0, 1], pipes: [new(0, 1)]);
        using var queuedTrace = queued.Snapshot;
        Assert.Null(queued.Results[1].Fault);
        Assert.Equal(73L, queued.Results[1].Value!.Value.Bits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitMessageBudgetFaultsOnlySenderAndPreservesCommittedValue(bool parallel)
    {
        var sender = Sender() with { Code = [Push(73), new(Op.Send, 1),
            Push(99), new(Op.Send, 1), Push(0), new(Op.Return)] };
        var receiver = new PortableTypedFunction([], 0, U(),
            [.. Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 12),
             new(Op.Receive, 0), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() =>
            PortableTypedTemporal.Run([sender, receiver], [0, 1], pipes: [new(0, 1)], maxMessages: 0));
        var limited = PortableTypedTemporal.Run([sender, receiver], [0, 1],
            fuel: 20, parallel: parallel, pipes: [new(0, 1)], maxMessages: 1);
        using var limitedSnapshot = limited.Snapshot;
        Assert.IsType<InvalidDataException>(limited.Results[0].Fault);
        Assert.Equal(16, limited.Results[0].RemainingFuel);
        Assert.Null(limited.Results[1].Fault);
        Assert.Equal(73L, limited.Results[1].Value!.Value.Bits);
        var send = Assert.Single(limited.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receive = Assert.Single(limited.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Contains(send.Id, receive.Effect!.Dependencies);

        var sufficient = PortableTypedTemporal.Run([sender, receiver], [0, 1],
            fuel: 20, parallel: parallel, pipes: [new(0, 1)], maxMessages: 2);
        using var sufficientSnapshot = sufficient.Snapshot;
        Assert.All(sufficient.Results, r => Assert.Null(r.Fault));
        Assert.Equal(73L, sufficient.Results[1].Value!.Value.Bits);
        Assert.Equal(2, sufficient.Events.Count(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend));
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
