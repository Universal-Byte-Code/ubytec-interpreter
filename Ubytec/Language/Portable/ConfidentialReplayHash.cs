using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Version-local binary replay commitment. Domain tags distinguish
/// single and batch receipts, typed and caller-supplied textual traces.
/// Ordered, length-delimited fields are streamed into SHA-256 through one
/// bounded scratch buffer; no complete snapshot or event JSON is produced.
/// Receipt digests are in-process evidence, not a persistent wire ABI.</summary>
internal static class ConfidentialReplayHash
{
    internal static byte[] Single(PortableTemporalSnapshot? snapshot, ConfidentialInvocationResult result)
    {
        using var sink = new Commitment();
        sink.Writer.U32(0x34535255); // URS4
        Snapshot(sink.Writer, snapshot);
        Result(sink.Writer, result);
        return sink.Finish();
    }

    internal static byte[] Batch(PortableTemporalSnapshot? snapshot, IReadOnlyList<ConfidentialInvocationResult> results)
    {
        using var sink = new Commitment();
        sink.Writer.U32(0x34425255); // URB4
        Snapshot(sink.Writer, snapshot);
        sink.Writer.I32(results.Count);
        foreach (var result in results) Result(sink.Writer, result);
        return sink.Finish();
    }

    private static void Result(PortableEventBinaryCodec.Writer w, ConfidentialInvocationResult result)
    {
        w.U64((ulong)result.Status);
        w.Bool(result.Value.HasValue);
        if (result.Value.HasValue) w.U64(result.Value.Value);
    }

    private static void Snapshot(PortableEventBinaryCodec.Writer w, PortableTemporalSnapshot? snapshot)
    {
        w.Bool(snapshot is not null);
        if (snapshot is null) return;
        w.U64(snapshot.Round);
        // Only a captured typed trace can take the binary path. External
        // text has a separate domain and cannot impersonate a typed trace.
        var typed = snapshot.Trace as PortableSnapshotTrace;
        w.Bool(typed is not null);
        w.I32(snapshot.Trace.Count);
        if (typed is not null)
        {
            for (int i = 0; i < typed.Count; ++i)
                PortableEventBinaryCodec.WriteReplayEvent(w, typed.ReadEvent(i));
        }
        else
            foreach (var row in snapshot.Trace) w.String(row);
        var contexts = snapshot.Contexts as PortableSnapshotContexts;
        w.Bool(contexts is not null);
        if (contexts is not null)
        {
            w.I32(contexts.Count);
            for (int i = 0; i < contexts.Count; ++i)
                PortableEventBinaryCodec.WriteSnapshotContext(w, contexts.Read(i));
        }
        else Strings(w, snapshot.Contexts);
        Journal(w, snapshot.Journal);
        w.I32(snapshot.Observations.Count);
        foreach (var row in snapshot.Observations)
        {
            w.U64(row.Round);
            w.U64(row.ContextOrdinal);
            w.U64(row.Nanoseconds);
            w.U64(row.RequestOrdinal);
        }
        Journal(w, snapshot.Pending);
        w.Bool(snapshot.TypedClockPolicy.HasValue);
        if (snapshot.TypedClockPolicy is { } policy)
        {
            w.String(policy.Source);
            w.Bool(policy.ResolutionNanoseconds.HasValue);
            if (policy.ResolutionNanoseconds is { } resolution) w.U64(resolution);
            w.Bool(policy.ExcludesSuspend.HasValue);
            if (policy.ExcludesSuspend is { } excludes) w.Bool(excludes);
        }
        else w.String(snapshot.ClockPolicy);
        var resources = snapshot.Resources as PortableSnapshotResources;
        w.Bool(resources is not null);
        if (resources is not null) resources.WriteCommitment(w);
        else Strings(w, snapshot.Resources);
        w.String(snapshot.NominalPolicyDigest);
    }

    private static void Strings(PortableEventBinaryCodec.Writer w, IReadOnlyList<string> values)
    {
        w.I32(values.Count);
        foreach (var value in values) w.String(value);
    }

    private static void Journal(PortableEventBinaryCodec.Writer w, IReadOnlyList<PortableJournalEntry> values)
    {
        w.I32(values.Count);
        foreach (var row in values)
        {
            w.U64(row.Ordinal);
            w.U64(row.Round);
            w.U64((ulong)row.Kind);
            w.U64(row.Value);
        }
    }

    private sealed class Commitment : IDisposable
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[] scratch = new byte[4096];
        internal PortableEventBinaryCodec.Writer Writer { get; }

        internal Commitment() => Writer = new(scratch, hash);

        internal byte[] Finish()
        {
            Writer.Flush();
            return hash.GetHashAndReset();
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(scratch);
            hash.Dispose();
        }
    }
}
