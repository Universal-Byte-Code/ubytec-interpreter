using System.Buffers;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

internal sealed partial class PortableVectorClock
{
    // UVS0: magic, session, first ordinal, count, then length-delimited
    // records. Record 0 is a full UVC1 body (without repeated magic/session).
    // Subsequent records choose full, unsigned or signed delta against
    // the immediately preceding record in this exact immutable segment.
    // No ordering/causality is inferred from adjacency in commit order.
    // Public/reference only; authenticate the complete segment externally.
    internal static class Segment
    {
        private const byte Full = 0, Unsigned = 1, Signed = 2;

        private static byte[] Select(PortableVectorClock value, PortableVectorClock? previous)
        {
            byte[] full = value.EncodeAdaptive();
            byte[] best = new byte[1 + full.Length - 20];
            best[0] = Full;
            full.AsSpan(20).CopyTo(best.AsSpan(1));
            if (previous is null) return best;
            var relation = previous.Compare(value);
            void Consider(CausalDeltaMode mode, byte tag)
            {
                var body = new ArrayBufferWriter<byte>();
                body.GetSpan(1)[0] = tag; body.Advance(1);
                value.WriteDeltaBody(body, previous, mode);
                // Length framing is monotonic in body extent. Ties
                // prefer full, then unsigned, then signed.
                if (body.WrittenCount < best.Length) best = body.WrittenSpan.ToArray();
            }
            if (relation is CausalRelation.Before or CausalRelation.Equal)
                Consider(CausalDeltaMode.Monotonic, Unsigned);
            Consider(CausalDeltaMode.Signed, Signed);
            return best;
        }

        // Incremental bounded reference writer. The final count can cross
        // a varint-width boundary; admission includes that exact header cost.
        // Previously accepted records are never selected or encoded again.
        // Public/reference data only. This writer is not a protected lease.
        internal interface IWriter : IDisposable
        {
            int Count { get; }
            bool TryAppend(PortableVectorClock value);
            byte[] Seal();
        }

        internal sealed class Writer : IWriter
        {
            private readonly Guid session;
            private readonly ulong first;
            private readonly int budget;
            private readonly ArrayBufferWriter<byte> records = new();
            private PortableVectorClock? previous;
            private bool sealedWriter;
            public int Count { get; private set; }

            internal Writer(Guid session, ulong first, int budget)
            {
                if (session == Guid.Empty || first == 0 || budget < 22)
                    throw new ArgumentException("Invalid causal segment writer.");
                this.session = session; this.first = first; this.budget = budget;
            }

            public bool TryAppend(PortableVectorClock value)
            {
                ArgumentNullException.ThrowIfNull(value);
                if (sealedWriter) throw new InvalidOperationException("Segment is sealed.");
                if (value.Session != session) throw new InvalidDataException("Mixed causal session.");
                if (Count == int.MaxValue || (ulong)Count > ulong.MaxValue - first)
                    return false;
                byte[] record = Select(value, previous);
                long total = 20L + VarSize(first) + VarSize((ulong)Count + 1) +
                    records.WrittenCount + VarSize((ulong)record.Length) + record.Length;
                if (total > budget) return false;
                // Reserve the entire record before mutating the logical writer.
                // WriteVar then copies into that already reserved capacity.
                _ = records.GetSpan(checked(VarSize((ulong)record.Length) + record.Length));
                WriteVar(records, (ulong)record.Length);
                record.CopyTo(records.GetSpan(record.Length));
                records.Advance(record.Length);
                previous = value;
                Count++;
                return true;
            }

            public byte[] Seal()
            {
                if (sealedWriter || Count == 0)
                    throw new InvalidOperationException("Segment must be nonempty and unsealed.");
                int total = checked(20 + VarSize(first) + VarSize((ulong)Count) + records.WrittenCount);
                var writer = new ArrayBufferWriter<byte>(total);
                "UVS0"u8.CopyTo(writer.GetSpan(4)); writer.Advance(4);
                session.TryWriteBytes(writer.GetSpan(16)); writer.Advance(16);
                WriteVar(writer, first);
                WriteVar(writer, (ulong)Count);
                records.WrittenSpan.CopyTo(writer.GetSpan(records.WrittenCount));
                writer.Advance(records.WrittenCount);
                byte[] result = writer.WrittenSpan.ToArray();
                sealedWriter = true;
                previous = null;
                return result;
            }

