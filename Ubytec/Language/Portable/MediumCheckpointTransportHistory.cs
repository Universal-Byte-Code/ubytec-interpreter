using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

/// <summary>Trusted transport-only projection of an authenticated journal
/// prefix. Replay no guest code. Retain only admitted-capacity queues and
/// context closure flags in guarded storage; no history-sized event set.
/// This is a capture-time gate, not a standalone execution proof.</summary>
internal sealed class MediumCheckpointTransportHistory : IDisposable
{
    private readonly ConfidentialPlaintextBuffer scalar, designation, edges, closed;
    private readonly int contexts, scalarCapacity, designationCapacity, edgeCount;
    private int scalarCount, designationCount;
    private ulong scalarWatermark, designationWatermark, last;
    private bool disposed;
    private ulong seedOrdinal, scalarSeedPage, designationSeedPage;

    internal MediumCheckpointTransportHistory(int contexts, int scalarCapacity,
        ReadOnlySpan<ulong> designationHeader, ConfidentialPlaintextMemory memory)
    {
        if (contexts is < 1 or > 128 || scalarCapacity is < 1 or > 1_000_000 ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidDataException("Invalid transport history capacity.");
        this.contexts = contexts;
        this.scalarCapacity = scalarCapacity;
        if (designationHeader.Length == 1 && designationHeader[0] == 0)
        {
            edgeCount = designationCapacity = 0;
        }
        else
        {
            if (designationHeader.Length < 16 || designationHeader[0] != 1 ||
                designationHeader[1] != 0 || designationHeader[2] != 0 ||
                designationHeader[3] is 0 or > 1024 || designationHeader[4] is 0 or > 1_000_000 ||
                designationHeader.Length != 7 + (int)designationHeader[3] * 9)
                throw new InvalidDataException("Invalid designation history header.");
            edgeCount = (int)designationHeader[3];
            designationCapacity = (int)designationHeader[4];
        }
        scalar = new(checked(scalarCapacity * 7 * sizeof(ulong)), memory);
        try
        {
            designation = new(checked(Math.Max(1, designationCapacity * 5) * sizeof(ulong)), memory);
            try
            {
                edges = new(checked(Math.Max(1, edgeCount * 9) * sizeof(ulong)), memory);
                try { closed = new(contexts * sizeof(ulong), memory); }
                catch { edges.Dispose(); throw; }
            }
            catch { designation.Dispose(); throw; }
        }
        catch { scalar.Dispose(); throw; }
        scalar.Span.Clear(); designation.Span.Clear(); edges.Span.Clear(); closed.Span.Clear();
        if (edgeCount != 0)
            MemoryMarshal.AsBytes(designationHeader[7..]).CopyTo(edges.Span);
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Checkpoint transport history differs from authenticated events.");
    }

    private int FindEdge(ulong source, ulong destination, ulong primitive)
    {
        var table = MemoryMarshal.Cast<byte, ulong>(edges.ReadOnlySpan);
        for (int i = 0; i < edgeCount; ++i)
            if (table[i * 9] == source && table[i * 9 + 1] == destination &&
                table[i * 9 + 2] == primitive)
                return i + 1;
        return 0;
    }

    private static void Remove(Span<ulong> rows, int width, ref int count, int index)
    {
        --count;
        if (index != count) rows.Slice(count * width, width).CopyTo(rows.Slice(index * width, width));
        rows.Slice(count * width, width).Clear();
    }

    private int ScalarHead(ReadOnlySpan<ulong> rows, ulong source, ulong destination)
    {
        int selected = -1;
        for (int i = 0; i < scalarCount; ++i)
            if (rows[i * 7 + 1] == source && rows[i * 7 + 2] == destination &&
                (selected < 0 || rows[i * 7 + 6] < rows[selected * 7 + 6]))
                selected = i;
        return selected;
    }

    private int DesignationHead(ReadOnlySpan<ulong> rows, int edge)
    {
        int selected = -1;
        for (int i = 0; i < designationCount; ++i)
            if (rows[i * 5 + 1] == (ulong)edge &&
                (selected < 0 || rows[i * 5 + 4] < rows[selected * 5 + 4]))
                selected = i;
        return selected;
    }

    // The scheduler freezes eligibility at the start of a round. A
    // pending designation counts even if its referent has retired.
    internal bool Pending(ulong source, ulong destination, ulong op)
    {
        if (op == 514)
            return ScalarHead(MemoryMarshal.Cast<byte, ulong>(scalar.ReadOnlySpan), source, destination) >= 0;
        if (op != 521) throw new InvalidDataException("Invalid checkpoint wait opcode.");
        var contracts = MemoryMarshal.Cast<byte, ulong>(edges.ReadOnlySpan);
        var rows = MemoryMarshal.Cast<byte, ulong>(designation.ReadOnlySpan);
        for (int i = 0; i < edgeCount; ++i)
            if (contracts[i * 9] == source && contracts[i * 9 + 1] == destination)
                return DesignationHead(rows, i + 1) >= 0;
        throw new InvalidDataException("Missing admitted checkpoint wait edge.");
    }

    // Seed only from the complete, authenticated previous manifest.
    // The existing admitted edge table is not overwritten by that image.
    internal void BeginSeed(ulong ordinal, ReadOnlySpan<ulong> contextImage)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Require(last == 0 && seedOrdinal == 0 && ordinal >= (ulong)contexts &&
            contextImage.Length == contexts * 11);
        var flags = MemoryMarshal.Cast<byte, ulong>(closed.Span);
        for (int i = 0; i < contexts; ++i)
            Require(contextImage[i * 11] is 1 or 2 or 3 or 5 or 6 or 7);
        for (int i = 0; i < contexts; ++i)
            flags[i] = contextImage[i * 11] is 1 or 6 ? 0UL : 1UL;
        seedOrdinal = ordinal;
    }

