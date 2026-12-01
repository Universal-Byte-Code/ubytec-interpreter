using System.Buffers;
using System.Numerics;

namespace Ubytec.Language.Portable;

internal enum CausalVectorEncoding : byte { Sparse = 0, Bitmap = 1, Packed = 2 }

internal sealed partial class PortableVectorClock
{
    // UVC1: magic, session, mode, then one of three self-contained bodies.
    // Sparse: UVC0 body. Bitmap: base, span, presence bits, nonzero varints.
    // Packed: base, span, lane bit width, contiguous little-endian bit lanes.
    // Dense candidates are sized analytically, never allocated for a huge
    // dimension gap. Ties prefer Sparse, then Bitmap, then Packed.
    private const int AdaptiveHeader = 21;

    private static int VarSize(ulong value) =>
        value == 0 ? 1 : (BitOperations.Log2(value) / 7) + 1;

    private (CausalVectorEncoding Mode, int Bytes, ulong Span, int Bits) ChooseEncoding()
    {
        UInt128 sparse = (uint)(AdaptiveHeader + VarSize((ulong)lanes.Length));
        UInt128 values = 0;
        ulong previous = 0, maximum = 0;
        foreach (var lane in lanes)
        {
            int valueBytes = VarSize(lane.Counter);
            sparse += (uint)(VarSize(lane.Dimension - previous) + valueBytes);
            values += (uint)valueBytes;
            previous = lane.Dimension;
            maximum = Math.Max(maximum, lane.Counter);
        }
        var mode = CausalVectorEncoding.Sparse;
        UInt128 best = sparse;
        ulong span = 0;
        int bits = 0;
        if (lanes.Length != 0 && lanes[^1].Dimension - lanes[0].Dimension != ulong.MaxValue)
        {
            span = lanes[^1].Dimension - lanes[0].Dimension + 1;
            bits = BitOperations.Log2(maximum) + 1;
            UInt128 framing = (uint)(AdaptiveHeader + VarSize(lanes[0].Dimension) + VarSize(span));
            UInt128 bitmap = framing + ((UInt128)span + 7) / 8 + values;
            UInt128 packed = framing + 1 + ((UInt128)span * (uint)bits + 7) / 8;
            if (bitmap < best) { best = bitmap; mode = CausalVectorEncoding.Bitmap; }
            if (packed < best) { best = packed; mode = CausalVectorEncoding.Packed; }
        }
        return (mode, checked((int)best), span, bits);
    }

    internal byte[] EncodeAdaptive()
    {
        var choice = ChooseEncoding();
        var writer = new ArrayBufferWriter<byte>(choice.Bytes);
        "UVC1"u8.CopyTo(writer.GetSpan(4)); writer.Advance(4);
        Session.TryWriteBytes(writer.GetSpan(16)); writer.Advance(16);
        writer.GetSpan(1)[0] = (byte)choice.Mode; writer.Advance(1);
        if (choice.Mode == CausalVectorEncoding.Sparse)
        {
            WriteVar(writer, (ulong)lanes.Length);
            ulong previous = 0;
            foreach (var lane in lanes)
            {
                WriteVar(writer, lane.Dimension - previous);
                WriteVar(writer, lane.Counter);
                previous = lane.Dimension;
            }
        }
        else
        {
            ulong first = lanes[0].Dimension;
            WriteVar(writer, first);
            WriteVar(writer, choice.Span);
            if (choice.Mode == CausalVectorEncoding.Bitmap)
            {
                int count = checked((int)(((UInt128)choice.Span + 7) / 8));
                Span<byte> mask = writer.GetSpan(count)[..count];
                mask.Clear();
                foreach (var lane in lanes)
                {
                    ulong index = lane.Dimension - first;
                    mask[(int)(index / 8)] |= (byte)(1 << (int)(index % 8));
                }
                writer.Advance(count);
                foreach (var lane in lanes) WriteVar(writer, lane.Counter);
            }
            else
            {
                writer.GetSpan(1)[0] = (byte)choice.Bits; writer.Advance(1);
                int count = checked((int)(((UInt128)choice.Span * (uint)choice.Bits + 7) / 8));
                Span<byte> payload = writer.GetSpan(count)[..count];
                payload.Clear();
                foreach (var lane in lanes)
                {
                    ulong bit = checked((lane.Dimension - first) * (ulong)choice.Bits);
                    for (int i = 0; i < choice.Bits; i++, bit++)
                        if (((lane.Counter >> i) & 1) != 0)
                            payload[(int)(bit / 8)] |= (byte)(1 << (int)(bit % 8));
                }
                writer.Advance(count);
            }
        }
        if (writer.WrittenCount != choice.Bytes) throw new InvalidOperationException("Vector size mismatch.");
        return writer.WrittenSpan.ToArray();
    }

