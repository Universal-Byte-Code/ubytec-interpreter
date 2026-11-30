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
        // Header 12, argument/binding counts 8, three 25-byte type entries.
        // Code count at 95, first instruction tag at 99.
        byte[] invalidType = (byte[])bytes.Clone();
        invalidType[20 + 21] = 1;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidType));
        byte[] invalidTag = (byte[])bytes.Clone();
        invalidTag[99] = 255;
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidTag));
        byte[] invalidIndex = (byte[])bytes.Clone();
        // PUSH is tag + 25 type bytes + 8 bits; INIT follows.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(invalidIndex.AsSpan(134), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalidIndex));
    }

    [Fact]
    public void StructuralValidityDoesNotGrantSemanticAdmission()
    {
        byte[] bytes = PortableTypedBinary.EncodePayload(Plan());
        // Replace final RETURN tag with a NOP, leaving all framing intact.
        // End of instruction stream precedes owners (8), iterations (4),
        // and eight root-only path depth bytes.
        bytes[bytes.Length - 21] = 0;
        PortableTypedRawVerifier.Verify(bytes);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(bytes));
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
