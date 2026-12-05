using System.Buffers.Binary;
using System.Text;
using Ubytec.Language.Operations;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>
/// Fully decoded Portable Module Format image. Container-only sections are retained verbatim while
/// the indexed executable profile, when present, is represented as typed binary data.
/// </summary>
[CLSCompliant(false)]
public sealed record PortableBinaryModule(
    ushort MajorVersion,
    ushort MinorVersion,
    IReadOnlyList<PortableModuleSection> ContainerSections,
    PortableExecutableModule? Executable);

/// <summary>Typed architecture-neutral indexed executable module.</summary>
[CLSCompliant(false)]
public sealed record PortableExecutableModule(
    IReadOnlyList<string> Strings,
    IReadOnlyList<PortableExecutableType> Types,
    IReadOnlyList<PortableExecutableFunction> Functions,
    IReadOnlyList<PortableExecutableImport> Imports,
    IReadOnlyList<PortableExecutableExport> Exports,
    IReadOnlyList<byte[]> Constants,
    PortableContextTable Contexts,
    PortableCallableTable? CallableSlots = null)
{
    /// <summary>Verified optional extension bindings for the fixed executable profile.</summary>
    public bool HasExtensionBindings { get; init; }
}

/// <summary>One indexed type-table entry.</summary>
[CLSCompliant(false)]
public sealed record PortableExecutableType(
    PrimitiveType Primitive,
    TypeModifiers Modifiers,
    ulong FixedArraySize,
    uint? NameStringIndex);

/// <summary>One indexed function and its decoded instruction stream.</summary>
[CLSCompliant(false)]
public sealed record PortableExecutableFunction(
    uint ReturnTypeIndex,
    IReadOnlyList<uint> ArgumentTypeIndices,
    IReadOnlyList<uint> LocalTypeIndices,
    IReadOnlyList<PortableInstruction> Instructions);

/// <summary>One portable import authority slot.</summary>
[CLSCompliant(false)]
public sealed record PortableExecutableImport(
    uint ModuleStringIndex,
    uint SymbolStringIndex,
    uint ReturnTypeIndex,
    IReadOnlyList<PortableBoundaryDescriptor> Arguments);

/// <summary>One portable export entry.</summary>
[CLSCompliant(false)]
public sealed record PortableExecutableExport(
    uint SymbolStringIndex,
    uint FunctionIndex,
    uint ReturnTypeIndex,
    IReadOnlyList<PortableBoundaryDescriptor> Arguments);

/// <summary>One portable module-boundary parameter descriptor.</summary>
[CLSCompliant(false)]
public sealed record PortableBoundaryDescriptor(
    PortablePassingMode PassingMode,
    uint TypeIndex);

/// <summary>Portable CALL target classes.</summary>
public enum PortableCallTargetKind : byte
{
    /// <summary>Target is a local function index.</summary>
    LocalFunction = 0,
    /// <summary>Target is an import index.</summary>
    Import = 1
}

/// <summary>Portable raw/named memory addressing modes.</summary>
public enum PortableMemoryAccessMode : byte
{
    /// <summary>Untyped address operand.</summary>
    Address = 0,
    /// <summary>Explicitly typed raw memory access.</summary>
    RawTyped = 1,
    /// <summary>Frame binding access.</summary>
    Binding = 2
}

/// <summary>Base type for one decoded indexed executable instruction.</summary>
public abstract record PortableInstruction(byte OpCode);

/// <summary>An operand-free core opcode.</summary>
public sealed record PortableOperandFreeInstruction(byte Value) : PortableInstruction(Value);

/// <summary>RETURN, optionally carrying an explicit TypeIndex.</summary>
[CLSCompliant(false)]
public sealed record PortableReturnInstruction(uint? TypeIndex) : PortableInstruction(RETURN.OP);

/// <summary>Portable local initialization.</summary>
[CLSCompliant(false)]
public sealed record PortableVariableInstruction(uint BindingIndex, ulong InitialCell) : PortableInstruction(0x10);

/// <summary>PUSH with its canonical one-to-eight-byte immediate.</summary>
public sealed record PortablePushInstruction(byte[] Immediate) : PortableInstruction(StackOperations.PUSH.OP);

/// <summary>DROP/PICK/ROLL with their one-byte stack index.</summary>
public sealed record PortableStackIndexInstruction(byte StackOpCode, byte Index) : PortableInstruction(StackOpCode);

/// <summary>Direct local or imported call.</summary>
[CLSCompliant(false)]
public sealed record PortableCallInstruction(PortableCallTargetKind TargetKind, uint TargetIndex)
    : PortableInstruction(FunctionOperations.CALL.OP);

/// <summary>Local function-address materialization.</summary>
[CLSCompliant(false)]
public sealed record PortableFunctionAddressInstruction(uint FunctionIndex)
    : PortableInstruction(FunctionOperations.FNADDR.OP);

/// <summary>Indirect-call signature operands.</summary>
public sealed record PortableCallIndirectInstruction(byte ArgumentCount, PrimitiveType ReturnType)
    : PortableInstruction(FunctionOperations.CALLI.OP);

