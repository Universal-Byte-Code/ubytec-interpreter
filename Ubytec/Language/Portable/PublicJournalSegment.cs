using System.IO.MemoryMappedFiles;

namespace Ubytec.Language.Portable;

/// <summary>Single-owner public staging chunk, with the same little-endian
/// six-cell header, sparse row codec and stride-16 index as typed-journal.ubc.
/// This is trusted PUBLIC input only. Never pass a secret row to this type.
/// Mapped staging files are not committed history; a sealed immutable copy
/// is published through the block store. No implicit mmap downgrade.</summary>
internal sealed unsafe class PublicJournalSegment : IDisposable
{
    private const int HeaderCells = 6;
    private readonly int width, extent;
    private readonly ulong first;
    private byte[]? buffer;
    private FileStream? file;
    private MemoryMappedFile? mapping;
    private MemoryMappedViewAccessor? view;
    private byte* pointer;
    private bool acquired, disposed;
    private int count, used = HeaderCells;

    internal PublicJournalSegment(string stagingDirectory, JournalStorageAccess access,
        int width, int extent, ulong first)
    {
        if (width is not (10 or 12 or 17 or 39) || extent < HeaderCells + width + 2 ||
            extent > JournalStorageReference.MaximumBytes / 8 || first == 0)
            throw new InvalidDataException("Invalid public journal segment extent or identity.");
        this.width = width; this.extent = extent; this.first = first;
        try
        {
            switch (access)
            {
                case JournalStorageAccess.Buffered:
                    buffer = new byte[extent * 8];
                    break;
                case JournalStorageAccess.Mapped:
                    Directory.CreateDirectory(stagingDirectory);
                    string path = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N") + ".staging");
                    file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                        bufferSize: 4096, FileOptions.DeleteOnClose);
                    file.SetLength(extent * 8L);
                    mapping = MemoryMappedFile.CreateFromFile(file, null, 0,
                        MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                    view = mapping.CreateViewAccessor(0, extent * 8L, MemoryMappedFileAccess.ReadWrite);
                    view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                    acquired = true;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(access));
            }
            JournalSegmentCodec.Initialize(Bytes, width, first);
        }
        catch { Dispose(); throw; }
    }

    private Span<byte> Bytes
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return buffer is not null ? buffer :
                new Span<byte>(pointer + view!.PointerOffset, extent * 8);
        }
    }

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

        internal Reader(JournalStorageBlock block, int expectedWidth, ulong expectedFirst, ulong expectedCount)
        {
            ArgumentNullException.ThrowIfNull(block);
            if (block.Reference.Kind != JournalStorageKind.Public)
                throw new InvalidDataException("Expected public journal segment.");
            JournalSegmentCodec.Validate(block.Bytes, expectedWidth, expectedFirst, expectedCount);
            this.block = block;
            width = expectedWidth; first = expectedFirst; count = checked((int)expectedCount);
        }

        internal bool TryRead(ulong ordinal, Span<ulong> destination) =>
            JournalSegmentCodec.TryRead(block.Bytes, width, first, count, ordinal, destination);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (acquired)
        {
            view!.SafeMemoryMappedViewHandle.ReleasePointer();
            acquired = false;
        }
        pointer = null;
        view?.Dispose(); mapping?.Dispose(); file?.Dispose();
        buffer = null;
    }
}