    internal void SeedSection(MediumCheckpointSection section, ReadOnlySpan<ulong> cells)
    {
        Require(seedOrdinal != 0 && last == 0 && cells.Length == section.Cells);
        bool isDesignation = section.Kind == MediumCheckpointSectionKind.DesignationQueue;
        Require(isDesignation || section.Kind == MediumCheckpointSectionKind.ScalarQueue);
        ulong scalarPages = 1 + ((ulong)scalarCapacity + 65535) / 65536;
        ulong designationPages = 1 + ((ulong)designationCapacity + 65535) / 65536;
        Require(isDesignation
            ? scalarSeedPage == scalarPages && section.Index == designationSeedPage && designationSeedPage < designationPages
            : designationSeedPage == 0 && section.Index == scalarSeedPage && scalarSeedPage < scalarPages);
        if (section.Index == 0)
        {
            if (!isDesignation)
            {
                Require(cells.Length == 5 && cells[0] == 1 && cells[1] == (ulong)contexts &&
                    cells[2] == (ulong)scalarCapacity && cells[3] <= cells[2] &&
                    cells[4] <= seedOrdinal && cells[3] <= cells[4]);
                scalarCount = (int)cells[3]; scalarWatermark = cells[4];
            }
            else if (edgeCount == 0)
                Require(cells.Length == 1 && cells[0] == 0);
            else
            {
                Require(cells.Length == 7 + edgeCount * 9 && cells[0] == 1 &&
                    cells[1] == 0 && cells[2] == 0 && cells[3] == (ulong)edgeCount &&
                    cells[4] == (ulong)designationCapacity && cells[5] <= cells[4] &&
                    cells[6] <= seedOrdinal && cells[5] <= cells[6] &&
                    cells[7..].SequenceEqual(MemoryMarshal.Cast<byte, ulong>(edges.ReadOnlySpan)));
                designationCount = (int)cells[5]; designationWatermark = cells[6];
            }
        }
        else
        {
            int width = isDesignation ? 5 : 7;
            int capacity = isDesignation ? designationCapacity : scalarCapacity;
            int pending = isDesignation ? designationCount : scalarCount;
            ulong watermark = isDesignation ? designationWatermark : scalarWatermark;
            int first = checked((int)((section.Index - 1) * 65536));
            Require(first < capacity);
            int count = Math.Min(65536, capacity - first);
            Require(cells.Length == count * width);
            var flags = MemoryMarshal.Cast<byte, ulong>(closed.ReadOnlySpan);
            var contracts = MemoryMarshal.Cast<byte, ulong>(edges.ReadOnlySpan);
            for (int i = 0; i < count; ++i)
            {
                var row = cells.Slice(i * width, width);
                if (first + i >= pending)
                {
                    foreach (ulong value in row) Require(value == 0);
                    continue;
                }
                Require(row[0] == 1 && row[width - 1] > (ulong)contexts &&
                    row[width - 1] <= watermark && row[width - 2] != 0 &&
                    row[width - 2] <= row[width - 1]);
                if (isDesignation)
                {
                    Require(row[1] >= 1 && row[1] <= (ulong)edgeCount && row[2] != 0);
                    ulong destination = contracts[checked((int)(row[1] - 1) * 9 + 1)];
                    Require(destination >= 1 && destination <= (ulong)contexts && flags[(int)destination - 1] == 0);
                }
                else
                    Require(row[1] >= 1 && row[1] <= (ulong)contexts &&
                        row[2] >= 1 && row[2] <= (ulong)contexts && row[1] != row[2] &&
                        flags[(int)row[2] - 1] == 0 && row[3] is >= 1 and <= 11);
            }
            var destinationRows = MemoryMarshal.Cast<byte, ulong>((isDesignation ? designation : scalar).Span);
            cells.CopyTo(destinationRows.Slice(first * width, cells.Length));
        }
        if (isDesignation) ++designationSeedPage; else ++scalarSeedPage;
    }

