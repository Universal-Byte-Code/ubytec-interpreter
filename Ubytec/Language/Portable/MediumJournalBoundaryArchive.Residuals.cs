using System.Buffers;
using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBPA: exact affine strips plus sparse row-indexed region overwrites.
    // Header, strip parameters, u8 exceptional-row count, directory
    // (u8 row, u16 relative payload offset), then canonical region deltas.
    // Unexceptional rows need no record; zero patches can erase cells.
    private const int ResidualDirectory = 3, ResidualRows = 128;

    private static AffineSurface[]? ResidualCandidate(
        PortableCausalBoundary.UniformInterval[] a,
        PortableCausalBoundary.UniformInterval[] b, int first)
    {
        if (a.Length != b.Length) return null;
        var models = MakePiece(a, b);
        for (int j = 0; j < models.Length; ++j)
        {
            var model = models[j];
            models[j] = model with
            {
                Start = model.Start - model.StartStep * first,
                End = model.End - model.EndStep * first,
                Value = model.Value - model.ValueStep * first
            };
        }
        return models;
    }

    private static void ValidateResidualModels(AffineSurface[] models, ulong count)
    {
        UInt128 aEnd = 0, bEnd = 0;
        foreach (var model in models)
        {
            var a = model.Row(0); var b = model.Row(count - 1);
            if (a.Start >= a.End || b.Start >= b.End || a.Start < aEnd || b.Start < bEnd)
                throw new InvalidDataException("Overlapping or empty causal residual model.");
            aEnd = a.End; bEnd = b.End;
        }
    }

    internal static byte[]? FitResidualTable(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots)
    {
        if (anchor.Length != HeaderBytes || roots.Length < 4 || roots.Length > ResidualRows) return null;
        int n = roots.Length;
        byte[]? best = null;
        // A bounded deterministic search of adjacent sample pairs. A bad
        // sample is merely a failed model, never a data admission failure.
        int[] starts = [0, 1, n / 4, n / 2, 3 * n / 4, n - 2];
        foreach (int first in starts.Distinct())
        {
            if (first + 1 >= n ||
                roots[first].TryUniformIntervals(StripLimit) is not { } a ||
                roots[first + 1].TryUniformIntervals(StripLimit) is not { } b ||
                ResidualCandidate(a, b, first) is not { } models) continue;
            try { ValidateResidualModels(models, (ulong)n); }
            catch (InvalidDataException) { continue; }
            var rows = new List<byte>();
            var patches = new List<byte[]>();
            int payloadBytes = 0;
            bool valid = true;
            for (int i = 0; i < n; ++i)
            {
                if (roots[i].Session != roots[0].Session) { valid = false; break; }
                var baseline = PortableCausalBoundary.FromUniformIntervals(roots[0].Session,
                    StripRow(models, (ulong)i));
                if (roots[i].TryRegionDelta(baseline) is not { } changes)
                { valid = false; break; }
                if (changes.Length == 0) continue;
                // The exact patch operation is the proof, not sampling.
                // Independently check the reconstruction before admission.
                if (baseline.ApplyRegionDelta(changes).Compare(roots[i]) != CausalRelation.Equal)
                { valid = false; break; }
                var encoded = PortableCausalBoundary.EncodeRegionDelta(changes);
                rows.Add((byte)i);
                patches.Add(encoded);
                payloadBytes = checked(payloadBytes + encoded.Length);
                if (rows.Count > n / 4 || payloadBytes > ushort.MaxValue)
                { valid = false; break; }
            }
            if (!valid || rows.Count == 0) continue;
            var parameters = new ArrayBufferWriter<byte>();
            parameters.GetSpan(1)[0] = (byte)models.Length;
            parameters.Advance(1);
            foreach (var model in models) WriteAffineParameters(parameters, model);
            int directory = HeaderBytes + parameters.WrittenCount + 1;
            int data = directory + rows.Count * ResidualDirectory;
            int size = data + payloadBytes;
            if (size > HeaderBytes + (long)n * PinBytes || best is not null && size >= best.Length) continue;
            var table = new byte[size];
            anchor.CopyTo(table);
            "VBPA"u8.CopyTo(table);
            parameters.WrittenSpan.CopyTo(table.AsSpan(HeaderBytes));
            table[directory - 1] = (byte)rows.Count;
            int offset = 0;
            for (int i = 0; i < rows.Count; ++i)
            {
                int slot = directory + i * ResidualDirectory;
                table[slot] = rows[i];
                BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(slot + 1), checked((ushort)offset));
                patches[i].CopyTo(table.AsSpan(data + offset));
                offset += patches[i].Length;
            }
            best = table;
        }
        return best;
    }

    private sealed record ResidualExtent(AffineSurface[] Models, int Directory, int Data, int Exceptions);

    private static ResidualExtent DecodeResidualExtent(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count < 4 || count > ResidualRows || bytes.Length < HeaderBytes + 2 ||
            !bytes[..4].SequenceEqual("VBPA"u8))
            throw new InvalidDataException("Invalid causal residual header.");
        int n = bytes[HeaderBytes], cursor = HeaderBytes + 1;
        if (n > StripLimit) throw new InvalidDataException("Invalid residual strip count.");
        var models = new AffineSurface[n];
        for (int i = 0; i < n; ++i) models[i] = ReadAffineParameters(bytes, ref cursor);
        try { ValidateResidualModels(models, count); }
        catch (OverflowException e) { throw new InvalidDataException("Residual model overflow.", e); }
        if (cursor >= bytes.Length) throw new InvalidDataException("Missing residual directory.");
        int exceptions = bytes[cursor++];
        int data = cursor + exceptions * ResidualDirectory;
        if (exceptions == 0 || (ulong)exceptions > count / 4 || data >= bytes.Length)
            throw new InvalidDataException("Invalid residual directory extent.");
        int priorRow = -1, priorOffset = -1;
        for (int i = 0; i < exceptions; ++i)
        {
            int slot = cursor + i * ResidualDirectory;
            int row = bytes[slot];
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(slot + 1)..]);
            if (row <= priorRow || (ulong)row >= count || offset <= priorOffset ||
                offset >= bytes.Length - data || (i == 0 && offset != 0))
                throw new InvalidDataException("Invalid residual directory record.");
            priorRow = row; priorOffset = offset;
        }
        return new(models, cursor, data, exceptions);
    }

    private static RootRecipe ReadResidualRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        var extent = DecodeResidualExtent(bytes, count);
        if (index >= count) throw new InvalidDataException("Invalid residual ordinal.");
        int lo = 0, hi = extent.Exceptions;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if ((ulong)bytes[extent.Directory + mid * ResidualDirectory] < index) lo = mid + 1;
            else hi = mid;
        }
        PortableCausalBoundary.RegionPatch[]? patches = null;
        if (lo < extent.Exceptions && bytes[extent.Directory + lo * ResidualDirectory] == index)
        {
            int slot = extent.Directory + lo * ResidualDirectory;
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(slot + 1)..]);
            int end = lo + 1 == extent.Exceptions ? bytes.Length - extent.Data :
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[(slot + ResidualDirectory + 1)..]);
            // At most eight regions, each of three ten-byte varints plus
            // the count. Reject oversized records before allocating.
            if (end - offset > 241) throw new InvalidDataException("Oversized causal residual.");
            patches = PortableCausalBoundary.DecodeRegionDelta(bytes.Slice(extent.Data + offset, end - offset));
            if (patches.Length is < 1 or > 8) throw new InvalidDataException("Invalid causal residual patch count.");
        }
        return new(null, patches, Strips: StripRow(extent.Models, index));
    }

    internal static PortableCausalBoundary RestoreResidualRoot(Guid session, ReadOnlySpan<byte> bytes,
        ulong count, ulong index)
    {
        var recipe = ReadResidualRoot(bytes, count, index);
        return recipe.Apply(PortableCausalBoundary.FromUniformIntervals(session, recipe.Strips!));
    }

    internal static ulong ReadResidualCounter(ReadOnlySpan<byte> bytes, ulong count, ulong index, ulong dimension)
    {
        var recipe = ReadResidualRoot(bytes, count, index);
        return recipe.Counter(StripCounter(recipe.Strips!, dimension), dimension);
    }
}
