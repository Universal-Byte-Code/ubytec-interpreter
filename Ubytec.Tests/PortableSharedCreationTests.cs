using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableSharedCreationTests
{
    private static readonly PortableEntityTypeEntry U = new(PrimitiveType.UInt64, TypeModifiers.None, 0);
    private static readonly Guid Binder = EntityDomain.SourceBinder("M");
    private static readonly PortableEntityTypeEntry D = U.Designate(new EntityDomain.CommonMedium(Binder));
    private static PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: U, LiteralBits: value);
    private static PortableTypedInstruction Create() => new(Op.CreateDesignation, LiteralType: D);
    private static PortableTypedInstruction Retire() => new(Op.RetireDesignation, LiteralType: D);
    private static PortableTypedCommonMedium Medium(PortableSharedRights rights, int limit) =>
        new([], [], [new(0, Binder, rights, limit)]);

    [Fact]
    public void FreshCreationAndRetirementUseMonotonicIdentitiesAndCausalWriter()
    {
        var function = new PortableTypedFunction([], 0, U,
            [Push(73), Create(), Retire(), Push(42), Create(), new(Op.Evaluate), new(Op.Return)]);
        var plan = new PortableTypedBinaryPlan(0, [function]);
        var bytes = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(bytes)));
        var medium = Medium(PortableSharedRights.Read | PortableSharedRights.Retire, 2);
        var run = PortableTypedTemporal.Run([function], [0], medium: medium, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(42L, run.Results[0].Value!.Value.Bits);
        var births = run.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate).ToArray();
        Assert.Equal(2, births.Length);
        Assert.Equal(1UL, births[0].Effect!.Value);
        Assert.Equal(2UL, births[1].Effect!.Value);
        var retirement = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        Assert.Contains(births[0].Id, retirement.Effect!.Dependencies);
        var read = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
        Assert.Contains(births[1].Id, read.Effect!.Dependencies);
        var serial = PortableTypedTemporal.Run([function], [0], medium: medium);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void RetirementDoesNotRefundCreationQuota()
    {
        var function = new PortableTypedFunction([], 0, U,
            [Push(1), Create(), Retire(), Push(2), Create(), new(Op.Evaluate), new(Op.Return)]);
        var run = PortableTypedTemporal.Run([function], [0],
            medium: Medium(PortableSharedRights.Read | PortableSharedRights.Retire, 1));
        using var snapshot = run.Snapshot;
        Assert.IsType<InvalidDataException>(run.Results[0].Fault);
        Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate);
    }

    [Fact]
    public void CreationAndContentAuthorityAreIndependent()
    {
        var function = new PortableTypedFunction([], 0, U,
            [Push(1), Create(), new(Op.Evaluate), new(Op.Return)]);
        var noGrant = PortableTypedTemporal.Run([function], [0]);
        using var noGrantSnapshot = noGrant.Snapshot;
        Assert.IsType<InvalidDataException>(noGrant.Results[0].Fault);
        Assert.DoesNotContain(noGrant.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate);
        var noRead = PortableTypedTemporal.Run([function], [0], medium: Medium(0, 1));
        using var noReadSnapshot = noRead.Snapshot;
        Assert.IsType<InvalidDataException>(noRead.Results[0].Fault);
        Assert.Single(noRead.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate);
        Assert.DoesNotContain(noRead.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
    }

    [Fact]
    public void TwoCreatorsInOneMediumCommitDistinctIndividualsInTheSameOrder()
    {
        var function = new PortableTypedFunction([], 0, U,
            [Push(73), Create(), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([], [],
            [new(0, Binder, PortableSharedRights.Read, 1), new(1, Binder, PortableSharedRights.Read, 1)]);
        var run = PortableTypedTemporal.Run([function], [0, 0], medium: medium, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, result =>
        {
            Assert.Null(result.Fault);
            Assert.Equal(73L, result.Value!.Value.Bits);
        });
        var births = run.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate).ToArray();
        Assert.Equal(new[] { 1UL, 2UL }, births.Select(e => e.Effect!.Value).ToArray());
        Assert.NotEqual(births[0].Id.Context, births[1].Id.Context);
        foreach (var birth in births)
        {
            var read = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead &&
                e.Id.Context == birth.Id.Context);
            Assert.Contains(birth.Id, read.Effect!.Dependencies);
        }
        var serial = PortableTypedTemporal.Run([function], [0, 0], medium: medium);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void CreationDoesNotImplicitlyEnlargeAdmittedPipeMembership()
    {
        var sender = new PortableTypedFunction([], 0, U,
            [Push(73), Create(), new(Op.SendDesignation, 1, LiteralType: D), Push(0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, U,
            [new(Op.ReceiveDesignation, 0, LiteralType: D), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([1UL],
            [new(0, 0, 0, 0, Binder), new(1, 0, 0, PortableSharedRights.Read, Binder)],
            [new(0, Binder, PortableSharedRights.Read, 1)]);
        var run = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium,
            pipes: [new(0, 1, Binder, Binder)], parallel: true);
        using var snapshot = run.Snapshot;
        Assert.IsType<InvalidDataException>(run.Results[0].Fault);
        Assert.IsType<InvalidDataException>(run.Results[1].Fault);
        Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate);
        Assert.DoesNotContain(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
    }

    [Fact]
    public void AmbiguousOrDuplicateCreationAuthorityIsRejectedDuringAdmission()
    {
        var function = new PortableTypedFunction([], 0, U,
            [Push(73), Create(), new(Op.Evaluate), new(Op.Return)]);
        var grant = new PortableTypedCreationGrant(0, Binder, PortableSharedRights.Read, 1);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([function], [0],
            media: [new([], [], [grant]), new([], [], [grant])]));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([function], [0],
            medium: new([], [], [grant, grant])));
    }

    [Fact]
    public void CreatedIdentityCrossesExplicitDynamicChannelWithIndependentRights()
    {
        Guid other = EntityDomain.SourceBinder("Other");
        var otherType = U.Designate(new EntityDomain.CommonMedium(other));
        var sender = new PortableTypedFunction([], 0, U,
            [Push(73), Create(), new(Op.SendDesignation, 1, LiteralType: D), Push(0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, U,
            [new(Op.ReceiveDesignation, 0, LiteralType: otherType), new(Op.Evaluate), new(Op.Return)]);
        var pipe = new PortableTypedPipeGrant(0, 1, Binder, other, AllowCreated: true);
        PortableTypedCommonMedium Policy(PortableSharedRights rights) =>
            new([], [], [new(0, Binder, 0, 1)], [new(1, other, rights)]);
        var run = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: Policy(PortableSharedRights.Read),
            pipes: [pipe], parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, result => Assert.Null(result.Fault));
        Assert.Equal(73L, run.Results[1].Value!.Value.Bits);
        var birth = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate);
        var sent = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var received = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        var read = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
        Assert.Equal(birth.Effect!.Value, received.Effect!.DesignationMessage!.Location);
        Assert.Contains(sent.Id, received.Effect.Dependencies);
        Assert.Contains(birth.Id, read.Effect!.Dependencies);
        var serial = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: Policy(PortableSharedRights.Read), pipes: [pipe]);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());

        var denied = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: Policy(0), pipes: [pipe]);
        using var deniedSnapshot = denied.Snapshot;
        Assert.Null(denied.Results[0].Fault);
        Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
        Assert.Single(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
    }

    [Fact]
    public void DynamicChannelRequiresExplicitDestinationAdmissionInSameMedium()
    {
        Guid other = EntityDomain.SourceBinder("Other");
        var otherType = U.Designate(new EntityDomain.CommonMedium(other));
        var sender = new PortableTypedFunction([], 0, U,
            [Push(73), Create(), new(Op.SendDesignation, 1, LiteralType: D), Push(0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, U,
            [new(Op.ReceiveDesignation, 0, LiteralType: otherType), new(Op.Evaluate), new(Op.Return)]);
        var pipe = new PortableTypedPipeGrant(0, 1, Binder, other, AllowCreated: true);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([sender, receiver], [0, 1],
            medium: new([1UL], [new(1, 0, 0, PortableSharedRights.Read, other)], [new(0, Binder, 0, 1)]),
            pipes: [pipe]));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([sender, receiver], [0, 1],
            media: [new([], [], [new(0, Binder, 0, 1)]),
                new([1UL], [], DynamicResolution: [new(1, other, PortableSharedRights.Read)])], pipes: [pipe]));
    }

    [Fact]
    public void SourceCompilesDynamicAuthorityAndRunsFromPortableBytes()
    {
        const string source = """
            process A = Producer
            process B = Consumer
            medium M
            grant A M create 2 identity
            grant B M resolve read
            A >-> B : t_uint64&[M] dynamic
            module (name:"dynamic",version:"0.1",author:"Ubytec")
            {
                func Producer() -> t_uint64
                {
                    t_uint64&[M] d create_M(73UL);
                    call send_B(@d);
                    return 0UL;
                }
                func Consumer() -> t_uint64
                {
                    t_uint64&[M] d receive_A();
                    return @@d;
                }
            }
            """;
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        var common = Assert.Single(plan.Topology!.Media!);
        Assert.Equal(2, Assert.Single(common.Creations!).Limit);
        Assert.Equal(PortableSharedRights.Read, Assert.Single(common.DynamicResolution!).Rights);
        Assert.True(Assert.Single(plan.Topology.Pipes).AllowCreated);
        var payload = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(payload)));
        var run = PortableTypedTemporal.RunProcessModule(batch.Image, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, result => Assert.Null(result.Fault));
        Assert.Equal(73L, run.Results[1].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(batch.Image));
        var noCreation = plan with { Topology = plan.Topology with {
            Media = [common with { Creations = [] }] } };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(noCreation));
        var wrongCreator = plan with { Topology = plan.Topology with {
            Media = [common with { Creations = [new(1, Binder, 0, 2)],
                DynamicResolution = [new(0, Binder, 0), new(1, Binder, PortableSharedRights.Read)] }] } };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(wrongCreator));
        var noResolution = plan with { Topology = plan.Topology with {
            Media = [common with { DynamicResolution = [] }] } };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(noResolution));
    }
}
