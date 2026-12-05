using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;

namespace Ubytec.Language.Portable;

/// <summary>UBCO v0: non-executable framed code object, tied to a trusted source link.
/// Function and table indices are kept in one existing module coordinate space.</summary>
public static class PortableCodeObject
{
    /// <summary>Maximum number of functions in a portable code object.</summary>
    public const int MaxFunctions = 65536;
    /// <summary>Maximum number of instructions accepted in a portable code object.</summary>
    public const int MaxInstructions = 1000000;
    private static ReadOnlySpan<byte> Magic => "UBCO"u8;

    /// <summary>Serialize a code object; no operand semantics or execution admission is implied.</summary>
    public static byte[] Encode(IReadOnlyList<IReadOnlyList<RelocatableInstruction>> functions,
        ExtensionOpcodeLink sourceLink)
    {
        ArgumentNullException.ThrowIfNull(functions);
        ArgumentNullException.ThrowIfNull(sourceLink);
        // Validate shape, references and layout against the exact source context.
        if (functions.Count is < 1 or > MaxFunctions) throw new InvalidDataException("Invalid object function count.");
        long total = 0;
        foreach (var function in functions)
        {
            total += function.Count;
            if (function.Count == 0 || total > MaxInstructions)
                throw new InvalidDataException("Invalid object instruction count.");
        }
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(0u);
        writer.Write(ContextDigest(sourceLink));
        writer.Write((uint)functions.Count);
        var packageIndices = sourceLink.Packages.Select((p, i) => (p.Key, Index: (uint)i))
            .ToDictionary(x => x.Key, x => x.Index);
        foreach (var function in functions)
        {
            ValidateCoordinates(function);
            writer.Write((uint)function.Count);
            foreach (var instruction in function)
            {
                switch (instruction)
                {
                    case FixedRelocatableInstruction fixedOp:
                    {
                        byte[] bytes = PortableBinaryCodec.EncodeInstructions([fixedOp.Instruction]);
                        _ = DecodeFixed(bytes);
                        writer.Write((byte)0);
                        WritePayload(writer, bytes);
                        break;
                    }
                    case LocalRelocatableInstruction local:
                        _ = sourceLink.ResolveLocal(local.Package, local.Local);
                        writer.Write((byte)1);
                        writer.Write(packageIndices[local.Package]);
                        WritePath(writer, local.Local);
                        WriteOperands(writer, local.Operands);
                        break;
                    case EffectiveRelocatableInstruction effective:
                        _ = sourceLink.ResolveEffective(effective.Effective);
                        writer.Write(effective.Absolute ? (byte)3 : (byte)2);
                        WritePath(writer, effective.Effective);
                        WriteOperands(writer, effective.Operands);
                        break;
                    default:
                        throw new InvalidDataException("Unknown object instruction kind.");
                }
                if (stream.Length > PortableModuleFormat.MaxModuleBytes)
                    throw new InvalidDataException("Code object exceeds size limit.");
            }
        }
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Read one bounded object in its externally supplied trusted source context.</summary>
    public static IReadOnlyList<IReadOnlyList<RelocatableInstruction>> Decode(
        ReadOnlySpan<byte> bytes, ExtensionOpcodeLink sourceLink)
    {
        ArgumentNullException.ThrowIfNull(sourceLink);
        if (bytes.Length > PortableModuleFormat.MaxModuleBytes)
            throw new InvalidDataException("Code object exceeds size limit.");
        var reader = new Reader(bytes);
        if (!reader.Take(4).SequenceEqual(Magic) || reader.UInt32() != 0)
            throw new InvalidDataException("Unsupported code object magic or version.");
        if (!reader.Take(32).SequenceEqual(ContextDigest(sourceLink)))
            throw new InvalidDataException("Code object source link context mismatch.");
        uint count = reader.UInt32();
        if (count == 0 || count > MaxFunctions || count > (uint)(reader.Remaining / 10))
            throw new InvalidDataException("Invalid object function count.");
        var functions = new List<IReadOnlyList<RelocatableInstruction>>();
        long total = 0;
        for (uint f = 0; f < count; f++)
        {
            uint instructions = reader.UInt32();
            total += instructions;
            if (instructions == 0 || total > MaxInstructions || instructions > (uint)(reader.Remaining / 5))
                throw new InvalidDataException("Invalid object instruction count.");
            var function = new List<RelocatableInstruction>();
            for (uint i = 0; i < instructions; i++)
            {
                byte kind = reader.Byte();
                switch (kind)
                {
                    case 0:
                        function.Add(new FixedRelocatableInstruction(DecodeFixed(reader.Payload())));
                        break;
                    case 1:
                    {
                        uint index = reader.UInt32();
                        if (index >= (uint)sourceLink.Packages.Count)
                            throw new InvalidDataException("Unknown object package index.");
                        var package = sourceLink.Packages[(int)index].Key;
                        var path = reader.Path();
                        _ = sourceLink.ResolveLocal(package, path);
                        function.Add(new LocalRelocatableInstruction(package, path,
                            ImmutableArray.CreateRange(reader.Payload().ToArray())));
                        break;
                    }
                    case 2:
                    case 3:
                    {
                        var path = reader.Path();
                        _ = sourceLink.ResolveEffective(path);
                        function.Add(new EffectiveRelocatableInstruction(path,
                            ImmutableArray.CreateRange(reader.Payload().ToArray()), Absolute: kind == 3));
                        break;
                    }
                    default:
                        throw new InvalidDataException("Unknown object instruction kind.");
                }
            }
            ValidateCoordinates(function);
            functions.Add(function.AsReadOnly());
        }
        if (reader.Remaining != 0) throw new InvalidDataException("Trailing code object bytes.");
        return functions.AsReadOnly();
    }

    /// <summary>Link a serialized code object without allowing local package content substitution.
    /// The output remains an unverified layout candidate, not a UBCM image.</summary>
    [CLSCompliant(false)]
    public static RelocatedCode Link(ReadOnlySpan<byte> bytes,
        ExtensionOpcodeLink sourceLink, ExtensionOpcodeLink targetLink)
    {
        var functions = Decode(bytes, sourceLink);
        var sourcePackages = sourceLink.Packages.ToDictionary(x => x.Key);
        var targetPackages = targetLink.Packages.ToDictionary(x => x.Key);
        foreach (var local in functions.SelectMany(x => x).OfType<LocalRelocatableInstruction>())
        {
            if (!targetPackages.TryGetValue(local.Package, out var target) ||
                target != sourcePackages[local.Package])
                throw new InvalidDataException("Object local package manifest identity changed.");
        }
        return PortableOpcodeRelocator.Relocate(functions, targetLink, sourceLink);
    }

    /// <summary>Re-encode an object in another extension context, without emitting
    /// a linked executable. Non-opcode table coordinates are unchanged.</summary>
    internal static byte[] Rebind(ReadOnlySpan<byte> bytes,
        ExtensionOpcodeLink sourceLink, ExtensionOpcodeLink targetLink)
    {
        if (sourceLink.RegistryAuthority != targetLink.RegistryAuthority ||
            sourceLink.RegistryVersion != targetLink.RegistryVersion ||
            sourceLink.RegistryDigest != targetLink.RegistryDigest)
            throw new InvalidDataException("Relinking across different registry snapshots is unsupported.");
        var sourcePackages = sourceLink.Packages.ToDictionary(x => x.Key);
        var targetPackages = targetLink.Packages.ToDictionary(x => x.Key);
        void RequirePackage(ExtensionPackageKey package)
        {
            if (!targetPackages.TryGetValue(package, out var target) ||
                !sourcePackages.TryGetValue(package, out var source) || target != source)
                throw new InvalidDataException("Object package manifest identity changed.");
        }

        var functions = Decode(bytes, sourceLink);
        var rebound = new List<IReadOnlyList<RelocatableInstruction>>(functions.Count);
        foreach (var function in functions)
        {
            var rewritten = new List<RelocatableInstruction>(function.Count);
            foreach (var instruction in function)
            {
                switch (instruction)
                {
                    case LocalRelocatableInstruction local:
                        RequirePackage(local.Package);
                        _ = targetLink.ResolveLocal(local.Package, local.Local);
                        rewritten.Add(local);
                        break;
                    case EffectiveRelocatableInstruction effective:
                        var source = sourceLink.ResolveEffective(effective.Effective);
                        RequirePackage(source.Package);
                        var destination = targetLink.ResolveLocal(source.Package, source.Local);
                        if (effective.Absolute && effective.Effective != destination.Effective)
                            throw new InvalidDataException("Absolute opcode address cannot be relocated.");
                        rewritten.Add(effective with { Effective = destination.Effective });
                        break;
                    default:
                        rewritten.Add(instruction);
                        break;
                }
            }
            rebound.Add(rewritten);
        }
        return Encode(rebound, targetLink);
    }

    internal static byte[] ContextDigest(ExtensionOpcodeLink link)
    {
        // Empty context is not a valid extension binding section in v0.
        // Code objects require a nonempty selected extension context as well.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-OBJECT-LINK-V0\0"u8);
        hash.AppendData(PortableExtensionBindings.Encode(link));
        return hash.GetHashAndReset();
    }

    private static void ValidateCoordinates(IReadOnlyList<RelocatableInstruction> function)
    {
        if (function.Any(x => x is LocalRelocatableInstruction) &&
            function.Any(x => x is EffectiveRelocatableInstruction))
            throw new InvalidDataException("Mixed object function coordinates.");
    }

    private static PortableInstruction DecodeFixed(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > 11 + 4 * PortableContractBlockInstruction.MaxInputs)
            throw new InvalidDataException("Invalid fixed instruction length.");
        var decoded = PortableBinaryCodec.DecodeInstructions(bytes);
        if (decoded.Count != 1 ||
            decoded[0] is PortableOperandFreeInstruction free && !PortableCoreWireContract.IsOperandFree(free.OpCode) ||
            decoded[0] is PortablePushInstruction push && push.Immediate.Length is < 1 or > 8 ||
            !bytes.SequenceEqual(PortableBinaryCodec.EncodeInstructions(decoded)))
            throw new InvalidDataException("Fixed record must contain exactly one canonical typed instruction.");
        return decoded[0];
    }

