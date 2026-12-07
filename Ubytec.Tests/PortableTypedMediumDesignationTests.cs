using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedMediumDesignationTests
{
    private static readonly Guid Binder = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static PortableEntityTypeEntry U() => new(PrimitiveType.UInt64, TypeModifiers.None, 0);
    private static PortableEntityTypeEntry D() => U().Designate(new EntityDomain.CommonMedium(Binder));
    private static PortableTypedInstruction Designate(int slot) => new(Op.SharedDesignate, slot, LiteralType: D());
    private static PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: U(), LiteralBits: value);

    [Fact]
    public void StoredDesignationRetainsDomainAndUsesOrdinaryLoadStore()
    {
        var f = new PortableTypedFunction([D()], 0, U(),
            [Designate(7), new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Evaluate),
             Push(73), new(Op.Store), new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var encoded = PortableTypedBinary.EncodePayload(new(0, [f]));
        var plan = PortableTypedBinary.DecodePayload(encoded);
        Assert.Equal(encoded, PortableTypedBinary.EncodePayload(plan));
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run(plan.Functions));
        var result = PortableTypedTemporal.Run(plan.Functions, [0],
            medium: new([42UL], [new(0, 7, 0, PortableSharedRights.Read | PortableSharedRights.Write, Binder)]));
        using var trace = result.Snapshot;
        Assert.Null(result.Results[0].Fault);
        Assert.Equal(73L, result.Results[0].Value!.Value.Bits);
        var write = Assert.Single(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedWrite);
        var read = Assert.Single(result.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
        Assert.Equal("51", write.Effect!.Typed!.Instruction!.Opcode);
        Assert.Equal("50", read.Effect!.Typed!.Instruction!.Opcode);
        Assert.Contains(write.Id, read.Effect.Dependencies);
    }

    [Fact]
    public void IdentityEqualityUsesIndividualNotValueOrSlot()
    {
        var b = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        var same = new PortableTypedFunction([], 0, b,
            [Designate(7), Designate(7), new(Op.IdentityEqual), new(Op.Return)]);
        var different = same with { Code = [Designate(7), Designate(8), new(Op.IdentityEqual), new(Op.Return)] };
        var result = PortableTypedTemporal.Run([same, different], [0, 1],
            medium: new([42UL, 42UL], [new(0, 7, 0, PortableSharedRights.Read, Binder),
                new(1, 7, 0, PortableSharedRights.Read, Binder), new(1, 8, 1, PortableSharedRights.Read, Binder)]));
        using var trace = result.Snapshot;
        Assert.All(result.Results, item => Assert.Null(item.Fault));
        Assert.Equal(1L, result.Results[0].Value!.Value.Bits);
        Assert.Equal(0L, result.Results[1].Value!.Value.Bits);
        Assert.DoesNotContain(result.Events, e => e.Effect?.Shared is not null);
    }

    [Fact]
    public void BinderAdmissionAndWriteAuthorityAreIndependent()
    {
        var f = new PortableTypedFunction([], 0, U(),
            [Designate(7), Push(73), new(Op.StoreResult), new(Op.Return)]);
        var wrong = PortableTypedTemporal.Run([f], [0], medium: new([42UL],
            [new(0, 7, 0, PortableSharedRights.Read | PortableSharedRights.Write, Guid.NewGuid())]));
        using var wrongTrace = wrong.Snapshot;
        Assert.IsType<InvalidDataException>(wrong.Results[0].Fault);
        var readOnly = PortableTypedTemporal.Run([f], [0], medium: new([42UL],
            [new(0, 7, 0, PortableSharedRights.Read, Binder)]));
        using var readOnlyTrace = readOnly.Snapshot;
        Assert.IsType<InvalidDataException>(readOnly.Results[0].Fault);
        Assert.DoesNotContain(readOnly.Events, e => e.Effect?.Shared is not null);
        var granted = PortableTypedTemporal.Run([f], [0], medium: new([42UL],
            [new(0, 7, 0, PortableSharedRights.Write, Binder)]));
        using var grantedTrace = granted.Snapshot;
        Assert.Null(granted.Results[0].Fault);
        Assert.Equal(73L, granted.Results[0].Value!.Value.Bits);
    }

    [Fact]
    public void NoImplicitTransportOrCommonModuleBoundary()
    {
        var f = new PortableTypedFunction([], 0, U(),
            [Designate(7), new(Op.Send, 0), Push(0), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(0, [f])));
        var callee = new PortableTypedFunction([D()], 1, U(), [Push(0), new(Op.Return)]);
        var payload = PortableTypedBinary.EncodePayload(new(-1, [callee]));
        Assert.Single(PortableTypedBinary.DecodePayload(payload).Functions);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(
            new(-1, [callee], [], [new("common", 0)])));
    }
}
