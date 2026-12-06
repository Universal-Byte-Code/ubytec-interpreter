namespace Ubytec.Language.Portable;

/// <summary>Single-owner public staging chunk, with the same little-endian
/// six-cell header, sparse row codec and stride-16 index as typed-journal.ubc.
/// This is trusted PUBLIC input only. Never pass a secret row to this type.
/// Mapped staging files are not committed history; a sealed immutable copy
/// is published through the block store. No implicit mmap downgrade.</summary>
internal sealed class PublicJournalSegment : IDisposable
{
    private const int HeaderCells = 6;
    private readonly int width;
    private readonly ulong first;
    private readonly PublicJournalStagingBuffer staging;
    private int count, used = HeaderCells;

    internal PublicJournalSegment(string stagingDirectory, JournalStorageAccess access,
        int width, int extent, ulong first)
    {
        if (width is not (10 or 12 or 17 or 39) || extent < HeaderCells + width + 2 ||
            extent > JournalStorageReference.MaximumBytes / 8 || first == 0)
            throw new InvalidDataException("Invalid public journal segment extent or identity.");
        this.width = width; this.first = first;
        staging = new(stagingDirectory, access, checked(extent * 8));
        try { JournalSegmentCodec.Initialize(Bytes, width, first); }
        catch { staging.Dispose(); throw; }
    }

    private Span<byte> Bytes => staging.Bytes;

    internal ulong First => first;
    internal int Count => count;

    internal bool TryAppend(ReadOnlySpan<ulong> publicRow) =>
        JournalSegmentCodec.TryAppend(Bytes, width, first, ref count, ref used, publicRow);

    internal bool TryRead(ulong ordinal, Span<ulong> destination) =>
        JournalSegmentCodec.TryRead(Bytes, width, first, count, ordinal, destination);

    internal JournalStorageBlock Seal()
    {
        JournalSegmentCodec.Seal(Bytes, count);
        return JournalStorageBlock.FromPublic(Bytes);
    }

    internal sealed class Reader
    {
        private readonly JournalStorageBlock block;
        private readonly int width, count;
        private readonly ulong first;
        internal bool IsVirtual { get; }

        internal Reader(JournalStorageBlock block, int expectedWidth, ulong expectedFirst, ulong expectedCount)
        {
            ArgumentNullException.ThrowIfNull(block);
            if (block.Reference.Kind != JournalStorageKind.Public)
                throw new InvalidDataException("Expected public journal segment.");
            IsVirtual = JournalSegmentCodec.ValidatePublic(block.Bytes, expectedWidth, expectedFirst, expectedCount);
            this.block = block;
            width = expectedWidth; first = expectedFirst; count = checked((int)expectedCount);
        }

        internal bool TryRead(ulong ordinal, Span<ulong> destination) =>
            IsVirtual
                ? JournalSegmentCodec.TryReadVirtualPublic(block.Bytes, first, count, ordinal, destination)
                : JournalSegmentCodec.TryRead(block.Bytes, width, first, count, ordinal, destination);
    }

    public void Dispose() => staging.Dispose();
}
