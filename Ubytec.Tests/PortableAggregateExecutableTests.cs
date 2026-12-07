using System.Buffers.Binary;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableAggregateExecutableTests
{
    private static PortableEntityTypeEntry I => new(PrimitiveType.Int32, TypeModifiers.None, 0);
    private static PortableAggregateContract Contract(int count) => PortableAggregateContract.Bind(
        StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), (ulong)count),
        new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
    private static PortableTypedBinaryPlan Plan(int leaf = 1)
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        return new(0, [new([], 0, I,
            [new(Op.Push, LiteralType: I, LiteralBits: unchecked((ulong)-73L)),
             new(Op.Push, LiteralType: I, LiteralBits: 42),
             new(Op.Pack, LiteralType: type, AggregateContract: contract),
             new(Op.Project, leaf, LiteralType: type, AggregateContract: contract),
             new(Op.Return)])]);
    }

    [Theory]
    [InlineData(0, -73L)]
    [InlineData(1, 42L)]
    public void V20RoundTripExecutesStructuralAggregateInBothManagedProfiles(int leaf, long expected)
    {
        var bytes = PortableTypedBinary.EncodePayload(Plan(leaf));
        Assert.Equal(20u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        PortableTypedRawVerifier.Verify(bytes);
        var decoded = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(decoded));
        Assert.Equal(expected, PortableTypedReference.Run(decoded.Functions, 0).Value!.Value.Bits);
        var serial = PortableTypedTemporal.Run(decoded.Functions, [0]);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(decoded.Functions, [0], parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.Null(serial.Results[0].Fault);
        Assert.Null(parallel.Results[0].Fault);
        Assert.Equal(expected, serial.Results[0].Value!.Value.Bits);
        Assert.Equal(expected, parallel.Results[0].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
    }

    [Fact]
    public void RejectsWrongTypeAndOutOfBoundsProjectionBeforeExecution()
    {
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(Plan(2)));
        var plan = Plan();
        var fn = plan.Functions[0];
        var code = fn.Code.ToArray();
        code[0] = new(Op.Push, LiteralType: new(PrimitiveType.Bool, TypeModifiers.None, 0), LiteralBits: 1);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with { Functions = [fn with { Code = code }] }));
        code = fn.Code.ToArray();
        code[3] = code[3] with { AggregateContract = Contract(3) };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with { Functions = [fn with { Code = code }] }));
    }

    [Fact]
    public void RawVerifierRejectsTamperedContractTableAndTruncatedPayload()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        for (int i = 0; i < bytes.Length; i++)
            Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(bytes.AsSpan(0, i)));
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify([.. bytes, 0]));
        int offset = 16;
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
        for (int i = 0; i < count; i++)
            offset += 4 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
        // outer table extent, row count, fingerprint, body extent, descriptor
        bytes[offset + 4 + 4 + 32 + 4 + 4] ^= 1;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(bytes));
    }

    [Fact]
    public void AggregateBindingsAndCallsPreserveContentAndContextualIdentity()
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        var designation = type.Designate();
        PortableTypedInstruction Pack() => new(Op.Pack, LiteralType: type, AggregateContract: contract);
        PortableTypedInstruction Project(int leaf) => new(Op.Project, leaf, LiteralType: type, AggregateContract: contract);
        PortableTypedInstruction Push(long value) => new(Op.Push, LiteralType: I, LiteralBits: unchecked((ulong)value));
        // Caller owns two distinct individuals. They initially have equal
        // immutable content; replacing one binding cannot change the other.
        var root = new PortableTypedFunction([type, type], 0, I,
            [Push(-73), Push(42), Pack(), new(Op.Initialize, 0),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Call, 1), new(Op.Initialize, 1),
             new(Op.Designate, 0), new(Op.Call, 2),
             new(Op.Designate, 0), new(Op.Evaluate), Project(1),
             new(Op.Designate, 1), new(Op.Evaluate), Project(1),
             new(Op.Scalar, Opcode: 0x21), new(Op.Return)]);
        // A by-value argument and return share an immutable payload.
        var copy = new PortableTypedFunction([type], 1, type,
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        // A contextual loan permits replacing the caller-owned content.
        var mutate = new PortableTypedFunction([designation], 1,
            new(PrimitiveType.Void, TypeModifiers.None, 0),
            [new(Op.Designate, 0), new(Op.Evaluate), Push(-73), Push(99), Pack(),
             new(Op.Store), new(Op.Return)]);
        var plan = new PortableTypedBinaryPlan(0, [root, copy, mutate]);
        byte[] bytes = PortableTypedBinary.EncodePayload(plan);
        var decoded = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(decoded));
        Assert.Equal(57L, PortableTypedReference.Run(decoded.Functions, 0).Value!.Value.Bits);
        var serial = PortableTypedTemporal.Run(decoded.Functions, [0]);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(decoded.Functions, [0], parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.Null(serial.Results[0].Fault);
        Assert.Null(parallel.Results[0].Fault);
        Assert.Equal(57L, serial.Results[0].Value!.Value.Bits);
        Assert.Equal(57L, parallel.Results[0].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
    }

    [Fact]
    public void AggregateSignatureCannotLackDescriptorOrEscapeThroughEntryResult()
    {
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(Contract(2).Fingerprint));
        var missing = new PortableTypedFunction([type], 1, type,
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(-1, [missing])));
        var plan = Plan();
        var root = plan.Functions[0];
        var escape = root with { Result = type, Code = [.. root.Code.Take(3), new(Op.Return)] };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(0, [escape])));
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run([escape], 0));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([escape], [0]));
    }

    [Fact]
    public void DynamicAggregateOpcodesUseIndependentReceiverAuthorityAndCausalRetirement()
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        Guid from = EntityDomain.SourceBinder("M"), to = EntityDomain.SourceBinder("N");
        var source = type.Designate(new EntityDomain.CommonMedium(from));
        var target = type.Designate(new EntityDomain.CommonMedium(to));
        PortableTypedInstruction Push(long value) => new(Op.Push, LiteralType: I, LiteralBits: unchecked((ulong)value));
        PortableTypedInstruction Pack() => new(Op.Pack, LiteralType: type, AggregateContract: contract);
        var sender = new PortableTypedFunction([source], 0, I,
            [Push(-73), Push(42), Pack(), new(Op.CreateDesignation, LiteralType: source, AggregateContract: contract),
             new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Evaluate),
             Push(-73), Push(99), Pack(), new(Op.Store),
             new(Op.Designate, 0), new(Op.Evaluate),
             new(Op.SendDesignation, 1, LiteralType: source, AggregateContract: contract), Push(0), new(Op.Return)]);
        var receiver = new PortableTypedFunction([target, I], 0, I,
            [new(Op.ReceiveDesignation, 0, LiteralType: target, AggregateContract: contract), new(Op.Initialize, 0),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate),
             new(Op.Project, 1, LiteralType: type, AggregateContract: contract), new(Op.Initialize, 1),
             new(Op.Designate, 0), new(Op.Evaluate), new(Op.RetireDesignation, LiteralType: target, AggregateContract: contract),
             new(Op.Designate, 1), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedAggregateMedium(
            [new(0, from, contract, PortableSharedRights.Write, 1)],
            [new(1, to, contract, PortableSharedRights.Read | PortableSharedRights.Retire)],
            [new(0, 1, from, to, contract)]);
        var scalarMedium = new PortableTypedProcessMedium("M", [new("Scalar", 73)],
            [new(0, 0, 0, PortableSharedRights.Read, from)]);
        var topology = new PortableTypedProcessTopology([new("A", 0), new("B", 1)], [],
            [scalarMedium], medium with { ScalarMediumIndex = 0 });
        var processPlan = new PortableTypedBinaryPlan(-1, [sender, receiver], Topology: topology);
        byte[] processBytes = PortableTypedBinary.EncodePayload(processPlan);
        var closed = PortableTypedBinary.DecodePayload(processBytes);
        Assert.Equal(processBytes, PortableTypedBinary.EncodePayload(closed));
        Assert.Equal(0, closed.Topology!.AggregateMedium!.ScalarMediumIndex);
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] image = PortableTypedBinary.EncodeModule(ast, processPlan);
        PortableBinaryVerifier.Verify(image);
        var closedSerial = PortableTypedTemporal.RunProcessModule(image);
        using var closedSerialSnapshot = closedSerial.Snapshot;
        var closedParallel = PortableTypedTemporal.RunProcessModule(image, parallel: true);
        using var closedParallelSnapshot = closedParallel.Snapshot;
        Assert.All(closedSerial.Results, result => Assert.Null(result.Fault));
        Assert.All(closedParallel.Results, result => Assert.Null(result.Fault));
        Assert.Equal(99L, closedParallel.Results[1].Value!.Value.Bits);
        Assert.Equal(closedSerialSnapshot.Trace.ToArray(), closedParallelSnapshot.Trace.ToArray());
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(processPlan with
        { Topology = topology with { AggregateMedium = medium } }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(processPlan with
        { Topology = topology with { AggregateMedium = medium with { ScalarMediumIndex = 0, Receivers = [] } } }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(processPlan with
        { Topology = topology with { AggregateMedium = medium with { ScalarMediumIndex = 0, Edges = [] } } }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(processPlan with
        { Topology = topology with { AggregateMedium = medium with { ScalarMediumIndex = 0, Creators = [] } } }));
        var bytes = PortableTypedBinary.EncodePayload(new(-1, [sender, receiver]));
        var decoded = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(decoded));
        var serial = PortableTypedTemporal.Run(decoded.Functions, [0, 1], aggregateMedium: medium);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(decoded.Functions, [0, 1], aggregateMedium: medium, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, result => Assert.Null(result.Fault));
        Assert.All(parallel.Results, result => Assert.Null(result.Fault));
        Assert.Equal(99L, parallel.Results[1].Value!.Value.Bits);
        var birth = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateCreate);
        var write = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateWrite);
        var read = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
        var death = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRetire);
        Assert.Contains(birth.Id, write.Effect!.Dependencies);
        Assert.Contains(write.Id, read.Effect!.Dependencies);
        Assert.Contains(write.Id, death.Effect!.Dependencies);
        Assert.NotNull(read.Effect.Typed?.Instruction);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var denied = PortableTypedTemporal.Run(decoded.Functions, [0, 1],
            aggregateMedium: medium with { Receivers = [new(1, to, contract, 0)] });
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
    }

    [Fact]
    public void StaticAggregateSlotsAndIndependentMediaExecuteFromPortableModule()
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        Guid m = EntityDomain.SourceBinder("M"), n = EntityDomain.SourceBinder("N"), alias = EntityDomain.SourceBinder("Alias");
        var first = type.Designate(new EntityDomain.CommonMedium(m));
        var second = type.Designate(new EntityDomain.CommonMedium(n));
        var received = type.Designate(new EntityDomain.CommonMedium(alias));
        PortableTypedInstruction Slot(int slot, PortableEntityTypeEntry entry) =>
            new(Op.SharedDesignate, slot, LiteralType: entry, AggregateContract: contract);
        PortableTypedInstruction Leaf(int leaf) => new(Op.Project, leaf, LiteralType: type, AggregateContract: contract);
        var producer = new PortableTypedFunction([], 0, I,
            [Slot(0, first), new(Op.SendDesignation, 1, LiteralType: first, AggregateContract: contract),
             Slot(1, second), new(Op.Evaluate), Leaf(1), new(Op.Return)]);
        var consumer = new PortableTypedFunction([], 0, I,
            [new(Op.ReceiveDesignation, 0, LiteralType: received, AggregateContract: contract),
             new(Op.Evaluate), Leaf(0), new(Op.Return)]);
        PortableTypedAggregateResource Resource(string name, long x, long y) =>
            new(name, contract, new PortableAggregateValue(contract,
                [new(PrimitiveType.Int32, x), new(PrimitiveType.Int32, y)]));
        var a = new PortableTypedAggregateMedium([], [],
            [new(0, 1, m, alias, contract, false)], Resources: [Resource("Shared", -73, 42)],
            Slots: [new(0, 0, 0, m, 0), new(1, 0, 0, alias, PortableSharedRights.Read)]);
        var b = new PortableTypedAggregateMedium([], [], [], Resources: [Resource("Independent", 1, 99)],
            Slots: [new(0, 1, 0, n, PortableSharedRights.Read)]);
        var topology = new PortableTypedProcessTopology([new("A", 0), new("B", 1)], [],
            AggregateMedia: [a, b]);
        var plan = new PortableTypedBinaryPlan(-1, [producer, consumer], Topology: topology);
        byte[] bytes = PortableTypedBinary.EncodePayload(plan);
        PortableTypedRawVerifier.Verify(bytes);
        var decoded = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(2, decoded.Topology!.AllAggregateMedia().Count);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(decoded));
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] image = PortableTypedBinary.EncodeModule(ast, plan);
        var serial = PortableTypedTemporal.RunProcessModule(image);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.RunProcessModule(image, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, result => Assert.Null(result.Fault));
        Assert.All(parallel.Results, result => Assert.Null(result.Fault));
        Assert.Equal(99L, parallel.Results[0].Value!.Value.Bits);
        Assert.Equal(-73L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var send = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receipt = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(send.Effect!.AggregateMessage!.Location, receipt.Effect!.AggregateMessage!.Location);
        Assert.Contains(send.Id, receipt.Effect.Dependencies);

        // A contextual binder cannot name two independent witnesses.
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Topology = topology with { AggregateMedia = [a, b with { Slots = [new(0, 1, 0, m, PortableSharedRights.Read)] }] } }));
        // A slot cannot be independently populated by another medium.
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Topology = topology with { Media = [new("Scalar", [new("X", 1)], [new(0, 0, 0, PortableSharedRights.Read)])] } }));
        // Static membership never silently becomes dynamic delivery.
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Topology = topology with { AggregateMedia = [a with { Edges = [new(0, 1, m, alias, contract, true)] }, b] } }));
    }

    [Theory]
    [InlineData(0L, -73L)]
    [InlineData(1L, 42L)]
    [InlineData(-1L, null)]
    [InlineData(2L, null)]
    [InlineData(4294967296L, null)]
    public void DynamicSelectionHasIdenticalBoundsInBothExecutors(long index, long? expected)
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        var indexType = new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 0);
        var fn = new PortableTypedFunction([type], 0, I,
            [new(Op.Push, LiteralType: I, LiteralBits: unchecked((ulong)-73L)),
             new(Op.Push, LiteralType: I, LiteralBits: 42),
             new(Op.Pack, LiteralType: type, AggregateContract: contract), new(Op.Initialize, 0),
             new(Op.Designate, 0), new(Op.Push, LiteralType: indexType, LiteralBits: unchecked((ulong)index)),
             new(Op.SelectElementDynamic, LiteralType: type, AggregateContract: contract),
             new(Op.Evaluate), new(Op.Return)]);
        byte[] bytes = PortableTypedBinary.EncodePayload(new(0, [fn]));
        PortableTypedRawVerifier.Verify(bytes);
        var decoded = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(decoded));
        var serial = PortableTypedTemporal.Run(decoded.Functions, [0]);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(decoded.Functions, [0], parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        if (expected.HasValue)
        {
            Assert.Equal(expected.Value, PortableTypedReference.Run(decoded.Functions, 0).Value!.Value.Bits);
            Assert.Null(serial.Results[0].Fault);
            Assert.Null(parallel.Results[0].Fault);
            Assert.Equal(expected.Value, serial.Results[0].Value!.Value.Bits);
            Assert.Equal(expected.Value, parallel.Results[0].Value!.Value.Bits);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run(decoded.Functions, 0));
            Assert.IsType<InvalidDataException>(serial.Results[0].Fault);
            Assert.IsType<InvalidDataException>(parallel.Results[0].Fault);
        }
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
    }

    [Fact]
    public void LocalElementUpdatesRemainContextLocalAcrossParallelPreparation()
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        PortableTypedInstruction Push(long value) => new(Op.Push, LiteralType: I, LiteralBits: unchecked((ulong)value));
        PortableTypedInstruction Select(int leaf) => new(Op.SelectElement, leaf, LiteralType: type, AggregateContract: contract);
        PortableTypedFunction Root(long value) => new([type], 0, I,
            [Push(-73), Push(42), new(Op.Pack, LiteralType: type, AggregateContract: contract),
             new(Op.Initialize, 0), new(Op.Designate, 0), Select(1), Push(value), new(Op.Store),
             new(Op.Designate, 0), Select(1), new(Op.Evaluate), new(Op.Return)]);
        PortableTypedFunction[] functions = [Root(99), Root(123)];
        var serial = PortableTypedTemporal.Run(functions, [0, 1]);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(functions, [0, 1], parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, result => Assert.Null(result.Fault));
        Assert.All(parallel.Results, result => Assert.Null(result.Fault));
        Assert.Equal(new long[] { 99, 123 }, serial.Results.Select(result => result.Value!.Value.Bits).ToArray());
        Assert.Equal(new long[] { 99, 123 }, parallel.Results.Select(result => result.Value!.Value.Bits).ToArray());
        Assert.Equal(serial.Results.Select(r => r.RemainingFuel), parallel.Results.Select(r => r.RemainingFuel));
        Assert.True(PortableSnapshotTrace.ReplayEquals(serialSnapshot.Trace, parallelSnapshot.Trace));
    }

    [Fact]
    public void CommonMediumComponentEffectsUseParentIdentityAndIndependentRights()
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        Guid m = EntityDomain.SourceBinder("M");
        var parent = type.Designate(new EntityDomain.CommonMedium(m));
        var leafType = I.Designate(new EntityDomain.CommonMedium(m));
        PortableTypedInstruction Slot() => new(Op.SharedDesignate, 0, LiteralType: parent, AggregateContract: contract);
        PortableTypedInstruction Select(int leaf) => new(Op.SelectElement, leaf, LiteralType: type, AggregateContract: contract);
        PortableTypedInstruction Push(long value) => new(Op.Push, LiteralType: I, LiteralBits: unchecked((ulong)value));
        var writer = new PortableTypedFunction([], 0, I,
            [Slot(), Select(1), Push(99), new(Op.Store),
             Slot(), new(Op.SendDesignation, 1, LiteralType: parent, AggregateContract: contract),
             Push(0), new(Op.Return)]);
        var reader = new PortableTypedFunction([leafType], 0, I,
            [new(Op.ReceiveDesignation, 0, LiteralType: parent, AggregateContract: contract),
             Push(1), new(Op.SelectElementDynamic, LiteralType: type, AggregateContract: contract),
             new(Op.Initialize, 0), new(Op.Designate, 0), new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedAggregateMedium([], [],
            [new(0, 1, m, m, contract, false)],
            Resources: [new("Pair", contract, new PortableAggregateValue(contract,
                [new(PrimitiveType.Int32, -73), new(PrimitiveType.Int32, 42)]))],
            Slots: [new(0, 0, 0, m, PortableSharedRights.Write), new(1, 0, 0, m, PortableSharedRights.Read)]);
        var topology = new PortableTypedProcessTopology([new("A", 0), new("B", 1)], [], AggregateMedia: [medium]);
        var plan = new PortableTypedBinaryPlan(-1, [writer, reader], Topology: topology);
        byte[] bytes = PortableTypedBinary.EncodePayload(plan);
        PortableTypedRawVerifier.Verify(bytes);
        var decoded = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(decoded));
        var serial = PortableTypedTemporal.Run(decoded.Functions, [0, 1], aggregateMedia: decoded.Topology!.AllAggregateMedia());
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(decoded.Functions, [0, 1], aggregateMedia: decoded.Topology.AllAggregateMedia(), parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, x => Assert.Null(x.Fault));
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(99L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var write = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateWrite);
        var read = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
        Assert.Equal(1, write.Effect!.Aggregate!.Leaf);
        Assert.Null(write.Effect.Aggregate.Before);
        Assert.Equal(99UL, write.Effect.Aggregate.After);
        Assert.Equal(write.Effect.Aggregate.Location, read.Effect!.Aggregate!.Location);
        Assert.Equal(1, read.Effect.Aggregate.Leaf);
        Assert.Contains(write.Id, read.Effect.Dependencies);
        var denied = PortableTypedTemporal.Run(decoded.Functions, [0, 1], aggregateMedium: medium with
        { Slots = [new(0, 0, 0, m, 0, [new(1, PortableSharedRights.Write)]), new(1, 0, 0, m, 0)] });
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
    }

    [Fact]
    public void MediumComponentCannotRetireAnIndependentScalarIndividual()
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        var domain = new EntityDomain.CommonMedium(EntityDomain.SourceBinder("M"));
        var parent = type.Designate(domain);
        var leaf = I.Designate(domain);
        var fn = new PortableTypedFunction([], 0, I,
            [new(Op.SharedDesignate, 0, LiteralType: parent, AggregateContract: contract),
             new(Op.SelectElement, 1, LiteralType: type, AggregateContract: contract),
             new(Op.RetireDesignation, LiteralType: leaf),
             new(Op.Push, LiteralType: I), new(Op.Return)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(-1, [fn])));
    }

    [Fact]
    public void AggregateValuePipeExecutesFromClosedBinaryWithoutMedium()
    {
        var contract = Contract(2);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        PortableTypedInstruction Push(long value) => new(Op.Push, LiteralType: I, LiteralBits: unchecked((ulong)value));
        var producer = new PortableTypedFunction([], 0, I,
            [Push(-73), Push(42), new(Op.Pack, LiteralType: type, AggregateContract: contract),
             new(Op.SendAggregateValue, 1, LiteralType: type, AggregateContract: contract), Push(0), new(Op.Return)]);
        var consumer = new PortableTypedFunction([], 0, I,
            [new(Op.ReceiveAggregateValue, 0, LiteralType: type, AggregateContract: contract),
             new(Op.Project, 0, LiteralType: type, AggregateContract: contract), new(Op.Return)]);
        var topology = new PortableTypedProcessTopology([new("A", 0), new("B", 1)], [],
            AggregateValuePipes: [new(0, 1, contract)]);
        var plan = new PortableTypedBinaryPlan(-1, [producer, consumer], Topology: topology);
        byte[] bytes = PortableTypedBinary.EncodePayload(plan);
        PortableTypedRawVerifier.Verify(bytes);
        var decoded = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(decoded));
        Assert.Empty(decoded.Topology!.AllAggregateMedia());
        Assert.Equal(contract.Fingerprint, Assert.Single(decoded.Topology.AggregateValuePipes!).Contract.Fingerprint);
        var serial = PortableTypedTemporal.Run(decoded.Functions, [0, 1], aggregateValuePipes: decoded.Topology.AggregateValuePipes);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(decoded.Functions, [0, 1], parallel: true, aggregateValuePipes: decoded.Topology.AggregateValuePipes);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, result => Assert.Null(result.Fault));
        Assert.All(parallel.Results, result => Assert.Null(result.Fault));
        Assert.Equal(-73L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var send = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receive = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(send.Effect!.AggregateValueMessage, receive.Effect!.AggregateValueMessage);
        Assert.Contains(send.Id, receive.Effect!.Dependencies);
        Assert.NotNull(receive.Effect.Typed?.Instruction);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Topology = topology with { AggregateValuePipes = [] } }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Topology = topology with { AggregateValuePipes = [new(1, 0, contract)] } }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Topology = topology with { AggregateValuePipes = [new(0, 1, Contract(3))] } }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Topology = topology with { Pipes = [new(0, 1)] } }));
        var wrong = producer.Code.ToArray();
        wrong[3] = wrong[3] with { LiteralType = type.Designate() };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        { Functions = [producer with { Code = wrong }, consumer] }));
    }
}