            public void Dispose()
            {
                sealedWriter = true;
                previous = null;
                records.Clear();
            }
        }

        // Per-segment byte capacity is a storage policy, not a history cap.
        // Caller can rotate at any record boundary and start a fresh segment.
        internal static byte[] Encode(Guid session, ulong first, IReadOnlyList<PortableVectorClock> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (session == Guid.Empty || first == 0 || values.Count == 0 ||
                (ulong)(values.Count - 1) > ulong.MaxValue - first)
                throw new ArgumentException("Invalid causal segment identity.");
            var writer = new ArrayBufferWriter<byte>();
            "UVS0"u8.CopyTo(writer.GetSpan(4)); writer.Advance(4);
            session.TryWriteBytes(writer.GetSpan(16)); writer.Advance(16);
            WriteVar(writer, first); WriteVar(writer, (ulong)values.Count);
            PortableVectorClock? previous = null;
            foreach (var value in values)
            {
                if (value.Session != session) throw new InvalidDataException("Mixed causal session.");
                byte[] record = Select(value, previous);
                WriteVar(writer, (ulong)record.Length);
                record.CopyTo(writer.GetSpan(record.Length)); writer.Advance(record.Length);
                previous = value;
            }
            return writer.WrittenSpan.ToArray();
        }

        /// <summary>Single pass validation and streaming decode under an
        /// independently trusted exact segment digest. The visitor may
        /// retain values by choice; the decoder retains only previous/current.
        /// Do not use callbacks to commit effects before complete validation.
        /// </summary>
        internal static void Read(ReadOnlySpan<byte> bytes, Guid session, ulong first,
            ulong count, ReadOnlySpan<byte> expectedDigest, Action<ulong, PortableVectorClock> visit)
        {
            ArgumentNullException.ThrowIfNull(visit);
            if (expectedDigest.Length != 32 || !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(bytes), expectedDigest))
                throw new CryptographicException("Causal segment identity mismatch.");
            if (bytes.Length < 22 || session == Guid.Empty || first == 0 || count == 0 ||
                count - 1 > ulong.MaxValue - first || !bytes[..4].SequenceEqual("UVS0"u8) ||
                new Guid(bytes.Slice(4, 16)) != session)
                throw new InvalidDataException("Invalid causal segment framing.");
            int offset = 20;
            if (ReadVar(bytes, ref offset) != first || ReadVar(bytes, ref offset) != count ||
                count > (ulong)(bytes.Length - offset) / 3)
                throw new InvalidDataException("Causal segment range mismatch.");
            PortableVectorClock? previous = null;
            for (ulong i = 0; i < count; i++)
            {
                ulong length = ReadVar(bytes, ref offset);
                if (length < 2 || length > (ulong)(bytes.Length - offset))
                    throw new InvalidDataException("Invalid causal record extent.");
                var record = bytes.Slice(offset, (int)length);
                offset += (int)length;
                PortableVectorClock value;
                if (record[0] == Full)
                {
                    byte[] full = new byte[checked(20 + record.Length - 1)];
                    "UVC1"u8.CopyTo(full);
                    session.TryWriteBytes(full.AsSpan(4, 16));
                    record[1..].CopyTo(full.AsSpan(20));
                    value = DecodeAdaptive(full, session);
                }
                else if (previous is not null && record[0] is Unsigned or Signed)
                    value = ReadDeltaBody(record[1..], previous,
                        record[0] == Unsigned ? CausalDeltaMode.Monotonic : CausalDeltaMode.Signed);
                else throw new InvalidDataException("Missing full causal baseline or unknown record mode.");
                if (!Select(value, previous).AsSpan().SequenceEqual(record))
                    throw new InvalidDataException("Noncanonical causal segment record.");
                visit(first + i, value);
                previous = value;
            }
            if (offset != bytes.Length) throw new InvalidDataException("Trailing causal segment bytes.");
        }
    }
}
