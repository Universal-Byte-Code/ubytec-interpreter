using System.Buffers;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBPB: phase-indexed affine strips. Each phase has its own model
    // over the cycle index, not the event ordinal. Phase topology may
    // differ, and every admitted original row must match exactly.
    // Header, u8 period, then per-phase (u8 strip count, parameters).
    private const int PeriodLimit = 16, PeriodSearchRows = 128;

    internal static byte[]? FitPeriodicTable(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots, GeometryRows? analysis = null)
    {
        if (anchor.Length != HeaderBytes || roots.Length < 6 || roots.Length > PeriodSearchRows)
            return null;
        int n = roots.Length;
        var rows = new PortableCausalBoundary.UniformInterval[n][];
        for (int i = 0; i < n; ++i)
        {
            if (roots[i].Session != roots[0].Session ||
                Runs(roots, i, analysis) is not { } row) return null;
            rows[i] = row;
        }
        return FitPeriodicRows(anchor, rows);
    }

    private static byte[]? FitPeriodicRows(ReadOnlySpan<byte> anchor,
        PortableCausalBoundary.UniformInterval[][] rows)
    {
        int n = rows.Length;
        if (anchor.Length != HeaderBytes || n < 6 || n > PeriodSearchRows) return null;
        byte[]? best = null;
        for (int period = 2; period <= Math.Min(PeriodLimit, n / 3); ++period)
        {
            // At least three observations per phase; reject incompatible
            // topology or numeric bounds before evaluating all rows.
            long lower = HeaderBytes + 1L + period;
            for (int phase = 0; phase < period; ++phase)
                lower += 6L * rows[phase].Length;
            if (best is not null && lower >= best.Length) continue;
            var phases = new AffineSurface[period][];
            bool valid = true;
            for (int phase = 0; phase < period; ++phase)
            {
                if (rows[phase].Length != rows[phase + period].Length)
                { valid = false; break; }
                phases[phase] = MakePiece(rows[phase], rows[phase + period]);
            }
            if (!valid) continue;
            try
            {
                for (int i = 0; i < n && valid; ++i)
                {
                    var models = phases[i % period];
                    if (models.Length != rows[i].Length) { valid = false; break; }
                    for (int j = 0; j < models.Length; ++j)
                        if (models[j].Row((ulong)(i / period)) != rows[i][j])
                        { valid = false; break; }
                }
            }
            catch (InvalidDataException) { valid = false; }
            if (!valid) continue;
            var payload = new ArrayBufferWriter<byte>();
            payload.GetSpan(1)[0] = checked((byte)period);
            payload.Advance(1);
            foreach (var phase in phases)
            {
                payload.GetSpan(1)[0] = checked((byte)phase.Length);
                payload.Advance(1);
                foreach (var model in phase) WriteAffineParameters(payload, model);
            }
            int size = HeaderBytes + payload.WrittenCount;
            if (size > HeaderBytes + (long)n * PinBytes ||
                best is not null && size >= best.Length) continue;
            var table = new byte[size];
            anchor.CopyTo(table);
            "VBPB"u8.CopyTo(table);
            payload.WrittenSpan.CopyTo(table.AsSpan(HeaderBytes));
            best = table;
        }
        return best;
    }

    private static AffineSurface[][] DecodePeriodicTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count < 6 || count > PeriodSearchRows || bytes.Length < HeaderBytes + 3 ||
            !bytes[..4].SequenceEqual("VBPB"u8))
            throw new InvalidDataException("Invalid periodic causal header.");
        int period = bytes[HeaderBytes];
        if (period < 2 || period > PeriodLimit || (ulong)period > count / 3)
            throw new InvalidDataException("Invalid causal period.");
        int offset = HeaderBytes + 1;
        var phases = new AffineSurface[period][];
        for (int p = 0; p < period; ++p)
        {
            if (offset >= bytes.Length) throw new InvalidDataException("Truncated causal phase.");
            int strips = bytes[offset++];
            if (strips > StripLimit || bytes.Length - offset < strips * 6)
                throw new InvalidDataException("Invalid causal phase strip count.");
            var models = new AffineSurface[strips];
            for (int i = 0; i < strips; ++i) models[i] = ReadAffineParameters(bytes, ref offset);
            ulong cycles = 1 + (count - 1 - (ulong)p) / (ulong)period;
            try { ValidateResidualModels(models, cycles); }
            catch (OverflowException e) { throw new InvalidDataException("Causal phase overflow.", e); }
            phases[p] = models;
        }
        if (offset != bytes.Length) throw new InvalidDataException("Trailing causal phase bytes.");
        return phases;
    }

    internal static PortableCausalBoundary.UniformInterval[] ReadPeriodicRow(
        ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        if (index >= count) throw new InvalidDataException("Invalid periodic causal ordinal.");
        var phases = DecodePeriodicTable(bytes, count);
        ulong period = (ulong)phases.Length;
        return StripRow(phases[(int)(index % period)], index / period);
    }

    private static RootRecipe ReadPeriodicRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index) =>
        new(null, null, Strips: ReadPeriodicRow(bytes, count, index));
}
