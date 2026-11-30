using Ubytec.Language.Operations;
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
        // Header 12, type count 4, two 25-byte entries, function header
        // (argument/binding counts, result and two binding type indices, code count).
        // First instruction tag at 90.
        byte[] invalidType = (byte[])bytes.Clone();
        invalidType[16 + 21] = 1;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidType));
        byte[] invalidTag = (byte[])bytes.Clone();
        invalidTag[90] = 0xFE;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidTag));
        byte[] invalidIndex = (byte[])bytes.Clone();
        // PUSH is tag + 4 type-index bytes + 8 bits; INIT follows.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(invalidIndex.AsSpan(106), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidIndex));
    }

    [Fact]
    public void TypeTableDeduplicatesAndRejectsNoncanonicalEntries()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        Assert.Equal(2, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)));
        var duplicate = (byte[])bytes.Clone();
        duplicate.AsSpan(16, 25).CopyTo(duplicate.AsSpan(41, 25));
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(duplicate));
        var reversed = (byte[])bytes.Clone();
        bytes.AsSpan(16, 25).CopyTo(reversed.AsSpan(41, 25));
        bytes.AsSpan(41, 25).CopyTo(reversed.AsSpan(16, 25));
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(reversed));
        var badIndex = (byte[])bytes.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(badIndex.AsSpan(74), 2);
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(badIndex));
        var oldVersion = (byte[])bytes.Clone();
        oldVersion[0] = 5;
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(oldVersion));
    }

    [Fact]
    public void StructuralValidityDoesNotGrantSemanticAdmission()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        // Replace final RETURN tag with a NOP, leaving all framing intact.
        // End of instruction stream precedes owners (8), iterations (4),
        // and eight root-only path depth bytes.
        bytes[bytes.Length - 21 - 8 - 4 - PortableTypedOpcodeCatalog.LinkBinding.Length] = 0x01;
        PortableTypedRawVerifier.Verify(bytes);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(bytes));
    }

    [Fact]
    public void UsesCoreIdentitiesAndHostSelectedRelocatableExtension()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        Assert.Equal((byte)0x11, bytes[90]);
        Assert.Equal(new byte[] { 0xFF, 0xF0, 2 }, bytes.AsSpan(103, 3).ToArray());
        Assert.Equal(new byte[] { 0x50 }, PortableTypedOpcodeCatalog.Identity(Op.Evaluate).Encode());
        Assert.Equal(new byte[] { 0x20 }, PortableTypedOpcodeCatalog.Identity(Op.Scalar, 0x20).Encode());
        Assert.Equal(new byte[] { 0x13 }, PortableTypedOpcodeCatalog.Identity(Op.Stack, 0x13).Encode());
        var forged = (byte[])bytes.Clone();
        forged[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(forged));
        var foreign = (byte[])bytes.Clone();
        foreign[104] = 0xF2;
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(foreign));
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
                    return @@x
                }
                func Main() -> t_int64
                {
                    t_int64 value 42
                    push Read(value)
                    block (t_int64) -> t_int64
                    end
                    return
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
