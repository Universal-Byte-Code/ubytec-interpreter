using System.Buffers.Binary;
using Ubytec.Language.Operations;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Portable;

/// <summary>One guarded copy of the canonical instruction extent of a verified
/// confidential function, owned by its residence, not its activations.
/// Readers may run concurrently; only the coordinator retires it after all
/// preparations have joined. This is not isolation from the managed host.</summary>
internal sealed class ConfidentialResidentInstructions : IDisposable
{
    private readonly ConfidentialPlaintextBuffer bytes;
    private readonly int[] offsets;
    internal ConfidentialPlaintextMemory Memory { get; }

    internal ConfidentialResidentInstructions(ReadOnlySpan<byte> code,
        IReadOnlyList<PortableInstructionOccurrence> sites, ConfidentialPlaintextMemory memory)
    {
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        if (sites.Count == 0 || code.IsEmpty || sites[0].InstructionOffset != 0)
            throw new InvalidDataException("Invalid resident instruction boundaries.");
        Memory = memory;
        offsets = new int[sites.Count + 1];
        for (int i = 0; i < sites.Count; i++)
        {
            uint offset = sites[i].InstructionOffset;
            if (offset >= (uint)code.Length || i > 0 && offset <= (uint)offsets[i - 1])
                throw new InvalidDataException("Invalid resident instruction order.");
            offsets[i] = (int)offset;
        }
        offsets[^1] = code.Length;
        bytes = new ConfidentialPlaintextBuffer(code.Length, memory);
        try
        {
            code.CopyTo(bytes.Span);
            bytes.SealReadOnly();
        }
        catch { bytes.Dispose(); throw; }
    }

    private ReadOnlySpan<byte> At(int site)
    {
        if ((uint)site >= (uint)(offsets.Length - 1))
            throw new InvalidDataException("Unknown resident instruction.");
        return bytes.ReadOnlySpan.Slice(offsets[site], offsets[site + 1] - offsets[site]);
    }

    internal ulong ReadPush(int site)
    {
        try
        {
            var frame = At(site);
            if (frame.Length < 3 || frame[0] != StackOperations.PUSH.OP ||
                frame[1] is < 1 or > 8 || frame.Length != frame[1] + 2)
                throw new InvalidDataException("Invalid resident PUSH.");
            ulong cell = 0;
            for (int i = 2; i < frame.Length; i++) cell |= (ulong)frame[i] << (8 * (i - 2));
            return cell;
        }
        finally { GC.KeepAlive(bytes); }
    }

    internal ulong ReadInitializer(int site)
    {
        try
        {
            var frame = At(site);
            if (frame.Length != 13 || frame[0] != 0x10)
                throw new InvalidDataException("Invalid resident initializer.");
            return BinaryPrimitives.ReadUInt64LittleEndian(frame[5..]);
        }
        finally { GC.KeepAlive(bytes); }
    }

    internal ulong ReadBranch(int site)
    {
        try
        {
            var frame = At(site);
            if (frame.Length != 9 || frame[0] != BRANCH.OP)
                throw new InvalidDataException("Invalid resident BRANCH.");
            return BinaryPrimitives.ReadUInt64LittleEndian(frame[1..]);
        }
        finally { GC.KeepAlive(bytes); }
    }

    // Only non-common instructions need transient typed decoding. PUSH,
    // initializer and BRANCH literals are read directly from the owned pages.
    internal PortableInstruction Decode(int site)
    {
        try
        {
            var frame = At(site);
            if (frame[0] is StackOperations.PUSH.OP or 0x10 or BRANCH.OP)
                throw new InvalidOperationException("Resident scalar literal requires direct read.");
            var decoded = PortableBinaryCodec.DecodeInstructions(frame);
            if (decoded.Count != 1) throw new InvalidDataException("Invalid resident instruction extent.");
            return decoded[0];
        }
        finally { GC.KeepAlive(bytes); }
    }

    public void Dispose() => bytes.Dispose();
}
