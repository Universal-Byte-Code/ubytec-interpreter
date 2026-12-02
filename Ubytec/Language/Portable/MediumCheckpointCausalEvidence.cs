using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

/// <summary>Provisional, guarded causal evidence for a semantic checkpoint.
/// Each record contains ordinal, scalar clock, role, emitting context,
/// local sequence, private lane count, fixed-capacity vector pairs,
/// then the complete authenticated source event in guarded custody.
/// This is not a storage format or a retention receipt. A trusted consumer
/// must stage every record and abandon the staging set if any read fails.
/// The source journal and both independent pins remain authoritative.</summary>
internal static class MediumCheckpointCausalEvidence
{
    internal const int HeaderCells = 6;
    internal const int EventCells = PublicMediumJournalBridge.Width;
    private const int Width = EventCells;

    internal static ReadOnlySpan<ulong> Event(ReadOnlySpan<ulong> evidence) => evidence[^EventCells..];
    internal static ReadOnlySpan<ulong> Vector(ReadOnlySpan<ulong> evidence) => evidence[HeaderCells..^EventCells];
    internal delegate void Visitor(ReadOnlySpan<ulong> evidence);

    private static void ValidateRoot(JournalHeadCheckpoint pin, ReadOnlySpan<ulong> root)
    {
        if (root.Length != 3 || root[0] == 0 || root[0] > pin.LastOrdinal ||
            root[2] is < 1 or > 7)
            throw new InvalidDataException("Invalid semantic checkpoint causal root.");
    }

    private static void ReadProjection(FileJournalHeadStore source, JournalHeadCheckpoint pin,
        ReadOnlySpan<ulong> root, bool confidential, Span<ulong> destination)
    {
        var range = source.FindRange(pin, root[0])
            ?? throw new InvalidDataException("Missing authenticated causal root.");
        var block = source.ReadBlock(range.Block);
        ulong count = range.Last - range.First + 1;
        if (ConfidentialJournalRange.IsDescriptor(block))
        {
            if (!confidential)
                throw new UnauthorizedAccessException("Public evidence cannot admit a secret range.");
            var descriptor = ConfidentialJournalRange.Decode(block, source.JournalId, Width, range.First, count);
            block = source.ReadBlock(descriptor.Projection);
        }
        if (block.Reference.Kind != JournalStorageKind.Public ||
            !new PublicJournalSegment.Reader(block, Width, range.First, count).TryRead(root[0], destination) ||
            destination[4] != root[0] || destination[1] == 0 || destination[2] == 0 ||
            destination[3] == 0 || (root[1] != 0 && root[1] != destination[3]))
            throw new InvalidDataException("Checkpoint causal root differs from its authenticated source.");
    }

    private static void FillHeader(Span<ulong> evidence, ReadOnlySpan<ulong> root,
        ReadOnlySpan<ulong> row, int count)
    {
        evidence[0] = root[0];
        evidence[1] = row[3];
        evidence[2] = root[2];
        evidence[3] = row[1];
        evidence[4] = row[2];
        evidence[5] = (ulong)count;
    }

    internal static void VisitPublic(FileJournalHeadStore source, JournalHeadCheckpoint pin,
        MediumJournalVectorArchive archive, ReadOnlySpan<ulong> root,
        int capacity, ConfidentialPlaintextMemory memory, Visitor visit,
        NativeMediumJournalSession.InvokeEntry? native = null)
    {
        ArgumentNullException.ThrowIfNull(visit);
        archive.RequireCheckpointSource(source, pin);
        ValidateRoot(pin, root);
        if (capacity is < 1 or > 128 ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentException("Invalid public causal evidence capacity or custody.");
        using var projection = new ConfidentialPlaintextBuffer(Width * sizeof(ulong), memory);
        var row = MemoryMarshal.Cast<byte, ulong>(projection.Span);
        ReadProjection(source, pin, root, false, row);
        if (!archive.TryRead(root[0], out var clock, native) || clock is null ||
            clock.Session != source.JournalId || clock.Components.Length > capacity ||
            clock.Counter(row[1]) != row[2])
            throw new InvalidDataException("Missing or inconsistent checkpoint vector.");
        using var owner = new ConfidentialPlaintextBuffer((HeaderCells + capacity * 2 + EventCells) * sizeof(ulong), memory);
        var cells = MemoryMarshal.Cast<byte, ulong>(owner.Span);
        cells.Clear();
        FillHeader(cells, root, row, clock.Components.Length);
        int i = HeaderCells;
        foreach (var lane in clock.Components)
        {
            cells[i++] = lane.Dimension;
            cells[i++] = lane.Counter;
        }
        row.CopyTo(cells[^EventCells..]);
        owner.SealReadOnly();
        visit(MemoryMarshal.Cast<byte, ulong>(owner.ReadOnlySpan));
    }

    internal static void VisitConfidential(FileJournalHeadStore source, JournalHeadCheckpoint pin,
        ConfidentialMediumVectorArchive archive, ReadOnlySpan<ulong> root,
        ConfidentialPlaintextMemory memory, Visitor visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        archive.RequireCheckpointSource(source, pin, memory);
        ValidateRoot(pin, root);
        // Authorize both vector and full event under the existing pinned
        // source authority. Never substitute the redacted projection.
        using var clock = archive.Read(root[0]);
        using var projection = new ConfidentialPlaintextBuffer(Width * sizeof(ulong), memory);
        var row = MemoryMarshal.Cast<byte, ulong>(projection.Span);
        archive.ReadCheckpointEvent(root[0], row);
        if (row[4] != root[0] || row[1] == 0 || row[2] == 0 ||
            (root[1] != 0 && row[3] != root[1]))
            throw new InvalidDataException("Protected checkpoint event differs from its causal root.");
        var lanes = clock.Cells;
        if (clock.Session != source.JournalId)
            throw new InvalidDataException("Checkpoint vector session differs.");
        bool found = false;
        for (int i = 0; i < clock.Count; i++)
            if (lanes[2 * i] == row[1] && lanes[2 * i + 1] == row[2])
                found = true;
        if (!found)
            throw new InvalidDataException("Checkpoint vector local sequence differs.");
        using var owner = new ConfidentialPlaintextBuffer(
            checked((HeaderCells + clock.Capacity * 2 + EventCells) * sizeof(ulong)), memory);
        var cells = MemoryMarshal.Cast<byte, ulong>(owner.Span);
        cells.Clear();
        FillHeader(cells, root, row, clock.Count);
        lanes.CopyTo(cells[HeaderCells..^EventCells]);
        row.CopyTo(cells[^EventCells..]);
        owner.SealReadOnly();
        visit(MemoryMarshal.Cast<byte, ulong>(owner.ReadOnlySpan));
    }
}
