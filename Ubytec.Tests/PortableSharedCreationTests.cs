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
}
