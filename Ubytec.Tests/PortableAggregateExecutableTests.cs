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
}
