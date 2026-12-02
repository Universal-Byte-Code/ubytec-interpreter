using System.Buffers;
using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // UCP1: same session/count as UCP0, one-byte dictionary count,
    // u16 absolute record offsets, a page-local dictionary (u16 extent
    // and 32-byte digest), then independent variable-length records.
    // The existing vector LEB128 primitive is shared. Pack kind/height
    // and dictionary index/slot into unsigned integers; encode aligned
    // origin in units of its region size (no redundant zero low bits).
    // No vector expansion and no dependency on preceding records.
    private const int CompactHeader = PageHeader + 1, DictionaryRecord = 34;

    private static byte[] EncodeCompactPage(ReadOnlySpan<byte> fixedPage)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(fixedPage[20..]);
        var references = new List<(int Length, string Digest)>();
        var indices = new Dictionary<(int Length, string Digest), int>();
        var records = new ArrayBufferWriter<byte>();
        var offsets = new int[count];
        for (int i = 0; i < count; ++i)
        {
            offsets[i] = records.WrittenCount;
            var record = fixedPage.Slice(PageHeader + i * PageRecord, PageRecord);
            int kind = record[0], height = record[1];
            PortableVectorClock.WriteVar(records, (ulong)((height << 2) | kind));
            ulong origin = BinaryPrimitives.ReadUInt64LittleEndian(record[4..]);
            if (kind != 0 && height != 64) PortableVectorClock.WriteVar(records, origin >> height);
            if (kind == 1) PortableVectorClock.WriteVar(records, BinaryPrimitives.ReadUInt64LittleEndian(record[12..]));
            if (kind == 2)
            {
                WriteCompactLocation(records, record.Slice(20, 40), references, indices);
                WriteCompactLocation(records, record.Slice(60, 40), references, indices);
            }
        }
        int start = CompactHeader + count * 2 + references.Count * DictionaryRecord;
        var bytes = new byte[checked(start + records.WrittenCount)];
        "UCP1"u8.CopyTo(bytes);
        fixedPage.Slice(4, 20).CopyTo(bytes.AsSpan(4));
        bytes[PageHeader] = checked((byte)references.Count);
        for (int i = 0; i < count; ++i)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(CompactHeader + i * 2), checked((ushort)(start + offsets[i])));
        for (int i = 0; i < references.Count; ++i)
        {
            var entry = bytes.AsSpan(CompactHeader + count * 2 + i * DictionaryRecord, DictionaryRecord);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, checked((ushort)references[i].Length));
            Convert.FromHexString(references[i].Digest).CopyTo(entry[2..]);
        }
        records.WrittenSpan.CopyTo(bytes.AsSpan(start));
        return bytes;
    }

    private static void WriteCompactLocation(IBufferWriter<byte> writer, ReadOnlySpan<byte> record,
        List<(int Length, string Digest)> references, Dictionary<(int Length, string Digest), int> indices)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(record);
        int slot = BinaryPrimitives.ReadInt32LittleEndian(record[4..]);
        int index = 0;
        if (length != 0)
        {
            var key = (length, Convert.ToHexString(record[8..]));
            if (!indices.TryGetValue(key, out index))
            {
                references.Add(key);
                index = references.Count;
                indices.Add(key, index);
            }
        }
        // Six bits suffice for the existing 40-region page. The remaining
        // bits identify an external page; zero denotes the current page.
        PortableVectorClock.WriteVar(writer, ((ulong)index << 6) | (uint)slot);
    }

    private static int CompactOffset(ReadOnlySpan<byte> bytes, int slot) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes[(CompactHeader + slot * 2)..]);

    private static void ValidateCompactPage(ReadOnlySpan<byte> bytes, int count)
    {
        int dictionary = bytes[PageHeader];
        if (dictionary > count * 2)
            throw new InvalidDataException("Invalid compact page dictionary.");
        int start = CompactHeader + count * 2 + dictionary * DictionaryRecord;
        if (start >= bytes.Length || CompactOffset(bytes, 0) != start)
            throw new InvalidDataException("Invalid compact page extent.");
        int previous = start - 1;
        for (int i = 0; i < count; ++i)
        {
            int offset = CompactOffset(bytes, i);
            if (offset <= previous || offset >= bytes.Length)
                throw new InvalidDataException("Invalid compact page record offset.");
            previous = offset;
        }
    }

    private static PublicPagePin ReadCompactLocation(ReadOnlySpan<byte> page, ReadOnlySpan<byte> record,
        PublicPagePin owner, int count, ref int offset)
    {
        ulong packed = PortableVectorClock.ReadVar(record, ref offset);
        int slot = (int)(packed & 63);
        ulong index = packed >> 6;
        if (slot >= RegionsPerPage || index > page[PageHeader])
            throw new InvalidDataException("Invalid compact page reference.");
        if (index == 0)
        {
            if (slot >= owner.Slot) throw new InvalidDataException("Invalid compact local reference.");
            return new(owner.Page, slot);
        }
        var entry = page.Slice(CompactHeader + count * 2 + ((int)index - 1) * DictionaryRecord, DictionaryRecord);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(entry);
        if (!ValidPageExtent(length)) throw new InvalidDataException("Invalid compact external extent.");
        return new(new JournalStorageReference(JournalStorageKind.Public, length, Convert.ToHexString(entry[2..])), slot);
    }

    private static PageRegion DecodeCompactRegion(ReadOnlySpan<byte> bytes, PublicPagePin pin, int count)
    {
        int start = CompactOffset(bytes, pin.Slot);
        int end = pin.Slot + 1 == count ? bytes.Length : CompactOffset(bytes, pin.Slot + 1);
        var record = bytes[start..end];
        int offset = 0;
        ulong tag = PortableVectorClock.ReadVar(record, ref offset);
        int kind = (int)(tag & 3);
        ulong heightValue = tag >> 2;
        if (heightValue > 64 || kind == 3 || (kind == 0 && heightValue != 0) || (kind == 2 && heightValue == 0))
            throw new InvalidDataException("Invalid compact causal region.");
        int height = (int)heightValue;
        ulong origin = 0, counter = 0;
        if (kind != 0 && height != 64)
        {
            ulong unit = PortableVectorClock.ReadVar(record, ref offset);
            if (unit > (ulong.MaxValue >> height))
                throw new InvalidDataException("Overflowing compact causal origin.");
            origin = unit << height;
        }
        PublicPagePin? left = null, right = null;
        if (kind == 1)
        {
            counter = PortableVectorClock.ReadVar(record, ref offset);
            if (counter == 0) throw new InvalidDataException("Zero compact causal counter.");
        }
        else if (kind == 2)
        {
            left = ReadCompactLocation(bytes, record, pin, count, ref offset);
            right = ReadCompactLocation(bytes, record, pin, count, ref offset);
        }
        if (offset != record.Length) throw new InvalidDataException("Trailing compact causal record bytes.");
        return new((byte)kind, height, origin, counter, left, right);
    }
}
