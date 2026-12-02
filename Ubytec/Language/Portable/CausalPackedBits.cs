namespace Ubytec.Language.Portable;

/// <summary>Shared little-endian variable-width unsigned integer lanes.
/// Callers validate payload extent, lane width and canonical padding.</summary>
internal static class CausalPackedBits
{
    internal static void Write(Span<byte> payload, ulong bit, int width, ulong value)
    {
        for (int i = 0; i < width; ++i, ++bit)
            if (((value >> i) & 1) != 0)
                payload[checked((int)(bit / 8))] |= (byte)(1 << (int)(bit % 8));
    }

    internal static ulong Read(ReadOnlySpan<byte> payload, ulong bit, int width)
    {
        ulong value = 0;
        for (int i = 0; i < width; ++i, ++bit)
            if ((payload[checked((int)(bit / 8))] & (1 << (int)(bit % 8))) != 0)
                value |= 1UL << i;
        return value;
    }
}
