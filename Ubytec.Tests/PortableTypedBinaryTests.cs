using System.Buffers.Binary;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedBinaryTests
{
    private static PortableEntityTypeEntry I(int depth = 0) => new(PrimitiveType.Int64, TypeModifiers.None, depth);
    private static PortableTypedBinaryPlan Plan() => new(0,
        [new([I(), I(1)], 0, I(),
            [new(Op.Push, LiteralType: I(), LiteralBits: 42), new(Op.Initialize, 0),
             new(Op.Designate, 0), new(Op.Initialize, 1), new(Op.Designate, 1),
             new(Op.Evaluate), new(Op.Evaluate), new(Op.Return)])]);

    private static int FunctionHeader(byte[] bytes)
    {
        int offset = 16;
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
        for (int i = 0; i < count; i++)
            offset += 4 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
        return offset;
    }

    [Fact]
    public void PayloadRoundTripExecutesWithoutNumericDesignationEncoding()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        var plan = PortableTypedBinary.DecodePayload(bytes);
        PortableTypedRawVerifier.Verify(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(plan));
        Assert.Equal(42L, PortableTypedReference.Run(plan.Functions, plan.Entry).Value!.Value.Bits);
    }


    [Fact]
    public void DecodedProvenanceIsBoundToExactPlanAndStackLimit()
    {
        var functions = LoanFunctions();
        byte[] bytes = PortableTypedBinary.EncodePayload(new(0, functions));
        var first = PortableTypedBinary.DecodedPayload.Decode(bytes);
        var second = PortableTypedBinary.DecodedPayload.Decode(bytes);
        var evidence = first.ClosedSummariesFor(first.Plan.Functions, 4096);
        Assert.NotNull(evidence);
        var independent = PortableDesignationProvenance.InferModule(first.Plan.Functions);
        Assert.Equal(independent.Count, evidence!.Count);
        for (int i = 0; i < independent.Count; i++)
        {
            Assert.Equal(independent[i].Access.ToArray(), evidence[i].Access.ToArray());
            Assert.Equal(independent[i].ReturnArguments.ToArray(), evidence[i].ReturnArguments.ToArray());
            Assert.Equal(independent[i].DerivedReturns.ToArray(), evidence[i].DerivedReturns.ToArray());
        }
        Assert.Equal(new[] { 0 }, evidence[1].ReturnArguments.ToArray());
        Assert.Null(first.ClosedSummariesFor(functions, 4096));
        Assert.Null(first.ClosedSummariesFor(second.Plan.Functions, 4096));
        Assert.Null(first.ClosedSummariesFor(first.Plan.Functions, 4095));
        Assert.Null(first.ClosedSummariesFor(first.Plan.Functions, 4097));
        Assert.NotSame(evidence, second.ClosedSummariesFor(second.Plan.Functions, 4096));
        Assert.Throws<InvalidDataException>(() =>
            PortableTypedBinary.DecodedPayload.Decode([.. bytes, 0]));
    }

    [Fact]
    public void ImportAssumptionsAreNotClosedExecutionEvidence()
    {
        var stub = new PortableTypedFunction([I(1)], 1, I(1), [new(Op.Trap)]);
        var plan = new PortableTypedBinaryPlan(PortableTypedBinary.NoEntry, [stub],
            [new(0, "provider", "forward", new([PortableLoanAccess.Read], [0]))]);
        var decoded = PortableTypedBinary.DecodedPayload.Decode(PortableTypedBinary.EncodePayload(plan));
        Assert.Single(decoded.Plan.Imports!);
        Assert.Null(decoded.ClosedSummariesFor(decoded.Plan.Functions, 4096));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReusedLoanAnalysisPreservesResultsFuelTraceAndFreshSession(bool parallel)
    {
        var functions = LoanFunctions();
        var reused = PortableTypedTemporal.Run(functions, [0], parallel: parallel);
        using var reusedSnapshot = reused.Snapshot;
        // A nondefault stack bound forces the independently inferred path.
        var fresh = PortableTypedTemporal.Run(functions, [0], parallel: parallel, maxStack: 64);
        using var freshSnapshot = fresh.Snapshot;
        var a = Assert.Single(reused.Results);
        var b = Assert.Single(fresh.Results);
        Assert.Null(a.Fault);
        Assert.Null(b.Fault);
        Assert.Equal(42L, a.Value!.Value.Bits);
        Assert.Equal(a.Value, b.Value);
        Assert.Equal(a.RemainingFuel, b.RemainingFuel);
        Assert.Equal(reusedSnapshot.Trace.ToArray(), freshSnapshot.Trace.ToArray());
        Assert.NotEqual(reused.Events[0].Id.Context.Session, fresh.Events[0].Id.Context.Session);
    }

    [Fact]
    public void DecodedEvidenceCannotBypassSmallerStackLimit()
    {
        var function = new PortableTypedFunction([], 0, I(),
            [new(Op.Push, LiteralType: I(), LiteralBits: 42),
             new(Op.Push, LiteralType: I(), LiteralBits: 7),
             new(Op.Stack, Opcode: 0x12), new(Op.Return)]);
        var valid = PortableTypedTemporal.Run([function], [0], maxStack: 2);
        using var snapshot = valid.Snapshot;
        Assert.Null(Assert.Single(valid.Results).Fault);
        Assert.Equal(42L, valid.Results[0].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([function], [0], maxStack: 1));
    }

    private static PortableTypedFunction[] LoanFunctions() =>
        [new([I()], 0, I(),
            [new(Op.Push, LiteralType: I(), LiteralBits: 42), new(Op.Initialize, 0),
             new(Op.Designate, 0), new(Op.Call, 1), new(Op.Evaluate), new(Op.Return)]),
         new([I(1)], 1, I(1),
            [new(Op.Designate, 0), new(Op.Evaluate), new(Op.Return)])];

    [Fact]
    public void EveryTruncatedPrefixAndTrailingByteIsRejected()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        for (int i = 0; i < bytes.Length; i++)
        {
            Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(bytes.AsSpan(0, i)));
            Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(bytes.AsSpan(0, i)));
        }
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload([.. bytes, 0]));
        bytes[0] = 255;
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(bytes));
    }

    [Fact]
    public void StructuralPreflightRejectsCorruptTypeAndInstructionIndex()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        // Variable-width canonical entries; the first leaf starts after
        // its length prefix. The function header still has six i32 fields.
        int code = FunctionHeader(bytes) + 24;
        byte[] invalidType = (byte[])bytes.Clone();
        invalidType[20] = 255;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidType));
        byte[] invalidTag = (byte[])bytes.Clone();
        invalidTag[code] = 0xFE;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidTag));
        byte[] invalidIndex = (byte[])bytes.Clone();
        // PUSH is tag + 4 type-index bytes + 8 bits; INIT follows.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(invalidIndex.AsSpan(code + 16), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidIndex));
    }

    [Fact]
    public void TypeTableDeduplicatesAndRejectsNoncanonicalEntries()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        Assert.Equal(2, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)));
        int second = 16 + 4 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
        int header = FunctionHeader(bytes);
        byte[] duplicate = [.. bytes[..second], .. bytes[16..second], .. bytes[header..]];
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(duplicate));
        byte[] reversed = [.. bytes[..16], .. bytes[second..header], .. bytes[16..second], .. bytes[header..]];
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(reversed));
        var badIndex = (byte[])bytes.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badIndex.AsSpan(header + 8), 2);
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(badIndex));
        var oldVersion = (byte[])bytes.Clone();
        oldVersion[0] = 19;
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(oldVersion));
    }

    [Fact]
    public void StructuralValidityDoesNotGrantSemanticAdmission()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        // Replace final RETURN tag with a NOP, leaving all framing intact.
        // Locate from the known instruction stream rather than the
        // variable boundary/topology trailer.
        // PUSH (13), four extended indexed operations (7 each), two LOADs.
        int last = FunctionHeader(bytes) + 24 + 13 + 4 * 7 + 2;
        Assert.Equal((byte)0x09, bytes[last]);
        bytes[last] = 0x01;
        PortableTypedRawVerifier.Verify(bytes);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(bytes));
    }

    [Fact]
    public void UsesCoreIdentitiesAndHostSelectedRelocatableExtension()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        int code = FunctionHeader(bytes) + 24;
        Assert.Equal((byte)0x11, bytes[code]);
        Assert.Equal(new byte[] { 0xFF, 0xF0, 2 }, bytes.AsSpan(code + 13, 3).ToArray());
        Assert.Equal(new byte[] { 0x50 }, PortableTypedOpcodeCatalog.Identity(Op.Evaluate).Encode());
        Assert.Equal(new byte[] { 0x20 }, PortableTypedOpcodeCatalog.Identity(Op.Scalar, 0x20).Encode());
        Assert.Equal(new byte[] { 0x13 }, PortableTypedOpcodeCatalog.Identity(Op.Stack, 0x13).Encode());
        var forged = (byte[])bytes.Clone();
        forged[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(forged));
        var foreign = (byte[])bytes.Clone();
        foreign[code + 14] = 0xF2;
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(foreign));
    }

    [Fact]
    public void StructurallyValidCommonDomainDoesNotAdmitExecution()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        int second = 16 + 4 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
        int header = FunctionHeader(bytes);
        var shared = I().Designate(new EntityDomain.CommonMedium(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")));
        byte[] encoded = shared.Encode();
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, encoded.Length);
        // Keep the indices and canonical ordering; replace contextual type
        // with a structurally valid but not executable common-medium type.
        byte[] candidate = [.. bytes[..second], .. length, .. encoded, .. bytes[header..]];
        PortableTypedRawVerifier.Verify(candidate);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(candidate));
        var function = Plan().Functions[0] with { Bindings = [I(), shared] };
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(new(0, [function])));
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run([function]));
        // Nominal binder must not be empty even in structural preflight.
        Array.Clear(candidate, second + 5, 16);
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(candidate));
    }

    [Fact]
    public void CriticalContainerIsNotAdmittedByScalarExecutors()
    {
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] module = PortableTypedBinary.EncodeModule(ast, Plan());
        PortableBinaryVerifier.Verify(module);
        Assert.Equal(42L, PortableTypedBinary.RunModule(module).Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(module, PortableExecutionProfile.DirectOnly));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.IdentifyInstructions(module, 100));
        // Second section flags, after 12-byte header, 12-byte AST header and 2-byte AST.
        module[28] = 0;
        Assert.Throws<InvalidDataException>(() => PortableModuleFormat.Decode(module));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(module));
    }

    [Fact]
    public void SourceLoweringRoundTripsCallsAndBlockContracts()
    {
        var program = ManagedReferenceProgram.Compile("""
            module (name:"typed-binary",version:"0.1",author:"Ubytec")
            {
                func Read(t_int64& x) -> t_int64
                {
                    return @@x;
                }
                func Main() -> t_int64
                {
                    t_int64 value 42;
                    push Read(value);
                    block (t_int64) -> t_int64;
                    end;
                    return;
                }
            }
            """);
        var original = new PortableTypedBinaryPlan(1, program.LowerTyped());
        var bytes = PortableTypedBinary.EncodePayload(original);
        var plan = PortableTypedBinary.DecodePayload(bytes);
        Assert.Equal(bytes, PortableTypedBinary.EncodePayload(plan));
        Assert.Equal(program.Run().Bits, PortableTypedReference.Run(plan.Functions, plan.Entry).Value!.Value.Bits);
    }
}
