using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP5: source anchor, u8 base count, full synthetic pins, u32 relative
    // offsets, then (u8 base index, exact monotone overlay) per ordinal.
    // Membership is independent of ordinal adjacency. Each query follows
    // exactly one full pin, never a synthetic-to-synthetic dependency.
    private const int ClusterHeader = HeaderBytes + 1;
    private const int ClusterLimit = 8, ClusterSearchRoots = 128;

    private sealed class RootCluster(PortableCausalBoundary basis, int first)
    {
        internal PortableCausalBoundary Basis = basis;
        internal readonly List<int> Members = [first];
        internal byte[][] Payloads = [new byte[] { 0 }];
        internal int PayloadBytes = 1;
    }

    internal sealed record ClusterRootPlan(PortableCausalBoundary[] Bases, byte[] Membership,
        byte[][] Payloads, int TableBytes, int AdditionalRegions);

    internal static ClusterRootPlan? PlanClusterRoots(PortableCausalBoundary[] roots,
        RootDeltaChoice?[] direct, Func<IEnumerable<PortableCausalBoundary>, int?> estimate,
        MetaRootPlan? single = null)
    {
        // This is an optional bounded encoder search. Larger tables keep
        // using existing encodings; no restriction on admitted history.
        if (roots.Length < 8 || roots.Length > ClusterSearchRoots || direct.Length != roots.Length) return null;
        var clusters = new List<RootCluster>();
        for (int i = 0; i < roots.Length; ++i)
        {
            RootCluster? best = null;
            PortableCausalBoundary? bestBasis = null;
            byte[][]? bestPayloads = null;
            int bestBytes = 0;
            long bestSaving = 0;
            foreach (var cluster in clusters)
            {
                var common = cluster.Basis.Meet(roots[i]);
                var encoded = new byte[cluster.Members.Count + 1][];
                int bytes = 0;
                int first = 0;
                if (ReferenceEquals(common, cluster.Basis))
                {
                    // The common base did not change: every admitted
                    // overlay is already exact. Only encode the new root.
                    cluster.Payloads.CopyTo(encoded, 0);
                    bytes = cluster.PayloadBytes;
                    first = cluster.Members.Count;
                }
                bool valid = true;
                for (int j = first; j < encoded.Length; ++j)
                {
                    int ordinal = j == cluster.Members.Count ? i : cluster.Members[j];
                    if (roots[ordinal].TryRegionDelta(common) is not { } changes ||
                        changes.Any(p => p.Counter == 0))
                    { valid = false; break; }
                    var payload = PortableCausalBoundary.EncodeRegionDelta(changes);
                    if (payload.Length + 1 >= FullRootRecord)
                    { valid = false; break; }
                    encoded[j] = payload;
                    bytes += payload.Length;
                }
                if (!valid) continue;
                // Compare replacing this base with the meet against
                // opening a new full base. Include marginal distinct
                // regions, not merely the overlay byte increase.
                int? separate = estimate(new[] { cluster.Basis, roots[i] });
                int? combined = estimate(new[] { common });
                if (separate is not int separateRegions || combined is not int combinedRegions) continue;
                long saving = FullRootRecord + 1L - (bytes - cluster.PayloadBytes)
                    + 8L * (separateRegions - combinedRegions);
                if (saving <= bestSaving) continue;
                best = cluster; bestBasis = common; bestPayloads = encoded;
                bestBytes = bytes; bestSaving = saving;
            }
            if (best is null)
            {
                if (clusters.Count == ClusterLimit) return null;
                clusters.Add(new(roots[i], i));
            }
            else
            {
                best.Basis = bestBasis!;
                best.Members.Add(i);
                best.Payloads = bestPayloads!;
                best.PayloadBytes = bestBytes;
            }
        }
        if (clusters.Count < 2) return null;

        var bases = clusters.Select(c => c.Basis).ToArray();
        var membership = new byte[roots.Length];
        var payloads = new byte[roots.Length][];
        int tableBytes = checked(ClusterHeader + clusters.Count * FullRootRecord +
            roots.Length * (OffsetBytes + 1));
        for (int i = 0; i < clusters.Count; ++i)
        {
            var cluster = clusters[i];
            for (int j = 0; j < cluster.Members.Count; ++j)
            {
                int ordinal = cluster.Members[j];
                membership[ordinal] = (byte)i;
                payloads[ordinal] = cluster.Payloads[j];
                tableBytes = checked(tableBytes + payloads[ordinal].Length);
            }
        }
        if (tableBytes > HeaderBytes + (long)roots.Length * PinBytes) return null;
        var directFull = new List<PortableCausalBoundary>();
        int directBytes = checked(HeaderBytes + roots.Length * OffsetBytes);
        bool hasDelta = false;
        for (int i = 0; i < roots.Length; ++i)
        {
            if (direct[i] is { } choice)
            {
                hasDelta = true;
                directBytes += 2 + choice.Payload.Length;
            }
            else
            {
                directFull.Add(roots[i]);
                directBytes += FullRootRecord;
            }
        }
        if (!hasDelta) directBytes = Math.Min(directBytes,
            PackedRootHeader + RootDictionaryRecord + (roots.Length * 6 + 7) / 8);
        int? newRegions = estimate(bases);
        int? directRegions = estimate(directFull);
        if (newRegions is not int m || directRegions is not int d || m > d ||
            (long)tableBytes + 8L * m >= (long)directBytes + 8L * d) return null;
        if (single is not null && (m > single.AdditionalRegions ||
            (long)tableBytes + 8L * m >= (long)single.TableBytes + 8L * single.AdditionalRegions)) return null;
        return new(bases, membership, payloads, tableBytes, m);
    }

    private byte[] EncodeClusterTable(ReadOnlySpan<byte> anchor, ClusterRootPlan plan) =>
        EncodeClusterTable(anchor, writer.StoreClassifiedPublicBatch(plan.Bases), plan);

    internal static byte[] EncodeClusterTable(ReadOnlySpan<byte> anchor,
        PortableCausalBoundary.PublicPagePin[] pins, ClusterRootPlan plan)
    {
        if (pins.Length != plan.Bases.Length || pins.Length < 2 || pins.Length > ClusterLimit)
            throw new ArgumentException("Invalid causal cluster plan.");
        var result = new byte[plan.TableBytes];
        anchor.CopyTo(result);
        "VBP5"u8.CopyTo(result);
        result[HeaderBytes] = (byte)pins.Length;
        for (int i = 0; i < pins.Length; ++i)
        {
            var pin = pins[i];
            var record = result.AsSpan(ClusterHeader + i * FullRootRecord, FullRootRecord);
            record[0] = FullRoot;
            BinaryPrimitives.WriteUInt16LittleEndian(record[1..], checked((ushort)pin.Page.Length));
            record[3] = checked((byte)pin.Slot);
            Convert.FromHexString(pin.Page.Digest).CopyTo(record[4..]);
        }
        int offsets = ClusterHeader + pins.Length * FullRootRecord;
        int start = offsets + plan.Payloads.Length * OffsetBytes, offset = 0;
        for (int i = 0; i < plan.Payloads.Length; ++i)
        {
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(offsets + i * OffsetBytes), offset);
            result[start + offset++] = plan.Membership[i];
            plan.Payloads[i].CopyTo(result.AsSpan(start + offset));
            offset += plan.Payloads[i].Length;
        }
        if (start + offset != result.Length) throw new InvalidOperationException("Invalid causal cluster extent.");
        return result;
    }

    private static (int Offsets, int Start, int Bases) ClusterExtent(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (bytes.Length < ClusterHeader || count == 0) throw new InvalidDataException("Truncated causal cluster table.");
        int bases = bytes[HeaderBytes];
        int offsets = ClusterHeader + bases * FullRootRecord;
        if (bases < 2 || bases > ClusterLimit || (ulong)bases > count ||
            offsets > bytes.Length || count > (ulong)(bytes.Length - offsets) / (OffsetBytes + 2))
            throw new InvalidDataException("Invalid causal cluster extent.");
        return (offsets, checked(offsets + (int)count * OffsetBytes), bases);
    }

    private static void ValidateClusterTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        var extent = ClusterExtent(bytes, count);
        if (BinaryPrimitives.ReadInt32LittleEndian(bytes[extent.Offsets..]) != 0)
            throw new InvalidDataException("Invalid first cluster offset.");
        for (int i = 0; i < extent.Bases; ++i)
            _ = ReadFullRoot(bytes.Slice(ClusterHeader + i * FullRootRecord, FullRootRecord));
    }

    private static RootRecipe ReadClusterRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        var extent = ClusterExtent(bytes, count);
        if (index >= count) throw new InvalidDataException("Invalid cluster ordinal.");
        int slot = checked(extent.Offsets + (int)index * OffsetBytes);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[slot..]);
        int end = index == count - 1 ? bytes.Length - extent.Start :
            BinaryPrimitives.ReadInt32LittleEndian(bytes[(slot + OffsetBytes)..]);
        if (offset < 0 || end <= offset || end > bytes.Length - extent.Start ||
            end - offset < 2 || end - offset >= FullRootRecord)
            throw new InvalidDataException("Invalid cluster overlay extent.");
        var record = bytes.Slice(extent.Start + offset, end - offset);
        int basis = record[0];
        if (basis >= extent.Bases) throw new InvalidDataException("Invalid cluster membership.");
        var patches = PortableCausalBoundary.DecodeRegionDelta(record[1..]);
        foreach (var patch in patches)
            if (patch.Counter == 0) throw new InvalidDataException("Invalid zero cluster uplift.");
        return new(ReadFullRoot(bytes.Slice(ClusterHeader + basis * FullRootRecord, FullRootRecord)), patches, true);
    }

    internal static PortableCausalBoundary RestoreClusterRoot(IJournalBlockStore pages, Guid session,
        ReadOnlySpan<byte> table, ulong count, ulong index)
    {
        ValidateClusterTable(table, count);
        var recipe = ReadClusterRoot(table, count, index);
        return recipe.Apply(PortableCausalBoundary.RestoreClassifiedPublicPages(pages, session, recipe.Basis!));
    }
}
