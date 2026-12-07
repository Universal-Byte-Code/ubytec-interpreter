using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedCommonMediumTests
{
    private static PortableEntityTypeEntry U(int depth = 0) => new(PrimitiveType.UInt64, TypeModifiers.None, depth);
    private static PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: U(), LiteralBits: value);
    private const PortableSharedRights Atomic = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic;

    [Fact]
    public void DifferentLocalSlotsResolveSameVersionedIndividualInCommitOrder()
    {
        var a = new PortableTypedFunction([], 0, U(), [Push(2), new(Op.SharedAdd, 7), new(Op.Return)]);
        var b = new PortableTypedFunction([], 0, U(), [Push(3), new(Op.SharedAdd, 99), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([10UL], [new(0, 7, 0, Atomic), new(1, 99, 0, Atomic)]);
        var payload = PortableTypedBinary.EncodePayload(new(0, [a, b]));
        var plan = PortableTypedBinary.DecodePayload(payload);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(plan));
        var parallel = PortableTypedTemporal.Run(plan.Functions, [0, 1], parallel: true, medium: medium);
        using var trace = parallel.Snapshot;
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(12L, parallel.Results[0].Value!.Value.Bits);
        Assert.Equal(15L, parallel.Results[1].Value!.Value.Bits);
        var effects = parallel.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.SharedAdd).ToArray();
        Assert.Equal(2, effects.Length);
        Assert.Equal(effects[0].Effect!.Shared!.Location, effects[1].Effect!.Shared!.Location);
        Assert.Equal(2UL, effects[1].Effect!.Shared!.AfterVersion);
        Assert.Contains(effects[0].Id, effects[1].Effect!.Dependencies);
        Assert.All(effects, e => Assert.NotNull(e.Effect!.Typed!.Instruction));
        var serial = PortableTypedTemporal.Run(plan.Functions, [0, 1], medium: medium);
        using var serialTrace = serial.Snapshot;
        Assert.Equal(trace.Trace.ToArray(), serialTrace.Trace.ToArray());
    }

    [Fact]
    public void CompareExchangeReportsSuccessAndReadObservesCommit()
    {
        var f = new PortableTypedFunction([], 0, U(), [Push(9), new(Op.SharedWrite, 4),
            Push(9), Push(12), new(Op.SharedCompareExchange, 4), new(Op.Stack, Opcode: 0x12),
            Push(9), Push(99), new(Op.SharedCompareExchange, 4), new(Op.Stack, Opcode: 0x12),
            new(Op.SharedRead, 4), new(Op.Return)]);
        var result = PortableTypedTemporal.Run([f], [0],
            medium: new([0UL], [new(0, 4, 0, Atomic)]));
        using var trace = result.Snapshot;
        Assert.Null(result.Results[0].Fault);
        Assert.Equal(12L, result.Results[0].Value!.Value.Bits);
        var changes = result.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.SharedCompareExchange)
            .Select(e => e.Effect!.Shared!).ToArray();
        Assert.True(changes[0].Written);
        Assert.False(changes[1].Written);
        Assert.Equal(changes[1].BeforeVersion, changes[1].AfterVersion);
    }

    [Fact]
    public void ResolutionDoesNotGrantWriteOrAtomicAuthority()
    {
        var f = new PortableTypedFunction([], 0, U(), [Push(1), new(Op.SharedAdd, 0), new(Op.Return)]);
        var result = PortableTypedTemporal.Run([f], [0], medium: new([0UL],
            [new(0, 0, 0, PortableSharedRights.Read)]));
        using var trace = result.Snapshot;
        Assert.IsType<InvalidDataException>(result.Results[0].Fault);
        Assert.DoesNotContain(result.Events, e => e.Effect?.Shared is not null);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([f], [0],
            medium: new([0UL], [new(0, 0, 0, Atomic), new(0, 0, 0, Atomic)])));
        var invalid = new PortableTypedFunction([U()], 0, U(), [Push(0), new(Op.Initialize, 0),
            new(Op.Designate, 0), new(Op.SharedWrite, 0), Push(0), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(0, [invalid])));
    }
}
