using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Bounded resident cache over immutable sealed journal blocks.
/// Persistent storage remains authoritative for misses. Neither eviction
/// nor oversized reads alter the journal's logical history. The byte
/// budget accounts for retained payloads, not OS cache, transient I/O,
/// CLR overhead or blocks separately retained by a trusted caller.</summary>
internal sealed class CachedJournalBlockStore : IJournalBlockStore
{
    private readonly record struct Key(JournalStorageKind Kind, int Length, string Digest)
    {
        internal static Key From(JournalStorageReference reference) =>
            new(reference.Kind, reference.Length, reference.Digest);
    }

    private sealed record Entry(Key Key, JournalStorageBlock Block);

    private readonly IJournalBlockStore backing;
    private readonly object gate = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> entries = new();
    private readonly LinkedList<Entry> recency = new();
    private readonly int maxEntries;
    private long budgetBytes, residentBytes;

    internal CachedJournalBlockStore(IJournalBlockStore backing, long budgetBytes, int maxEntries = 1024)
    {
        ArgumentNullException.ThrowIfNull(backing);
        if (budgetBytes < 0) throw new ArgumentOutOfRangeException(nameof(budgetBytes));
        if (maxEntries < 0) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        this.backing = backing;
        this.budgetBytes = budgetBytes;
        this.maxEntries = maxEntries;
    }

    internal long ResidentBytes { get { lock (gate) return residentBytes; } }
    internal int ResidentCount { get { lock (gate) return entries.Count; } }

    // Synchronous serialized operations: no provider callback may reenter
    // this cache. A failed write must not admit its block to the cache.
    public void Put(JournalStorageBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        lock (gate)
        {
            backing.Put(block);
            Remember(Key.From(block.Reference), block);
        }
    }

    // Borrowed publication deliberately does not populate the resident
    // cache: doing so would recreate the full payload snapshot.
    public JournalStorageReference PutPublicParts(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        lock (gate) return backing.PutPublicParts(prefix, payload);
    }

    public void SynchronizePublished(IJournalDirectoryBarrier barrier)
    {
        lock (gate) backing.SynchronizePublished(barrier);
    }

    // Invalidate every physical digest alias before attempting unlink,
    // including when the final directory barrier fails.
    public void RetireUnreferenced(JournalStorageReference expected, IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(expected);
        lock (gate)
        {
            var node = recency.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.Digest == expected.Digest)
                {
                    recency.Remove(node);
                    entries.Remove(node.Value.Key);
                    residentBytes -= node.Value.Key.Length;
                }
                node = next;
            }
            backing.RetireUnreferenced(expected, barrier);
        }
    }

    // Borrow directly from backing storage rather than create or retain
    // an owned cache snapshot. Callback must not reenter this cache.
    public T ReadPublic<T>(JournalStorageReference expected, JournalPublicBlockReader<T> read)
    {
        lock (gate) return backing.ReadPublic(expected, read);
    }

    public JournalStorageBlock Read(JournalStorageReference expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var key = Key.From(expected);
        lock (gate)
        {
            if (entries.TryGetValue(key, out var found))
            {
                Touch(found);
                return found.Value.Block;
            }
            var block = backing.Read(expected);
            if (Key.From(block.Reference) != key || block.Bytes.Length != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(block.Bytes),
                    Convert.FromHexString(expected.Digest)))
                throw new CryptographicException("Journal cache refill identity mismatch.");
            Remember(key, block);
            return block;
        }
    }

    // Host can change its residency policy while the journal is live.
    // Zero disables retention without disabling reads or writes.
    internal void SetBudget(long bytes)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (gate)
        {
            budgetBytes = bytes;
            while (residentBytes > budgetBytes)
                EvictOldest();
        }
    }

    internal void DropResident()
    {
        lock (gate)
        {
            entries.Clear();
            recency.Clear();
            residentBytes = 0;
        }
    }

    private void Remember(Key key, JournalStorageBlock block)
    {
        if (maxEntries == 0 || key.Length > budgetBytes)
            return; // transient access; no eviction of useful smaller blocks
        if (entries.TryGetValue(key, out var existing))
        {
            Touch(existing);
            return;
        }
        // Subtraction avoids overflow even for large host budgets.
        while (entries.Count >= maxEntries || residentBytes > budgetBytes - key.Length)
            EvictOldest();
        var node = recency.AddFirst(new Entry(key, block));
        try { entries.Add(key, node); }
        catch { recency.Remove(node); throw; }
        residentBytes += key.Length;
    }

    private void Touch(LinkedListNode<Entry> node)
    {
        recency.Remove(node);
        recency.AddFirst(node);
    }

    private void EvictOldest()
    {
        var node = recency.Last ?? throw new InvalidOperationException("Inconsistent journal cache accounting.");
        recency.RemoveLast();
        entries.Remove(node.Value.Key);
        residentBytes -= node.Value.Key.Length;
    }
}
