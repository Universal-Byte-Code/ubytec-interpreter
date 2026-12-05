using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedDesignationPipeTests
{
    private static readonly Guid A = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid B = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static PortableEntityTypeEntry U() => new(PrimitiveType.UInt64, TypeModifiers.None, 0);
    private static PortableEntityTypeEntry D(Guid binder) => U().Designate(new EntityDomain.CommonMedium(binder));
    private static PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: U(), LiteralBits: value);
    private static PortableTypedFunction Sender() => new([], 0, U(),
        [new(Op.Nop), new(Op.Nop), new(Op.SharedDesignate, 7, LiteralType: D(A)),
         new(Op.SendDesignation, 1, LiteralType: D(A)), Push(0), new(Op.Return)]);
    private static PortableTypedFunction Reader() => new([D(B)], 0, U(),
        [new(Op.ReceiveDesignation, 0, LiteralType: D(B)), new(Op.Initialize, 0),
         new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
    private static PortableTypedCommonMedium Medium(PortableSharedRights recipient) => new([73UL],
        [new(0, 7, 0, PortableSharedRights.Read | PortableSharedRights.Write, A),
         new(1, 99, 0, recipient, B)]);

    [Fact]
    public void TransferRebindsNominalDomainAndPreservesCausalIdentity()
    {
        var bytes = PortableTypedBinary.EncodePayload(new(0, [Sender(), Reader()]));
        var plan = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(plan));
        var result = PortableTypedTemporal.Run(plan.Functions, [0, 1], parallel: true,
            pipes: [new(0, 1, A, B)], medium: Medium(PortableSharedRights.Read));
        using var snapshot = result.Snapshot;
        Assert.All(result.Results, x => Assert.Null(x.Fault));
        Assert.Equal(73L, result.Results[1].Value!.Value.Bits);
        var send = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend));
        var receive = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive));
        var wait = Assert.Single(result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveWait));
        Assert.Null(send.Effect!.Message);
        Assert.Equal(send.Effect.DesignationMessage, receive.Effect!.DesignationMessage);
        Assert.Equal(A, send.Effect.DesignationMessage!.SourceBinder);
        Assert.Equal(B, receive.Effect.DesignationMessage!.DestinationBinder);
        Assert.Contains(send.Id, receive.Effect.Dependencies);
        Assert.Contains(wait.Id, receive.Effect.Dependencies);
        Assert.Equal(receive.Effect.DesignationMessage.Location,
            Assert.Single(result.Events.Where(e => e.Effect?.Shared is not null)).Effect!.Shared!.Location);
        var serial = PortableTypedTemporal.Run(plan.Functions, [0, 1],
            pipes: [new(0, 1, A, B)], medium: Medium(PortableSharedRights.Read));
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void IdentityOnlyRecipientCanCompareButCannotReadOrWrite()
    {
        var boolean = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        var compare = new PortableTypedFunction([], 0, boolean,
            [new(Op.ReceiveDesignation, 0, LiteralType: D(B)),
             new(Op.SharedDesignate, 99, LiteralType: D(B)), new(Op.IdentityEqual), new(Op.Return)]);
        var equal = PortableTypedTemporal.Run([Sender(), compare], [0, 1],
            pipes: [new(0, 1, A, B)], medium: Medium(0));
        using var equalSnapshot = equal.Snapshot;
        Assert.All(equal.Results, x => Assert.Null(x.Fault));
        Assert.Equal(1L, equal.Results[1].Value!.Value.Bits);
        var read = PortableTypedTemporal.Run([Sender(), Reader()], [0, 1],
            pipes: [new(0, 1, A, B)], medium: Medium(0));
        using var readSnapshot = read.Snapshot;
        Assert.Null(read.Results[0].Fault);
        Assert.IsType<InvalidDataException>(read.Results[1].Fault);
        var writer = new PortableTypedFunction([], 0, U(), [new(Op.ReceiveDesignation, 0, LiteralType: D(B)),
            Push(99), new(Op.StoreResult), new(Op.Return)]);
        var write = PortableTypedTemporal.Run([Sender(), writer], [0, 1],
            pipes: [new(0, 1, A, B)], medium: Medium(PortableSharedRights.Read));
        using var writeSnapshot = write.Snapshot;
        Assert.IsType<InvalidDataException>(write.Results[1].Fault);
        Assert.DoesNotContain(write.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedWrite);
    }

    [Fact]
    public void ScalarChannelAndMissingCommonIndividualCannotTransportDesignation()
    {
        var scalar = PortableTypedTemporal.Run([Sender(), Reader()], [0, 1],
            pipes: [new(0, 1)], medium: Medium(PortableSharedRights.Read));
        using var scalarSnapshot = scalar.Snapshot;
        Assert.All(scalar.Results, x => Assert.IsType<InvalidDataException>(x.Fault));
        var separated = new PortableTypedCommonMedium([73UL, 73UL],
            [new(0, 7, 0, PortableSharedRights.Read, A), new(1, 99, 1, PortableSharedRights.Read, B)]);
        var failure = PortableTypedTemporal.Run([Sender(), Reader()], [0, 1],
            pipes: [new(0, 1, A, B)], medium: separated);
        using var failureSnapshot = failure.Snapshot;
        Assert.All(failure.Results, x => Assert.IsType<InvalidDataException>(x.Fault));
        Assert.DoesNotContain(failure.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var local = new PortableTypedFunction([U()], 0, U(),
            [Push(73), new(Op.Initialize, 0), new(Op.Designate, 0),
             new(Op.SendDesignation, 1, LiteralType: D(A)), Push(0), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(0, [local])));
    }
}
