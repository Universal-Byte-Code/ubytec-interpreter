using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

internal enum MediumCheckpointSectionKind : uint
{
    Frontier = 1, Contexts = 2, Activations = 3, Operands = 4,
    Individuals = 5, SharedStatic = 6, SharedDynamic = 7, Loans = 8,
    ScalarQueue = 9, DesignationQueue = 10, Types = 11, Admission = 12
}

internal readonly record struct MediumCheckpointSection(MediumCheckpointSectionKind Kind,
    ulong Index, int Cells);

/// <summary>Canonical section directory for a fresh admitted medium
/// profile. The layout depends on capacities, never occupancy. It
/// describes the exact required sections, not their authentication or
/// durability. Reconstruct it independently from admission at restore.</summary>
internal sealed class MediumCheckpointLayout
{
    private readonly MediumCheckpointSection[] sections;
    internal int Contexts { get; }
    internal ulong EvidenceSlots { get; }
    internal int Count => sections.Length;
    internal MediumCheckpointSection this[int index] => sections[index];

    internal MediumCheckpointLayout(int contexts, int activationCells, int operandCells,
        int individualCells, int loanCells, int staticCells, int dynamicCells,
        ulong staticLocations, ulong dynamicCapacity, ulong scalarCapacity,
        int designationHeaderCells, ulong designationCapacity, int typeCells)
    {
        if (contexts is < 1 or > 128 || activationCells < contexts * 9 ||
            activationCells % contexts != 0 || operandCells < 514 ||
            individualCells < 10 || loanCells < 11 || staticCells < 5 ||
            dynamicCells < 8 || staticLocations > 4096 || dynamicCapacity > 65536 ||
            scalarCapacity is 0 or > 1_000_000 || designationCapacity > 1_000_000 ||
            (designationCapacity == 0 ? designationHeaderCells != 1 :
                designationHeaderCells < 16 || (designationHeaderCells - 7) % 9 != 0 ||
                designationHeaderCells > 7 + 1024 * 9) || typeCells < 12)
            throw new InvalidDataException("Invalid checkpoint admission layout.");
        Contexts = contexts;
        // Count roles, not distinct ordinals. Context last + wait,
        // static writer/retirement, dynamic writer + retirement, sends.
        EvidenceSlots = checked(2UL * (ulong)contexts + staticLocations +
            2 * dynamicCapacity + scalarCapacity + designationCapacity);
        var list = new List<MediumCheckpointSection>();
        void Add(MediumCheckpointSectionKind kind, ulong index, int cells)
        {
            if (cells <= 0 || (long)cells * sizeof(ulong) >
                PortableConfidentialEnvelope.MaxPayloadBytes - ConfidentialJournalProtection.LengthBytes)
                throw new InvalidDataException("Invalid physical checkpoint section extent.");
            list.Add(new(kind, index, cells));
        }
        Add(MediumCheckpointSectionKind.Admission, 0, 4);
        Add(MediumCheckpointSectionKind.Frontier, 0, 11);
        Add(MediumCheckpointSectionKind.Contexts, 0, checked(contexts * 11));
        Add(MediumCheckpointSectionKind.Activations, 0, activationCells);
        for (ulong context = 1; context <= (ulong)contexts; context++)
        {
            Add(MediumCheckpointSectionKind.Operands, context, operandCells);
            Add(MediumCheckpointSectionKind.Individuals, context, individualCells);
            Add(MediumCheckpointSectionKind.Loans, context, loanCells);
        }
        Add(MediumCheckpointSectionKind.SharedStatic, 0, staticCells);
        Add(MediumCheckpointSectionKind.SharedDynamic, 0, dynamicCells);
        void Queue(MediumCheckpointSectionKind kind, int header, ulong capacity, int width)
        {
            Add(kind, 0, header);
            ulong left = capacity;
            for (ulong page = 1; left != 0; page++)
            {
                ulong rows = Math.Min(65536UL, left);
                Add(kind, page, checked((int)rows * width));
                left -= rows;
            }
        }
        Queue(MediumCheckpointSectionKind.ScalarQueue, 5, scalarCapacity, 7);
        Queue(MediumCheckpointSectionKind.DesignationQueue, designationHeaderCells, designationCapacity, 5);
        Add(MediumCheckpointSectionKind.Types, 0, typeCells);
        sections = list.ToArray();
    }

    // Public, versioned commitment to ordered required section identities
    // and exact extents; no native addresses or private data hashed here.
    internal byte[] Digest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-MEDIUM-CHECKPOINT-LAYOUT-V1\0"u8);
        Span<byte> header = stackalloc byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(header, Contexts);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], Count);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..], EvidenceSlots);
        hash.AppendData(header);
        Span<byte> row = stackalloc byte[16];
        foreach (var section in sections)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(row, (uint)section.Kind);
            BinaryPrimitives.WriteUInt64LittleEndian(row[4..12], section.Index);
            BinaryPrimitives.WriteInt32LittleEndian(row[12..], section.Cells);
            hash.AppendData(row);
        }
        return hash.GetHashAndReset();
    }
}
