using System.Buffers.Binary;
using System.Numerics;

namespace Ubytec.Language.Portable;

/// <summary>Shared canonical UBC segment codec over a caller-owned span.
/// No allocation, classification, or persistence. Secret callers supply
/// protected memory; the mask and sparse index never leave that memory.</summary>
internal static class JournalSegmentCodec
{
    internal const int HeaderCells = 6;
    internal static bool ValidWidth(int width) => width is 10 or 12 or 17 or 39;

    private static ulong Cell(ReadOnlySpan<byte> bytes, int index) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(index * 8, 8));

    private static void Set(Span<byte> bytes, int index, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.Slice(index * 8, 8), value);

    internal static void Initialize(Span<byte> bytes, int width, ulong first)
    {
        if (!ValidWidth(width) || first == 0 || bytes.Length % 8 != 0 ||
            bytes.Length / 8 < HeaderCells + width + 2)
            throw new InvalidDataException("Invalid journal segment identity or extent.");
        bytes.Clear();
        Set(bytes, 0, 1); Set(bytes, 1, (ulong)width); Set(bytes, 2, first);
        Set(bytes, 4, HeaderCells); Set(bytes, 5, (ulong)(bytes.Length / 8));
    }

    // Only admitted single-owner staging may call Append. Capacity checks
    // precede mutation; false does not consume an ordinal.
    internal static bool TryAppend(Span<byte> bytes, int width, ulong first,
        ref int count, ref int used, ReadOnlySpan<ulong> row)
    {
        if (Cell(bytes, 0) != 1) throw new InvalidOperationException("Journal segment already sealed.");
        if (row.Length != width || (ulong)count > ulong.MaxValue - first || row[4] != first + (ulong)count)
            throw new InvalidDataException("Invalid journal row or ordinal.");
        ulong mask = 0;
        for (int i = 0; i < width; i++)
            if (row[i] != 0) mask |= 1UL << i;
        int needed = 1 + BitOperations.PopCount(mask);
        int extent = bytes.Length / 8, indexes = (count + 16) / 16;
        if (needed > extent - used - indexes) return false;
        int position = used;
        Set(bytes, position++, mask);
        for (int i = 0; i < width; i++)
            if (row[i] != 0) Set(bytes, position++, row[i]);
        if (count % 16 == 0) Set(bytes, extent - indexes, (ulong)used);
        used = position;
        count++;
        Set(bytes, 4, (ulong)used);
        Set(bytes, 3, (ulong)count);
        return true;
    }

    internal static void Seal(Span<byte> bytes, int count)
    {
        if (count == 0) throw new InvalidOperationException("Cannot publish an empty segment.");
        Set(bytes, 0, 2);
    }

    internal static void Validate(ReadOnlySpan<byte> bytes, int width, ulong first, ulong expectedCount)
    {
        if (bytes.Length % 8 != 0 || bytes.Length < 9 * 8 || !ValidWidth(width))
            throw new InvalidDataException("Invalid journal segment.");
        int extent = bytes.Length / 8;
        ulong count = Cell(bytes, 3), used = Cell(bytes, 4);
        if (Cell(bytes, 0) != 2 || Cell(bytes, 1) != (ulong)width || Cell(bytes, 2) != first ||
            first == 0 || count == 0 || count != expectedCount || count > (ulong)extent ||
            count - 1 > ulong.MaxValue - first || used < HeaderCells || used > (ulong)extent ||
            Cell(bytes, 5) != (ulong)extent || (count + 15) / 16 > (ulong)extent - used)
            throw new InvalidDataException("Journal segment header mismatch.");
        int offset = HeaderCells;
        for (int i = 0; i < (int)count; i++)
        {
            if (i % 16 == 0 && Cell(bytes, extent - i / 16 - 1) != (ulong)offset)
                throw new InvalidDataException("Invalid sparse journal index.");
            offset = Scan(bytes, width, (int)used, offset, first + (ulong)i, Span<ulong>.Empty);
        }
        if (offset != (int)used) throw new InvalidDataException("Invalid journal segment data extent.");
    }

    // Marker 3 is an explicitly public-only fixed-size R6c segment.
    // Keep Validate/TryRead unchanged for confidential payloads.
    internal static bool ValidatePublic(ReadOnlySpan<byte> bytes, int width, ulong first, ulong expectedCount)
    {
        if (bytes.Length < 8 || Cell(bytes, 0) != 3)
        {
            Validate(bytes, width, first, expectedCount);
            return false;
        }
        if (bytes.Length != 112 || width != 39 || Cell(bytes, 1) != 39 ||
            Cell(bytes, 2) != first || Cell(bytes, 3) != expectedCount ||
            Cell(bytes, 4) != 14 || Cell(bytes, 5) != 14 || Cell(bytes, 6) != 1)
            throw new InvalidDataException("Invalid virtual public journal segment header.");
        ulong prior = Cell(bytes, 7), count = Cell(bytes, 8), period = Cell(bytes, 12), fuel = Cell(bytes, 13);
        if (prior == 0 || count == 0 || count > 1_000_000 || count != expectedCount ||
            count > ulong.MaxValue - prior || first != prior + 1 ||
            period == 0 || period > 256 || period > count / 2 || count % period != 0 ||
            Cell(bytes, 9) == 0 || fuel < count || fuel > 1_000_000 ||
            Cell(bytes, 11) > ulong.MaxValue - (period - 1))
            throw new InvalidDataException("Invalid virtual public journal descriptor.");
        return true;
    }

    // Only an admitted immutable virtual public segment may use this
    // decoder. A random lookup is independent of the region length.
    internal static bool TryReadVirtualPublic(ReadOnlySpan<byte> bytes, ulong first, int count,
        ulong ordinal, Span<ulong> destination)
    {
        if (destination.Length != 39)
            throw new ArgumentException("Wrong destination row width.", nameof(destination));
        if (ordinal < first || ordinal - first >= (ulong)count) return false;
        ulong i = ordinal - first, prior = ordinal - 1;
        destination.Clear();
        destination[0] = prior;
        destination[1] = 1;
        destination[2] = destination[3] = destination[4] = ordinal;
        destination[5] = 1;
        destination[6] = Cell(bytes, 9);
        destination[7] = Cell(bytes, 10);
        destination[8] = Cell(bytes, 11) + i % Cell(bytes, 12);
        destination[9] = Cell(bytes, 13) - i - 1;
        destination[13] = prior;
        return true;
    }

    private static int Scan(ReadOnlySpan<byte> bytes, int width, int used, int offset,
        ulong ordinal, Span<ulong> destination)
    {
        if (offset < HeaderCells || offset >= used)
            throw new InvalidDataException("Truncated journal record.");
        ulong mask = Cell(bytes, offset++);
        if (mask >= (1UL << width) || BitOperations.PopCount(mask) > used - offset)
            throw new InvalidDataException("Invalid journal row mask.");
        for (int i = 0; i < width; i++)
        {
            ulong value = 0;
            if ((mask & (1UL << i)) != 0)
            {
                value = Cell(bytes, offset++);
                if (value == 0) throw new InvalidDataException("Noncanonical journal cell.");
            }
            if (i == 4 && value != ordinal) throw new InvalidDataException("Journal row ordinal mismatch.");
            if (!destination.IsEmpty) destination[i] = value;
        }
        return offset;
    }

    // Input must be an admitted immutable segment or trusted staging.
    internal static bool TryRead(ReadOnlySpan<byte> bytes, int width, ulong first, int count,
        ulong ordinal, Span<ulong> destination)
    {
        if (destination.Length != width)
            throw new ArgumentException("Wrong destination row width.", nameof(destination));
        if (ordinal < first || ordinal - first >= (ulong)count) return false;
        int local = (int)(ordinal - first);
        int start = local / 16 * 16;
        int offset = checked((int)Cell(bytes, bytes.Length / 8 - local / 16 - 1));
        int used = checked((int)Cell(bytes, 4));
        for (int i = start; i <= local; i++)
            offset = Scan(bytes, width, used, offset, first + (ulong)i,
                i == local ? destination : Span<ulong>.Empty);
        return true;
    }
}
