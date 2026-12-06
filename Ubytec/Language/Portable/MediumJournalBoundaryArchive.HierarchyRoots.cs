using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP6: authenticated source anchor, one superroot pin, u8 cluster
    // count, fixed-size directory of cluster-overlay offsets, cluster
    // overlays, then the ordinary VBP5 per-event offsets and payloads.
    // Exactly one physical root plus two independent monotone overlays.
    // No recursive lookup, no reconstruction of unrelated cluster roots.
    private const int HierarchyHeader = HeaderBytes + FullRootRecord + 1;

    internal sealed record HierarchyRootPlan(PortableCausalBoundary Basis,
        byte[][] ClusterPayloads, ClusterRootPlan Clusters, int TableBytes, int AdditionalRegions);

    internal static HierarchyRootPlan? PlanHierarchy(ClusterRootPlan clusters,
        Func<IEnumerable<PortableCausalBoundary>, int?> estimate)
    {
        if (clusters.Bases.Length < 2 || clusters.Bases.Length > ClusterLimit) return null;
        var basis = clusters.Bases[0];
        for (int i = 1; i < clusters.Bases.Length; ++i) basis = basis.Meet(clusters.Bases[i]);
        var payloads = new byte[clusters.Bases.Length][];
        int bytes = checked(HierarchyHeader + (payloads.Length + 1) * OffsetBytes +
            clusters.Payloads.Length * (OffsetBytes + 1));
        for (int i = 0; i < payloads.Length; ++i)
        {
            if (clusters.Bases[i].TryRegionDelta(basis) is not { } changes ||
                changes.Any(p => p.Counter == 0)) return null;
            payloads[i] = PortableCausalBoundary.EncodeRegionDelta(changes);
            if (payloads[i].Length >= FullRootRecord) return null;
            bytes = checked(bytes + payloads[i].Length);
        }
        foreach (var payload in clusters.Payloads) bytes = checked(bytes + payload.Length);
        if (bytes > HeaderBytes + (long)clusters.Payloads.Length * PinBytes) return null;
        int? regions = estimate(new[] { basis });
        // Extra overlay work must buy a strict estimated storage saving.
        // Require non-increasing region count and charge four bytes per
        // cluster as an initial indirection penalty (not measured latency).
        if (regions is not int m || m > clusters.AdditionalRegions ||
            (long)bytes + 8L * m + 4L * payloads.Length >=
            (long)clusters.TableBytes + 8L * clusters.AdditionalRegions) return null;
        return new(basis, payloads, clusters, bytes, m);
    }

    private byte[] EncodeHierarchyTable(ReadOnlySpan<byte> anchor, HierarchyRootPlan plan) =>
        EncodeHierarchyTable(anchor, writer.StoreClassifiedPublic(plan.Basis), plan);

    internal static byte[] EncodeHierarchyTable(ReadOnlySpan<byte> anchor,
        PortableCausalBoundary.PublicPagePin pin, HierarchyRootPlan plan)
    {
        var table = new byte[plan.TableBytes];
        anchor.CopyTo(table);
        "VBP6"u8.CopyTo(table);
        var record = table.AsSpan(HeaderBytes, FullRootRecord);
        record[0] = FullRoot;
        BinaryPrimitives.WriteUInt16LittleEndian(record[1..], checked((ushort)pin.Page.Length));
        record[3] = checked((byte)pin.Slot);
        Convert.FromHexString(pin.Page.Digest).CopyTo(record[4..]);
        int count = plan.ClusterPayloads.Length;
        table[HeaderBytes + FullRootRecord] = checked((byte)count);
        int start = HierarchyHeader + (count + 1) * OffsetBytes, offset = 0;
        for (int i = 0; i < count; ++i)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(HierarchyHeader + i * OffsetBytes), offset);
            plan.ClusterPayloads[i].CopyTo(table.AsSpan(start + offset));
            offset += plan.ClusterPayloads[i].Length;
        }
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(HierarchyHeader + count * OffsetBytes), offset);
        int offsets = start + offset;
        start = offsets + plan.Clusters.Payloads.Length * OffsetBytes;
        offset = 0;
        for (int i = 0; i < plan.Clusters.Payloads.Length; ++i)
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(offsets + i * OffsetBytes), offset);
            table[start + offset++] = plan.Clusters.Membership[i];
            plan.Clusters.Payloads[i].CopyTo(table.AsSpan(start + offset));
            offset += plan.Clusters.Payloads[i].Length;
        }
        if (start + offset != table.Length) throw new InvalidOperationException("Invalid causal hierarchy plan.");
        return table;
    }

    private static (int Clusters, int ClusterStart, int Offsets, int Start) HierarchyExtent(
        ReadOnlySpan<byte> bytes, ulong count)
    {
        if (bytes.Length < HierarchyHeader || count == 0) throw new InvalidDataException("Truncated hierarchy table.");
        int clusters = bytes[HeaderBytes + FullRootRecord];
        int clusterStart = HierarchyHeader + (clusters + 1) * OffsetBytes;
        if (clusters < 2 || clusters > ClusterLimit || (ulong)clusters > count || clusterStart > bytes.Length)
            throw new InvalidDataException("Invalid hierarchy cluster count.");
        int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[(HierarchyHeader + clusters * OffsetBytes)..]);
        if (size < clusters || size > clusters * (FullRootRecord - 1) || size > bytes.Length - clusterStart)
            throw new InvalidDataException("Invalid hierarchy overlay extent.");
        int offsets = clusterStart + size;
        if (count > (ulong)(bytes.Length - offsets) / (OffsetBytes + 2))
            throw new InvalidDataException("Invalid hierarchy root extent.");
        return (clusters, clusterStart, offsets, checked(offsets + (int)count * OffsetBytes));
    }

    private static PortableCausalBoundary.RegionPatch[] ReadHierarchyOverlay(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length >= FullRootRecord)
            throw new InvalidDataException("Invalid hierarchy patch extent.");
        var patches = PortableCausalBoundary.DecodeRegionDelta(bytes);
        foreach (var patch in patches)
            if (patch.Counter == 0) throw new InvalidDataException("Invalid zero hierarchy uplift.");
        return patches;
    }

    private static void ValidateHierarchyTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        var extent = HierarchyExtent(bytes, count);
        _ = ReadFullRoot(bytes.Slice(HeaderBytes, FullRootRecord));
        if (BinaryPrimitives.ReadInt32LittleEndian(bytes[HierarchyHeader..]) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[extent.Offsets..]) != 0)
            throw new InvalidDataException("Invalid first hierarchy offset.");
        // Check the small cluster directory without decoding unrelated patches.
        int last = 0;
        for (int i = 1; i <= extent.Clusters; ++i)
        {
            int end = BinaryPrimitives.ReadInt32LittleEndian(bytes[(HierarchyHeader + i * OffsetBytes)..]);
            if (end <= last || end > extent.Offsets - extent.ClusterStart || end - last >= FullRootRecord)
                throw new InvalidDataException("Invalid hierarchy cluster record.");
            last = end;
        }
    }

    private static RootRecipe ReadHierarchyRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        var extent = HierarchyExtent(bytes, count);
        if (index >= count) throw new InvalidDataException("Invalid hierarchy ordinal.");
        int slot = checked(extent.Offsets + (int)index * OffsetBytes);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[slot..]);
        int end = index == count - 1 ? bytes.Length - extent.Start :
            BinaryPrimitives.ReadInt32LittleEndian(bytes[(slot + OffsetBytes)..]);
        if (offset < 0 || end <= offset || end > bytes.Length - extent.Start ||
            end - offset < 2 || end - offset >= FullRootRecord)
            throw new InvalidDataException("Invalid hierarchy event overlay.");
        var record = bytes.Slice(extent.Start + offset, end - offset);
        int cluster = record[0];
        if (cluster >= extent.Clusters) throw new InvalidDataException("Invalid hierarchy cluster membership.");
        int clusterSlot = HierarchyHeader + cluster * OffsetBytes;
        int first = BinaryPrimitives.ReadInt32LittleEndian(bytes[clusterSlot..]);
        int last = BinaryPrimitives.ReadInt32LittleEndian(bytes[(clusterSlot + OffsetBytes)..]);
        if (first < 0 || last <= first || last > extent.Offsets - extent.ClusterStart)
            throw new InvalidDataException("Invalid selected hierarchy cluster.");
        var common = ReadHierarchyOverlay(bytes.Slice(extent.ClusterStart + first, last - first));
        var patches = ReadHierarchyOverlay(record[1..]);
        return new(ReadFullRoot(bytes.Slice(HeaderBytes, FullRootRecord)), patches, true, common);
    }

    internal static PortableCausalBoundary RestoreHierarchyRoot(IJournalBlockStore pages, Guid session,
        ReadOnlySpan<byte> table, ulong count, ulong index)
    {
        ValidateHierarchyTable(table, count);
        var recipe = ReadHierarchyRoot(table, count, index);
        return recipe.Apply(PortableCausalBoundary.RestoreClassifiedPublicPages(pages, session, recipe.Basis!));
    }

    internal static ulong ReadHierarchyCounter(IJournalBlockStore pages, Guid session,
        ReadOnlySpan<byte> table, ulong count, ulong index, ulong dimension)
    {
        ValidateHierarchyTable(table, count);
        var recipe = ReadHierarchyRoot(table, count, index);
        return recipe.Counter(PortableCausalBoundary.ReadClassifiedPublicPageCounter(pages, session,
            recipe.Basis!, dimension), dimension);
    }
}
