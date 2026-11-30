using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableHeterogeneousMediumTests
{
    private static readonly Guid M = EntityDomain.SourceBinder("M");
    private static PortableEntityTypeEntry Type(PrimitiveType primitive) => new(primitive, TypeModifiers.None, 0);
    private static PortableEntityTypeEntry Designation(PrimitiveType primitive) =>
        Type(primitive).Designate(new EntityDomain.CommonMedium(M));

    [Fact]
    public void OneMediumHoldsIndependentScalarTypesAndPreservesSignedContent()
    {
        var i = Designation(PrimitiveType.Int32);
        var b = Designation(PrimitiveType.Bool);
        var function = new PortableTypedFunction([], 0, Type(PrimitiveType.Int32),
            [new(Op.SharedDesignate, 1, LiteralType: b), new(Op.RetireDesignation, LiteralType: b),
             new(Op.SharedDesignate, 0, LiteralType: i), new(Op.Push, LiteralType: Type(PrimitiveType.Int32), LiteralBits: unchecked((ulong)-7L)),
             new(Op.Store), new(Op.SharedDesignate, 0, LiteralType: i), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([unchecked((ulong)-3L), 1UL],
            [new(0, 0, 0, PortableSharedRights.Read | PortableSharedRights.Write, M),
             new(0, 1, 1, PortableSharedRights.Retire, M)],
            InitialTypes: [PrimitiveType.Int32, PrimitiveType.Bool]);
        var run = PortableTypedTemporal.Run([function], [0], medium: medium, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(-7L, run.Results[0].Value!.Value.Bits);
        Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        var serial = PortableTypedTemporal.Run([function], [0], medium: medium);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void StaticTypeCannotBeReinterpretedAndInitialBitsMustBeCanonical()
    {
        var actual = Designation(PrimitiveType.Int32);
        var function = new PortableTypedFunction([], 0, Type(PrimitiveType.Int32),
            [new(Op.SharedDesignate, 0, LiteralType: actual), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([unchecked((ulong)-3L), 1UL],
            [new(0, 0, 0, PortableSharedRights.Read, M), new(0, 1, 1, PortableSharedRights.Read, M)],
            InitialTypes: [PrimitiveType.Int32, PrimitiveType.Bool]);
        var run = PortableTypedTemporal.Run([function], [0], medium: medium);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(-3L, run.Results[0].Value!.Value.Bits);
        var forged = function with { Result = Type(PrimitiveType.Bool),
            Code = [new(Op.SharedDesignate, 0, LiteralType: Designation(PrimitiveType.Bool)), new(Op.Evaluate), new(Op.Return)] };
        var denied = PortableTypedTemporal.Run([forged], [0], medium: medium);
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[0].Fault);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([function], [0],
            medium: medium with { InitialValues = [unchecked((ulong)-3L), 2UL] }));
    }

    private static PortableTypedInstruction Push(PrimitiveType primitive, ulong bits) =>
        new(Op.Push, LiteralType: Type(primitive), LiteralBits: bits);

    [Fact]
    public void CreationQuotaAndRightsAreIndependentForEachTypeInOneMedium()
    {
        var i = Designation(PrimitiveType.Int32);
        var b = Designation(PrimitiveType.Bool);
        var function = new PortableTypedFunction([i], 0, Type(PrimitiveType.Int32),
            [Push(PrimitiveType.Bool, 1), new(Op.CreateDesignation, LiteralType: b), new(Op.RetireDesignation, LiteralType: b),
             Push(PrimitiveType.Int32, unchecked((ulong)-7L)), new(Op.CreateDesignation, LiteralType: i),
             new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([], [],
            [new(0, M, PortableSharedRights.Retire, 1, PrimitiveType.Bool),
             new(0, M, PortableSharedRights.Read, 1, PrimitiveType.Int32)]);
        var run = PortableTypedTemporal.Run([function], [0], medium: medium, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(-7L, run.Results[0].Value!.Value.Bits);
        var births = run.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate).ToArray();
        Assert.Equal(2, births.Length);
        Assert.Equal(PrimitiveType.Bool, births[0].Effect!.ReferentType);
        Assert.Equal(PrimitiveType.Int32, births[1].Effect!.ReferentType);
        Assert.Equal(new[] { 1UL, 2UL }, births.Select(e => e.Effect!.Value).ToArray());
        var read = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
        Assert.Equal(PrimitiveType.Int32, read.Effect!.Shared!.Primitive);
        Assert.Contains(births[1].Id, read.Effect.Dependencies);
        var serial = PortableTypedTemporal.Run([function], [0], medium: medium);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
        var denied = PortableTypedTemporal.Run([function], [0], medium: medium with {
            Creations = [new(0, M, PortableSharedRights.Retire | PortableSharedRights.Read, 2, PrimitiveType.Bool)] });
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[0].Fault);
        Assert.Single(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate);
    }

    [Fact]
    public void TypedDynamicPipePreservesIdentityTypeAndDestinationAuthority()
    {
        var i = Designation(PrimitiveType.Int32);
        var other = EntityDomain.SourceBinder("Other");
        var target = Type(PrimitiveType.Int32).Designate(new EntityDomain.CommonMedium(other));
        var sender = new PortableTypedFunction([], 0, Type(PrimitiveType.UInt64),
            [Push(PrimitiveType.Int32, unchecked((ulong)-73L)), new(Op.CreateDesignation, LiteralType: i),
             new(Op.SendDesignation, 1, LiteralType: i), Push(PrimitiveType.UInt64, 0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([target], 0, Type(PrimitiveType.Int32),
            [new(Op.ReceiveDesignation, 0, LiteralType: target), new(Op.Initialize, 0),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([], [],
            [new(0, M, 0, 1, PrimitiveType.Int32)],
            [new(1, other, PortableSharedRights.Read, PrimitiveType.Int32)]);
        var pipe = new PortableTypedPipeGrant(0, 1, M, other, PrimitiveType.Int32, true);
        var run = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium, pipes: [pipe], parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, result => Assert.Null(result.Fault));
        Assert.Equal(-73L, run.Results[1].Value!.Value.Bits);
        var birth = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCreate);
        var receipt = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(birth.Effect!.Value, receipt.Effect!.DesignationMessage!.Location);
        Assert.Equal(PrimitiveType.Int32, receipt.Effect.DesignationMessage.Primitive);
        var serial = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium, pipes: [pipe]);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([sender, receiver], [0, 1],
            medium: medium with { DynamicResolution = [new(1, other, PortableSharedRights.Read, PrimitiveType.Bool)] },
            pipes: [pipe]));
        var denied = PortableTypedTemporal.Run([sender, receiver], [0, 1],
            medium: medium with { DynamicResolution = [new(1, other, 0, PrimitiveType.Int32)] }, pipes: [pipe]);
        using var deniedSnapshot = denied.Snapshot;
        Assert.Null(denied.Results[0].Fault);
        Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
        Assert.Single(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
    }

    [Fact]
    public void StaticTypedChannelRejectsMismatchedReferentEvenWithMatchingBinder()
    {
        var i = Designation(PrimitiveType.Int32);
        var sender = new PortableTypedFunction([], 0, Type(PrimitiveType.UInt64),
            [new(Op.SharedDesignate, 0, LiteralType: i), new(Op.SendDesignation, 1, LiteralType: i),
             Push(PrimitiveType.UInt64, 0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([], 0, Type(PrimitiveType.Int32),
            [new(Op.ReceiveDesignation, 0, LiteralType: i), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([unchecked((ulong)-5L)],
            [new(0, 0, 0, 0, M), new(1, 0, 0, PortableSharedRights.Read, M)],
            InitialTypes: [PrimitiveType.Int32]);
        var pipe = new PortableTypedPipeGrant(0, 1, M, M, PrimitiveType.Int32);
        var run = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium, pipes: [pipe]);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, result => Assert.Null(result.Fault));
        Assert.Equal(-5L, run.Results[1].Value!.Value.Bits);
        var denied = PortableTypedTemporal.Run([sender, receiver], [0, 1], medium: medium,
            pipes: [pipe with { PayloadType = PrimitiveType.Bool }]);
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[0].Fault);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
    }
}
