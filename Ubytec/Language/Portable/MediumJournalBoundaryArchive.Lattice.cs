using System.Buffers;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBPC: an exact affine strip model in a reduced dimension lattice.
    // d = residue + stride*q, with zero outside that residue class.
    // Header, varint stride/residue, strip count, affine parameters.
    internal sealed record LatticeRow(ulong Stride, ulong Residue,
        PortableCausalBoundary.UniformInterval[] Intervals)
    {
        internal PortableCausalBoundary Restore(Guid session) =>
            Stride == 1 ? PortableCausalBoundary.FromUniformIntervals(session, Intervals)
                : PortableCausalBoundary.FromLatticeIntervals(session, Stride, Residue, Intervals);
        internal ulong Counter(ulong dimension) =>
            Stride == 1 ? StripCounter(Intervals, dimension)
                : PortableCausalBoundary.LatticeCounter(Stride, Residue, Intervals, dimension);
    }

    internal static byte[]? FitLatticeTable(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots, GeometryRows? analysis = null)
    {
        if (anchor.Length != HeaderBytes || roots.Length < 3 || roots.Length > PieceSearchRows) return null;
        int n = roots.Length;
        // Discover a few exact coordinate transforms from occupied
        // samples. A GCD is only a candidate, never proof of a fit.
        var candidates = new HashSet<(ulong Stride, ulong Residue)>();
        foreach (int i in new[] { n - 1, n / 2, 0 })
            if (TryStride(roots, i, analysis, out ulong stride, out ulong residue))
                candidates.Add((stride, residue));
        byte[]? best = null;
        foreach (var (stride, residue) in candidates)
        {
            if (roots[0].TryLatticeIntervals(stride, residue, StripLimit) is not { Length: > 0 } a ||
                roots[1].TryLatticeIntervals(stride, residue, StripLimit) is not { } b ||
                a.Length != b.Length) continue;
            var models = MakePiece(a, b);
            bool valid = true;
            try
            {
                ValidateResidualModels(models, (ulong)n);
                PortableCausalBoundary.ValidateLatticeRow(stride, residue, StripRow(models, 0));
                PortableCausalBoundary.ValidateLatticeRow(stride, residue, StripRow(models, (ulong)n - 1));
                for (int i = 0; i < n && valid; ++i)
                {
                    if (roots[i].Session != roots[0].Session ||
                        roots[i].TryLatticeIntervals(stride, residue, StripLimit) is not { } actual ||
                        actual.Length != models.Length)
                    { valid = false; break; }
                    for (int j = 0; j < models.Length; ++j)
                        if (models[j].Row((ulong)i) != actual[j])
                        { valid = false; break; }
                }
            }
            catch (InvalidDataException) { valid = false; }
            if (!valid) continue;
            var table = EncodeLatticeTable(anchor, stride, residue, models);
            if (table.Length > HeaderBytes + (long)n * PinBytes ||
                best is not null && table.Length >= best.Length) continue;
            best = table;
        }
        return best;
    }

    internal static byte[] EncodeLatticeTable(ReadOnlySpan<byte> anchor, ulong stride, ulong residue,
        AffineSurface[] models)
    {
        if (anchor.Length != HeaderBytes || models.Length < 1 || models.Length > StripLimit)
            throw new ArgumentException("Invalid lattice plan.");
        var payload = new ArrayBufferWriter<byte>();
        PortableVectorClock.WriteVar(payload, stride);
        PortableVectorClock.WriteVar(payload, residue);
        payload.GetSpan(1)[0] = checked((byte)models.Length);
        payload.Advance(1);
        foreach (var model in models) WriteAffineParameters(payload, model);
        var table = new byte[HeaderBytes + payload.WrittenCount];
        anchor.CopyTo(table);
        "VBPC"u8.CopyTo(table);
        payload.WrittenSpan.CopyTo(table.AsSpan(HeaderBytes));
        return table;
    }

    private static (ulong Stride, ulong Residue, AffineSurface[] Models) DecodeLatticeTable(
        ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count < 3 || count > PieceSearchRows || bytes.Length < HeaderBytes + 9 ||
            !bytes[..4].SequenceEqual("VBPC"u8))
            throw new InvalidDataException("Invalid causal lattice table.");
        int offset = HeaderBytes;
        ulong stride = PortableVectorClock.ReadVar(bytes, ref offset);
        ulong residue = PortableVectorClock.ReadVar(bytes, ref offset);
        if (stride < 2 || residue >= stride || offset >= bytes.Length)
            throw new InvalidDataException("Invalid lattice transform.");
        int n = bytes[offset++];
        if (n < 1 || n > StripLimit || bytes.Length - offset < 6 * n)
            throw new InvalidDataException("Invalid lattice model count.");
        var models = new AffineSurface[n];
        for (int i = 0; i < n; ++i) models[i] = ReadAffineParameters(bytes, ref offset);
        if (offset != bytes.Length) throw new InvalidDataException("Trailing lattice parameters.");
        // Bounds, separation and total occupied count are affine in
        // the event index. Endpoint proofs suffice for all rows.
        try
        {
            ValidateResidualModels(models, count);
            PortableCausalBoundary.ValidateLatticeRow(stride, residue, StripRow(models, 0));
            PortableCausalBoundary.ValidateLatticeRow(stride, residue, StripRow(models, count - 1));
        }
        catch (OverflowException e) { throw new InvalidDataException("Lattice arithmetic overflow.", e); }
        return (stride, residue, models);
    }

    internal static LatticeRow ReadLatticeRow(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        if (index >= count) throw new InvalidDataException("Invalid lattice ordinal.");
        var model = DecodeLatticeTable(bytes, count);
        return new(model.Stride, model.Residue, StripRow(model.Models, index));
    }

    private static RootRecipe ReadLatticeRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index) =>
        new(null, null, Lattice: ReadLatticeRow(bytes, count, index));
}
