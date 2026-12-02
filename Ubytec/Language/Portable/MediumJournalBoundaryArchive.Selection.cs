using System.Diagnostics;
using System.Text;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // One bounded, lazy analysis per candidate batch. Cache failed
    // extractions too: a row exceeding the strip policy cannot become
    // eligible merely by asking another codec to traverse it again.
    internal sealed class GeometryRows(PortableCausalBoundary[] roots)
    {
        private readonly PortableCausalBoundary.UniformInterval[]?[] rows =
            new PortableCausalBoundary.UniformInterval[]?[roots.Length];
        private readonly bool[] visited = new bool[roots.Length];
        private readonly (ulong Stride, ulong Residue)[] transforms = new (ulong, ulong)[roots.Length];
        private readonly bool[] transformVisited = new bool[roots.Length];
        internal int ExtractedRows { get; private set; }
        internal int ExtractedTransforms { get; private set; }

        internal PortableCausalBoundary.UniformInterval[]? Get(int index)
        {
            if (!visited[index])
            {
                rows[index] = roots[index].TryUniformIntervals(StripLimit);
                visited[index] = true;
                ++ExtractedRows;
            }
            return rows[index];
        }

        internal bool TryStride(int index, out ulong stride, out ulong residue)
        {
            if (!transformVisited[index])
            {
                if (roots[index].TryLatticeStride(out ulong s, out ulong r))
                    transforms[index] = (s, r);
                transformVisited[index] = true;
                ++ExtractedTransforms;
            }
            (stride, residue) = transforms[index];
            return stride != 0;
        }
    }

    private static PortableCausalBoundary.UniformInterval[]? Runs(
        PortableCausalBoundary[] roots, int index, GeometryRows? analysis) =>
        analysis is null ? roots[index].TryUniformIntervals(StripLimit) : analysis.Get(index);

    private static bool TryStride(PortableCausalBoundary[] roots, int index, GeometryRows? analysis,
        out ulong stride, out ulong residue) => analysis is null
            ? roots[index].TryLatticeStride(out stride, out residue)
            : analysis.TryStride(index, out stride, out residue);

    // Optional bounded aggregate telemetry. No rows, identities, payloads
    // or history are retained. Durations are inclusive within a stage;
    // table encoding includes the page writer and is not pure planning.
    internal enum SelectionStage { Affine, Strips, Lattice, Mixed, Periodic, Piecewise,
        Residual, Deltas, Meta, Clusters, Hierarchy, Preview, PageWrite, TableEncode, Publish }
    internal readonly record struct SelectionSample(long Attempts, long Fits, long Bytes,
        long Ticks, long Allocated);
    internal readonly record struct SelectedFormat(long Tables, long Rows, long Bytes);

    internal sealed class SelectionStatistics
    {
        private readonly SelectionSample[] stages = new SelectionSample[System.Enum.GetValues<SelectionStage>().Length];
        private readonly Dictionary<string, SelectedFormat> formats = new(StringComparer.Ordinal);
        internal long ExtractedRows { get; private set; }
        internal long ExtractedTransforms { get; private set; }
        internal IReadOnlyDictionary<string, SelectedFormat> Formats => formats;
        internal SelectionSample Stage(SelectionStage stage) => stages[(int)stage];

        internal void Add(SelectionStage stage, int? bytes, long ticks, long allocated)
        {
            var old = stages[(int)stage];
            stages[(int)stage] = new(old.Attempts + 1, old.Fits + (bytes.HasValue ? 1 : 0),
                old.Bytes + (bytes ?? 0), old.Ticks + ticks, old.Allocated + allocated);
        }

        internal void ObserveAnalysis(GeometryRows? analysis)
        {
            if (analysis is null) return;
            ExtractedRows += analysis.ExtractedRows;
            ExtractedTransforms += analysis.ExtractedTransforms;
        }

        internal void Published(ReadOnlySpan<byte> table, int rows)
        {
            string format = Encoding.ASCII.GetString(table[..4]);
            formats.TryGetValue(format, out var old);
            formats[format] = new(old.Tables + 1, old.Rows + rows, old.Bytes + table.Length);
        }
    }

    private readonly record struct SelectionProbe(long Ticks, long Allocated);
    internal SelectionStatistics? Selection { get; private set; }
    private SelectionProbe BeginSelection() => Selection is null ? default :
        new(Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());

    private void EndSelection(SelectionStage stage, SelectionProbe probe, int? bytes)
    {
        Selection?.Add(stage, bytes, Stopwatch.GetTimestamp() - probe.Ticks,
            GC.GetAllocatedBytesForCurrentThread() - probe.Allocated);
    }

    private byte[]? SelectGeometry(ReadOnlySpan<byte> anchor, PortableCausalBoundary[] roots)
    {
        var probe = BeginSelection();
        byte[]? encoded = FitAffineSurface(roots) is { } geometry ? EncodeAffineTable(anchor, geometry) : null;
        EndSelection(SelectionStage.Affine, probe, encoded?.Length);
        if (encoded is not null) return encoded;

        GeometryRows? analysis = roots.Length <= PieceSearchRows ? new(roots) : null;
        try
        {
            probe = BeginSelection();
            encoded = FitAffineStrips(roots, analysis) is { } strips ? EncodeStripTable(anchor, strips) : null;
            EndSelection(SelectionStage.Strips, probe, encoded?.Length);
            if (encoded is not null) return encoded;

            probe = BeginSelection();
            encoded = FitLatticeTable(anchor, roots, analysis);
            EndSelection(SelectionStage.Lattice, probe, encoded?.Length);
            if (encoded is null)
            {
                probe = BeginSelection();
                encoded = FitLatticePeriodicTable(anchor, roots, analysis);
                EndSelection(SelectionStage.Mixed, probe, encoded?.Length);
            }

            probe = BeginSelection();
            var periodic = FitPeriodicTable(anchor, roots, analysis);
            EndSelection(SelectionStage.Periodic, probe, periodic?.Length);
            if (periodic is not null && (encoded is null || periodic.Length < encoded.Length))
                encoded = periodic;

            // VBP9 needs at least two 8-byte directory entries and two
            // one-byte strip counts, plus the 46-byte header. No need
            // to search if an existing encoding beats that lower bound.
            if (encoded is null || encoded.Length > PieceHeader + 2 * (PieceDirectory + 1))
            {
                probe = BeginSelection();
                var piece = FitPiecewiseTable(anchor, roots, analysis);
                EndSelection(SelectionStage.Piecewise, probe, piece?.Length);
                if (piece is not null && (encoded is null || piece.Length < encoded.Length))
                    encoded = piece;
            }
            if (encoded is null || !(encoded.AsSpan(0, 4).SequenceEqual("VBPB"u8) ||
                encoded.AsSpan(0, 4).SequenceEqual("VBPC"u8) ||
                encoded.AsSpan(0, 4).SequenceEqual("VBPD"u8)))
            {
                probe = BeginSelection();
                var residual = FitResidualTable(anchor, roots, analysis);
                EndSelection(SelectionStage.Residual, probe, residual?.Length);
                if (residual is not null && (encoded is null || residual.Length < encoded.Length))
                    encoded = residual;
            }
            return encoded;
        }
        finally { Selection?.ObserveAnalysis(analysis); }
    }
}
