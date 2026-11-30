using System.Buffers.Binary;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Portable;

/// <summary>Trusted lazy admission from a previously verified/authenticated
/// directory. Reconstruct the canonical verifier image directly from fixed
/// frames, not a decoded instruction graph or an intermediate code stream.
/// The independent verifier still admits the entire reconstructed image.</summary>
internal static class ConfidentialResidentImage
{
    private readonly record struct Section(int Header, int Offset, int Length, ushort Kind);
    private readonly record struct Function(int Offset, int Length, int Arguments, int Locals, int CodeOffset, int CodeLength);
    private static uint U32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static void Put(Span<byte> data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    internal static byte[] Rebuild(ReadOnlySpan<byte> directory, uint slot, ReadOnlySpan<byte> body,
        ExtensionOpcodeLink link, uint revision)
    {
        using var owner = RebuildOwned(directory, slot, body, link, revision, ConfidentialPlaintextMemory.Managed);
        return owner.DetachManaged();
    }

    internal static ConfidentialPlaintextBuffer RebuildOwned(ReadOnlySpan<byte> directory, uint slot,
        ReadOnlySpan<byte> body, ExtensionOpcodeLink link, uint revision, ConfidentialPlaintextMemory memory)
    {
        // The directory has already verified; check all bounds used by this
        // raw splice independently before allocating or writing output.
        if (directory.Length < 12 || !directory[..4].SequenceEqual("UBCM"u8))
            throw new InvalidDataException("Invalid resident directory.");
        uint count = U32(directory, 8);
        if (count == 0 || count > PortableModuleFormat.MaxSectionCount)
            throw new InvalidDataException("Invalid resident section count.");
        var sections = new List<Section>((int)count);
        int offset = 12;
        for (uint i = 0; i < count; i++)
        {
            if (directory.Length - offset < 12) throw new InvalidDataException("Truncated directory section.");
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(directory[(offset + 4)..]);
            if (length > (ulong)(directory.Length - offset - 12))
                throw new InvalidDataException("Truncated directory section payload.");
            sections.Add(new(offset, offset + 12, (int)length, BinaryPrimitives.ReadUInt16LittleEndian(directory[offset..])));
            offset += 12 + (int)length;
        }
        if (offset != directory.Length) throw new InvalidDataException("Trailing directory bytes.");
        var table = sections.Single(s => s.Kind == (ushort)PortableModuleSectionKind.IndexedFunctionTable);
        var code = sections.Single(s => s.Kind == (ushort)PortableModuleSectionKind.IndexedCode);
        var tableBytes = directory.Slice(table.Offset, table.Length);
        if (tableBytes.Length < 4) throw new InvalidDataException("Truncated directory function table.");
        uint functions = U32(tableBytes, 0);
        if (slot >= functions || functions > (uint)((tableBytes.Length - 4) / 24))
            throw new InvalidDataException("Invalid resident function slot.");
        var rows = new List<Function>((int)functions);
        int cursor = 4, expectedCodeOffset = 0;
        for (uint i = 0; i < functions; i++)
        {
            if (tableBytes.Length - cursor < 24) throw new InvalidDataException("Truncated directory function.");
            uint args = U32(tableBytes, cursor + 4), locals = U32(tableBytes, cursor + 8);
            uint codeStart = U32(tableBytes, cursor + 12), codeSize = U32(tableBytes, cursor + 16);
            long row = 24L + 4L * ((long)args + locals);
            if (row > tableBytes.Length - cursor || codeStart != (uint)expectedCodeOffset ||
                codeSize > (uint)(code.Length - expectedCodeOffset))
                throw new InvalidDataException("Invalid directory function bounds.");
            rows.Add(new(cursor, (int)row, (int)args, (int)locals, (int)codeStart, (int)codeSize));
            cursor += (int)row;
            expectedCodeOffset += (int)codeSize;
        }
        if (cursor != tableBytes.Length || expectedCodeOffset != code.Length)
            throw new InvalidDataException("Invalid directory function extent.");
        var stub = rows[(int)slot];
        if (stub.CodeLength != 1 || directory[code.Offset + stub.CodeOffset] != TRAP.OP)
            throw new InvalidDataException("Expected protected directory placeholder.");

        ReadOnlySpan<byte> localBytes = default;
        int localDelta = 0;
        if (revision == 1)
        {
            if (body.Length < 16 || !body[..4].SequenceEqual("UBCI"u8) || U32(body, 4) != 0 || stub.Locals != 0)
                throw new InvalidDataException("Invalid isolated body framing.");
            uint locals = U32(body, 8);
            if (locals > (uint)((body.Length - 16) / 4))
                throw new InvalidDataException("Truncated isolated binding layout.");
            localDelta = checked((int)locals * 4);
            localBytes = body.Slice(12, localDelta);
            for (int i = 0; i < localDelta; i += 4)
                if (!ConfidentialEntityLayout.IsLocalType(U32(localBytes, i)))
                    throw new InvalidDataException("Invalid isolated local type.");
            int objectOffset = 16 + localDelta;
            if (U32(body, objectOffset - 4) != (uint)(body.Length - objectOffset))
                throw new InvalidDataException("Invalid isolated code frame.");
            body = body[objectOffset..];
        }
        else if (revision != 0) throw new InvalidDataException("Unknown directory revision.");
        int bodyLength = PortableCodeObject.ReadFixedBody(body, link);
        int codeDelta = checked(bodyLength - stub.CodeLength);
        long total = (long)directory.Length + localDelta + codeDelta;
        if (total > PortableModuleFormat.MaxModuleBytes)
            throw new InvalidDataException("Resident image exceeds size limit.");
        var owner = ConfidentialPlaintextBuffer.CreateModuleImage((int)total, memory);
        try
        {
            Span<byte> output = owner.Span;
            directory[..12].CopyTo(output);
            int dest = 12;
            foreach (var section in sections)
            {
                directory.Slice(section.Header, 12).CopyTo(output.Slice(dest));
                int length = section.Length + (section == table ? localDelta : section == code ? codeDelta : 0);
                BinaryPrimitives.WriteUInt64LittleEndian(output.Slice(dest + 4), (ulong)length);
                dest += 12;
                var target = output.Slice(dest, length);
                var original = directory.Slice(section.Offset, section.Length);
                if (section == table)
                {
                    original[..4].CopyTo(target);
                    int rowOffset = 4;
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var row = rows[i];
                        original.Slice(row.Offset, row.Length).CopyTo(target[rowOffset..]);
                        if ((uint)i == slot)
                        {
                            Put(target, rowOffset + 8, (uint)(row.Locals + localDelta / 4));
                            Put(target, rowOffset + 16, (uint)bodyLength);
                            localBytes.CopyTo(target[(rowOffset + row.Length)..]);
                            rowOffset += localDelta;
                        }
                        else if ((uint)i > slot)
                            Put(target, rowOffset + 12, (uint)(row.CodeOffset + codeDelta));
                        rowOffset += row.Length;
                    }
                }
                else if (section == code)
                {
                    original[..stub.CodeOffset].CopyTo(target);
                    PortableCodeObject.ReadFixedBody(body, link, target.Slice(stub.CodeOffset, bodyLength), validate: false);
                    original[(stub.CodeOffset + stub.CodeLength)..].CopyTo(target[(stub.CodeOffset + bodyLength)..]);
                }
                else original.CopyTo(target);
                dest += length;
            }
            PortableBinaryVerifier.Verify(output, PortableExecutionProfile.DirectOnly);
            if (memory != ConfidentialPlaintextMemory.Managed) owner.SealReadOnly();
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
        finally { GC.KeepAlive(owner); }
    }
}
