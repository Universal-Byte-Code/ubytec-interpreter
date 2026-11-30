using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Hash the existing version-local JSON commitment incrementally.
/// Keep property order, nulls, escaping and array order identical to the
/// original serializer. Flush each element; no complete replay JSON buffer
/// is constructed. This is not a new wire encoding or an authority grant.</summary>
internal static class ConfidentialReplayHash
{
    internal static byte[] Single(PortableTemporalSnapshot? snapshot, ConfidentialInvocationResult result)
    {
        using var sink = new HashBuffer();
        using var writer = new Utf8JsonWriter(sink);
        writer.WriteStartObject();
        writer.WritePropertyName("Snapshot");
        Snapshot(writer, snapshot);
        writer.WritePropertyName("Result");
        JsonSerializer.Serialize(writer, result);
        writer.WriteEndObject();
        writer.Flush();
        return sink.Finish();
    }

    internal static byte[] Batch(PortableTemporalSnapshot? snapshot, IReadOnlyList<ConfidentialInvocationResult> results)
    {
        using var sink = new HashBuffer();
        using var writer = new Utf8JsonWriter(sink);
        writer.WriteStartObject();
        writer.WriteString("Domain", "UBYTEC-CONFIDENTIAL-BATCH-OUTCOME-V0");
        writer.WritePropertyName("Snapshot");
        Snapshot(writer, snapshot);
        Sequence(writer, "Results", results);
        writer.WriteEndObject();
        writer.Flush();
        return sink.Finish();
    }

    private static void Snapshot(Utf8JsonWriter writer, PortableTemporalSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        writer.WriteNumber(nameof(snapshot.Round), snapshot.Round);
        Sequence(writer, nameof(snapshot.Trace), snapshot.Trace);
        Sequence(writer, nameof(snapshot.Contexts), snapshot.Contexts);
        Sequence(writer, nameof(snapshot.Journal), snapshot.Journal);
        Sequence(writer, nameof(snapshot.Observations), snapshot.Observations);
        Sequence(writer, nameof(snapshot.Pending), snapshot.Pending);
        writer.WriteString(nameof(snapshot.ClockPolicy), snapshot.ClockPolicy);
        Sequence(writer, nameof(snapshot.Resources), snapshot.Resources);
        writer.WriteEndObject();
        writer.Flush();
    }

    private static void Sequence<T>(Utf8JsonWriter writer, string name, IReadOnlyList<T> sequence)
    {
        writer.WritePropertyName(name);
        writer.WriteStartArray();
        foreach (var element in sequence)
        {
            JsonSerializer.Serialize(writer, element);
            writer.Flush();
        }
        writer.WriteEndArray();
        writer.Flush();
    }

    // The writer requests storage for its current token/record. Hash and
    // erase committed bytes at Advance; clear abandoned storage on resize
    // or disposal. Capacity tracks the largest requested chunk, not total
    // history length. Serializer-internal temporaries are outside this owner.
    private sealed class HashBuffer : IBufferWriter<byte>, IDisposable
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private byte[] buffer = new byte[4096];
        private bool finished, disposed;

        private void RequireActive()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (finished) throw new InvalidOperationException("Replay hash already finalized.");
        }

        public void Advance(int count)
        {
            RequireActive();
            if ((uint)count > (uint)buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
            try { hash.AppendData(buffer.AsSpan(0, count)); }
            finally { CryptographicOperations.ZeroMemory(buffer.AsSpan(0, count)); }
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            RequireActive();
            if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
            if (sizeHint > buffer.Length)
            {
                var next = new byte[sizeHint];
                CryptographicOperations.ZeroMemory(buffer);
                buffer = next;
            }
            return buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        internal byte[] Finish()
        {
            RequireActive();
            finished = true;
            return hash.GetHashAndReset();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            CryptographicOperations.ZeroMemory(buffer);
            hash.Dispose();
        }
    }
}
