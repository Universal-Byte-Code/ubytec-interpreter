using System.Buffers;
using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP9: optimal byte partition within the bounded candidate family.
    // Header, u16 segment count, directory (exclusive row end, relative
    // payload offset), then independently affine strip sets. A singleton
    // is an exact exception row, not a delta dependency or replay.
    private const int PieceHeader = HeaderBytes + 2, PieceDirectory = 8, PieceSearchRows = 128;

    private static AffineSurface[] MakePiece(PortableCausalBoundary.UniformInterval[] a,
        PortableCausalBoundary.UniformInterval[] b)
    {
        var surfaces = new AffineSurface[a.Length];
        for (int i = 0; i < a.Length; ++i)
            surfaces[i] = new((Int128)a[i].Start, (Int128)a[i].End, a[i].Counter,
                (Int128)b[i].Start - (Int128)a[i].Start, (Int128)b[i].End - (Int128)a[i].End,
                (Int128)b[i].Counter - a[i].Counter);
        return surfaces;
    }

    private static byte[] EncodePiece(AffineSurface[] surfaces)
    {
        var payload = new ArrayBufferWriter<byte>();
        payload.GetSpan(1)[0] = checked((byte)surfaces.Length);
        payload.Advance(1);
        foreach (var surface in surfaces) WriteAffineParameters(payload, surface);
        return payload.WrittenSpan.ToArray();
    }

    internal static byte[]? FitPiecewiseTable(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots, GeometryRows? analysis = null,
        int incumbentBytes = int.MaxValue)
    {
        if (anchor.Length != HeaderBytes || roots.Length < 3 || roots.Length > PieceSearchRows) return null;
        int n = roots.Length;
        var rows = new PortableCausalBoundary.UniformInterval[n][];
        for (int i = 0; i < n; ++i)
        {
            if (roots[i].Session != roots[0].Session ||
                Runs(roots, i, analysis) is not { } intervals) return null;
            rows[i] = intervals;
        }
        // A segment cannot cross a strip-count change. Sum a minimum
        // directory + parameter cost per maximal equal-count run.
        // This is a true lower bound even when a run needs more pieces.
        long lower = PieceHeader;
        for (int i = 0; i < n; ++i)
            if (i == 0 || rows[i].Length != rows[i - 1].Length)
                lower += PieceDirectory + 1L + 6L * rows[i].Length;
        if (lower >= incumbentBytes) return null;

        // Every possible segment has a unique affine fit determined by
        // its first two rows, or zero slope for a singleton. Dynamic
        // programming minimizes actual directory + parameter bytes.
        var cost = new int[n + 1];
        var next = new int[n];
        var payloads = new byte[n][];
        for (int start = n - 1; start >= 0; --start)
        {
            byte[] singleton = EncodePiece(MakePiece(rows[start], rows[start]));
            cost[start] = PieceDirectory + singleton.Length + cost[start + 1];
            next[start] = start + 1;
            payloads[start] = singleton;
            if (start + 1 == n || rows[start].Length != rows[start + 1].Length) continue;
            var model = MakePiece(rows[start], rows[start + 1]);
            byte[] encoded = EncodePiece(model);
            for (int end = start + 1; end < n; ++end)
            {
                if (rows[end].Length != model.Length) break;
                bool equal = true;
                try
                {
                    for (int j = 0; j < model.Length; ++j)
                        if (model[j].Row((ulong)(end - start)) != rows[end][j])
                        { equal = false; break; }
                }
                catch (InvalidDataException) { equal = false; }
                if (!equal) break;
                int candidate = PieceDirectory + encoded.Length + cost[end + 1];
                if (candidate <= cost[start])
                {
                    cost[start] = candidate;
                    next[start] = end + 1;
                    payloads[start] = encoded;
                }
            }
        }
        if (PieceHeader + (long)cost[0] >= incumbentBytes) return null;
        int segments = 0;
        for (int i = 0; i < n; i = next[i]) ++segments;
        if (segments < 2) return null; // VBP7/8 already cover one piece.
        var table = new byte[checked(PieceHeader + cost[0])];
        anchor.CopyTo(table);
        "VBP9"u8.CopyTo(table);
        BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(HeaderBytes), (ushort)segments);
        int directory = PieceHeader, data = PieceHeader + segments * PieceDirectory, offset = 0;
        for (int i = 0; i < n; i = next[i])
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(directory), next[i]);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(directory + 4), offset);
            payloads[i].CopyTo(table.AsSpan(data + offset));
            offset += payloads[i].Length;
            directory += PieceDirectory;
        }
        return table;
    }

    private static (int Segments, int Data) ValidatePiecewiseTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count < 3 || count > PieceSearchRows || bytes.Length < PieceHeader ||
            !bytes[..4].SequenceEqual("VBP9"u8)) throw new InvalidDataException("Invalid causal piecewise header.");
        int n = BinaryPrimitives.ReadUInt16LittleEndian(bytes[HeaderBytes..]);
        int data = PieceHeader + n * PieceDirectory;
        if (n < 2 || (ulong)n > count || data >= bytes.Length)
            throw new InvalidDataException("Invalid causal piece count.");
        int priorEnd = 0, priorOffset = -1;
        for (int i = 0; i < n; ++i)
        {
            int at = PieceHeader + i * PieceDirectory;
            int end = BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[(at + 4)..]);
            if (end <= priorEnd || (ulong)end > count || offset <= priorOffset ||
                offset >= bytes.Length - data || (i == 0 && offset != 0))
                throw new InvalidDataException("Invalid causal piece directory.");
            priorEnd = end; priorOffset = offset;
        }
        if ((ulong)priorEnd != count) throw new InvalidDataException("Incomplete causal piece coverage.");
        return (n, data);
    }

    internal static PortableCausalBoundary.UniformInterval[] ReadPiecewiseRow(
        ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        var extent = ValidatePiecewiseTable(bytes, count);
        if (index >= count) throw new InvalidDataException("Invalid causal piece row.");
        int lo = 0, hi = extent.Segments;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int end = BinaryPrimitives.ReadInt32LittleEndian(bytes[(PieceHeader + mid * PieceDirectory)..]);
            if (index < (ulong)end) hi = mid;
            else lo = mid + 1;
        }
        int slot = PieceHeader + lo * PieceDirectory;
        int first = lo == 0 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(bytes[(slot - PieceDirectory)..]);
        int last = BinaryPrimitives.ReadInt32LittleEndian(bytes[slot..]);
        int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes[(slot + 4)..]);
        int endOffset = lo + 1 == extent.Segments ? bytes.Length - extent.Data :
            BinaryPrimitives.ReadInt32LittleEndian(bytes[(slot + PieceDirectory + 4)..]);
        var payload = bytes.Slice(extent.Data + offset, endOffset - offset);
        int strips = payload[0];
        if (strips > StripLimit || payload.Length < 1 + strips * 6 ||
            payload.Length > 1 + strips * 60)
            throw new InvalidDataException("Invalid causal piece payload.");
        var result = new PortableCausalBoundary.UniformInterval[strips];
        int cursor = 1;
        UInt128 aEnd = 0, bEnd = 0;
        try
        {
            for (int i = 0; i < strips; ++i)
            {
                var model = ReadAffineParameters(payload, ref cursor);
                var a = model.Row(0); var b = model.Row((ulong)(last - first - 1));
                if (a.Start >= a.End || b.Start >= b.End || a.Start < aEnd || b.Start < bEnd)
                    throw new InvalidDataException("Overlapping or empty causal piece strips.");
                aEnd = a.End; bEnd = b.End;
                result[i] = model.Row(index - (ulong)first);
            }
        }
        catch (OverflowException e) { throw new InvalidDataException("Causal piece arithmetic overflow.", e); }
        if (cursor != payload.Length) throw new InvalidDataException("Trailing causal piece payload.");
        return result;
    }

    private static RootRecipe ReadPiecewiseRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index) =>
        new(null, null, Strips: ReadPiecewiseRow(bytes, count, index));
}