/// <summary>Depth-one group 0x13 callable operations; never scalar addresses.</summary>
[CLSCompliant(false)]
public sealed record PortableCallableInstruction(byte Operation, uint Slot, uint? Second = null)
    : PortableInstruction(0xFF);

/// <summary>Depth-one extended stack instruction with a little-endian UInt16 operand.</summary>
[CLSCompliant(false)]
public sealed record PortableExtendedStackInstruction(byte Operation, ushort Index) : PortableInstruction(0xFF);

/// <summary>Lexical BLOCK, optionally declaring a void or one-cell result.</summary>
[CLSCompliant(false)]
public sealed record PortableBlockInstruction(uint? ResultTypeIndex) : PortableInstruction(BLOCK.OP);

/// <summary>Explicit scalar input/result contract, eligible for structured BREAK.</summary>
[CLSCompliant(false)]
public sealed record PortableContractBlockInstruction(
    IReadOnlyList<uint> InputTypeIndices, uint ResultTypeIndex, bool Checked)
    : PortableInstruction(BLOCK.OP)
{
    /// <summary>Maximum number of inputs in a scalar block contract.</summary>
    public const int MaxInputs = 1024;
}

/// <summary>BREAK/CONTINUE with an ordinal among eligible enclosing control scopes.</summary>
[CLSCompliant(false)]
public sealed record PortableControlTransferInstruction(byte Operation, uint TargetOrdinal)
    : PortableInstruction(Operation);

/// <summary>Exact 64-bit case literal for structured BRANCH.</summary>
[CLSCompliant(false)]
public sealed record PortableBranchInstruction(ulong CaseCell) : PortableInstruction(BRANCH.OP);

/// <summary>LOAD/STORE portable addressing operands.</summary>
[CLSCompliant(false)]
public sealed record PortableMemoryInstruction(
    byte MemoryOpCode,
    PortableMemoryAccessMode Mode,
    PrimitiveType? RawType,
    uint? BindingIndex) : PortableInstruction(MemoryOpCode);

/// <summary>
/// Symmetric codec for canonical PMF v0. Decode produces a typed executable representation without
/// reconstructing source AST objects; Encode derives table framing and code offsets from that model.
/// For canonical input, Encode(Decode(bytes)) is byte-for-byte identical.
/// </summary>
[CLSCompliant(false)]
public static class PortableBinaryCodec
{
    private static readonly byte[] Magic = "UBCM"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int HeaderSize = 12;
    private const int SectionHeaderSize = 12;
    private const byte VariableOpcode = 0x10;

    /// <summary>Decodes and verifies a canonical PMF image into its typed binary representation.</summary>
    public static PortableBinaryModule Decode(ReadOnlySpan<byte> bytes)
    {
        PortableModuleImage image = PortableModuleFormat.Decode(bytes);
        PortableExecutableModule? executable = IndexedExecutableFormat.IsPresent(image)
            ? DecodeExecutable(image)
            : null;

        PortableModuleSection[] containerSections = image.Sections
            .Where(section => !IsIndexedExecutableKind(section.Kind))
            .Select(section => new PortableModuleSection(
                section.Kind,
                section.Flags,
                section.Payload.ToArray()))
            .ToArray();

        return new PortableBinaryModule(
            image.MajorVersion,
            image.MinorVersion,
            containerSections,
            executable);
    }

    /// <summary>Encodes a typed PMF model and verifies the resulting canonical image.</summary>
    public static byte[] Encode(PortableBinaryModule module) => Encode(module, null);

