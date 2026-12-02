using System.Buffers.Binary;
using System.Numerics;

namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // UCP2 uniform-region counter plane. Presence bitmap identifies slots;
    // rank selects a packed lane. Candidates: absolute unsigned values,
    // unsigned deltas from a page minimum, or signed ZigZag deltas with
    // an absolute anchor every eight occupied slots. No cross-page chain.
    // Header: u64 mask, mode, width; then anchors and packed little-endian lanes.
    private const int PlaneHeader = 10, DeltaGroup = 8;
    private const byte AbsolutePlane = 0, MinimumPlane = 1, SignedPlane = 2;

    private static UInt128 MathMax(UInt128 a, UInt128 b) => a > b ? a : b;
    private static int Width(UInt128 value) => BitOperations.Log2((ulong)(value >> 64)) + 65;
    private static int LaneWidth(UInt128 value) =>
        value <= ulong.MaxValue ? (value == 0 ? 0 : BitOperations.Log2((ulong)value) + 1) : Width(value);

    private static byte[]? EncodeCounterPlane(ReadOnlySpan<byte> page)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(page[20..]);
        Span<ulong> values = stackalloc ulong[RegionsPerPage];
        ulong mask = 0;
        int n = 0;
        for (int i = 0; i < count; ++i)
        {
            var record = page.Slice(PageHeader + i * PageRecord, PageRecord);
            if (record[0] != 1) continue;
            mask |= 1UL << i;
            values[n++] = BinaryPrimitives.ReadUInt64LittleEndian(record[12..]);
        }
        if (n == 0) return null;
        return EncodeCounterValues(mask, values[..n]);
    }

    internal static byte[] EncodeCounterValues(ulong mask, ReadOnlySpan<ulong> values)
    {
        if (values.IsEmpty || values.Length > RegionsPerPage || BitOperations.PopCount(mask) != values.Length ||
            (mask >> RegionsPerPage) != 0)
            throw new ArgumentException("Invalid causal counter population.");
        ulong min = ulong.MaxValue, max = 0;
        UInt128 maximumSigned = 0;
        for (int i = 0; i < values.Length; ++i)
        {
            ulong value = values[i];
            if (value == 0) throw new InvalidDataException("Zero causal counter.");
            min = Math.Min(min, value); max = Math.Max(max, value);
            if (i % DeltaGroup != 0)
                maximumSigned = MathMax(maximumSigned, PortableVectorClock.EncodeSignedDifference(values[i - 1], value));
        }
        int n = values.Length, groups = (n + DeltaGroup - 1) / DeltaGroup;
        byte mode = AbsolutePlane;
        int width = LaneWidth(max), best = PlaneHeader + (n * width + 7) / 8;
        int minimumBits = LaneWidth(max - min);
        int minimumBytes = PlaneHeader + 8 + (n * minimumBits + 7) / 8;
        if (minimumBytes < best) { mode = MinimumPlane; width = minimumBits; best = minimumBytes; }
        int signedBits = LaneWidth(maximumSigned);
        int signedBytes = PlaneHeader + groups * 8 + ((n - groups) * signedBits + 7) / 8;
        if (signedBytes < best) { mode = SignedPlane; width = signedBits; best = signedBytes; }
        var result = new byte[best];
        BinaryPrimitives.WriteUInt64LittleEndian(result, mask);
        result[8] = mode; result[9] = (byte)width;
        int payloadStart = PlaneHeader + (mode == MinimumPlane ? 8 : mode == SignedPlane ? groups * 8 : 0);
        if (mode == MinimumPlane) BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(PlaneHeader), min);
        int lane = 0;
        for (int i = 0; i < n; ++i)
        {
            if (mode == SignedPlane && i % DeltaGroup == 0)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(PlaneHeader + i / DeltaGroup * 8), values[i]);
                continue;
            }
            UInt128 value = mode == SignedPlane ? PortableVectorClock.EncodeSignedDifference(values[i - 1], values[i])
                : mode == MinimumPlane ? values[i] - min : values[i];
            CausalPackedBits.WriteWide(result.AsSpan(payloadStart), (ulong)(lane++ * width), width, value);
        }
        return result;
    }

    internal static void ValidateCounterPlane(ReadOnlySpan<byte> plane, int count)
    {
        if (plane.Length < PlaneHeader || count < 1 || count > RegionsPerPage)
            throw new InvalidDataException("Truncated causal counter plane.");
        ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(plane);
        byte mode = plane[8]; int width = plane[9];
        int n = BitOperations.PopCount(mask);
        if (n == 0 || (mask >> count) != 0 || mode > SignedPlane ||
            width > (mode == SignedPlane ? 65 : 64) || (mode == AbsolutePlane && width == 0))
            throw new InvalidDataException("Invalid causal counter plane header.");
        int groups = (n + DeltaGroup - 1) / DeltaGroup;
        int anchors = mode == MinimumPlane ? 1 : mode == SignedPlane ? groups : 0;
        int lanes = mode == SignedPlane ? n - groups : n;
        int bits = lanes * width;
        if (plane.Length != PlaneHeader + anchors * 8 + (bits + 7) / 8 ||
            (bits % 8 != 0 && (plane[^1] >> (bits % 8)) != 0))
            throw new InvalidDataException("Invalid causal counter plane extent or padding.");
        for (int i = 0; i < anchors; ++i)
            if (BinaryPrimitives.ReadUInt64LittleEndian(plane[(PlaneHeader + i * 8)..]) == 0)
                throw new InvalidDataException("Zero causal counter anchor.");
    }

    internal static ulong ReadPlaneCounter(ReadOnlySpan<byte> plane, int slot)
    {
        ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(plane);
        if (slot < 0 || slot >= RegionsPerPage || ((mask >> slot) & 1) == 0)
            throw new InvalidDataException("Missing causal counter lane.");
        int rank = BitOperations.PopCount(mask & ((1UL << slot) - 1));
        byte mode = plane[8]; int width = plane[9];
        if (mode == AbsolutePlane)
        {
            ulong value = CausalPackedBits.Read(plane[PlaneHeader..], (ulong)(rank * width), width);
            if (value == 0) throw new InvalidDataException("Zero packed causal counter.");
            return value;
        }
        if (mode == MinimumPlane)
        {
            ulong anchor = BinaryPrimitives.ReadUInt64LittleEndian(plane[PlaneHeader..]);
            ulong delta = CausalPackedBits.Read(plane[(PlaneHeader + 8)..], (ulong)(rank * width), width);
            return PortableVectorClock.ApplyDifference(anchor, delta, CausalDeltaMode.Monotonic);
        }
        int group = rank / DeltaGroup, inGroup = rank % DeltaGroup;
        int groups = (BitOperations.PopCount(mask) + DeltaGroup - 1) / DeltaGroup;
        ulong counter = BinaryPrimitives.ReadUInt64LittleEndian(plane[(PlaneHeader + group * 8)..]);
        var payload = plane[(PlaneHeader + groups * 8)..];
        for (int i = 0; i < inGroup; ++i)
        {
            int lane = group * (DeltaGroup - 1) + i;
            UInt128 delta = CausalPackedBits.ReadWide(payload, (ulong)(lane * width), width);
            counter = PortableVectorClock.ApplyDifference(counter, delta, CausalDeltaMode.Signed);
            if (counter == 0) throw new InvalidDataException("Zero reconstructed causal counter.");
        }
        return counter;
    }
}
