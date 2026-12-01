using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Numerics;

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
    private bool acquired, disposed, sealedSegment;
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
            Bytes.Clear(); // canonical unused cells, never stale staging bytes
            Set(0, 1); Set(1, (ulong)width); Set(2, first);
            Set(3, 0); Set(4, HeaderCells); Set(5, (ulong)extent);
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

    private void Set(int cell, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(Bytes.Slice(cell * 8, 8), value);

    internal ulong First => first;
    internal int Count => count;

    /// <summary>False requests rotation without touching staging bytes or
    /// consuming the incoming ordinal. The caller owns the row.</summary>
    internal bool TryAppend(ReadOnlySpan<ulong> publicRow)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedSegment) throw new InvalidOperationException("Journal segment already sealed.");
        if (publicRow.Length != width || (ulong)count > ulong.MaxValue - first ||
            publicRow[4] != first + (ulong)count)
            throw new InvalidDataException("Invalid public journal row or ordinal.");
        ulong mask = 0;
        for (int i = 0; i < width; i++)
            if (publicRow[i] != 0) mask |= 1UL << i;
        int needed = 1 + BitOperations.PopCount(mask);
        int indexes = (count + 16) / 16;
        if (needed > extent - used - indexes) return false;
        int position = used;
        Set(position++, mask);
        for (int i = 0; i < width; i++)
            if (publicRow[i] != 0) Set(position++, publicRow[i]);
        if (count % 16 == 0) Set(extent - indexes, (ulong)used);
        used = position;
        count++;
        Set(4, (ulong)used);
        Set(3, (ulong)count);
        return true;
    }

    // Read the single-owner staging state without sealing or copying it.
    // All cells were created by TryAppend, not supplied by an untrusted file.
    internal bool TryRead(ulong ordinal, Span<ulong> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (destination.Length != width)
            throw new ArgumentException("Wrong destination row width.", nameof(destination));
        if (ordinal < first || ordinal - first >= (ulong)count) return false;
        int local = (int)(ordinal - first);
        int start = local / 16 * 16;
        int position = checked((int)Get(extent - local / 16 - 1));
        for (int i = start; i < local; i++)
            position += 1 + BitOperations.PopCount(Get(position));
        ulong mask = Get(position++);
        for (int i = 0; i < width; i++)
            destination[i] = (mask & (1UL << i)) != 0 ? Get(position++) : 0;
        return true;
    }

    private ulong Get(int cell) =>
        BinaryPrimitives.ReadUInt64LittleEndian(Bytes.Slice(cell * 8, 8));

    internal JournalStorageBlock Seal()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (count == 0) throw new InvalidOperationException("Cannot publish an empty segment.");
        Set(0, 2);
        sealedSegment = true;
        // The staging mapping is disposable scratch. Durability is provided
        // by the immutable block publication, not by flushing scratch.
        return JournalStorageBlock.FromPublic(Bytes);
    }

    /// <summary>Independent managed reader for the sealed UBC cell layout.
    /// Full structural validation is done on admission; callers can retain
    /// an admitted reader to avoid repeating the scan for every lookup.</summary>
    internal sealed class Reader
    {
        private readonly JournalStorageBlock block;
        private readonly int width, extent, used, count;
        private readonly ulong first;

        internal Reader(JournalStorageBlock block, int expectedWidth, ulong expectedFirst, ulong expectedCount)
        {
            ArgumentNullException.ThrowIfNull(block);
            if (block.Reference.Kind != JournalStorageKind.Public || block.Bytes.Length % 8 != 0 ||
                block.Bytes.Length < 9 * 8 || expectedWidth is not (10 or 12 or 17 or 39))
                throw new InvalidDataException("Invalid public journal segment.");
            this.block = block;
            extent = block.Bytes.Length / 8;
            width = expectedWidth; first = expectedFirst;
            ulong rawCount = Cell(3), rawUsed = Cell(4);
            if (Cell(0) != 2 || Cell(1) != (ulong)width || Cell(2) != first || first == 0 ||
                rawCount == 0 || rawCount != expectedCount || rawCount > (ulong)extent ||
                rawCount - 1 > ulong.MaxValue - first || rawUsed < HeaderCells ||
                rawUsed > (ulong)extent || Cell(5) != (ulong)extent)
                throw new InvalidDataException("Public journal segment header mismatch.");
            count = (int)rawCount; used = (int)rawUsed;
            if ((count + 15) / 16 > extent - used)
                throw new InvalidDataException("Overlapping journal segment index.");
            int offset = HeaderCells;
            for (int i = 0; i < count; i++)
            {
                if (i % 16 == 0 && Cell(extent - i / 16 - 1) != (ulong)offset)
                    throw new InvalidDataException("Invalid sparse journal index.");
                offset = Scan(offset, first + (ulong)i, Span<ulong>.Empty);
            }
            if (offset != used)
                throw new InvalidDataException("Invalid journal segment data extent.");
        }

        private ulong Cell(int index) =>
            BinaryPrimitives.ReadUInt64LittleEndian(block.Bytes.Slice(index * 8, 8));

        private int Scan(int offset, ulong ordinal, Span<ulong> destination)
        {
            if (offset < HeaderCells || offset >= used)
                throw new InvalidDataException("Truncated journal record.");
            ulong mask = Cell(offset++);
            if (mask >= (1UL << width) || BitOperations.PopCount(mask) > used - offset)
                throw new InvalidDataException("Invalid journal row mask.");
            for (int i = 0; i < width; i++)
            {
                ulong value = 0;
                if ((mask & (1UL << i)) != 0)
                {
                    value = Cell(offset++);
                    if (value == 0) throw new InvalidDataException("Noncanonical journal cell.");
                }
                if (i == 4 && value != ordinal)
                    throw new InvalidDataException("Journal row ordinal mismatch.");
                if (!destination.IsEmpty) destination[i] = value;
            }
            return offset;
        }

        internal bool TryRead(ulong ordinal, Span<ulong> destination)
        {
            if (destination.Length != width)
                throw new ArgumentException("Wrong destination row width.", nameof(destination));
            if (ordinal < first || ordinal - first >= (ulong)count) return false;
            int local = (int)(ordinal - first);
            int start = local / 16 * 16;
            int offset = checked((int)Cell(extent - local / 16 - 1));
            for (int i = start; i <= local; i++)
                offset = Scan(offset, first + (ulong)i, i == local ? destination : Span<ulong>.Empty);
            return true;
        }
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
