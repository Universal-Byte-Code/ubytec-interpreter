using System.Buffers;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP8: a set of independently affine, ordered nonoverlapping strips.
    // The number of strips is constant across the table. Fit and prove
    // every row against maximal radix runs. No lane expansion, no pages,
    // no approximation. VBP7 is retained for single-strip tables.
    private const int StripLimit = 16;

    internal static AffineSurface[]? FitAffineStrips(PortableCausalBoundary[] roots)
    {
        if (roots.Length < 2 || roots[0].TryUniformIntervals(StripLimit) is not { Length: >= 2 } first ||
            roots[1].TryUniformIntervals(StripLimit) is not { } second || first.Length != second.Length)
            return null;
        var surfaces = new AffineSurface[first.Length];
        for (int i = 0; i < surfaces.Length; ++i)
        {
            var a = first[i]; var b = second[i];
            surfaces[i] = new((Int128)a.Start, (Int128)a.End, a.Counter,
                (Int128)b.Start - (Int128)a.Start, (Int128)b.End - (Int128)a.End,
                (Int128)b.Counter - a.Counter);
        }
        for (int i = 0; i < roots.Length; ++i)
        {
            if (roots[i].Session != roots[0].Session ||
                roots[i].TryUniformIntervals(StripLimit) is not { } actual || actual.Length != surfaces.Length)
                return null;
            try
            {
                for (int j = 0; j < surfaces.Length; ++j)
                    if (surfaces[j].Row((ulong)i) != actual[j]) return null;
            }
            catch (InvalidDataException) { return null; }
        }
        return surfaces;
    }

    internal static byte[] EncodeStripTable(ReadOnlySpan<byte> anchor, AffineSurface[] surfaces)
    {
        if (anchor.Length != HeaderBytes || surfaces.Length < 2 || surfaces.Length > StripLimit)
            throw new ArgumentException("Invalid causal strip plan.");
        var payload = new ArrayBufferWriter<byte>();
        payload.GetSpan(1)[0] = checked((byte)surfaces.Length);
        payload.Advance(1);
        foreach (var surface in surfaces) WriteAffineParameters(payload, surface);
        var table = new byte[HeaderBytes + payload.WrittenCount];
        anchor.CopyTo(table);
        "VBP8"u8.CopyTo(table);
        payload.WrittenSpan.CopyTo(table.AsSpan(HeaderBytes));
        return table;
    }

    internal static AffineSurface[] DecodeStripTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count < 2 || bytes.Length < HeaderBytes + 1 + 12 || bytes.Length > HeaderBytes + 1 + 60 * StripLimit ||
            !bytes[..4].SequenceEqual("VBP8"u8))
            throw new InvalidDataException("Invalid causal strip extent.");
        int n = bytes[HeaderBytes];
        if (n < 2 || n > StripLimit || bytes.Length < HeaderBytes + 1 + 6 * n)
            throw new InvalidDataException("Invalid causal strip count.");
        var surfaces = new AffineSurface[n];
        int offset = HeaderBytes + 1;
        UInt128 firstEnd = 0, lastEnd = 0;
        try
        {
            for (int i = 0; i < n; ++i)
            {
                var surface = ReadAffineParameters(bytes, ref offset);
                var a = surface.Row(0); var b = surface.Row(count - 1);
                // All inequalities are linear in row index, hence the two
                // endpoints prove positivity and nonoverlap everywhere.
                if (a.Start >= a.End || b.Start >= b.End ||
                    a.Start < firstEnd || b.Start < lastEnd)
                    throw new InvalidDataException("Overlapping or empty affine strips.");
                firstEnd = a.End; lastEnd = b.End;
                surfaces[i] = surface;
            }
        }
        catch (OverflowException e) { throw new InvalidDataException("Causal strip parameter overflow.", e); }
        if (offset != bytes.Length) throw new InvalidDataException("Trailing causal strip bytes.");
        return surfaces;
    }

    internal static PortableCausalBoundary.UniformInterval[] StripRow(AffineSurface[] surfaces, ulong index)
    {
        var intervals = new PortableCausalBoundary.UniformInterval[surfaces.Length];
        for (int i = 0; i < intervals.Length; ++i) intervals[i] = surfaces[i].Row(index);
        return intervals;
    }

    private static RootRecipe ReadStripRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        if (index >= count) throw new InvalidDataException("Invalid causal strip row.");
        return new(null, null, Strips: StripRow(DecodeStripTable(bytes, count), index));
    }

    internal static ulong StripCounter(ReadOnlySpan<PortableCausalBoundary.UniformInterval> intervals, ulong dimension)
    {
        int lo = 0, hi = intervals.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if ((UInt128)dimension < intervals[mid].Start) hi = mid;
            else if ((UInt128)dimension >= intervals[mid].End) lo = mid + 1;
            else return intervals[mid].Counter;
        }
        return 0;
    }
}
