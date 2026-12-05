using System.Buffers;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

internal enum CausalDeltaMode : byte { Monotonic = 0, Signed = 1 }

internal sealed partial class PortableVectorClock
{
    // UVD0 is a reference format for an explicitly pinned baseline:
    // magic, session, mode, baseline ordinal, target ordinal, SHA256(UVC0
    // baseline), change count, ordered dimension gaps and nonzero deltas.
    // The pin identifies content, not authority. The outer authenticated
    // segment must independently admit both ordinal identities.
    // This managed codec is only for admitted public/reference data.
    private const int DeltaHeader = 21;
    private static readonly UInt128 MaxZigZag = (UInt128)ulong.MaxValue * 2;

    internal byte[] EncodeDelta(PortableVectorClock baseline, ulong baselineOrdinal,
        ulong targetOrdinal, CausalDeltaMode mode)
    {
        RequireSession(baseline);
        if (targetOrdinal <= baselineOrdinal ||
            mode is not (CausalDeltaMode.Monotonic or CausalDeltaMode.Signed))
            throw new ArgumentException("Invalid causal delta identity.");
        var writer = new ArrayBufferWriter<byte>();
        "UVD0"u8.CopyTo(writer.GetSpan(4)); writer.Advance(4);
        Session.TryWriteBytes(writer.GetSpan(16)); writer.Advance(16);
        writer.GetSpan(1)[0] = (byte)mode; writer.Advance(1);
        WriteVar(writer, baselineOrdinal);
        WriteVar(writer, targetOrdinal);
        SHA256.HashData(baseline.Encode(), writer.GetSpan(32)[..32]); writer.Advance(32);
        WriteDeltaBody(writer, baseline, mode);
        return writer.WrittenSpan.ToArray();
    }

    private void WriteDeltaBody(IBufferWriter<byte> writer, PortableVectorClock baseline, CausalDeltaMode mode)
    {
        var changes = new List<(ulong Dimension, UInt128 Value)>();
        int i = 0, j = 0;
        while (i < baseline.lanes.Length || j < lanes.Length)
        {
            ulong dimension, before = 0, after = 0;
            if (j == lanes.Length || i < baseline.lanes.Length &&
                baseline.lanes[i].Dimension < lanes[j].Dimension)
            {
                dimension = baseline.lanes[i].Dimension;
                before = baseline.lanes[i++].Counter;
            }
            else if (i == baseline.lanes.Length || lanes[j].Dimension < baseline.lanes[i].Dimension)
            {
                dimension = lanes[j].Dimension;
                after = lanes[j++].Counter;
            }
            else
            {
                dimension = lanes[j].Dimension;
                before = baseline.lanes[i++].Counter;
                after = lanes[j++].Counter;
            }
            if (before == after) continue;
            UInt128 encoded;
            if (mode == CausalDeltaMode.Monotonic)
            {
                if (after < before) throw new InvalidDataException("Causal counter regressed.");
                encoded = after - before;
            }
            else
            {
                // ZigZag of the exact signed difference of two uint64
                // values can require 65 bits, not just 64.
                encoded = EncodeSignedDifference(before, after);
            }
            changes.Add((dimension, encoded));
        }

        WriteVar(writer, (ulong)changes.Count);
        ulong previous = 0;
        foreach (var change in changes)
        {
            WriteVar(writer, change.Dimension - previous);
            WriteDeltaVar(writer, change.Value);
            previous = change.Dimension;
        }
    }