    // Fixed-only partition body. A first pass checks every frame using the
    // existing canonical decoder; a second pass copies only its wire bytes.
    // The caller owns the input and must keep it unchanged between passes.
    internal static int ReadFixedBody(ReadOnlySpan<byte> bytes, ExtensionOpcodeLink link,
        Span<byte> destination = default, bool validate = true)
    {
        if (bytes.Length > PortableModuleFormat.MaxModuleBytes)
            throw new InvalidDataException("Code object exceeds size limit.");
        var reader = new Reader(bytes);
        if (!reader.Take(4).SequenceEqual(Magic) || reader.UInt32() != 0 ||
            !reader.Take(32).SequenceEqual(ContextDigest(link)) || reader.UInt32() != 1)
            throw new InvalidDataException("Invalid fixed partition object context.");
        uint count = reader.UInt32();
        if (count == 0 || count > MaxInstructions || count > (uint)(reader.Remaining / 5))
            throw new InvalidDataException("Invalid object instruction count.");
        int length = 0;
        for (uint i = 0; i < count; i++)
        {
            if (reader.Byte() != 0) throw new InvalidDataException("Partition body must contain fixed instructions.");
            var frame = reader.Payload();
            if (validate)
            {
                // PUSH framing is entirely byte-local, so do not allocate its
                // immediate at all. Other instructions keep canonical checks.
                if (!frame.IsEmpty && frame[0] == StackOperations.PUSH.OP)
                {
                    if (frame.Length < 3 || frame[1] is < 1 or > 8 || frame.Length != frame[1] + 2)
                        throw new InvalidDataException("Invalid fixed PUSH frame.");
                }
                else _ = DecodeFixed(frame);
            }
            if (!destination.IsEmpty)
            {
                if (frame.Length > destination.Length - length)
                    throw new InvalidDataException("Invalid fixed body destination.");
                frame.CopyTo(destination[length..]);
            }
            length = checked(length + frame.Length);
        }
        if (reader.Remaining != 0 || !destination.IsEmpty && length != destination.Length)
            throw new InvalidDataException("Invalid fixed object extent.");
        return length;
    }

