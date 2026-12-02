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
        byte[]? geometryCandidate = null;
        if (enableGeometry)
        {
            byte[]? encoded = SelectGeometry(anchor, roots);
            // Conservative table lower bound; geometric encodings need
            // no extra pages. No speculative physical writes.
            long lower = Math.Min(HeaderBytes + (long)roots.Length * PinBytes,
                PackedRootHeader + RootDictionaryRecord + ((long)roots.Length * 6 + 7) / 8);
            lower = Math.Min(lower, HeaderBytes + FullRootRecord + (long)roots.Length * 4);
            if (encoded is not null && encoded.Length < lower) return encoded;
            geometryCandidate = encoded;
        }
        var probe = BeginSelection();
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

        EndSelection(SelectionStage.Deltas, probe, HeaderBytes + roots.Length * OffsetBytes + recordBytes);
        MetaRootPlan? meta = null;
        ClusterRootPlan? clustered = null;
        HierarchyRootPlan? hierarchy = null;
        long incumbent = geometryCandidate?.Length ?? long.MaxValue;
        if (enableMetaRoots)
        {
            if (CanBeat(SelectionStage.Meta, MetaTableLowerBound(roots.Length), incumbent))
            {
                probe = BeginSelection();
                meta = PlanMetaRoot(roots, deltas, writer.EstimateUnstoredRegions);
                EndSelection(SelectionStage.Meta, probe, meta?.TableBytes);
            }
            // Clusters can be an intermediate for hierarchy even when
            // their own table cannot beat the page-free incumbent.
            long clusterBound = ClusterTableLowerBound(roots.Length);
            if (enableHierarchy) clusterBound = Math.Min(clusterBound, HierarchyTableLowerBound(roots.Length));
            if (CanBeat(SelectionStage.Clusters, clusterBound, incumbent))
            {
                probe = BeginSelection();
                clustered = PlanClusterRoots(roots, deltas, writer.EstimateUnstoredRegions, meta);
                EndSelection(SelectionStage.Clusters, probe, clustered?.TableBytes);
            }
            if (clustered is not null && enableHierarchy &&
                CanBeat(SelectionStage.Hierarchy, HierarchyTableLowerBound(roots.Length), incumbent))
            {
                probe = BeginSelection();
                hierarchy = PlanHierarchy(clustered, writer.EstimateUnstoredRegions);
                EndSelection(SelectionStage.Hierarchy, probe, hierarchy?.TableBytes);
            }
        }

        bool directCanBeat = CanBeat(SelectionStage.Preview,
            DirectTableLowerBound(roots.Length, deltaCount, recordBytes), incumbent);
        if (!directCanBeat && meta is null && clustered is null && hierarchy is null)
            return geometryCandidate!;

        var fullRoots = full.ToArray();
        // Compare shortlisted candidates with exact generated page
        // bytes. Avoid preview overhead when there is no competitor.
        // Every prepared candidate shares the same writer revision.
        if (geometryCandidate is not null || meta is not null || clustered is not null)
        {
            probe = BeginSelection();
            var prepared = directCanBeat ? writer.PrepareClassifiedPublicBatch(fullRoots) : null;
            if (prepared is not null || !directCanBeat)
            {
                byte[] best = geometryCandidate ?? EncodeDirectTable(anchor, roots.Length, deltas,
                    deltaCount, recordBytes, prepared!.Pins);
                PortableCausalBoundary.PublicPageWriter.PreparedBatch? bestPages =
                    geometryCandidate is null ? prepared : null;
                long bestCost = best.Length + (bestPages?.EncodedBytes ?? 0);
                if (geometryCandidate is not null && prepared is not null)
                {
                    byte[] direct = EncodeDirectTable(anchor, roots.Length, deltas, deltaCount, recordBytes, prepared.Pins);
                    long directCost = direct.Length + prepared.EncodedBytes;
                    if (directCost < bestCost)
                    { best = direct; bestPages = prepared; bestCost = directCost; }
                }
                // Ref-like anchor cannot be captured by a local function.
                // All candidates use the same source anchor snapshot.
                byte[] savedAnchor = anchor.ToArray();
                void Consider(int tableBytes, PortableCausalBoundary[] bases,
                    Func<PortableCausalBoundary.PublicPagePin[], byte[]> encode)
                {
                    if (tableBytes >= bestCost)
                    { Selection?.Prune(SelectionStage.Preview); return; }
                    var candidate = writer.PrepareClassifiedPublicBatch(bases);
                    if (candidate is null) return;
                    byte[] table = encode(candidate.Pins);
                    long cost = table.Length + candidate.EncodedBytes;
                    if (cost >= bestCost) return;
                    best = table; bestPages = candidate; bestCost = cost;
                }
                if (meta is not null)
                    Consider(meta.TableBytes, [meta.Basis], pins => EncodeMetaTable(savedAnchor, pins[0], meta));
                if (clustered is not null)
                    Consider(clustered.TableBytes, clustered.Bases, pins => EncodeClusterTable(savedAnchor, pins, clustered));
                if (hierarchy is not null)
                    Consider(hierarchy.TableBytes, [hierarchy.Basis], pins => EncodeHierarchyTable(savedAnchor, pins[0], hierarchy));
                EndSelection(SelectionStage.Preview, probe, best.Length);
                if (bestPages is not null)
                {
                    probe = BeginSelection();
                    writer.PublishPrepared(bestPages);
                    EndSelection(SelectionStage.PageWrite, probe, checked((int)bestPages.EncodedBytes));
                }
                return best;
            }
            EndSelection(SelectionStage.Preview, probe, null);
        }

        // If preview exceeds its optional budget, retain the previous
        // streaming path and heuristic preference. Never reject history.
        probe = BeginSelection();
        if (hierarchy is not null)
        {
            var result = EncodeHierarchyTable(anchor, hierarchy);
            EndSelection(SelectionStage.PageWrite, probe, result.Length);
            return result;
        }
        if (clustered is not null)
        {
            var result = EncodeClusterTable(anchor, clustered);
            EndSelection(SelectionStage.PageWrite, probe, result.Length);
            return result;
        }
        if (meta is not null)
        {
            var result = EncodeMetaTable(anchor, meta);
            EndSelection(SelectionStage.PageWrite, probe, result.Length);
            return result;
        }
        var pins = writer.StoreClassifiedPublicBatch(fullRoots);
        EndSelection(SelectionStage.PageWrite, probe, 0);
        return EncodeDirectTable(anchor, roots.Length, deltas, deltaCount, recordBytes, pins);
    }

    private static byte[] EncodeDirectTable(ReadOnlySpan<byte> anchor, int count,
        RootDeltaChoice?[] deltas, int deltaCount, int recordBytes, PortableCausalBoundary.PublicPagePin[] pins)
    {
        if (deltaCount == 0)
        {
            var fixedTable = new byte[checked(HeaderBytes + count * PinBytes)];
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

        var table = new byte[checked(HeaderBytes + count * OffsetBytes + recordBytes)];
        anchor.CopyTo(table);
        "VBP3"u8.CopyTo(table);
        int start = HeaderBytes + count * OffsetBytes, offset = 0, fullIndex = 0;
        for (int i = 0; i < count; ++i)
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