    internal static PortableVectorClock DecodeAdaptive(ReadOnlySpan<byte> bytes, Guid admittedSession)
    {
        if (admittedSession == Guid.Empty || bytes.Length < AdaptiveHeader + 1 ||
            !bytes[..4].SequenceEqual("UVC1"u8) || new Guid(bytes.Slice(4, 16)) != admittedSession)
            throw new InvalidDataException("Invalid adaptive causal identity.");
        var mode = (CausalVectorEncoding)bytes[20];
        int offset = AdaptiveHeader;
        var result = new List<CausalComponent>();
        if (mode == CausalVectorEncoding.Sparse)
        {
            ulong count = ReadVar(bytes, ref offset);
            if (count > (ulong)(bytes.Length - offset) / 2)
                throw new InvalidDataException("Truncated sparse causal vector.");
            ulong previous = 0;
            for (ulong i = 0; i < count; i++)
            {
                ulong gap = ReadVar(bytes, ref offset), counter = ReadVar(bytes, ref offset);
                if ((i != 0 && gap == 0) || gap > ulong.MaxValue - previous || counter == 0)
                    throw new InvalidDataException("Invalid sparse causal lane.");
                previous += gap;
                result.Add(new(previous, counter));
            }
        }
        else if (mode is CausalVectorEncoding.Bitmap or CausalVectorEncoding.Packed)
        {
            ulong first = ReadVar(bytes, ref offset), span = ReadVar(bytes, ref offset);
            if (span == 0 || span - 1 > ulong.MaxValue - first)
                throw new InvalidDataException("Invalid dense causal dimension range.");
            int bits = 1;
            if (mode == CausalVectorEncoding.Packed)
            {
                if (offset >= bytes.Length || bytes[offset] is < 1 or > 64)
                    throw new InvalidDataException("Invalid packed causal lane width.");
                bits = bytes[offset++];
            }
            UInt128 payloadBits = (UInt128)span * (uint)bits;
            UInt128 extent = (payloadBits + 7) / 8;
            if (extent > (uint)(bytes.Length - offset))
                throw new InvalidDataException("Truncated dense causal vector.");
            var payload = bytes.Slice(offset, (int)extent);
            offset += (int)extent;
            int remainder = (int)(payloadBits % 8);
            if (remainder != 0 && (payload[^1] >> remainder) != 0)
                throw new InvalidDataException("Nonzero causal padding.");
            // Every dimension examined consumes at least one encoded bit.
            // No allocation proportional to an unencoded dimension gap.
            for (ulong index = 0; index < span; index++)
            {
                ulong value = 0;
                if (mode == CausalVectorEncoding.Bitmap)
                {
                    if ((payload[(int)(index / 8)] & (1 << (int)(index % 8))) == 0) continue;
                    value = ReadVar(bytes, ref offset);
                    if (value == 0) throw new InvalidDataException("Zero bitmap causal lane.");
                }
                else
                {
                    ulong bit = index * (ulong)bits;
                    for (int i = 0; i < bits; i++, bit++)
                        if ((payload[(int)(bit / 8)] & (1 << (int)(bit % 8))) != 0)
                            value |= 1UL << i;
                }
                if (value != 0) result.Add(new(first + index, value));
            }
            if (result.Count == 0 || result[0].Dimension != first ||
                result[^1].Dimension != first + (span - 1))
                throw new InvalidDataException("Nonminimal dense causal range.");
        }
        else throw new InvalidDataException("Unknown adaptive causal mode.");
        if (offset != bytes.Length) throw new InvalidDataException("Trailing adaptive causal bytes.");
        var clock = new PortableVectorClock(admittedSession, result.ToArray());
        var canonical = clock.ChooseEncoding();
        if (canonical.Mode != mode || canonical.Bytes != bytes.Length ||
            !clock.EncodeAdaptive().AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("Noncanonical adaptive causal representation.");
        return clock;
    }
}
