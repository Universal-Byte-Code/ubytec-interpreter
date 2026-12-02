using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP2: same authenticated source anchor, u32 relative record offsets,
    // then one record per ordinal. Groups of eight start with a full pin.
    // Other records are independently either full pins or disjoint region
    // assignments against that group's anchor, never against another delta.
    private const int RootGroup = 8, FullRootRecord = 36, OffsetBytes = 4;
    private const byte FullRoot = 0, DeltaRoot = 1;

    private sealed record RootRecipe(PortableCausalBoundary.PublicPagePin Basis,
        PortableCausalBoundary.RegionPatch[]? Patches)
    {
        internal PortableCausalBoundary Apply(PortableCausalBoundary baseline) =>
            Patches is null ? baseline : baseline.ApplyRegionDelta(Patches);
    }

    private byte[] EncodeRootTable(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots)
    {
        var deltas = new byte[]?[roots.Length];
        var full = new List<PortableCausalBoundary>();
        int deltaCount = 0;
        int recordBytes = 0;
        for (int i = 0; i < roots.Length; ++i)
        {
            if (i % RootGroup != 0 &&
                roots[i].TryRegionDelta(roots[i - i % RootGroup]) is { } changes)
            {
                byte[] encoded = PortableCausalBoundary.EncodeRegionDelta(changes);
                if (encoded.Length + 1 < FullRootRecord)
                {
                    deltas[i] = encoded;
                    ++deltaCount;
                    recordBytes = checked(recordBytes + encoded.Length + 1);
                    continue;
                }
            }
            full.Add(roots[i]);
            recordBytes = checked(recordBytes + FullRootRecord);
        }

        // Crucially, do not persist the full trees of roots represented
        // by patches. The fixed representation is the admission bound:
        // four offset bytes plus at most 36 bytes for each record.
        var pins = writer.StoreClassifiedPublicBatch(full.ToArray());
        if (deltaCount == 0)
        {
            var fixedTable = new byte[checked(HeaderBytes + roots.Length * PinBytes)];
            anchor.CopyTo(fixedTable);
            for (int i = 0; i < pins.Length; ++i)
            {
                var record = fixedTable.AsSpan(HeaderBytes + i * PinBytes, PinBytes);
                BinaryPrimitives.WriteInt32LittleEndian(record, pins[i].Page.Length);
                BinaryPrimitives.WriteInt32LittleEndian(record[4..], pins[i].Slot);
                Convert.FromHexString(pins[i].Page.Digest).CopyTo(record[8..]);
            }
            byte[] packed = EncodePackedRoots(anchor, pins);
            return packed.Length < fixedTable.Length ? packed : fixedTable;
        }

        var table = new byte[checked(HeaderBytes + roots.Length * OffsetBytes + recordBytes)];
        anchor.CopyTo(table);
        "VBP2"u8.CopyTo(table);
        int start = HeaderBytes + roots.Length * OffsetBytes, offset = 0, fullIndex = 0;
        for (int i = 0; i < roots.Length; ++i)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(HeaderBytes + i * OffsetBytes), offset);
            if (deltas[i] is { } delta)
            {
                table[start + offset++] = DeltaRoot;
                delta.CopyTo(table.AsSpan(start + offset));
                offset += delta.Length;
            }
            else
            {
                var pin = pins[fullIndex++];
                var record = table.AsSpan(start + offset, FullRootRecord);
                record[0] = FullRoot;
                BinaryPrimitives.WriteUInt16LittleEndian(record[1..], checked((ushort)pin.Page.Length));
                record[3] = checked((byte)pin.Slot);
                Convert.FromHexString(pin.Page.Digest).CopyTo(record[4..]);
                offset += FullRootRecord;
            }
        }
        return table;
    }

    private static int RootRecordsStart(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count == 0 || count > (ulong)(bytes.Length - HeaderBytes) / (OffsetBytes + 1))
            throw new InvalidDataException("Invalid causal delta root count.");
        return checked(HeaderBytes + (int)count * OffsetBytes);
    }

    private static void ValidateDeltaRootTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        int start = RootRecordsStart(bytes, count);
        if (BinaryPrimitives.ReadInt32LittleEndian(bytes[HeaderBytes..]) != 0 ||
            bytes.Length - start < FullRootRecord || bytes[start] != FullRoot)
            throw new InvalidDataException("Missing causal root anchor.");
    }

    private static ReadOnlySpan<byte> DeltaRootRecord(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        int start = RootRecordsStart(bytes, count);
        if (index >= count) throw new InvalidDataException("Invalid causal root ordinal.");
        int slot = checked(HeaderBytes + (int)index * OffsetBytes);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[slot..]);
        int end = index == count - 1 ? bytes.Length - start :
            BinaryPrimitives.ReadInt32LittleEndian(bytes[(slot + OffsetBytes)..]);
        if (offset < 0 || end <= offset || end > bytes.Length - start || end - offset > FullRootRecord)
            throw new InvalidDataException("Invalid causal delta root record extent.");
        return bytes.Slice(start + offset, end - offset);
    }

    private static PortableCausalBoundary.PublicPagePin ReadFullRoot(ReadOnlySpan<byte> record)
    {
        if (record.Length != FullRootRecord || record[0] != FullRoot)
            throw new InvalidDataException("Missing full causal delta root.");
        int length = BinaryPrimitives.ReadUInt16LittleEndian(record[1..]);
        int slot = record[3];
        if (length <= 24 || length > 4024 || slot >= PortableCausalBoundary.RegionsPerPage)
            throw new InvalidDataException("Invalid causal delta anchor pin.");
        return new(new JournalStorageReference(JournalStorageKind.Public, length,
            Convert.ToHexString(record[4..])), slot);
    }

    private static RootRecipe ReadDeltaRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        var record = DeltaRootRecord(bytes, count, index);
        if (record[0] == FullRoot) return new(ReadFullRoot(record), null);
        if (record[0] != DeltaRoot || index % RootGroup == 0 || record.Length >= FullRootRecord)
            throw new InvalidDataException("Invalid causal root delta.");
        var basis = ReadFullRoot(DeltaRootRecord(bytes, count, index - index % RootGroup));
        return new(basis, PortableCausalBoundary.DecodeRegionDelta(record[1..]));
    }
}
