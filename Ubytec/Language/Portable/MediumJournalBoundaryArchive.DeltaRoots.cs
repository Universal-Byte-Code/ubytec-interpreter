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
    // VBP3 encodes a backward distance to a FULL root in the same table.
    // The search horizon and candidate count bound encoding work, not
    // history size. Decoding always follows exactly one anchor reference.
    private const int AnchorHorizon = 32, AnchorCandidates = 4;
    internal sealed record RootDeltaChoice(int Distance, byte[] Payload, int PatchCount);

    internal static RootDeltaChoice?[] PlanRootDeltas(PortableCausalBoundary[] roots)
    {
        var choices = new RootDeltaChoice?[roots.Length];
        // Ring of recent full roots, newest first. Delta roots never enter
        // this ring, so a decoder cannot encounter a chain of patches.
        var anchors = new int[AnchorCandidates];
        int available = 0;
        for (int i = 0; i < roots.Length; ++i)
        {
            RootDeltaChoice? best = null;
            for (int j = 0; j < available; ++j)
            {
                int distance = i - anchors[j];
                if (distance > AnchorHorizon) break;
                if (roots[i].TryRegionDelta(roots[anchors[j]]) is not { } changes) continue;
                byte[] payload = PortableCausalBoundary.EncodeRegionDelta(changes);
                if (payload.Length + 2 >= FullRootRecord) continue;
                // Prefer fewer bytes, then fewer region applications,
                // then the most recent anchor (stable deterministic ties).
                if (best is null || payload.Length < best.Payload.Length ||
                    (payload.Length == best.Payload.Length && changes.Length < best.PatchCount))
                    best = new(distance, payload, changes.Length);
                if (payload.Length == 1) break; // exact equality
            }
            choices[i] = best;
            if (best is null)
            {
                for (int j = Math.Min(available, AnchorCandidates - 1); j > 0; --j)
                    anchors[j] = anchors[j - 1];
                anchors[0] = i;
                available = Math.Min(available + 1, AnchorCandidates);
            }
        }
        return choices;
    }

    private sealed record RootRecipe(PortableCausalBoundary.PublicPagePin? Basis,
        PortableCausalBoundary.RegionPatch[]? Patches, bool Monotone = false,
        PortableCausalBoundary.RegionPatch[]? CommonPatches = null,
        PortableCausalBoundary.UniformInterval? Geometry = null,
        PortableCausalBoundary.UniformInterval[]? Strips = null, LatticeRow? Lattice = null)
    {
        internal PortableCausalBoundary Apply(PortableCausalBoundary baseline)
        {
            if (CommonPatches is { } common) baseline = baseline.ApplyMetaDelta(common);
            return Patches is null ? baseline : Monotone ? baseline.ApplyMetaDelta(Patches) : baseline.ApplyRegionDelta(Patches);
        }

        internal ulong Counter(ulong baseline, ulong dimension)
        {
            if (CommonPatches is { } common &&
                PortableCausalBoundary.TryPatchedCounter(common, dimension, out ulong value))
                baseline = Math.Max(baseline, value);
            return Patches is { } patches && PortableCausalBoundary.TryPatchedCounter(patches, dimension, out ulong counter)
                ? (Monotone ? Math.Max(baseline, counter) : counter) : baseline;
        }
    }

    private byte[] EncodeRootTable(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots)
    {
        if (enableGeometry)
        {
            byte[]? encoded = FitAffineSurface(roots) is { } geometry
                ? EncodeAffineTable(anchor, geometry)
                : FitAffineStrips(roots) is { } strips ? EncodeStripTable(anchor, strips) : null;
            if (encoded is null)
            {
                encoded = FitLatticeTable(anchor, roots);
                // A short affine lattice candidate already describes the
                // entire table; only search mixed phases otherwise.
                if (encoded is null) encoded = FitLatticePeriodicTable(anchor, roots);
                var periodic = FitPeriodicTable(anchor, roots);
                if (periodic is not null && (encoded is null || periodic.Length < encoded.Length))
                    encoded = periodic;
                // Compare exact transformed and piecewise candidate sizes.
                var piece = FitPiecewiseTable(anchor, roots);
                if (piece is not null && (encoded is null || piece.Length < encoded.Length))
                    encoded = piece;
                // Residual fitting creates temporary radix trees. Do not
                // spend this work if a short exact periodic fit exists.
                if (encoded is null || !(encoded.AsSpan(0, 4).SequenceEqual("VBPB"u8) ||
                    encoded.AsSpan(0, 4).SequenceEqual("VBPC"u8) ||
                    encoded.AsSpan(0, 4).SequenceEqual("VBPD"u8)))
                {
                    var residual = FitResidualTable(anchor, roots);
                    if (residual is not null && (encoded is null || residual.Length < encoded.Length))
                        encoded = residual;
                }
            }
            // Conservative table lower bound; geometric encodings need
            // no extra pages. No speculative physical writes.
            long lower = Math.Min(HeaderBytes + (long)roots.Length * PinBytes,
                PackedRootHeader + RootDictionaryRecord + ((long)roots.Length * 6 + 7) / 8);
            lower = Math.Min(lower, HeaderBytes + FullRootRecord + (long)roots.Length * 4);
            if (encoded is not null && encoded.Length < lower) return encoded;
        }
        var deltas = PlanRootDeltas(roots);
        var full = new List<PortableCausalBoundary>();
        int deltaCount = 0;
        int recordBytes = 0;
        for (int i = 0; i < roots.Length; ++i)
        {
            if (deltas[i] is { } choice)
            {
                ++deltaCount;
                recordBytes = checked(recordBytes + choice.Payload.Length + 2);
            }
            else
            {
                full.Add(roots[i]);
                recordBytes = checked(recordBytes + FullRootRecord);
            }
        }

        if (enableMetaRoots)
        {
            var meta = PlanMetaRoot(roots, deltas, writer.EstimateUnstoredRegions);
            if (PlanClusterRoots(roots, deltas, writer.EstimateUnstoredRegions, meta) is { } clustered)
            {
                if (enableHierarchy && PlanHierarchy(clustered, writer.EstimateUnstoredRegions) is { } hierarchy)
                    return EncodeHierarchyTable(anchor, hierarchy);
                return EncodeClusterTable(anchor, clustered);
            }
            if (meta is not null) return EncodeMetaTable(anchor, meta);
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
        "VBP3"u8.CopyTo(table);
        int start = HeaderBytes + roots.Length * OffsetBytes, offset = 0, fullIndex = 0;
        for (int i = 0; i < roots.Length; ++i)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(HeaderBytes + i * OffsetBytes), offset);
            if (deltas[i] is { } delta)
            {
                table[start + offset++] = DeltaRoot;
                table[start + offset++] = checked((byte)delta.Distance);
                delta.Payload.CopyTo(table.AsSpan(start + offset));
                offset += delta.Payload.Length;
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
        if (record[0] != DeltaRoot || record.Length >= FullRootRecord)
            throw new InvalidDataException("Invalid causal root delta.");
        ulong distance;
        int payload;
        if (bytes[..4].SequenceEqual("VBP3"u8))
        {
            if (record.Length < 3 || record[1] == 0 || record[1] > AnchorHorizon ||
                (ulong)record[1] > index)
                throw new InvalidDataException("Invalid causal delta anchor distance.");
            distance = record[1];
            payload = 2;
        }
        else
        {
            distance = index % RootGroup;
            if (distance == 0) throw new InvalidDataException("Missing fixed group anchor.");
            payload = 1;
        }
        var basis = ReadFullRoot(DeltaRootRecord(bytes, count, index - distance));
        return new(basis, PortableCausalBoundary.DecodeRegionDelta(record[payload..]));
    }
}
