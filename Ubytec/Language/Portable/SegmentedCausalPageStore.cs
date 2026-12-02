using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Single trusted writer, dedicated public causal-page provider.
/// Staged puts are private to the archive until Flush commits their locator
/// run. Immutable segment bytes retain their original SHA256 identities.
/// The on-disk locator is not an authority: every read verifies its pin.
/// No sweep or confidential payload support. Legacy loose pages remain readable.</summary>
internal sealed class SegmentedCausalPageStore : IJournalBlockStore
{
    private const int EntryBytes = 60;
    private readonly string directory;
    private readonly JournalStorageAccess access;
    private readonly IJournalDirectoryBarrier? barrier;
    private readonly FileJournalBlockStore legacy;
    private readonly int segmentBytes;
    private readonly SortedDictionary<int, string> runs = new();
    private readonly Dictionary<string, JournalStorageBlock> pending = new(StringComparer.Ordinal);
    private int pendingBytes;
    // Physical segments are immutable and never retired by this provider.
    // A verified positive locator survives index compaction. Cache misses
    // always use exact disk search; no negative entries or history quota.
    private const int LocatorCacheEntries = 2048;
    private readonly Dictionary<string, Entry> locators = new(StringComparer.Ordinal);
    private readonly Queue<string> locatorOrder = new(LocatorCacheEntries);
    internal int ResidentLocators => locators.Count;

    private void Remember(Entry entry)
    {
        if (locators.ContainsKey(entry.Digest)) return;
        if (locators.Count == LocatorCacheEntries) locators.Remove(locatorOrder.Dequeue());
        locators.Add(entry.Digest, entry);
        locatorOrder.Enqueue(entry.Digest);
    }
    private bool faulted;
    private sealed record Entry(string Digest, int Length, Guid Segment, long Offset);

    internal SegmentedCausalPageStore(string directory, FileJournalBlockStore legacy,
        JournalStorageAccess access, IJournalDirectoryBarrier? barrier = null, int segmentBytes = 256 * 1024)
    {
        if (segmentBytes < 4024 || access is not (JournalStorageAccess.Buffered or JournalStorageAccess.Mapped))
            throw new ArgumentException("Invalid causal segment policy.");
        this.directory = Path.GetFullPath(directory); this.legacy = legacy;
        this.access = access; this.barrier = barrier; this.segmentBytes = segmentBytes;
        Directory.CreateDirectory(this.directory);
        // Only logarithmically many sorted locator runs in a clean store.
        // Overlapping runs after interrupted compaction are safe duplicates.
        foreach (string file in Directory.EnumerateFiles(this.directory, "level-*.idx"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (!int.TryParse(name.AsSpan(6), out int level) || level < 0 ||
                !StringComparer.Ordinal.Equals(file, RunPath(level)))
                throw new InvalidDataException("Invalid causal index level.");
            runs.Add(level, file);
        }
    }

    private string RunPath(int level) => Path.Combine(directory, $"level-{level}.idx");
    private string SegmentPath(Guid id) => Path.Combine(directory, id.ToString("N") + ".seg");
    private string Temporary() => Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pending");

    private void RequireHealthy()
    {
        if (faulted) throw new InvalidOperationException("Reopen faulted causal segment store.");
    }

    private static FileStream OpenRun(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.RandomAccess);
        if (stream.Length == 0 || stream.Length % EntryBytes != 0)
        {
            stream.Dispose();
            throw new InvalidDataException("Invalid causal index extent.");
        }
        return stream;
    }

    private static Entry ReadEntry(FileStream stream)
    {
        Span<byte> bytes = stackalloc byte[EntryBytes];
        stream.ReadExactly(bytes);
        return DecodeEntry(bytes);
    }

