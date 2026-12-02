using System.Buffers;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBPD: independent spatial coordinate lattice per temporal phase.
    // The full model uses e = p*q + phase and d = stride*x + residue.
    // Each phase can use a different lattice, or ordinary contiguous
    // coordinates (stride 1), including phases with no occupied lanes.
    // A phase is affine in q. No dependence on previous event rows.
    internal sealed record LatticePhase(ulong Stride, ulong Residue, AffineSurface[] Models);

    private static PortableCausalBoundary.UniformInterval[]? ExtractPhaseRow(
        PortableCausalBoundary[] roots, int index, ulong stride, ulong residue, GeometryRows? analysis) =>
        stride == 1 ? Runs(roots, index, analysis)
            : roots[index].TryLatticeIntervals(stride, residue, StripLimit);

    private static void ValidateLatticePhase(LatticePhase phase, ulong cycles)
    {
        if (phase.Stride == 0 || phase.Residue >= phase.Stride)
            throw new InvalidDataException("Invalid periodic lattice transform.");
        ValidateResidualModels(phase.Models, cycles);
        if (phase.Stride != 1)
        {
            PortableCausalBoundary.ValidateLatticeRow(phase.Stride, phase.Residue, StripRow(phase.Models, 0));
            PortableCausalBoundary.ValidateLatticeRow(phase.Stride, phase.Residue, StripRow(phase.Models, cycles - 1));
        }
    }

    private static LatticePhase? FitLatticePhase(PortableCausalBoundary[] roots, int period, int phase, GeometryRows? analysis)
    {
        int last = phase + ((roots.Length - 1 - phase) / period) * period;
        int middle = phase + ((last - phase) / period / 2) * period;
        var candidates = new HashSet<(ulong Stride, ulong Residue)> { (1, 0) };
        foreach (int i in new[] { last, middle, phase })
            if (TryStride(roots, i, analysis, out ulong stride, out ulong residue))
                candidates.Add((stride, residue));
        LatticePhase? best = null;
        int bestBytes = int.MaxValue;
        foreach (var (stride, residue) in candidates)
        {
            var a = ExtractPhaseRow(roots, phase, stride, residue, analysis);
            var b = ExtractPhaseRow(roots, phase + period, stride, residue, analysis);
            if (a is null || b is null || a.Length != b.Length) continue;
            var model = new LatticePhase(stride, residue, MakePiece(a, b));
            bool valid = true;
            try
            {
                ValidateLatticePhase(model, (ulong)((last - phase) / period + 1));
                for (int i = phase; i <= last && valid; i += period)
                {
                    var actual = ExtractPhaseRow(roots, i, stride, residue, analysis);
                    if (actual is null || actual.Length != model.Models.Length)
                    { valid = false; break; }
                    for (int j = 0; j < actual.Length; ++j)
                        if (model.Models[j].Row((ulong)((i - phase) / period)) != actual[j])
                        { valid = false; break; }
                }
            }
            catch (InvalidDataException) { valid = false; }
            if (!valid) continue;
            var payload = new ArrayBufferWriter<byte>();
            WriteLatticePhase(payload, model);
            if (payload.WrittenCount >= bestBytes) continue;
            best = model; bestBytes = payload.WrittenCount;
        }
        return best;
    }

    private static void WriteLatticePhase(ArrayBufferWriter<byte> payload, LatticePhase phase)
    {
        PortableVectorClock.WriteVar(payload, phase.Stride);
        PortableVectorClock.WriteVar(payload, phase.Residue);
        payload.GetSpan(1)[0] = checked((byte)phase.Models.Length);
        payload.Advance(1);
        foreach (var model in phase.Models) WriteAffineParameters(payload, model);
    }

    internal static byte[]? FitLatticePeriodicTable(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots, GeometryRows? analysis = null)
    {
        if (anchor.Length != HeaderBytes || roots.Length < 6 || roots.Length > PeriodSearchRows) return null;
        if (roots.Any(root => root.Session != roots[0].Session)) return null;
        // Don't pay phase-search cost on purely contiguous histories.
        bool sparse = false;
        foreach (int i in new[] { roots.Length - 1, roots.Length / 2, 0, 1, 2 })
            if (TryStride(roots, i, analysis, out _, out _)) { sparse = true; break; }
        if (!sparse) return null;
        byte[]? best = null;
        for (int period = 2; period <= Math.Min(PeriodLimit, roots.Length / 3); ++period)
        {
            var phases = new LatticePhase[period];
            bool valid = true, transformed = false;
            for (int phase = 0; phase < period; ++phase)
            {
                if (FitLatticePhase(roots, period, phase, analysis) is not { } model)
                { valid = false; break; }
                phases[phase] = model;
                transformed |= model.Stride > 1;
            }
            if (!valid || !transformed) continue;
            var encoded = EncodeLatticePeriodicTable(anchor, phases);
            if (encoded.Length > HeaderBytes + (long)roots.Length * PinBytes ||
                best is not null && encoded.Length >= best.Length) continue;
            best = encoded;
        }
        return best;
    }

    internal static byte[] EncodeLatticePeriodicTable(ReadOnlySpan<byte> anchor, LatticePhase[] phases)
    {
        if (anchor.Length != HeaderBytes || phases.Length < 2 || phases.Length > PeriodLimit)
            throw new ArgumentException("Invalid periodic lattice plan.");
        var payload = new ArrayBufferWriter<byte>();
        payload.GetSpan(1)[0] = checked((byte)phases.Length);
        payload.Advance(1);
        foreach (var phase in phases) WriteLatticePhase(payload, phase);
        var table = new byte[HeaderBytes + payload.WrittenCount];
        anchor.CopyTo(table);
        "VBPD"u8.CopyTo(table);
        payload.WrittenSpan.CopyTo(table.AsSpan(HeaderBytes));
        return table;
    }

    private static LatticePhase[] DecodeLatticePeriodicTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count < 6 || count > PeriodSearchRows || bytes.Length < HeaderBytes + 7 ||
            !bytes[..4].SequenceEqual("VBPD"u8))
            throw new InvalidDataException("Invalid periodic lattice table.");
        int period = bytes[HeaderBytes], offset = HeaderBytes + 1;
        if (period < 2 || period > PeriodLimit || (ulong)period > count / 3)
            throw new InvalidDataException("Invalid periodic lattice period.");
        var phases = new LatticePhase[period];
        for (int p = 0; p < period; ++p)
        {
            ulong stride = PortableVectorClock.ReadVar(bytes, ref offset);
            ulong residue = PortableVectorClock.ReadVar(bytes, ref offset);
            if (stride == 0 || residue >= stride || offset >= bytes.Length)
                throw new InvalidDataException("Invalid periodic lattice parameters.");
            int n = bytes[offset++];
            if (n > StripLimit || bytes.Length - offset < 6 * n)
                throw new InvalidDataException("Invalid periodic lattice strip count.");
            var models = new AffineSurface[n];
            for (int j = 0; j < n; ++j) models[j] = ReadAffineParameters(bytes, ref offset);
            var phase = new LatticePhase(stride, residue, models);
            ulong cycles = 1 + (count - 1 - (ulong)p) / (ulong)period;
            try { ValidateLatticePhase(phase, cycles); }
            catch (OverflowException e) { throw new InvalidDataException("Periodic lattice overflow.", e); }
            phases[p] = phase;
        }
        if (offset != bytes.Length) throw new InvalidDataException("Trailing periodic lattice parameters.");
        return phases;
    }

    internal static LatticeRow ReadLatticePeriodicRow(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        if (index >= count) throw new InvalidDataException("Invalid periodic lattice ordinal.");
        var phases = DecodeLatticePeriodicTable(bytes, count);
        ulong period = (ulong)phases.Length;
        var phase = phases[(int)(index % period)];
        return new(phase.Stride, phase.Residue, StripRow(phase.Models, index / period));
    }

    private static RootRecipe ReadLatticePeriodicRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index) =>
        new(null, null, Lattice: ReadLatticePeriodicRow(bytes, count, index));
}