    private static void WritePath(BinaryWriter writer, OpcodeId path)
    {
        if (path.IsCore) throw new InvalidDataException("Expected extended opcode path.");
        writer.Write((uint)path.EscapeDepth);
        writer.Write(path.ExtensionGroup);
        writer.Write(path.ExtendedOpCode);
    }

    private static void WriteOperands(BinaryWriter writer, ImmutableArray<byte> operands)
    {
        if (operands.IsDefault) throw new InvalidDataException("Unframed object operands.");
        WritePayload(writer, operands.AsSpan());
    }

    private static void WritePayload(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > PortableModuleFormat.MaxModuleBytes - writer.BaseStream.Length - 4)
            throw new InvalidDataException("Code object exceeds size limit.");
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> buffer = data;
        private int offset;
        public int Remaining => buffer.Length - offset;
        public ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > Remaining) throw new InvalidDataException("Truncated code object.");
            var result = buffer.Slice(offset, length);
            offset += length;
            return result;
        }
        public byte Byte() => Take(1)[0];
        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ReadOnlySpan<byte> Payload()
        {
            uint length = UInt32();
            if (length > (uint)Remaining) throw new InvalidDataException("Truncated object payload.");
            return Take((int)length);
        }
        public OpcodeId Path()
        {
            uint depth = UInt32();
            byte group = Byte(), operation = Byte();
            if (depth == 0 || depth > int.MaxValue || group == 255 || operation == 255)
                throw new InvalidDataException("Invalid object opcode path.");
            return new OpcodeId((int)depth, group, operation);
        }
    }
}
