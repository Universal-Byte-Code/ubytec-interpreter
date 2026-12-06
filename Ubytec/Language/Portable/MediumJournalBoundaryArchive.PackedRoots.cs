using System.Buffers.Binary;
using System.Numerics;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP1: authenticated VBP0 source anchor, u32 dictionary count,
    // u8 lane width, dictionary (u16 extent, digest), then one contiguous
    // little-endian bit integer of page-index/slot lanes. As in UVC1,
    // width is selected analytically and padding must be zero.
    private const int PackedRootHeader = HeaderBytes + 5, RootDictionaryRecord = 34;

    private static int RootBits(int dictionaryCount) =>
        6 + (dictionaryCount <= 1 ? 0 : BitOperations.Log2((uint)(dictionaryCount - 1)) + 1);

    internal static byte[] EncodePackedRoots(ReadOnlySpan<byte> anchor,
        ReadOnlySpan<PortableCausalBoundary.PublicPagePin> pins)
    {
        if (anchor.Length != HeaderBytes || pins.IsEmpty)
            throw new ArgumentException("Invalid packed root input.");
        var dictionary = new List<(int Length, string Digest)>();
        var indices = new Dictionary<(int Length, string Digest), int>();
        var values = new ulong[pins.Length];
        for (int i = 0; i < pins.Length; i++)
        {
            var pin = pins[i];
            if (pin.Page.Kind != JournalStorageKind.Public || pin.Page.Length <= 24 ||
                pin.Page.Length > 4024 || pin.Slot < 0 || pin.Slot >= PortableCausalBoundary.RegionsPerPage)
                throw new InvalidDataException("Invalid packed root pin.");
            var key = (pin.Page.Length, pin.Page.Digest);
            if (!indices.TryGetValue(key, out int index))
            {
                index = dictionary.Count;
                dictionary.Add(key);
                indices.Add(key, index);
            }
            values[i] = ((ulong)index << 6) | (uint)pin.Slot;
        }
        int bits = RootBits(dictionary.Count);
        int start = checked(PackedRootHeader + dictionary.Count * RootDictionaryRecord);
        int payloadBytes = checked((int)(((long)pins.Length * bits + 7) / 8));
        var result = new byte[checked(start + payloadBytes)];
        anchor.CopyTo(result);
        "VBP1"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(HeaderBytes), dictionary.Count);
        result[HeaderBytes + 4] = (byte)bits;
        for (int i = 0; i < dictionary.Count; i++)
        {
            var entry = result.AsSpan(PackedRootHeader + i * RootDictionaryRecord, RootDictionaryRecord);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, checked((ushort)dictionary[i].Length));
            Convert.FromHexString(dictionary[i].Digest).CopyTo(entry[2..]);
        }
        for (int i = 0; i < values.Length; i++)
            CausalPackedBits.Write(result.AsSpan(start), (ulong)i * (uint)bits, bits, values[i]);
        return result;
    }

    private static void ValidatePackedRoots(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (bytes.Length < PackedRootHeader || count == 0)
            throw new InvalidDataException("Invalid packed root table.");
        int dictionary = BinaryPrimitives.ReadInt32LittleEndian(bytes[HeaderBytes..]);
        int bits = bytes[HeaderBytes + 4];
        if (dictionary <= 0 || (ulong)dictionary > count || bits != RootBits(dictionary))
            throw new InvalidDataException("Invalid packed root dictionary or width.");
        UInt128 extent = (uint)PackedRootHeader + (UInt128)(uint)dictionary * RootDictionaryRecord
            + ((UInt128)count * (uint)bits + 7) / 8;
        if (extent != (uint)bytes.Length)
            throw new InvalidDataException("Invalid packed root extent.");
        int remainder = (int)(((UInt128)count * (uint)bits) % 8);
        if (remainder != 0 && (bytes[^1] >> remainder) != 0)
            throw new InvalidDataException("Nonzero packed root padding.");
    }

    private static PortableCausalBoundary.PublicPagePin ReadPackedRoot(ReadOnlySpan<byte> bytes, ulong index)
    {
        int dictionary = BinaryPrimitives.ReadInt32LittleEndian(bytes[HeaderBytes..]);
        int bits = bytes[HeaderBytes + 4];
        int start = checked(PackedRootHeader + dictionary * RootDictionaryRecord);
        ulong value = CausalPackedBits.Read(bytes[start..], checked(index * (uint)bits), bits);
        ulong entryIndex = value >> 6;
        int slot = (int)(value & 63);
        if (entryIndex >= (ulong)dictionary || slot >= PortableCausalBoundary.RegionsPerPage)
            throw new InvalidDataException("Invalid packed root reference.");
        var entry = bytes.Slice(PackedRootHeader + (int)entryIndex * RootDictionaryRecord, RootDictionaryRecord);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(entry);
        if (length <= 24 || length > 4024)
            throw new InvalidDataException("Invalid packed root page extent.");
        return new(new JournalStorageReference(JournalStorageKind.Public, length,
            Convert.ToHexString(entry[2..])), slot);
    }
}