    internal static PortableVectorClock DecodeDelta(ReadOnlySpan<byte> bytes,
        PortableVectorClock baseline, ulong admittedBaselineOrdinal, ulong admittedTargetOrdinal,
        CausalDeltaMode admittedMode)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (admittedTargetOrdinal <= admittedBaselineOrdinal ||
            admittedMode is not (CausalDeltaMode.Monotonic or CausalDeltaMode.Signed) ||
            bytes.Length < DeltaHeader + 35 || !bytes[..4].SequenceEqual("UVD0"u8) ||
            new Guid(bytes.Slice(4, 16)) != baseline.Session || bytes[20] != (byte)admittedMode)
            throw new InvalidDataException("Invalid causal delta identity.");
        int offset = DeltaHeader;
        if (ReadVar(bytes, ref offset) != admittedBaselineOrdinal ||
            ReadVar(bytes, ref offset) != admittedTargetOrdinal || bytes.Length - offset < 32)
            throw new InvalidDataException("Causal delta ordinal mismatch.");
        if (!CryptographicOperations.FixedTimeEquals(bytes.Slice(offset, 32),
            SHA256.HashData(baseline.Encode())))
            throw new CryptographicException("Causal delta baseline content mismatch.");
        offset += 32;
        return ReadDeltaBody(bytes[offset..], baseline, admittedMode);
    }

    private static PortableVectorClock ReadDeltaBody(ReadOnlySpan<byte> bytes,
        PortableVectorClock baseline, CausalDeltaMode admittedMode)
    {
        int offset = 0;
        ulong count = ReadVar(bytes, ref offset);
        if (count > (ulong)(bytes.Length - offset) / 2)
            throw new InvalidDataException("Truncated causal delta.");
        var result = new List<CausalComponent>();
        int baselineIndex = 0;
        ulong previous = 0;
        for (ulong i = 0; i < count; i++)
        {
            ulong gap = ReadVar(bytes, ref offset);
            if ((i != 0 && gap == 0) || gap > ulong.MaxValue - previous)
                throw new InvalidDataException("Invalid causal delta dimension.");
            ulong dimension = previous + gap;
            previous = dimension;
            UInt128 encoded = ReadDeltaVar(bytes, ref offset);
            if (encoded == 0 || (admittedMode == CausalDeltaMode.Monotonic && encoded > ulong.MaxValue))
                throw new InvalidDataException("Invalid causal delta value.");
            while (baselineIndex < baseline.lanes.Length && baseline.lanes[baselineIndex].Dimension < dimension)
                result.Add(baseline.lanes[baselineIndex++]);
            ulong before = 0;
            if (baselineIndex < baseline.lanes.Length && baseline.lanes[baselineIndex].Dimension == dimension)
                before = baseline.lanes[baselineIndex++].Counter;
            ulong after = ApplyDifference(before, encoded, admittedMode);
            if (after != 0) result.Add(new(dimension, after));
        }
        while (baselineIndex < baseline.lanes.Length) result.Add(baseline.lanes[baselineIndex++]);
        if (offset != bytes.Length) throw new InvalidDataException("Trailing causal delta bytes.");
        return new(baseline.Session, result.ToArray());
    }

    internal static UInt128 EncodeSignedDifference(ulong before, ulong after) =>
        after >= before ? (UInt128)(after - before) * 2 : (UInt128)(before - after) * 2 - 1;

    internal static ulong ApplyDifference(ulong before, UInt128 encoded, CausalDeltaMode mode)
    {
        if (mode is not (CausalDeltaMode.Monotonic or CausalDeltaMode.Signed) ||
            encoded > (mode == CausalDeltaMode.Signed ? MaxZigZag : ulong.MaxValue))
            throw new InvalidDataException("Invalid causal delta value.");
        UInt128 magnitude = mode == CausalDeltaMode.Monotonic ? encoded : (encoded + (encoded & 1)) / 2;
        bool negative = mode == CausalDeltaMode.Signed && (encoded & 1) != 0;
        if (negative ? magnitude > before : magnitude > ulong.MaxValue - before)
            throw new InvalidDataException("Causal delta exceeds independent lane range.");
        return negative ? before - (ulong)magnitude : before + (ulong)magnitude;
    }

    private static void WriteDeltaVar(IBufferWriter<byte> writer, UInt128 value)
    {
        do
        {
            byte b = (byte)(value & 127);
            value >>= 7;
            writer.GetSpan(1)[0] = (byte)(b | (value != 0 ? 128 : 0));
            writer.Advance(1);
        } while (value != 0);
    }

    private static UInt128 ReadDeltaVar(ReadOnlySpan<byte> bytes, ref int offset)
    {
        UInt128 value = 0;
        for (int i = 0; i < 10; i++)
        {
            if (offset >= bytes.Length) throw new InvalidDataException("Truncated delta varint.");
            byte b = bytes[offset++];
            value |= (UInt128)(b & 127) << (7 * i);
            if ((b & 128) == 0)
            {
                if ((i != 0 && b == 0) || value > MaxZigZag)
                    throw new InvalidDataException("Noncanonical or overflowing delta varint.");
                return value;
            }
        }
        throw new InvalidDataException("Overflowing delta varint.");
    }
}
