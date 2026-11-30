using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>UBCD revision 1 / UBCI revision 0. A fixed, public scalar type
/// universe prevents type-table membership from revealing private local types.
/// A secret's local binding layout is stored only in its encrypted body.</summary>
internal static class ConfidentialEntityLayout
{
    // Sorting follows the canonical indexed type encoding: primitive byte,
    // little-endian modifier word, then equal extent/name/reserved fields.
    private static readonly PortableExecutableType[] Types =
        new[] { PrimitiveType.Void, PrimitiveType.Bool, PrimitiveType.Char8, PrimitiveType.Char16,
            PrimitiveType.Byte, PrimitiveType.SByte, PrimitiveType.UInt16, PrimitiveType.Int16,
            PrimitiveType.UInt32, PrimitiveType.Int32, PrimitiveType.UInt64, PrimitiveType.Int64 }
            .OrderBy(x => (byte)x)
            .SelectMany(x => (x == PrimitiveType.Void
                ? new[] { TypeModifiers.None }
                : new[] { TypeModifiers.None, TypeModifiers.Const, TypeModifiers.ReadOnly,
                    TypeModifiers.Const | TypeModifiers.ReadOnly })
                .OrderBy(m => BinaryPrimitives.ReverseEndianness((uint)m))
                .Select(m => new PortableExecutableType(x, m, 1, null))).ToArray();

    internal static PortableExecutableModule Normalize(PortableExecutableModule module)
    {
        if (module.Strings.Count != 0 || module.Constants.Count != 0 ||
            module.Imports.Count != 0 || module.Exports.Count != 0 ||
            module.CallableSlots is not null || module.HasExtensionBindings)
            throw new NotSupportedException("Isolated confidential layout requires flat scalar tables.");
        var map = module.Types.Select(type =>
        {
            int index = Array.IndexOf(Types, type);
            if (index < 0) throw new NotSupportedException("Non-scalar confidential type layout.");
            return (uint)index;
        }).ToArray();
        uint Index(uint i) => i < (uint)map.Length ? map[(int)i] :
            throw new InvalidDataException("Unknown source type index.");
        PortableInstruction Remap(PortableInstruction op) => op switch
        {
            PortableReturnInstruction r => r with { TypeIndex = r.TypeIndex is uint t ? Index(t) : null },
            PortableBlockInstruction b => b with { ResultTypeIndex = b.ResultTypeIndex is uint t ? Index(t) : null },
            PortableContractBlockInstruction b => b with
            {
                InputTypeIndices = b.InputTypeIndices.Select(Index).ToArray(),
                ResultTypeIndex = Index(b.ResultTypeIndex)
            },
            _ => op
        };
        var functions = module.Functions.Select(fn => fn with
        {
            ReturnTypeIndex = Index(fn.ReturnTypeIndex),
            ArgumentTypeIndices = fn.ArgumentTypeIndices.Select(Index).ToArray(),
            LocalTypeIndices = fn.LocalTypeIndices.Select(Index).ToArray(),
            Instructions = fn.Instructions.Select(Remap).ToArray()
        }).ToArray();
        return module with { Types = Array.AsReadOnly(Types), Functions = functions };
    }

    internal static void RequireDirectory(PortableExecutableModule module, IReadOnlyList<uint> slots)
    {
        if (!module.Types.SequenceEqual(Types) || module.Strings.Count != 0 ||
            module.Constants.Count != 0 || module.CallableSlots is not null || module.HasExtensionBindings ||
            slots.Any(slot => module.Functions[(int)slot].LocalTypeIndices.Count != 0))
            throw new InvalidDataException("Isolated directory exposes private layout or noncanonical tables.");
    }

    internal static byte[] Encode(PortableExecutableFunction fn, ExtensionOpcodeLink link)
    {
        byte[] code = PortableCodeObject.Encode([fn.Instructions
            .Select(x => (RelocatableInstruction)new FixedRelocatableInstruction(x)).ToArray()], link);
        try
        {
            long length = 16L + 4L * fn.LocalTypeIndices.Count + code.Length;
            if (length > PortableConfidentialEnvelope.MaxPayloadBytes)
                throw new InvalidDataException("Isolated body exceeds payload limit.");
            byte[] result = new byte[(int)length];
            "UBCI"u8.CopyTo(result);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), (uint)fn.LocalTypeIndices.Count);
            int offset = 12;
            foreach (uint type in fn.LocalTypeIndices)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset), type);
                offset += 4;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset), (uint)code.Length);
            code.CopyTo(result, offset + 4);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(code); }
    }

    internal static bool IsLocalType(uint index) =>
        index < (uint)Types.Length && Types[(int)index].Primitive != PrimitiveType.Void;

    internal static PortableExecutableFunction Restore(PortableExecutableFunction stub,
        ReadOnlySpan<byte> payload, ExtensionOpcodeLink link, uint directoryVersion)
    {
        IReadOnlyList<uint> locals = stub.LocalTypeIndices;
        if (directoryVersion == 1)
        {
            if (payload.Length < 16 || !payload[..4].SequenceEqual("UBCI"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]) != 0 || locals.Count != 0)
                throw new InvalidDataException("Invalid isolated body framing.");
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]);
            if (count > (uint)((payload.Length - 16) / 4))
                throw new InvalidDataException("Truncated isolated binding layout.");
            var indices = new uint[(int)count];
            int offset = 12;
            for (int i = 0; i < indices.Length; i++, offset += 4)
            {
                uint index = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
                if (index >= (uint)Types.Length || Types[(int)index].Primitive == PrimitiveType.Void)
                    throw new InvalidDataException("Invalid isolated local type.");
                indices[i] = index;
            }
            uint codeLength = BinaryPrimitives.ReadUInt32LittleEndian(payload[offset..]);
            if (codeLength != (uint)(payload.Length - offset - 4))
                throw new InvalidDataException("Invalid isolated code frame.");
            payload = payload[(offset + 4)..];
            locals = indices;
        }
        else if (directoryVersion != 0) throw new InvalidDataException("Unknown directory revision.");
        var functions = PortableCodeObject.Decode(payload, link);
        if (functions.Count != 1 || functions[0].Any(x => x is not FixedRelocatableInstruction))
            throw new InvalidDataException("Invalid partition body code object.");
        return stub with { LocalTypeIndices = locals,
            Instructions = functions[0].Cast<FixedRelocatableInstruction>().Select(x => x.Instruction).ToArray() };
    }
}
