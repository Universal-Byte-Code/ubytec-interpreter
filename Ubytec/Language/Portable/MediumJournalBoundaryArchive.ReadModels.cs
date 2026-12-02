namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // One immutable decoded model per archive. Never cache borrowed
    // bytes, mutable storage, or a successful authentication decision.
    // The full content reference and row count identify the validation
    // domain. Install only after the provider's authenticated borrow
    // has returned successfully (including mapped post-verification).
    private sealed record CachedGeometry(string Digest, int Length, ulong Count, GeometryModel Model);
    private CachedGeometry? cachedGeometry;
    private bool enableReadModelCache = true;

    private sealed record GeometryModel(AffineSurface? Single, LatticePhase[]? Phases)
    {
        internal RootRecipe Recipe(ulong index)
        {
            if (Single is { } single) return new(null, null, Geometry: single.Row(index));
            ulong period = (ulong)Phases!.Length;
            var phase = Phases[(int)(index % period)];
            var intervals = StripRow(phase.Models, index / period);
            return phase.Stride == 1 ? new(null, null, Strips: intervals)
                : new(null, null, Lattice: new(phase.Stride, phase.Residue, intervals));
        }

        internal ulong Counter(ulong index, ulong dimension)
        {
            if (Single is { } single) return GeometricCounter(single.Row(index), dimension);
            ulong period = (ulong)Phases!.Length;
            var phase = Phases[(int)(index % period)];
            if (dimension % phase.Stride != phase.Residue) return 0;
            ulong lane = (dimension - phase.Residue) / phase.Stride;
            ulong cycle = index / period;
            // Endpoint validation established sorted, disjoint strips
            // for every cycle. Evaluate only the O(log k) probed strips,
            // without materializing a complete row or radix tree.
            int lo = 0, hi = phase.Models.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var interval = phase.Models[mid].Row(cycle);
                if ((UInt128)lane < interval.Start) hi = mid;
                else if ((UInt128)lane >= interval.End) lo = mid + 1;
                else return interval.Counter;
            }
            return 0;
        }
    }

    private static bool IsModelTable(ReadOnlySpan<byte> bytes) =>
        bytes[..4].SequenceEqual("VBP7"u8) || bytes[..4].SequenceEqual("VBP8"u8) ||
        bytes[..4].SequenceEqual("VBPB"u8) || bytes[..4].SequenceEqual("VBPC"u8) ||
        bytes[..4].SequenceEqual("VBPD"u8);

    private static GeometryModel DecodeGeometryModel(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (bytes[..4].SequenceEqual("VBP7"u8)) return new(DecodeAffineTable(bytes, count), null);
        if (bytes[..4].SequenceEqual("VBP8"u8)) return new(null, [new(1, 0, DecodeStripTable(bytes, count))]);
        if (bytes[..4].SequenceEqual("VBPB"u8))
        {
            var models = DecodePeriodicTable(bytes, count);
            var phases = new LatticePhase[models.Length];
            for (int i = 0; i < phases.Length; ++i) phases[i] = new(1, 0, models[i]);
            return new(null, phases);
        }
        if (bytes[..4].SequenceEqual("VBPC"u8))
        {
            var lattice = DecodeLatticeTable(bytes, count);
            return new(null, [new(lattice.Stride, lattice.Residue, lattice.Models)]);
        }
        if (bytes[..4].SequenceEqual("VBPD"u8)) return new(null, DecodeLatticePeriodicTable(bytes, count));
        throw new InvalidDataException("Unknown causal geometry model.");
    }

    // Testable direct evaluator shares the production decoder and proof.
    internal static ulong EvaluateGeometryCounter(ReadOnlySpan<byte> bytes, ulong count, ulong index, ulong dimension)
    {
        if (bytes.Length < HeaderBytes || index >= count)
            throw new InvalidDataException("Invalid causal model ordinal.");
        return DecodeGeometryModel(bytes, count).Counter(index, dimension);
    }

    private readonly record struct RootRead(RootRecipe? Recipe, ulong Counter = 0);
}
