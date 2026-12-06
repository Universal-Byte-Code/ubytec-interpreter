using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP4: authenticated source anchor, one synthetic full page pin,
    // u32 relative offsets, then an exact monotone overlay for each root.
    // The metaroot is not a journal event and has no ordinal or authority.
    // Every logical root has exactly one physical anchor dependency.
    private const int MetaHeader = HeaderBytes + FullRootRecord;
    internal sealed record MetaRootPlan(PortableCausalBoundary Basis, byte[][] Payloads,
        int TableBytes, int AdditionalRegions, int DirectTableEstimate, int DirectRegions);

    internal static MetaRootPlan? PlanMetaRoot(PortableCausalBoundary[] roots,
        RootDeltaChoice?[] direct, Func<IEnumerable<PortableCausalBoundary>, int?> estimate)
    {
        if (roots.Length < 4 || direct.Length != roots.Length) return null;
        var basis = roots[0];
        for (int i = 1; i < roots.Length; ++i) basis = basis.Meet(roots[i]);
        var payloads = new byte[roots.Length][];
        int bytes = checked(MetaHeader + roots.Length * OffsetBytes);
        var full = new List<PortableCausalBoundary>();
        int directBytes = checked(HeaderBytes + roots.Length * OffsetBytes);
        bool hasDelta = false;
        for (int i = 0; i < roots.Length; ++i)
        {
            if (roots[i].TryRegionDelta(basis) is not { } changes) return null;
            foreach (var patch in changes)
                if (patch.Counter == 0) return null; // meet never requires erasure
            var encoded = PortableCausalBoundary.EncodeRegionDelta(changes);
            if (encoded.Length >= FullRootRecord) return null;
            payloads[i] = encoded;
            bytes = checked(bytes + encoded.Length);
            if (direct[i] is { } choice)
            {
                directBytes = checked(directBytes + 2 + choice.Payload.Length);
                hasDelta = true;
            }
            else
            {
                directBytes = checked(directBytes + FullRootRecord);
                full.Add(roots[i]);
            }
        }
        // Never exceed the existing per-batch admission bound.
        if (bytes > HeaderBytes + (long)roots.Length * PinBytes) return null;
        // For all-full tables, use the lower bound of VBP1 (one dictionary
        // entry, six bits per pin). Conservative, not an actual wire size.
        if (!hasDelta) directBytes = checked((int)Math.Min(directBytes,
            PackedRootHeader + RootDictionaryRecord + ((long)roots.Length * 6 + 7) / 8));
        int? metaRegions = estimate(new[] { basis });
        int? directRegions = estimate(full);
        if (metaRegions is not int m || directRegions is not int d || m > d) return null;
        // Initial conservative weighted cost model: 8 logical bytes per
        // additionally written region, before real encoding. No claim
        // this is the exact marginal disk size or a measured Pareto optimum.
        if ((long)bytes + 8L * m >= (long)directBytes + 8L * d) return null;
        return new(basis, payloads, bytes, m, directBytes, d);
    }

    private byte[] EncodeMetaTable(ReadOnlySpan<byte> anchor, MetaRootPlan plan)
    {
        var pin = writer.StoreClassifiedPublic(plan.Basis);
        return EncodeMetaTable(anchor, pin, plan);
    }

    internal static byte[] EncodeMetaTable(ReadOnlySpan<byte> anchor,
        PortableCausalBoundary.PublicPagePin pin, MetaRootPlan plan)
    {
        var result = new byte[plan.TableBytes];
        anchor.CopyTo(result);
        "VBP4"u8.CopyTo(result);
        var record = result.AsSpan(HeaderBytes, FullRootRecord);
        record[0] = FullRoot;
        BinaryPrimitives.WriteUInt16LittleEndian(record[1..], checked((ushort)pin.Page.Length));
        record[3] = checked((byte)pin.Slot);
        Convert.FromHexString(pin.Page.Digest).CopyTo(record[4..]);
        int start = MetaHeader + plan.Payloads.Length * OffsetBytes, offset = 0;
        for (int i = 0; i < plan.Payloads.Length; ++i)
        {
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(MetaHeader + i * OffsetBytes), offset);
            plan.Payloads[i].CopyTo(result.AsSpan(start + offset));
            offset += plan.Payloads[i].Length;
        }
        if (start + offset != result.Length) throw new InvalidOperationException("Invalid causal meta plan extent.");
        return result;
    }

    private static int MetaRecordsStart(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (bytes.Length < MetaHeader || count == 0 || count > (ulong)(bytes.Length - MetaHeader) / (OffsetBytes + 1))
            throw new InvalidDataException("Invalid causal metaroot table extent.");
        return checked(MetaHeader + (int)count * OffsetBytes);
    }

    internal static void ValidateMetaTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        _ = MetaRecordsStart(bytes, count);
        _ = ReadFullRoot(bytes.Slice(HeaderBytes, FullRootRecord));
        if (BinaryPrimitives.ReadInt32LittleEndian(bytes[MetaHeader..]) != 0)
            throw new InvalidDataException("Invalid causal meta offset.");
    }

    private static RootRecipe ReadMetaRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        int start = MetaRecordsStart(bytes, count);
        if (index >= count) throw new InvalidDataException("Invalid causal meta ordinal.");
        int slot = checked(MetaHeader + (int)index * OffsetBytes);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[slot..]);
        int end = index == count - 1 ? bytes.Length - start :
            BinaryPrimitives.ReadInt32LittleEndian(bytes[(slot + OffsetBytes)..]);
        if (offset < 0 || end <= offset || end > bytes.Length - start || end - offset >= FullRootRecord)
            throw new InvalidDataException("Invalid causal meta delta extent.");
        var patches = PortableCausalBoundary.DecodeRegionDelta(bytes.Slice(start + offset, end - offset));
        foreach (var patch in patches)
            if (patch.Counter == 0) throw new InvalidDataException("Invalid zero causal uplift.");
        return new(ReadFullRoot(bytes.Slice(HeaderBytes, FullRootRecord)), patches, true);
    }

    // Test/reference entry point, preserves authentication at the provider.
    internal static PortableCausalBoundary RestoreMetaRoot(IJournalBlockStore pages, Guid session,
        ReadOnlySpan<byte> table, ulong count, ulong index)
    {
        ValidateMetaTable(table, count);
        var recipe = ReadMetaRoot(table, count, index);
        return recipe.Apply(PortableCausalBoundary.RestoreClassifiedPublicPages(pages, session, recipe.Basis!));
    }
}
