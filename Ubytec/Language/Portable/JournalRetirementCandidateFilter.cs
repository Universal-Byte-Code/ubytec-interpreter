using System.IO.MemoryMappedFiles;
using System.Globalization;

namespace Ubytec.Language.Portable;

internal sealed record JournalRetirementFilterOptions(double FalsePositiveRate = 0.001,
    int MemoryBudgetBytes = 1 << 20, JournalStorageAccess Access = JournalStorageAccess.Mapped);

/// <summary>Ephemeral candidate-sized Bloom filter. Memory budget controls
/// the managed image or buffered page cache, not capacity. Mapped mode
/// uses OS demand paging; OS residency is not a hard managed-memory bound.
/// False positives only add marking work. Any unrepresentable capacity
/// disables filtering conservatively rather than limiting the journal.
/// </summary>
internal sealed class JournalRetirementCandidateFilter : IDisposable
{
    private const int PageBytes = 4096;
    private readonly byte[]? memory;
    private readonly FileStream? file;
    private MemoryMappedFile? mapping;
    private MemoryMappedViewAccessor? view;
    private readonly Page?[]? pages;
    private sealed class Page(long number, byte[] bytes)
    {
        internal readonly long Number = number;
        internal readonly byte[] Bytes = bytes;
        internal bool Dirty;
    }
    private bool sealedFilter, disposed;
    internal ulong BitCount { get; }
    internal int HashCount { get; }
    internal bool IsMapped => view is not null;
    internal bool IsFileBacked => file is not null;
    internal double EstimatedFalsePositiveRate(long count) => BitCount == 0 ? 1 :
        Math.Pow(1 - Math.Exp(-(double)HashCount * count / BitCount), HashCount);

    internal JournalRetirementCandidateFilter(long expectedCount, string scratchDirectory,
        JournalRetirementFilterOptions? options = null)
    {
        options ??= new();
        if (expectedCount < 0 || !double.IsFinite(options.FalsePositiveRate) ||
            options.FalsePositiveRate <= 0 || options.FalsePositiveRate >= 1 ||
            options.MemoryBudgetBytes < PageBytes ||
            options.Access is not (JournalStorageAccess.Buffered or JournalStorageAccess.Mapped))
            throw new ArgumentOutOfRangeException(nameof(options));
        double ln2 = Math.Log(2);
        double requestedBits = Math.Ceiling(Math.Max(1L, expectedCount) *
            -Math.Log(options.FalsePositiveRate) / (ln2 * ln2));
        // Limit only the optional accelerator, never the number of events.
        // Leave enough margin for byte rounding and signed file offsets.
        if (!double.IsFinite(requestedBits) || requestedBits >= (double)(1UL << 63))
            return;
        long bytes = Math.Max(1L, checked((long)Math.Ceiling(requestedBits / 8)));
        BitCount = checked((ulong)bytes * 8);
        HashCount = Math.Max(1, checked((int)Math.Round(-Math.Log(options.FalsePositiveRate) / ln2)));
        if (bytes <= options.MemoryBudgetBytes)
        {
            memory = new byte[(int)bytes];
            return;
        }
        Directory.CreateDirectory(scratchDirectory);
        file = new FileStream(Path.Combine(scratchDirectory, Guid.NewGuid().ToString("N") + ".bloom"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, PageBytes, FileOptions.DeleteOnClose);
        try
        {
            file.SetLength(bytes);
            if (options.Access == JournalStorageAccess.Mapped)
            {
                try
                {
                    mapping = MemoryMappedFile.CreateFromFile(file, null, bytes,
                        MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                    view = mapping.CreateViewAccessor(0, bytes, MemoryMappedFileAccess.ReadWrite);
                }
                catch (Exception ex) when (ex is NotSupportedException or IOException or UnauthorizedAccessException)
                {
                    view?.Dispose(); view = null;
                    mapping?.Dispose(); mapping = null;
                }
            }
            if (view is null)
                pages = new Page?[options.MemoryBudgetBytes / PageBytes];
        }
        catch
        {
            view?.Dispose();
            mapping?.Dispose();
            file.Dispose();
            throw;
        }
    }

    private Page GetPage(long offset)
    {
        long number = offset / PageBytes;
        int slot = (int)(number % pages!.Length);
        var page = pages[slot];
        if (page is not null && page.Number == number) return page;
        if (page is not null) WritePage(page);
        byte[] buffer = page?.Bytes ?? new byte[PageBytes];
        long start = number * PageBytes;
        int length = (int)Math.Min(PageBytes, file!.Length - start);
        file.Position = start;
        file.ReadExactly(buffer.AsSpan(0, length));
        page = new(number, buffer);
        pages[slot] = page;
        return page;
    }

    private void WritePage(Page page)
    {
        if (!page.Dirty) return;
        long start = page.Number * PageBytes;
        int length = (int)Math.Min(PageBytes, file!.Length - start);
        file.Position = start;
        file.Write(page.Bytes.AsSpan(0, length));
        page.Dirty = false;
    }

    private bool AccessBit(ulong bit, bool set)
    {
        long offset = (long)(bit >> 3);
        byte mask = (byte)(1 << (int)(bit & 7));
        if (memory is not null)
        {
            if (set) memory[(int)offset] |= mask;
            return (memory[(int)offset] & mask) != 0;
        }
        if (view is not null)
        {
            byte value = view.ReadByte(offset);
            if (set && (value & mask) == 0) view.Write(offset, value |= mask);
            return (value & mask) != 0;
        }
        var page = GetPage(offset);
        int index = (int)(offset % PageBytes);
        if (set && (page.Bytes[index] & mask) == 0)
        {
            page.Bytes[index] |= mask;
            page.Dirty = true;
        }
        return (page.Bytes[index] & mask) != 0;
    }

    private bool Probe(JournalStorageReference reference, bool set)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (BitCount == 0) return true;
        // Two independent 64-bit lanes of the physical SHA-256 digest.
        // UInt128 prevents wraparound before reducing modulo the bit count.
        ulong first = ulong.Parse(reference.Digest.AsSpan(0, 16), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture);
        ulong step = ulong.Parse(reference.Digest.AsSpan(16, 16), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture) | 1UL;
        for (int i = 0; i < HashCount; ++i)
        {
            ulong bit = (ulong)(((UInt128)first + (UInt128)(uint)i * step) % BitCount);
            if (!AccessBit(bit, set)) return false;
        }
        return true;
    }

    internal void Add(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedFilter) throw new InvalidOperationException("Candidate filter is sealed.");
        _ = Probe(reference, true);
    }

    internal void Seal()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (pages is not null)
            foreach (var page in pages)
                if (page is not null) WritePage(page);
        sealedFilter = true;
    }

    internal bool MayContain(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!sealedFilter) throw new InvalidOperationException("Candidate filter is incomplete.");
        return Probe(reference, false);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { view?.Dispose(); }
        finally
        {
            try { mapping?.Dispose(); }
            finally { file?.Dispose(); }
        }
    }
}
