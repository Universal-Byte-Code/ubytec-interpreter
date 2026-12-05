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
    private bool sealedFilter, disposed, buildFailed, building;
    internal ulong BitCount { get; }
    internal int HashCount { get; }
    internal bool IsMapped => view is not null;
    internal ulong PageReads { get; private set; }
    internal ulong PageWrites { get; private set; }
    internal bool IsBlocked => BitCount > PageBytes * 8UL;
    internal ulong PageCount => IsBlocked ? BitCount / (PageBytes * 8UL) : 1;
    internal bool NeedsPartitionedBuild => IsFileBacked && PageCount > buildPages;
    private readonly ulong buildPages;
    internal ulong PartitionPasses { get; private set; }
    internal ulong PartitionRecords { get; private set; }
    internal bool IsFileBacked => file is not null;
    // Mean-load approximation. Block occupancy variation and repeated
    // probes can shift the measured rate; the exact index remains authoritative.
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
        buildPages = (ulong)(options.MemoryBudgetBytes / PageBytes);
        double ln2 = Math.Log(2);
        double requestedBits = Math.Ceiling(Math.Max(1L, expectedCount) *
            -Math.Log(options.FalsePositiveRate) / (ln2 * ln2));
        // Limit only the optional accelerator, never the number of events.
        // Leave enough margin for byte rounding and signed file offsets.
        if (!double.IsFinite(requestedBits) || requestedBits >= (double)(1UL << 63))
            return;
        long bytes = Math.Max(1L, checked((long)Math.Ceiling(requestedBits / 8)));
        if (bytes > PageBytes)
        {
            // Blocked Bloom: 2% sizing headroom accounts for ordinary
            // statistical variation in page occupancy (not a hard bound).
            // Round to complete pages so the same digest always chooses
            // the same block independently of the storage access mode.
            double padded = Math.Ceiling(bytes * 1.02 / PageBytes) * PageBytes;
            if (padded >= (double)(1UL << 60)) return;
            bytes = checked((long)padded);
        }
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
        PageReads = checked(PageReads + 1);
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
        PageWrites = checked(PageWrites + 1);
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

    private static ulong Mix(ulong value)
    {
        unchecked
        {
            value ^= value >> 30; value *= 0xBF58476D1CE4E5B9UL;
            value ^= value >> 27; value *= 0x94D049BB133111EBUL;
            return value ^ (value >> 31);
        }
    }

    private (ulong Page, ulong Seed) Locate(JournalStorageReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ulong lane = ulong.Parse(reference.Digest.AsSpan(0, 16), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture);
        ulong seed = ulong.Parse(reference.Digest.AsSpan(16, 16), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture);
        return (lane % PageCount, seed);
    }

    internal ulong GetPageOrdinal(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!sealedFilter || buildFailed)
            throw new InvalidOperationException("Candidate filter is incomplete.");
        return BitCount == 0 ? 0 : Locate(reference).Page;
    }

    private bool Probe(JournalStorageReference reference, bool set)
    {
        if (BitCount == 0) return true;
        var (page, seed) = Locate(reference);
        return ProbeSeed(page, seed, set);
    }

    private bool ProbeSeed(ulong number, ulong seed, bool set)
    {
        ulong pageBits = IsBlocked ? PageBytes * 8UL : BitCount;
        ulong start = number * pageBits;
        Page? page = pages is null ? null : GetPage((long)(start >> 3));
        for (int i = 0; i < HashCount; ++i)
        {
            ulong local = Mix(unchecked(seed + (ulong)i * 0x9E3779B97F4A7C15UL)) % pageBits;
            if (page is null)
            {
                if (!AccessBit(start + local, set)) return false;
            }
            else
            {
                int offset = (int)(local >> 3);
                byte mask = (byte)(1 << (int)(local & 7));
                if (set && (page.Bytes[offset] & mask) == 0)
                {
                    page.Bytes[offset] |= mask;
                    page.Dirty = true;
                }
                if ((page.Bytes[offset] & mask) == 0) return false;
            }
        }
        return true;
    }

    // Bulk construction for a file-backed image larger than the cache.
    // Partition recursively by contiguous page intervals. Each terminal
    // interval fits the configured page cache and has no direct-map
    // collisions, so each touched page needs at most one cache load.
    // Scratch entries contain only the selected page and probe seed.
    // Fanout, open streams and their buffers are bounded independently
    // of candidate count. No guest quota is imposed.
    internal void AddAll(IEnumerable<JournalStorageReference> references, string scratchDirectory)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedFilter || buildFailed) throw new InvalidOperationException("Candidate filter cannot be built.");
        ArgumentNullException.ThrowIfNull(references);
        if (building) throw new InvalidOperationException("Candidate filter build is already active.");
        building = true;
        try
        {
            if (!NeedsPartitionedBuild)
            {
                foreach (var reference in references) _ = Probe(reference, true);
                return;
            }
            string work = Path.Combine(scratchDirectory, "bloom-partitions-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try { Partition(references.Select(Locate), 0, PageCount, work); }
            finally { Directory.Delete(work, recursive: true); }
        }
        catch { buildFailed = true; throw; }
        finally { building = false; }
    }

    private void Partition(IEnumerable<(ulong Page, ulong Seed)> entries,
        ulong first, ulong count, string work)
    {
        if (count <= buildPages)
        {
            foreach (var (page, seed) in entries)
            {
                if (page < first || page - first >= count)
                    throw new InvalidDataException("Bloom partition page outside its range.");
                _ = ProbeSeed(page, seed, true);
            }
            return;
        }

        const int Fanout = 16;
        ulong span = 1 + (count - 1) / Fanout;
        int buckets = (int)(1 + (count - 1) / span);
        var streams = new FileStream?[buckets];
        var names = new string?[buckets];
        PartitionPasses = checked(PartitionPasses + 1);
        try
        {
            Span<byte> record = stackalloc byte[16];
            foreach (var (page, seed) in entries)
            {
                if (page < first || page - first >= count)
                    throw new InvalidDataException("Bloom partition page outside its range.");
                int bucket = (int)((page - first) / span);
                if (streams[bucket] is null)
                {
                    string name = Path.Combine(work, Guid.NewGuid().ToString("N") + ".part");
                    names[bucket] = name;
                    streams[bucket] = new FileStream(name, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None, 4096, FileOptions.SequentialScan);
                }
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(record, page);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(record[8..], seed);
                streams[bucket]!.Write(record);
                PartitionRecords = checked(PartitionRecords + 1);
            }
        }
        finally
        {
            foreach (var stream in streams) stream?.Dispose();
        }
        // Close all writers before opening descendants. Parent partitions
        // are deleted as soon as their input is consumed.
        for (int bucket = 0; bucket < buckets; ++bucket)
        {
            if (names[bucket] is not { } name) continue;
            ulong offset = (ulong)bucket * span;
            Partition(ReadPartition(name), first + offset, Math.Min(span, count - offset), work);
            File.Delete(name);
        }
    }

    private static IEnumerable<(ulong Page, ulong Seed)> ReadPartition(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.SequentialScan);
        if (stream.Length % 16 != 0)
            throw new InvalidDataException("Invalid Bloom partition extent.");
        byte[] record = new byte[16];
        while (stream.Position < stream.Length)
        {
            stream.ReadExactly(record);
            yield return (System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(record),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(8)));
        }
    }

    internal void Add(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedFilter || buildFailed || building)
            throw new InvalidOperationException("Candidate filter cannot accept an insertion.");
        try { _ = Probe(reference, true); }
        catch { buildFailed = true; throw; }
    }

    internal void Seal()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (buildFailed || building)
            throw new InvalidOperationException("Candidate filter build is incomplete or failed.");
        try
        {
            if (pages is not null)
                foreach (var page in pages)
                    if (page is not null) WritePage(page);
            sealedFilter = true;
        }
        catch { buildFailed = true; throw; }
    }

    internal bool MayContain(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!sealedFilter || buildFailed) throw new InvalidOperationException("Candidate filter is incomplete.");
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
