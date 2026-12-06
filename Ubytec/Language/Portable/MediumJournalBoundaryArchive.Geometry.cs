using System.Buffers;
using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class MediumJournalBoundaryArchive
{
    // VBP7: exact geometric surface across the event and dimension axes.
    // C(i,d) = value(i) inside [start(i),end(i)), zero elsewhere.
    // All three functions are integer affine over the table's row index.
    // No page pins, floating point, approximate fit or event replay.
    // Parameters use 65-bit zigzag for signed differences, and endpoints
    // are 65-bit unsigned (exclusive end can be 2^64).
    private static readonly Int128 GeometryEnd = (Int128)1 << 64;
    internal sealed record AffineSurface(Int128 Start, Int128 End, Int128 Value,
        Int128 StartStep, Int128 EndStep, Int128 ValueStep)
    {
        internal PortableCausalBoundary.UniformInterval Row(ulong index)
        {
            Int128 start = checked(Start + StartStep * index);
            Int128 end = checked(End + EndStep * index);
            Int128 value = checked(Value + ValueStep * index);
            if (start < 0 || end < start || end > GeometryEnd || value < 0 || value > ulong.MaxValue ||
                (start == end ? start != 0 || value != 0 : value == 0))
                throw new InvalidDataException("Invalid affine causal row.");
            return new((UInt128)start, (UInt128)end, (ulong)value);
        }
    }

    internal static AffineSurface? FitAffineSurface(PortableCausalBoundary[] roots)
    {
        if (roots.Length == 0 || !roots[0].TryUniformInterval(out var first)) return null;
        var second = first;
        if (roots.Length > 1 && !roots[1].TryUniformInterval(out second)) return null;
        var surface = new AffineSurface((Int128)first.Start, (Int128)first.End, first.Counter,
            (Int128)second.Start - (Int128)first.Start, (Int128)second.End - (Int128)first.End,
            (Int128)second.Counter - first.Counter);
        for (int i = 0; i < roots.Length; ++i)
        {
            if (roots[i].Session != roots[0].Session || !roots[i].TryUniformInterval(out var actual)) return null;
            // Do not assume the affine extrapolation remains in bounds.
            try { if (surface.Row((ulong)i) != actual) return null; }
            catch (InvalidDataException) { return null; }
        }
        return surface;
    }

    private static void WriteGeometryVar(ArrayBufferWriter<byte> writer, UInt128 value)
    {
        do
        {
            byte next = (byte)(value & 127);
            value >>= 7;
            writer.GetSpan(1)[0] = (byte)(next | (value != 0 ? 128 : 0));
            writer.Advance(1);
        } while (value != 0);
    }

    private static UInt128 ReadGeometryVar(ReadOnlySpan<byte> bytes, ref int offset)
    {
        UInt128 result = 0;
        // 66 bits are needed to zigzag +/-2^64. Limit to ten bytes.
        for (int i = 0; i < 10; ++i)
        {
            if (offset >= bytes.Length) throw new InvalidDataException("Truncated geometric parameter.");
            byte next = bytes[offset++];
            result |= (UInt128)(next & 127) << (i * 7);
            if ((next & 128) == 0)
            {
                if (i != 0 && (next & 127) == 0) throw new InvalidDataException("Noncanonical geometric parameter.");
                return result;
            }
        }
        throw new InvalidDataException("Oversized geometric parameter.");
    }

    private static UInt128 Zig(Int128 value) => value < 0 ? (UInt128)(-value) * 2 - 1 : (UInt128)value * 2;
    private static Int128 Unzig(UInt128 value) => (value & 1) != 0
        ? -(Int128)((value >> 1) + 1) : (Int128)(value >> 1);

    internal static byte[] EncodeAffineTable(ReadOnlySpan<byte> anchor, AffineSurface surface)
    {
        if (anchor.Length != HeaderBytes) throw new ArgumentException("Invalid geometric anchor.");
        var payload = new ArrayBufferWriter<byte>();
        WriteAffineParameters(payload, surface);
        var table = new byte[HeaderBytes + payload.WrittenCount];
        anchor.CopyTo(table);
        "VBP7"u8.CopyTo(table);
        payload.WrittenSpan.CopyTo(table.AsSpan(HeaderBytes));
        return table;
    }

    private static void WriteAffineParameters(ArrayBufferWriter<byte> payload, AffineSurface surface)
    {
        WriteGeometryVar(payload, checked((UInt128)surface.Start));
        WriteGeometryVar(payload, checked((UInt128)surface.End));
        WriteGeometryVar(payload, checked((UInt128)surface.Value));
        WriteGeometryVar(payload, Zig(surface.StartStep));
        WriteGeometryVar(payload, Zig(surface.EndStep));
        WriteGeometryVar(payload, Zig(surface.ValueStep));
    }

    private static AffineSurface ReadAffineParameters(ReadOnlySpan<byte> bytes, ref int offset)
    {
        Span<Int128> values = stackalloc Int128[6];
        for (int i = 0; i < values.Length; ++i)
        {
            UInt128 value = ReadGeometryVar(bytes, ref offset);
            if (value > ((UInt128)GeometryEnd << (i < 3 ? 0 : 1)))
                throw new InvalidDataException("Geometric parameter exceeds domain.");
            values[i] = i < 3 ? (Int128)value : Unzig(value);
        }
        return new(values[0], values[1], values[2], values[3], values[4], values[5]);
    }

    internal static AffineSurface DecodeAffineTable(ReadOnlySpan<byte> bytes, ulong count)
    {
        if (count == 0 || bytes.Length < HeaderBytes + 6 || bytes.Length > HeaderBytes + 60 ||
            !bytes[..4].SequenceEqual("VBP7"u8))
            throw new InvalidDataException("Invalid geometric table extent.");
        int offset = HeaderBytes;
        var surface = ReadAffineParameters(bytes, ref offset);
        if (offset != bytes.Length) throw new InvalidDataException("Trailing geometric bytes.");
        // All numeric bounds are affine inequalities, so endpoint checks
        // suffice, except empty-row canonicality at a boundary. If both
        // endpoint widths are zero, every row is empty.
        try
        {
            _ = surface.Row(0);
            _ = surface.Row(count - 1);
            // Counter positivity on a nonempty interval also follows
            // from endpoint positivity and affine interpolation.
        }
        catch (OverflowException e) { throw new InvalidDataException("Geometric parameter overflow.", e); }
        return surface;
    }

    private static RootRecipe ReadAffineRoot(ReadOnlySpan<byte> bytes, ulong count, ulong index)
    {
        if (index >= count) throw new InvalidDataException("Invalid geometric row.");
        return new(null, null, Geometry: DecodeAffineTable(bytes, count).Row(index));
    }

    internal static ulong GeometricCounter(PortableCausalBoundary.UniformInterval interval, ulong dimension) =>
        (UInt128)dimension >= interval.Start && (UInt128)dimension < interval.End ? interval.Counter : 0;
}