    internal static byte[] Encode(PortableBinaryModule module,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(module.ContainerSections);

        var sections = new List<PortableModuleSection>(module.ContainerSections.Count + 8);
        foreach (PortableModuleSection section in module.ContainerSections)
        {
            if (IsIndexedExecutableKind(section.Kind))
                throw new InvalidDataException("ContainerSections must not contain indexed executable sections.");
            sections.Add(new PortableModuleSection(section.Kind, section.Flags, section.Payload.ToArray()));
        }

        if (module.Executable is not null)
            sections.AddRange(EncodeExecutableSections(module.Executable));

        sections.Sort(static (left, right) => left.Kind.CompareTo(right.Kind));
        if (sections.Count == 0)
            throw new InvalidDataException("Portable module must contain at least one section.");

        long totalLength = HeaderSize;
        foreach (PortableModuleSection section in sections)
            totalLength = checked(totalLength + SectionHeaderSize + section.Payload.Length);
        if (totalLength > int.MaxValue)
            throw new InvalidDataException("Portable module is too large to encode.");

        byte[] output = new byte[checked((int)totalLength)];
        Magic.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4, 2), module.MajorVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6, 2), module.MinorVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), checked((uint)sections.Count));

        int offset = HeaderSize;
        foreach (PortableModuleSection section in sections)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(offset, 2), section.Kind);
            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(offset + 2, 2), (ushort)section.Flags);
            BinaryPrimitives.WriteUInt64LittleEndian(
                output.AsSpan(offset + 4, 8),
                checked((ulong)section.Payload.Length));
            offset += SectionHeaderSize;
            section.Payload.Span.CopyTo(output.AsSpan(offset));
            offset += section.Payload.Length;
        }

        _ = PortableModuleFormat.Decode(output, trustedAggregates);
        return output;
    }

    // Trusted internal adapter: input must already pass the independent verifier.
    // Only borrow the requested function's exact instruction extent, never own
    // a second serialized copy of the confidential code section.
    internal static ReadOnlySpan<byte> BorrowVerifiedFunctionCode(ReadOnlySpan<byte> image, uint functionIndex,
        Action<uint, uint[], uint[]>? readSignature = null)
    {
        if (image.Length < HeaderSize || !image[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid verified image.");
        uint sections = BinaryPrimitives.ReadUInt32LittleEndian(image[8..]);
        int offset = HeaderSize;
        ReadOnlySpan<byte> table = default, code = default;
        for (uint i = 0; i < sections; i++)
        {
            if (image.Length - offset < SectionHeaderSize)
                throw new InvalidDataException("Truncated verified section.");
            ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(image[offset..]);
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(image[(offset + 4)..]);
            offset += SectionHeaderSize;
            if (length > (ulong)(image.Length - offset))
                throw new InvalidDataException("Invalid verified section length.");
            var payload = image.Slice(offset, (int)length);
            if (kind == (ushort)PortableModuleSectionKind.IndexedFunctionTable) table = payload;
            if (kind == (ushort)PortableModuleSectionKind.IndexedCode) code = payload;
            offset += (int)length;
        }
        var reader = new Reader(table);
        uint count = reader.ReadUInt32();
        if (functionIndex >= count) throw new InvalidDataException("Unknown verified function.");
        for (uint i = 0; i < count; i++)
        {
            uint resultType = reader.ReadUInt32();
            uint args = reader.ReadUInt32(), locals = reader.ReadUInt32();
            uint start = reader.ReadUInt32(), length = reader.ReadUInt32();
            _ = reader.ReadUInt32();
            if (i == functionIndex)
            {
                if ((ulong)start + length > (ulong)code.Length)
                    throw new InvalidDataException("Invalid verified function extent.");
                if (readSignature is not null)
                {
                    var arguments = new uint[checked((int)args)];
                    var localTypes = new uint[checked((int)locals)];
                    for (int a = 0; a < arguments.Length; a++) arguments[a] = reader.ReadUInt32();
                    for (int l = 0; l < localTypes.Length; l++) localTypes[l] = reader.ReadUInt32();
                    readSignature(resultType, arguments, localTypes);
                }
                return code.Slice((int)start, (int)length);
            }
            _ = reader.ReadBytes(checked((int)(((ulong)args + locals) * 4)));
        }
        throw new InvalidDataException("Unknown verified function.");
    }

    // Trusted partition splice changes only the selected function row/code.
    // All other types and functions remain in the authenticated directory model.
    internal static PortableExecutableFunction DecodeVerifiedResidentFunction(ReadOnlySpan<byte> image,
        uint index, PortableExecutableFunction stub, bool redactLiterals)
    {
        uint[]? locals = null;
        var code = BorrowVerifiedFunctionCode(image, index, (result, args, localTypes) =>
        {
            if (result != stub.ReturnTypeIndex || !args.SequenceEqual(stub.ArgumentTypeIndices))
                throw new InvalidDataException("Resident function signature differs from directory.");
            locals = localTypes;
        });
        return stub with { LocalTypeIndices = locals!, Instructions = DecodeInstructions(code, redactLiterals) };
    }

    private static PortableExecutableModule DecodeExecutable(PortableModuleImage image)
    {
        List<string> strings = DecodeStringTable(Required(image, PortableModuleSectionKind.IndexedStringTable));
        List<PortableExecutableType> types = DecodeTypeTable(
            Required(image, PortableModuleSectionKind.IndexedTypeTable));
        List<FunctionWireEntry> functionEntries = DecodeFunctionTable(
            Required(image, PortableModuleSectionKind.IndexedFunctionTable));
        List<PortableExecutableImport> imports = DecodeImportTable(
            Required(image, PortableModuleSectionKind.IndexedImportTable));
        List<PortableExecutableExport> exports = DecodeExportTable(
            Required(image, PortableModuleSectionKind.IndexedExportTable));
        List<byte[]> constants = DecodeConstantTable(
            Required(image, PortableModuleSectionKind.IndexedConstantTable));
        ReadOnlySpan<byte> code = Required(image, PortableModuleSectionKind.IndexedCode).Span;

        var functions = new List<PortableExecutableFunction>(functionEntries.Count);
        foreach (FunctionWireEntry function in functionEntries)
        {
            ReadOnlySpan<byte> body = code.Slice(
                checked((int)function.CodeOffset),
                checked((int)function.CodeLength));
            functions.Add(new PortableExecutableFunction(
                function.ReturnTypeIndex,
                function.ArgumentTypeIndices,
                function.LocalTypeIndices,
                DecodeInstructions(body)));
        }

        PortableContextTable contexts = PortableContextTable.Decode(
            Required(image, PortableModuleSectionKind.IndexedFunctionContexts).Span, functions.Count);
        PortableModuleSection? callableSection = image.GetSection(PortableModuleSectionKind.IndexedCallableSlots);
        PortableCallableTable? slots = PortableCallableTable.ReadSection(contexts, callableSection is not null,
            callableSection is null ? ReadOnlyMemory<byte>.Empty : callableSection.Payload, functions.Count,
            (index, result) => index < (uint)types.Count && PortableCallableTable.IsScalarSignatureType(
                types[(int)index].Primitive, (uint)types[(int)index].Modifiers, types[(int)index].FixedArraySize, result));
        return new PortableExecutableModule(strings, types, functions, imports, exports, constants, contexts, slots)
        {
            HasExtensionBindings = image.GetSection(PortableModuleSectionKind.IndexedExtensionBindings) is not null
        };
    }

    private static IReadOnlyList<PortableModuleSection> EncodeExecutableSections(PortableExecutableModule executable)
    {
        ArgumentNullException.ThrowIfNull(executable);

        byte[] strings = EncodeStringTable(executable.Strings);
        byte[] types = EncodeTypeTable(executable.Types);
        byte[] imports = EncodeImportTable(executable.Imports);
        byte[] exports = EncodeExportTable(executable.Exports);
        byte[] constants = EncodeConstantTable(executable.Constants);

        using var code = new MemoryStream();
        var functionEncodings = new List<EncodedFunction>(executable.Functions.Count);
        foreach (PortableExecutableFunction function in executable.Functions)
        {
            uint codeOffset = checked((uint)code.Length);
            byte[] body = EncodeInstructions(function.Instructions);
            code.Write(body);
            functionEncodings.Add(new EncodedFunction(function, codeOffset, checked((uint)body.Length)));
        }
        byte[] functions = EncodeFunctionTable(functionEncodings);

        var sections = new List<PortableModuleSection>
        {
            Critical(PortableModuleSectionKind.IndexedStringTable, strings),
            Critical(PortableModuleSectionKind.IndexedTypeTable, types),
            Critical(PortableModuleSectionKind.IndexedFunctionTable, functions),
            Critical(PortableModuleSectionKind.IndexedImportTable, imports),
            Critical(PortableModuleSectionKind.IndexedExportTable, exports),
            Critical(PortableModuleSectionKind.IndexedConstantTable, constants),
            Critical(PortableModuleSectionKind.IndexedCode, code.ToArray()),
            Critical(PortableModuleSectionKind.IndexedFunctionContexts, executable.Contexts.Encode())
        };
        if (executable.CallableSlots is not null)
            sections.Add(Critical(PortableModuleSectionKind.IndexedCallableSlots, executable.CallableSlots.Encode()));
        if (executable.HasExtensionBindings)
            sections.Add(Critical(PortableModuleSectionKind.IndexedExtensionBindings, PortableExtensionBindings.EncodeBuiltIn()));
        return sections;
    }

    private static PortableModuleSection Critical(PortableModuleSectionKind kind, byte[] payload) =>
        new((ushort)kind, PortableModuleSectionFlags.Critical, payload);

    private static ReadOnlyMemory<byte> Required(PortableModuleImage image, PortableModuleSectionKind kind) =>
        image.GetRequiredSection(kind).Payload;

    private static bool IsIndexedExecutableKind(ushort kind) =>
        kind == (ushort)PortableModuleSectionKind.IndexedExtensionBindings ||
        kind == (ushort)PortableModuleSectionKind.IndexedCallableSlots ||
        kind == (ushort)PortableModuleSectionKind.IndexedFunctionContexts ||
        kind is >= (ushort)PortableModuleSectionKind.IndexedStringTable
            and <= (ushort)PortableModuleSectionKind.IndexedCode;

    private static List<string> DecodeStringTable(ReadOnlyMemory<byte> payload)
    {
        var reader = new Reader(payload.Span);
        uint count = reader.ReadUInt32();
        var result = new List<string>(checked((int)count));
        for (uint index = 0; index < count; index++)
        {
            int length = checked((int)reader.ReadUInt32());
            result.Add(StrictUtf8.GetString(reader.ReadBytes(length)));
        }
        reader.RequireEnd();
        return result;
    }

    private static List<PortableExecutableType> DecodeTypeTable(ReadOnlyMemory<byte> payload)
    {
        var reader = new Reader(payload.Span);
        uint count = reader.ReadUInt32();
        var result = new List<PortableExecutableType>(checked((int)count));
        for (uint index = 0; index < count; index++)
        {
            var primitive = (PrimitiveType)reader.ReadByte();
            var modifiers = (TypeModifiers)reader.ReadUInt32();
            ulong fixedArraySize = reader.ReadUInt64();
            uint rawNameIndex = reader.ReadUInt32();
            _ = reader.ReadUInt64();
            result.Add(new PortableExecutableType(
                primitive,
                modifiers,
                fixedArraySize,
                rawNameIndex == IndexedExecutableFormat.NoIndex ? null : rawNameIndex));
        }
        reader.RequireEnd();
        return result;
    }

    private static List<FunctionWireEntry> DecodeFunctionTable(ReadOnlyMemory<byte> payload)
    {
        var reader = new Reader(payload.Span);
        uint count = reader.ReadUInt32();
        var result = new List<FunctionWireEntry>(checked((int)count));
        for (uint index = 0; index < count; index++)
        {
            uint returnType = reader.ReadUInt32();
            int argumentCount = checked((int)reader.ReadUInt32());
            int localCount = checked((int)reader.ReadUInt32());
            uint codeOffset = reader.ReadUInt32();
            uint codeLength = reader.ReadUInt32();
            _ = reader.ReadUInt32();

            var arguments = new uint[argumentCount];
            var locals = new uint[localCount];
            for (int argument = 0; argument < arguments.Length; argument++)
                arguments[argument] = reader.ReadUInt32();
            for (int local = 0; local < locals.Length; local++)
                locals[local] = reader.ReadUInt32();

            result.Add(new FunctionWireEntry(returnType, codeOffset, codeLength, arguments, locals));
        }
        reader.RequireEnd();
        return result;
    }

    private static List<PortableExecutableImport> DecodeImportTable(ReadOnlyMemory<byte> payload)
    {
        var reader = new Reader(payload.Span);
        uint count = reader.ReadUInt32();
        var result = new List<PortableExecutableImport>(checked((int)count));
        for (uint index = 0; index < count; index++)
        {
            uint module = reader.ReadUInt32();
            uint symbol = reader.ReadUInt32();
            uint returnType = reader.ReadUInt32();
            int argumentCount = checked((int)reader.ReadUInt32());
            var arguments = new PortableBoundaryDescriptor[argumentCount];
            for (int argument = 0; argument < arguments.Length; argument++)
                arguments[argument] = DecodeBoundaryDescriptor(ref reader);
            result.Add(new PortableExecutableImport(module, symbol, returnType, arguments));
        }
        reader.RequireEnd();
        return result;
    }

    private static List<PortableExecutableExport> DecodeExportTable(ReadOnlyMemory<byte> payload)
    {
        var reader = new Reader(payload.Span);
        uint count = reader.ReadUInt32();
        var result = new List<PortableExecutableExport>(checked((int)count));
        for (uint index = 0; index < count; index++)
        {
            uint symbol = reader.ReadUInt32();
            uint function = reader.ReadUInt32();
            uint returnType = reader.ReadUInt32();
            int argumentCount = checked((int)reader.ReadUInt32());
            var arguments = new PortableBoundaryDescriptor[argumentCount];
            for (int argument = 0; argument < arguments.Length; argument++)
                arguments[argument] = DecodeBoundaryDescriptor(ref reader);
            result.Add(new PortableExecutableExport(symbol, function, returnType, arguments));
        }
        reader.RequireEnd();
        return result;
    }

    private static PortableBoundaryDescriptor DecodeBoundaryDescriptor(ref Reader reader) =>
        new((PortablePassingMode)reader.ReadByte(), reader.ReadUInt32());

    private static List<byte[]> DecodeConstantTable(ReadOnlyMemory<byte> payload)
    {
        var reader = new Reader(payload.Span);
        uint count = reader.ReadUInt32();
        var result = new List<byte[]>(checked((int)count));
        for (uint index = 0; index < count; index++)
        {
            int length = checked((int)reader.ReadUInt32());
            result.Add(reader.ReadBytes(length).ToArray());
        }
        reader.RequireEnd();
        return result;
    }

    internal static List<PortableInstruction> DecodeInstructions(ReadOnlySpan<byte> body, bool redactLiterals = false)
    {
        var reader = new Reader(body);
        var result = new List<PortableInstruction>();
        while (!reader.AtEnd)
        {
            byte opcode = reader.ReadByte();
            switch (opcode)
            {
                case 0xFF:
                {
                    byte group = reader.ReadByte();
                    byte operation = reader.ReadByte();
                    if (group == 0x10)
                    {
                        if (operation is not (0x11 or 0x18 or 0x1D or 0x1E))
                            throw new InvalidDataException("Unknown extended stack opcode.");
                        ushort index = BinaryPrimitives.ReadUInt16LittleEndian(reader.ReadBytes(2));
                        result.Add(new PortableExtendedStackInstruction(operation, index));
                        break;
                    }
                    if (group != 0x13)
                        throw new NotSupportedException("Unsupported extended opcode depth/group.");
                    if (operation > 3) throw new InvalidDataException("Unknown callable opcode.");
                    uint slot = reader.ReadUInt32();
                    result.Add(new PortableCallableInstruction(operation, slot, operation <= 1 ? reader.ReadUInt32() : null));
                    break;
                }

                case BLOCK.OP:
                {
                    byte mode = reader.ReadByte();
                    if (mode == 2)
                    {
                        byte policy = reader.ReadByte();
                        if (policy > 1) throw new InvalidDataException("Unknown BLOCK conversion policy.");
                        uint count = reader.ReadUInt32();
                        if (count > PortableContractBlockInstruction.MaxInputs)
                            throw new InvalidDataException("Too many BLOCK inputs.");
                        var inputs = new uint[(int)count];
                        for (int i = 0; i < inputs.Length; i++) inputs[i] = reader.ReadUInt32();
                        result.Add(new PortableContractBlockInstruction(inputs, reader.ReadUInt32(), policy == 1));
                    }
                    else
                    {
                        if (mode > 1) throw new InvalidDataException("Unknown BLOCK result mode.");
                        result.Add(new PortableBlockInstruction(mode == 1 ? reader.ReadUInt32() : null));
                    }
                    break;
                }

                case BREAK.OP:
                case CONTINUE.OP:
                    result.Add(new PortableControlTransferInstruction(opcode, reader.ReadUInt32()));
                    break;

                case BRANCH.OP:
                    ulong branchValue = reader.ReadUInt64();
                    result.Add(new PortableBranchInstruction(redactLiterals ? 0UL : branchValue));
                    break;

                case RETURN.OP:
                {
                    byte mode = reader.ReadByte();
                    result.Add(new PortableReturnInstruction(mode == 0 ? null : reader.ReadUInt32()));
                    break;
                }

                case VariableOpcode:
                    uint bindingIndex = reader.ReadUInt32();
                    ulong initialCell = reader.ReadUInt64();
                    result.Add(new PortableVariableInstruction(bindingIndex, redactLiterals ? 0UL : initialCell));
                    break;

                case StackOperations.PUSH.OP:
                {
                    int length = reader.ReadByte();
                    var immediate = reader.ReadBytes(length);
                    result.Add(new PortablePushInstruction(redactLiterals ? Array.Empty<byte>() : immediate.ToArray()));
                    break;
                }

                case StackOperations.DROP.OP:
                case StackOperations.PICK.OP:
                case StackOperations.ROLL.OP:
                    result.Add(new PortableStackIndexInstruction(opcode, reader.ReadByte()));
                    break;

                case FunctionOperations.CALL.OP:
                    result.Add(new PortableCallInstruction(
                        (PortableCallTargetKind)reader.ReadByte(),
                        reader.ReadUInt32()));
                    break;

                case FunctionOperations.FNADDR.OP:
                    result.Add(new PortableFunctionAddressInstruction(reader.ReadUInt32()));
                    break;

                case FunctionOperations.CALLI.OP:
                    result.Add(new PortableCallIndirectInstruction(
                        reader.ReadByte(),
                        (PrimitiveType)reader.ReadByte()));
                    break;

                case MemoryOperations.LOAD.OP:
                case MemoryOperations.STORE.OP:
                    result.Add(DecodeMemoryInstruction(opcode, ref reader));
                    break;

                default:
                    result.Add(new PortableOperandFreeInstruction(opcode));
                    break;
            }
        }
        return result;
    }

    private static PortableMemoryInstruction DecodeMemoryInstruction(byte opcode, ref Reader reader)
    {
        var mode = (PortableMemoryAccessMode)reader.ReadByte();
        return mode switch
        {
            PortableMemoryAccessMode.Address => new PortableMemoryInstruction(opcode, mode, null, null),
            PortableMemoryAccessMode.RawTyped => new PortableMemoryInstruction(
                opcode, mode, (PrimitiveType)reader.ReadByte(), null),
            PortableMemoryAccessMode.Binding => new PortableMemoryInstruction(
                opcode, mode, null, reader.ReadUInt32()),
            _ => throw new InvalidDataException($"Unsupported portable memory mode {(byte)mode}.")
        };
    }

    private static byte[] EncodeStringTable(IReadOnlyList<string> strings)
    {
        using var stream = new MemoryStream();
        WriteUInt32(stream, checked((uint)strings.Count));
        foreach (string value in strings)
        {
            byte[] bytes = StrictUtf8.GetBytes(value);
            WriteUInt32(stream, checked((uint)bytes.Length));
            stream.Write(bytes);
        }
        return stream.ToArray();
    }

    private static byte[] EncodeTypeTable(IReadOnlyList<PortableExecutableType> types)
    {
        using var stream = new MemoryStream();
        WriteUInt32(stream, checked((uint)types.Count));
        foreach (PortableExecutableType type in types)
        {
            stream.WriteByte((byte)type.Primitive);
            WriteUInt32(stream, unchecked((uint)type.Modifiers));
            WriteUInt64(stream, type.FixedArraySize);
            WriteUInt32(stream, type.NameStringIndex ?? IndexedExecutableFormat.NoIndex);
            WriteUInt64(stream, 0);
        }
        return stream.ToArray();
    }

    private static byte[] EncodeFunctionTable(IReadOnlyList<EncodedFunction> functions)
    {
        using var stream = new MemoryStream();
        WriteUInt32(stream, checked((uint)functions.Count));
        foreach (EncodedFunction encoded in functions)
        {
            PortableExecutableFunction function = encoded.Function;
            WriteUInt32(stream, function.ReturnTypeIndex);
            WriteUInt32(stream, checked((uint)function.ArgumentTypeIndices.Count));
            WriteUInt32(stream, checked((uint)function.LocalTypeIndices.Count));
            WriteUInt32(stream, encoded.CodeOffset);
            WriteUInt32(stream, encoded.CodeLength);
            WriteUInt32(stream, 0);
            foreach (uint typeIndex in function.ArgumentTypeIndices)
                WriteUInt32(stream, typeIndex);
            foreach (uint typeIndex in function.LocalTypeIndices)
                WriteUInt32(stream, typeIndex);
        }
        return stream.ToArray();
    }

    private static byte[] EncodeImportTable(IReadOnlyList<PortableExecutableImport> imports)
    {
        using var stream = new MemoryStream();
        WriteUInt32(stream, checked((uint)imports.Count));
        foreach (PortableExecutableImport import in imports)
        {
            WriteUInt32(stream, import.ModuleStringIndex);
            WriteUInt32(stream, import.SymbolStringIndex);
            WriteUInt32(stream, import.ReturnTypeIndex);
            WriteUInt32(stream, checked((uint)import.Arguments.Count));
            foreach (PortableBoundaryDescriptor argument in import.Arguments)
                EncodeBoundaryDescriptor(stream, argument);
        }
        return stream.ToArray();
    }

    private static byte[] EncodeExportTable(IReadOnlyList<PortableExecutableExport> exports)
    {
        using var stream = new MemoryStream();
        WriteUInt32(stream, checked((uint)exports.Count));
        foreach (PortableExecutableExport export in exports)
        {
            WriteUInt32(stream, export.SymbolStringIndex);
            WriteUInt32(stream, export.FunctionIndex);
            WriteUInt32(stream, export.ReturnTypeIndex);
            WriteUInt32(stream, checked((uint)export.Arguments.Count));
            foreach (PortableBoundaryDescriptor argument in export.Arguments)
                EncodeBoundaryDescriptor(stream, argument);
        }
        return stream.ToArray();
    }

    private static void EncodeBoundaryDescriptor(Stream stream, PortableBoundaryDescriptor descriptor)
    {
        stream.WriteByte((byte)descriptor.PassingMode);
        WriteUInt32(stream, descriptor.TypeIndex);
    }

    private static byte[] EncodeConstantTable(IReadOnlyList<byte[]> constants)
    {
        using var stream = new MemoryStream();
        WriteUInt32(stream, checked((uint)constants.Count));
        foreach (byte[] constant in constants)
        {
            WriteUInt32(stream, checked((uint)constant.Length));
            stream.Write(constant);
        }
        return stream.ToArray();
    }

    internal static byte[] EncodeInstructions(IReadOnlyList<PortableInstruction> instructions)
    {
        using var stream = new MemoryStream();
        foreach (PortableInstruction instruction in instructions)
        {
            switch (instruction)
            {
                case PortableOperandFreeInstruction operandFree:
                    if (operandFree.OpCode is BREAK.OP or CONTINUE.OP or BLOCK.OP)
                        throw new InvalidDataException("Structured instruction requires explicit typed operands.");
                    stream.WriteByte(operandFree.OpCode);
                    break;

                case PortableContractBlockInstruction contract:
                    if (contract.InputTypeIndices.Count > PortableContractBlockInstruction.MaxInputs)
                        throw new InvalidDataException("Too many BLOCK inputs.");
                    stream.WriteByte(BLOCK.OP);
                    stream.WriteByte(2);
                    stream.WriteByte(contract.Checked ? (byte)1 : (byte)0);
                    WriteUInt32(stream, checked((uint)contract.InputTypeIndices.Count));
                    foreach (uint input in contract.InputTypeIndices) WriteUInt32(stream, input);
                    WriteUInt32(stream, contract.ResultTypeIndex);
                    break;

                case PortableBlockInstruction block:
                    stream.WriteByte(BLOCK.OP);
                    stream.WriteByte(block.ResultTypeIndex.HasValue ? (byte)1 : (byte)0);
                    if (block.ResultTypeIndex is uint resultType) WriteUInt32(stream, resultType);
                    break;

                case PortableControlTransferInstruction transfer:
                    if (transfer.Operation is not (BREAK.OP or CONTINUE.OP))
                        throw new InvalidDataException("Unknown control transfer opcode.");
                    stream.WriteByte(transfer.Operation);
                    WriteUInt32(stream, transfer.TargetOrdinal);
                    break;

                case PortableReturnInstruction ret:
                    stream.WriteByte(RETURN.OP);
                    if (ret.TypeIndex is uint typeIndex)
                    {
                        stream.WriteByte(1);
                        WriteUInt32(stream, typeIndex);
                    }
                    else
                    {
                        stream.WriteByte(0);
                    }
                    break;

                case PortableVariableInstruction variable:
                    stream.WriteByte(VariableOpcode);
                    WriteUInt32(stream, variable.BindingIndex);
                    WriteUInt64(stream, variable.InitialCell);
                    break;

                case PortablePushInstruction push:
                    stream.WriteByte(StackOperations.PUSH.OP);
                    stream.WriteByte(checked((byte)push.Immediate.Length));
                    stream.Write(push.Immediate);
                    break;

                case PortableExtendedStackInstruction extended:
                    if (extended.Operation is not (0x11 or 0x18 or 0x1D or 0x1E))
                        throw new InvalidDataException("Unknown extended stack opcode.");
                    stream.WriteByte(0xFF);
                    stream.WriteByte(0x10);
                    stream.WriteByte(extended.Operation);
                    stream.WriteByte((byte)extended.Index);
                    stream.WriteByte((byte)(extended.Index >> 8));
                    break;

                case PortableBranchInstruction branch:
                    stream.WriteByte(BRANCH.OP);
                    WriteUInt64(stream, branch.CaseCell);
                    break;

                case PortableStackIndexInstruction stack:
                    stream.WriteByte(stack.StackOpCode);
                    stream.WriteByte(stack.Index);
                    break;

                case PortableCallInstruction call:
                    stream.WriteByte(FunctionOperations.CALL.OP);
                    stream.WriteByte((byte)call.TargetKind);
                    WriteUInt32(stream, call.TargetIndex);
                    break;

                case PortableFunctionAddressInstruction address:
                    stream.WriteByte(FunctionOperations.FNADDR.OP);
                    WriteUInt32(stream, address.FunctionIndex);
                    break;

                case PortableCallIndirectInstruction indirect:
                    stream.WriteByte(FunctionOperations.CALLI.OP);
                    stream.WriteByte(indirect.ArgumentCount);
                    stream.WriteByte((byte)indirect.ReturnType);
                    break;

                case PortableCallableInstruction callable:
                    if (callable.Operation > 3 || (callable.Operation <= 1) != callable.Second.HasValue)
                        throw new InvalidDataException("Invalid callable opcode operands.");
                    stream.WriteByte(0xFF);
                    stream.WriteByte(0x13);
                    stream.WriteByte(callable.Operation);
                    WriteUInt32(stream, callable.Slot);
                    if (callable.Second is uint second) WriteUInt32(stream, second);
                    break;

                case PortableMemoryInstruction memory:
                    EncodeMemoryInstruction(stream, memory);
                    break;

                default:
                    throw new InvalidDataException(
                        $"Unsupported portable instruction model '{instruction.GetType().Name}'.");
            }
        }
        return stream.ToArray();
    }

    private static void EncodeMemoryInstruction(Stream stream, PortableMemoryInstruction memory)
    {
        stream.WriteByte(memory.MemoryOpCode);
        stream.WriteByte((byte)memory.Mode);
        switch (memory.Mode)
        {
            case PortableMemoryAccessMode.Address:
                if (memory.RawType is not null || memory.BindingIndex is not null)
                    throw new InvalidDataException("Address memory mode cannot carry additional operands.");
                break;
            case PortableMemoryAccessMode.RawTyped:
                if (memory.RawType is not PrimitiveType primitive || memory.BindingIndex is not null)
                    throw new InvalidDataException("RawTyped memory mode requires exactly one primitive type.");
                stream.WriteByte((byte)primitive);
                break;
            case PortableMemoryAccessMode.Binding:
                if (memory.BindingIndex is not uint binding || memory.RawType is not null)
                    throw new InvalidDataException("Binding memory mode requires exactly one BindingIndex.");
                WriteUInt32(stream, binding);
                break;
            default:
                throw new InvalidDataException($"Unsupported portable memory mode {(byte)memory.Mode}.");
        }
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt64(Stream stream, ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private sealed record FunctionWireEntry(
        uint ReturnTypeIndex,
        uint CodeOffset,
        uint CodeLength,
        uint[] ArgumentTypeIndices,
        uint[] LocalTypeIndices);

    private sealed record EncodedFunction(
        PortableExecutableFunction Function,
        uint CodeOffset,
        uint CodeLength);

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;

        internal bool AtEnd => _offset == _data.Length;

        internal byte ReadByte()
        {
            Ensure(1);
            return _data[_offset++];
        }

        internal uint ReadUInt32()
        {
            Ensure(4);
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_offset, 4));
            _offset += 4;
            return value;
        }

        internal ulong ReadUInt64()
        {
            Ensure(8);
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(_offset, 8));
            _offset += 8;
            return value;
        }

        internal ReadOnlySpan<byte> ReadBytes(int length)
        {
            Ensure(length);
            ReadOnlySpan<byte> value = _data.Slice(_offset, length);
            _offset += length;
            return value;
        }

        internal void RequireEnd()
        {
            if (!AtEnd)
                throw new InvalidDataException("Portable binary table contains trailing bytes.");
        }

        private void Ensure(int length)
        {
            if (length < 0 || _offset > _data.Length - length)
                throw new InvalidDataException("Portable binary payload is truncated.");
        }
    }
}
