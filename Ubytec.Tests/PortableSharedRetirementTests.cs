using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableSharedRetirementTests
{
    private static readonly PortableEntityTypeEntry U = new(PrimitiveType.UInt64, TypeModifiers.None, 0);
    private static readonly Guid Binder = EntityDomain.SourceBinder("M");
    private static readonly PortableEntityTypeEntry D = U.Designate(new EntityDomain.CommonMedium(Binder));
    private static PortableTypedInstruction Designate() => new(Op.SharedDesignate, 0, LiteralType: D);
    private static PortableTypedInstruction Retire() => new(Op.RetireDesignation, LiteralType: D);
    private static PortableTypedInstruction Zero() => new(Op.Push, LiteralType: U, LiteralBits: 0);
    private static PortableTypedCommonMedium Medium(PortableSharedRights rights) =>
        new([73UL], [new(0, 0, 0, rights, Binder)]);

    [Fact]
    public void IdentitySurvivesRetirementButContentDoesNot()
    {
        var boolean = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        var compare = new PortableTypedFunction([], 0, boolean,
            [Designate(), Designate(), Retire(), Designate(), new(Op.IdentityEqual), new(Op.Return)]);
        var plan = new PortableTypedBinaryPlan(0, [compare]);
        var payload = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(payload)));
        var run = PortableTypedTemporal.Run([compare], [0], medium: Medium(PortableSharedRights.Retire));
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(1L, run.Results[0].Value!.Value.Bits);
        var retired = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        Assert.Null(retired.Effect!.Shared);
        var read = new PortableTypedFunction([], 0, U,
            [Designate(), Designate(), Retire(), new(Op.Evaluate), new(Op.Return)]);
        var denied = PortableTypedTemporal.Run([read], [0], medium: Medium(PortableSharedRights.Retire | PortableSharedRights.Read));
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[0].Fault);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
    }

    [Fact]
    public void RetirementIsNotWriteAuthorityAndCannotBeRepeated()
    {
        var f = new PortableTypedFunction([], 0, U, [Designate(), Retire(), Zero(), new(Op.Return)]);
        var denied = PortableTypedTemporal.Run([f], [0], medium: Medium(PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic));
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[0].Fault);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        var twice = f with { Code = [Designate(), Retire(), Designate(), Retire(), Zero(), new(Op.Return)] };
        var repeated = PortableTypedTemporal.Run([twice], [0], medium: Medium(PortableSharedRights.Retire));
        using var repeatedSnapshot = repeated.Snapshot;
        Assert.IsType<InvalidDataException>(repeated.Results[0].Fault);
        Assert.Single(repeated.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
    }

    [Fact]
    public void QueuedRetiredIdentityFaultsWithSendAndRetirementDependencies()
    {
        var sender = new PortableTypedFunction([], 0, U,
            [Designate(), new(Op.SendDesignation, 1, LiteralType: D), Designate(), Retire(), Zero(), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, U,
            [.. Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 16),
             new(Op.ReceiveDesignation, 0, LiteralType: D), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([73UL],
            [new(0, 0, 0, PortableSharedRights.Retire, Binder), new(1, 0, 0, PortableSharedRights.Read, Binder)]);
        var run = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium,
            pipes: [new(0, 1, Binder, Binder)], parallel: true);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.IsType<InvalidDataException>(run.Results[1].Fault);
        var sent = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var retired = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        var invalid = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveInvalidated);
        Assert.Contains(sent.Id, invalid.Effect!.Dependencies);
        Assert.Contains(retired.Id, invalid.Effect.Dependencies);
        Assert.DoesNotContain(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        var serial = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium, pipes: [new(0, 1, Binder, Binder)]);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void SourceRetirementUsesGeneralDesignationOperand()
    {
        const string source = """
            process A = Main
            medium M
            shared M.X : t_uint64 = 73UL
            grant A M.X retire
            module (name:"retire",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_bool
                {
                    t_uint64&[M] d M.X;
                    call retire_M(@d);
                    return @d == M.X;
                }
            }
            """;
        var batch = PortableTypedProcessSource.Compile(source);
        Assert.Contains(batch.Plan.Functions[batch.Entries[0]].Code, i => i.Operation == Op.RetireDesignation);
        var run = PortableTypedProcessSource.Run(batch);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(1L, run.Results[0].Value!.Value.Bits);
    }

    [Theory]
    [InlineData((int)Op.SharedRead, PortableTemporalEffectKind.SharedRead)]
    [InlineData((int)Op.SharedWrite, PortableTemporalEffectKind.SharedWrite)]
    [InlineData((int)Op.SharedAdd, PortableTemporalEffectKind.SharedAdd)]
    [InlineData((int)Op.SharedCompareExchange, PortableTemporalEffectKind.SharedCompareExchange)]
    public void RetiredSlotRejectsEveryDirectContentEffect(int operationValue, PortableTemporalEffectKind effect)
    {
        var operation = (Op)operationValue;
        var prefix = new List<PortableTypedInstruction> { Designate(), Retire() };
        if (operation != Op.SharedRead) prefix.Add(Zero());
        if (operation == Op.SharedCompareExchange) prefix.Add(Zero());
        prefix.Add(new(operation, 0));
        if (operation == Op.SharedWrite) prefix.Add(Zero());
        prefix.Add(new(Op.Return));
        var result = operation == Op.SharedCompareExchange
            ? new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0) : U;
        var function = new PortableTypedFunction([], 0, result, prefix.ToArray());
        var run = PortableTypedTemporal.Run([function], [0],
            medium: Medium(PortableSharedRights.Read | PortableSharedRights.Write |
                PortableSharedRights.Atomic | PortableSharedRights.Retire));
        using var snapshot = run.Snapshot;
        Assert.IsType<InvalidDataException>(run.Results[0].Fault);
        Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        Assert.DoesNotContain(run.Events, e => e.Effect?.Kind == effect);
    }

    [Fact]
    public void HistoricalDesignationCannotWriteOrEnterANewMessage()
    {
        var store = new PortableTypedFunction([], 0, U,
            [Designate(), Designate(), Retire(), Zero(), new(Op.Store), Zero(), new(Op.Return)]);
        var denied = PortableTypedTemporal.Run([store], [0],
            medium: Medium(PortableSharedRights.Write | PortableSharedRights.Retire));
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[0].Fault);
        Assert.Single(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedWrite);

        var sender = new PortableTypedFunction([], 0, U,
            [Designate(), Designate(), Retire(), new(Op.SendDesignation, 1, LiteralType: D), Zero(), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, U,
            [new(Op.ReceiveDesignation, 0, LiteralType: D), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([73UL],
            [new(0, 0, 0, PortableSharedRights.Retire, Binder), new(1, 0, 0, PortableSharedRights.Read, Binder)]);
        var run = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium,
            pipes: [new(0, 1, Binder, Binder)], parallel: true);
        using var snapshot = run.Snapshot;
        Assert.IsType<InvalidDataException>(run.Results[0].Fault);
        Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        Assert.DoesNotContain(run.Events, e => e.Effect?.Kind is PortableTemporalEffectKind.MessageSend
            or PortableTemporalEffectKind.MessageReceive or PortableTemporalEffectKind.MessageReceiveInvalidated);
        var serial = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium,
            pipes: [new(0, 1, Binder, Binder)]);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }
}