    internal void CompleteSeed()
    {
        Require(last == 0 && seedOrdinal != 0 &&
            scalarSeedPage == 1 + ((ulong)scalarCapacity + 65535) / 65536 &&
            designationSeedPage == 1 + ((ulong)designationCapacity + 65535) / 65536 &&
            (scalarWatermark == 0 || scalarWatermark != designationWatermark));
        last = seedOrdinal;
        seedOrdinal = 0;
    }

    // Consume every event once, in exact global ordinal order.
    internal void Apply(ReadOnlySpan<ulong> row)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Require(seedOrdinal == 0 && row.Length == PublicMediumJournalBridge.Width && last != ulong.MaxValue &&
            row[4] == last + 1 && row[1] >= 1 && row[1] <= (ulong)contexts);
        ulong context = row[1], kind = row[5], peer = row[17], primitive = row[18], bits = row[19];
        var flags = MemoryMarshal.Cast<byte, ulong>(closed.Span);
        Require(flags[(int)context - 1] == 0);
        if (last < (ulong)contexts)
            Require(kind == 8 && context == last + 1 && row[2] == 1);
        else Require(kind != 8);
        var s = MemoryMarshal.Cast<byte, ulong>(scalar.Span);
        var d = MemoryMarshal.Cast<byte, ulong>(designation.Span);
        if (kind is 16 or 17 or 18 or 23 or 24 or 25)
        {
            Require(peer >= 1 && peer <= (ulong)contexts && peer != context &&
                primitive is >= 1 and <= 11 && row[16] == kind - 15 && row[23] == row[4]);
            if (kind == 16)
            {
                Require(flags[(int)peer - 1] == 0 && scalarCount < scalarCapacity &&
                    row[15] == 512 && row[21] == 0 && row[22] == 0);
                var target = s.Slice(scalarCount++ * 7, 7);
                target[0] = 1; target[1] = context; target[2] = peer;
                target[3] = primitive; target[4] = bits; target[5] = row[20]; target[6] = row[4];
                scalarWatermark = row[4];
            }
            else if (kind is 17 or 18)
            {
                Require(row[15] is 513 or 514);
                int head = ScalarHead(s, peer, context);
                if (kind == 18)
                    Require(head < 0 && row[15] == 513 && row[21] == 0 && row[19] == 0);
                else
                {
                    Require(head >= 0);
                    var message = s.Slice(head * 7, 7);
                    Require(message[3] == primitive && message[4] == bits && message[6] == row[21] &&
                        row[25] == 3 && row[26] == bits && row[28] == row[21]);
                    Remove(s, 7, ref scalarCount, head);
                }
            }
            else if (kind == 23)
            {
                int edge = FindEdge(context, peer, primitive);
                Require(flags[(int)peer - 1] == 0 && edge != 0 && designationCount < designationCapacity &&
                    bits != 0 && row[15] == 520 && row[21] == 0 && row[22] == 0);
                var target = d.Slice(designationCount++ * 5, 5);
                target[0] = 1; target[1] = (ulong)edge; target[2] = bits;
                target[3] = row[20]; target[4] = row[4];
                designationWatermark = row[4];
            }
            else
            {
                int edge = FindEdge(peer, context, primitive);
                Require(edge != 0 && row[15] == 521 && row[25] == 8);
                int head = DesignationHead(d, edge);
                Require(head >= 0);
                var message = d.Slice(head * 5, 5);
                var contract = MemoryMarshal.Cast<byte, ulong>(edges.ReadOnlySpan).Slice((edge - 1) * 9, 9);
                Require(message[2] == bits && message[4] == row[21] &&
                    row[26] == bits && row[27] == contract[6] && row[28] == contract[7] &&
                    row[29] == primitive && row[30] == contract[8] && row[32] == row[21] &&
                    row[33] == row[22] && (kind == 24 ? row[22] == 0 : row[22] > row[21] && row[22] < row[4]));
                Remove(d, 5, ref designationCount, head);
            }
        }
        if (kind == 12)
        {
            Require(peer >= 1 && peer <= (ulong)contexts && peer != context);
            if (row[15] == 514) Require(ScalarHead(s, peer, context) < 0);
            else
            {
                Require(row[15] == 521);
                int edge = FindEdge(peer, context, primitive);
                Require(edge != 0 && DesignationHead(d, edge) < 0);
            }
        }
        if (kind is 4 or 5 or 6 or 7 or 13 or 14 or 25)
        {
            flags[(int)context - 1] = 1;
            int i = 0;
            while (i < scalarCount)
            {
                if (s[i * 7 + 2] == context) Remove(s, 7, ref scalarCount, i);
                else ++i;
            }
            var table = MemoryMarshal.Cast<byte, ulong>(edges.ReadOnlySpan);
            i = 0;
            while (i < designationCount)
            {
                int edge = checked((int)d[i * 5 + 1] - 1);
                if (table[edge * 9 + 1] == context) Remove(d, 5, ref designationCount, i);
                else ++i;
            }
        }
        last = row[4];
    }

    internal void RequireFrontier(ulong ordinal) => Require(last == ordinal);

    internal void Compare(MediumCheckpointSection section, ReadOnlySpan<ulong> cells)
    {
        bool isDesignation = section.Kind == MediumCheckpointSectionKind.DesignationQueue;
        Require(isDesignation || section.Kind == MediumCheckpointSectionKind.ScalarQueue);
        if (section.Index == 0)
        {
            if (!isDesignation)
                Require(cells.Length == 5 && cells[0] == 1 && cells[1] == (ulong)contexts &&
                    cells[2] == (ulong)scalarCapacity && cells[3] == (ulong)scalarCount && cells[4] == scalarWatermark);
            else if (edgeCount == 0) Require(cells.Length == 1 && cells[0] == 0);
            else
                Require(cells.Length == 7 + edgeCount * 9 && cells[0] == 1 && cells[1] == 0 && cells[2] == 0 &&
                    cells[3] == (ulong)edgeCount && cells[4] == (ulong)designationCapacity &&
                    cells[5] == (ulong)designationCount && cells[6] == designationWatermark &&
                    cells[7..].SequenceEqual(MemoryMarshal.Cast<byte, ulong>(edges.ReadOnlySpan)));
            return;
        }
        int width = isDesignation ? 5 : 7;
        int capacity = isDesignation ? designationCapacity : scalarCapacity;
        ulong first = checked((section.Index - 1) * 65536);
        Require(first < (ulong)capacity);
        int length = checked(Math.Min(65536, capacity - (int)first) * width);
        var rows = MemoryMarshal.Cast<byte, ulong>((isDesignation ? designation : scalar).ReadOnlySpan);
        Require(cells.Length == length && cells.SequenceEqual(rows.Slice(checked((int)first * width), length)));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { closed.Dispose(); }
        finally { try { edges.Dispose(); } finally { try { designation.Dispose(); } finally { scalar.Dispose(); } } }
    }
}