    private static Entry DecodeEntry(ReadOnlySpan<byte> bytes)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]);
        var segment = new Guid(bytes.Slice(36, 16));
        long offset = BinaryPrimitives.ReadInt64LittleEndian(bytes[52..]);
        if (length <= 24 || length > 4024 || segment == Guid.Empty || offset < 0)
            throw new InvalidDataException("Invalid causal index entry.");
        return new(Convert.ToHexString(bytes[..32]), length, segment, offset);
    }

    private static void WriteEntry(FileStream stream, Entry entry)
    {
        Span<byte> bytes = stackalloc byte[EntryBytes];
        Convert.FromHexString(entry.Digest).CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[32..], entry.Length);
        entry.Segment.TryWriteBytes(bytes[36..52]);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[52..], entry.Offset);
        stream.Write(bytes);
    }

    private Entry? Find(string digest)
    {
        if (locators.TryGetValue(digest, out var saved)) return saved;
        byte[] key = Convert.FromHexString(digest);
        Span<byte> probe = stackalloc byte[EntryBytes];
        foreach (string path in runs.Values)
        {
            using var stream = OpenRun(path);
            long lo = 0, hi = stream.Length / EntryBytes;
            while (lo < hi)
            {
                long mid = lo + (hi - lo) / 2;
                stream.Position = mid * EntryBytes;
                stream.ReadExactly(probe);
                // Hexadecimal lexical order is identical to unsigned
                // byte order. Allocate an Entry only for the exact hit.
                int relation = probe[..32].SequenceCompareTo(key);
                if (relation == 0) return DecodeEntry(probe);
                if (relation < 0) lo = mid + 1; else hi = mid;
            }
        }
        return null;
    }

    public void Put(JournalStorageBlock block)
    {
        RequireHealthy();
        ArgumentNullException.ThrowIfNull(block);
        var bytes = block.Bytes;
        if (block.Reference.Kind != JournalStorageKind.Public || bytes.Length <= 24 ||
            bytes.Length > 4024 || !(bytes[..4].SequenceEqual("UCP0"u8) ||
                bytes[..4].SequenceEqual("UCP1"u8) || bytes[..4].SequenceEqual("UCP2"u8)))
            throw new InvalidDataException("Segment store admits only classified public causal pages.");
        if (pending.ContainsKey(block.Reference.Digest)) return;
        // Exact lookup, not probabilistic admission. Corrupt existing
        // content must fail rather than be masked by a duplicate write.
        if (Find(block.Reference.Digest) is { } existing)
        {
            _ = ReadLocated(block.Reference, existing);
            Remember(existing);
            return;
        }
        if (pendingBytes > segmentBytes - bytes.Length) Flush();
        pending.Add(block.Reference.Digest, block);
        pendingBytes += bytes.Length;
    }

    private JournalStorageBlock ReadLocated(JournalStorageReference expected, Entry entry)
    {
        if (entry.Length != expected.Length || entry.Digest != expected.Digest)
            throw new InvalidDataException("Causal segment locator mismatch.");
        using var stream = new FileStream(SegmentPath(entry.Segment), FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.RandomAccess);
        if (entry.Offset > stream.Length - entry.Length)
            throw new InvalidDataException("Causal segment range exceeds extent.");
        var bytes = new byte[entry.Length];
        if (access == JournalStorageAccess.Buffered)
        {
            stream.Position = entry.Offset;
            stream.ReadExactly(bytes);
        }
        else
        {
            using var map = MemoryMappedFile.CreateFromFile(stream, null, 0,
                MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            using var view = map.CreateViewStream(entry.Offset, entry.Length, MemoryMappedFileAccess.Read);
            view.ReadExactly(bytes);
        }
        return JournalStorageBlock.AdmitStored(expected, bytes);
    }

    public JournalStorageBlock Read(JournalStorageReference expected)
    {
        RequireHealthy();
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Kind != JournalStorageKind.Public || expected.Length <= 24 || expected.Length > 4024)
            throw new InvalidDataException("Invalid causal page reference.");
        if (pending.TryGetValue(expected.Digest, out var block))
        {
            if (block.Reference.Length != expected.Length)
                throw new InvalidDataException("Causal staged extent mismatch.");
            return block;
        }
        if (Find(expected.Digest) is not { } entry) return legacy.Read(expected);
        var located = ReadLocated(expected, entry);
        Remember(entry);
        return located;
    }

    public unsafe T ReadPublic<T>(JournalStorageReference expected, JournalPublicBlockReader<T> read)
    {
        RequireHealthy();
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(read);
        if (expected.Kind != JournalStorageKind.Public || expected.Length <= 24 || expected.Length > 4024)
            throw new InvalidDataException("Invalid causal page reference.");
        if (pending.TryGetValue(expected.Digest, out var staged))
        {
            if (staged.Reference.Length != expected.Length)
                throw new InvalidDataException("Causal staged extent mismatch.");
            return read(staged.Bytes);
        }
        if (Find(expected.Digest) is not { } entry) return legacy.ReadPublic(expected, read);
        if (entry.Length != expected.Length || entry.Digest != expected.Digest)
            throw new InvalidDataException("Causal segment locator mismatch.");
        using var stream = new FileStream(SegmentPath(entry.Segment), FileMode.Open, FileAccess.Read,
            FileShare.Read, 4096, FileOptions.RandomAccess);
        long extent = stream.Length;
        if (entry.Offset > extent - entry.Length)
            throw new InvalidDataException("Causal segment range exceeds extent.");
        byte[] digest = Convert.FromHexString(expected.Digest);
        T result;
        if (access == JournalStorageAccess.Buffered)
        {
            byte[] snapshot = new byte[entry.Length];
            stream.Position = entry.Offset;
            stream.ReadExactly(snapshot);
            RequireDigest(snapshot, digest);
            result = read(snapshot);
        }
        else
        {
            // Borrow only the pinned subrange. The trusted immutable
            // segment contract matches FileJournalBlockStore's mmap path.
            using var map = MemoryMappedFile.CreateFromFile(stream, null, 0,
                MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            using var view = map.CreateViewAccessor(entry.Offset, entry.Length, MemoryMappedFileAccess.Read);
            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            try
            {
                var bytes = new ReadOnlySpan<byte>(ptr + view.PointerOffset, entry.Length);
                RequireDigest(bytes, digest);
                result = read(bytes);
                RequireDigest(bytes, digest);
                if (stream.Length != extent)
                    throw new CryptographicException("Causal segment changed extent during borrow.");
            }
            finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
        }
        Remember(entry);
        return result;
    }

    private static void RequireDigest(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> expected)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        if (!CryptographicOperations.FixedTimeEquals(digest, expected))
            throw new CryptographicException("Causal segment page identity mismatch.");
    }

    private static FileStream NewOutput(string path) => new(path, FileMode.CreateNew,
        FileAccess.Write, FileShare.None, 4096, FileOptions.SequentialScan);

    // Stream merge, bounded to two current entries. The old runs are
    // retained until the new run is published and its directory synced.
    // Duplicate digests can occur after an interrupted lower-level unlink.
    private static void Merge(string a, string b, string output)
    {
        using var left = OpenRun(a);
        using var right = OpenRun(b);
        using var dest = NewOutput(output);
        Entry? x = ReadEntry(left), y = ReadEntry(right);
        while (x is not null || y is not null)
        {
            int order = x is null ? 1 : y is null ? -1 : StringComparer.Ordinal.Compare(x.Digest, y.Digest);
            if (order == 0)
            {
                if (x!.Length != y!.Length)
                    throw new InvalidDataException("Conflicting causal index entries.");
                WriteEntry(dest, x);
                x = left.Position < left.Length ? ReadEntry(left) : null;
                y = right.Position < right.Length ? ReadEntry(right) : null;
            }
            else if (order < 0)
            {
                WriteEntry(dest, x!);
                x = left.Position < left.Length ? ReadEntry(left) : null;
            }
            else
            {
                WriteEntry(dest, y!);
                y = right.Position < right.Length ? ReadEntry(right) : null;
            }
        }
        dest.Flush(flushToDisk: true);
    }

    internal void Flush()
    {
        RequireHealthy();
        if (pending.Count == 0) return;
        var temporary = new List<string>();
        string Temp() { string path = Temporary(); temporary.Add(path); return path; }
        try
        {
            Guid id = Guid.NewGuid();
            string data = Temp(), run = Temp();
            using (var segment = NewOutput(data))
            using (var index = NewOutput(run))
            {
                foreach (var block in pending.Values.OrderBy(b => b.Reference.Digest, StringComparer.Ordinal))
                {
                    WriteEntry(index, new(block.Reference.Digest, block.Reference.Length, id, segment.Position));
                    segment.Write(block.Bytes);
                }
                segment.Flush(flushToDisk: true);
                index.Flush(flushToDisk: true);
            }
            File.Move(data, SegmentPath(id), overwrite: false);
            barrier?.Synchronize(directory);
            int level = 0;
            while (runs.TryGetValue(level, out string? old))
            {
                string merged = Temp();
                Merge(old, run, merged);
                File.Delete(run);
                run = merged;
                ++level;
            }
            string destination = RunPath(level);
            File.Move(run, destination, overwrite: false);
            barrier?.Synchronize(directory);
            // Once the superset is durable, lower locator runs can be
            // removed. Physical data segments are never removed here.
            for (int i = 0; i < level; ++i)
            {
                File.Delete(runs[i]);
                runs.Remove(i);
            }
            barrier?.Synchronize(directory);
            runs.Add(level, destination);
            pending.Clear();
            pendingBytes = 0;
        }
        catch { faulted = true; throw; }
        finally
        {
            foreach (string file in temporary)
                if (File.Exists(file)) File.Delete(file);
        }
    }

    public void SynchronizePublished(IJournalDirectoryBarrier requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        // Strict durability requires the barrier during compaction, not
        // only after it, to protect against a lost superseding index rename.
        if (!ReferenceEquals(requested, barrier))
            throw new InvalidOperationException("Causal segment durability policy cannot change after publication.");
        Flush();
        requested.Synchronize(directory);
        legacy.SynchronizePublished(requested);
    }
}
