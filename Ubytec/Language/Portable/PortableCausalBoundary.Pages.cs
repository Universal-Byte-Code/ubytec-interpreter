using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // UCP0: immutable public pages, postorder records. The record's two
    // references are either earlier local slots or authenticated page pins.
    // Page size is a packing policy, never a maximum history size.
    private const int PageHeader = 24, PageRecord = 100;
    internal const int RegionsPerPage = 40;

    internal sealed record PublicPagePin(JournalStorageReference Page, int Slot);

    /// <summary>Single-writer, append-only public archive. Use only with
    /// classified-public surfaces; not an authority or secret codec.
    /// The weak identity index avoids revisiting unchanged live subtrees
    /// without retaining their history. This does not claim cross-process
    /// region deduplication. For retirement use format-aware registered pins
    /// under shared custody; raw stores must remain append-only. The caller
    /// must durably authenticate and pin returned roots before releasing custody.</summary>
    internal sealed partial class PublicPageWriter
    {
        private readonly IJournalBlockStore store;
        private readonly Guid session;
        private readonly bool compact;

        internal PublicPageWriter(IJournalBlockStore store, Guid session, bool compact = false)
        {
            this.store = store; this.session = session; this.compact = compact;
        }

        private sealed class Location(int slot)
        {
            internal readonly int Slot = slot;
            internal JournalStorageReference? Page;
            internal PublicPagePin Pin() => new(Page ?? throw new InvalidOperationException("Unsealed page."), Slot);
        }

        private readonly ConditionalWeakTable<Node, Location> known = new();
        // Weak reverse index: a restored live subtree can be shared by
        // another cold predecessor. Bounded metadata, no history roots.
        private const int RestoredSlots = 4096;
        private readonly Dictionary<(string Digest, int Length, int Slot), WeakReference<Node>> restored = new();
        private readonly Queue<(string Digest, int Length, int Slot)> restoredOrder = new(RestoredSlots);

        private static (string Digest, int Length, int Slot) Key(PublicPagePin pin) =>
            (pin.Page.Digest, pin.Page.Length, pin.Slot);

        private Node? FindRestored(PublicPagePin pin) =>
            restored.TryGetValue(Key(pin), out var weak) && weak.TryGetTarget(out var node) ? node : null;

        private void RememberRestored(PublicPagePin pin, Node node)
        {
            // The node was fully verified under this exact page identity.
            // Retain its existing location instead of rewriting its tree.
            if (!known.TryGetValue(node, out _))
                known.Add(node, new Location(pin.Slot) { Page = pin.Page });
            var key = Key(pin);
            if (!restored.ContainsKey(key))
            {
                if (restored.Count == RestoredSlots) restored.Remove(restoredOrder.Dequeue());
                restoredOrder.Enqueue(key);
            }
            restored[key] = new WeakReference<Node>(node);
        }

        // Trusted writer-side recovery, scoped to this provider and session.
        // Authenticates each newly visited page; an already verified live
        // subtree may be reused under the immutable-provider contract.
        // Independent cold readers still verify the complete reachable tree.
        internal PortableCausalBoundary RestoreClassifiedPublic(PublicPagePin pin)
        {
            if (failed) throw new InvalidOperationException("Archive writer faulted; reopen it.");
            using var operation = EnterWrite();
            try
            {
                var result = RestorePages(store, session, pin, FindRestored, RememberRestored);
                ++revision;
                return result;
            }
            catch { failed = true; throw; }
        }
        private readonly byte[] staging = new byte[PageHeader + RegionsPerPage * PageRecord];
        private readonly List<Location> pending = new(RegionsPerPage);
        private bool failed;
        private ulong observedSweep;

        private IDisposable? EnterWrite()
        {
            if (store is not CustodiedJournalBlockStore custody) return null;
            var scope = custody.EnterOperation(mutation: true);
            try
            {
                ulong generation = custody.SweepGeneration;
                if (observedSweep != generation)
                {
                    known.Clear(); // a previous page may have been retired
                    restored.Clear();
                    restoredOrder.Clear();
                    observedSweep = generation;
                }
                return scope;
            }
            catch { scope.Dispose(); throw; }
        }

        internal PublicPagePin StoreClassifiedPublic(PortableCausalBoundary boundary)
        {
            ArgumentNullException.ThrowIfNull(boundary);
            if (session == Guid.Empty || boundary.Session != session)
                throw new InvalidOperationException("Incompatible causal archive session.");
            if (failed) throw new InvalidOperationException("Archive writer faulted; reopen it.");
            using var operation = EnterWrite();
            try
            {
                var location = Write(boundary.root);
                Flush();
                ++revision;
                return location.Pin();
            }
            catch { failed = true; throw; }
        }

        // Explicit batch: return roots only after every referenced page has
        // been written. The caller chooses its batch size and still owns
        // authenticated durable publication. A failed batch returns no pins.
        internal PublicPagePin[] StoreClassifiedPublicBatch(ReadOnlySpan<PortableCausalBoundary> boundaries)
        {
            if (session == Guid.Empty) throw new InvalidOperationException("Missing causal archive session.");
            if (failed) throw new InvalidOperationException("Archive writer faulted; reopen it.");
            foreach (var boundary in boundaries)
            {
                ArgumentNullException.ThrowIfNull(boundary);
                if (boundary.Session != session)
                    throw new InvalidOperationException("Incompatible causal archive session.");
            }
            var locations = new Location[boundaries.Length];
            using var operation = EnterWrite();
            try
            {
                for (int i = 0; i < boundaries.Length; ++i) locations[i] = Write(boundaries[i].root);
                Flush();
                var pins = new PublicPagePin[locations.Length];
                for (int i = 0; i < pins.Length; ++i) pins[i] = locations[i].Pin();
                ++revision;
                return pins;
            }
            catch { failed = true; throw; }
        }

        // Bounded dry-run estimate of additional distinct nodes. No writes
        // or mutation of the writer index. Unknown estimates never decide
        // an encoding. Dedicated append-only archive invokes this between
        // batches; it is not a retirement authorization.
        internal int? EstimateUnstoredRegions(IEnumerable<PortableCausalBoundary> boundaries)
        {
            var seen = new HashSet<Node>();
            bool Walk(Node? node)
            {
                if (node is null || known.TryGetValue(node, out _) || !seen.Add(node)) return true;
                if (seen.Count > 4096) return false;
                return node.Uniform || Walk(node.Left) && Walk(node.Right);
            }
            foreach (var boundary in boundaries)
            {
                if (boundary.Session != session) throw new InvalidOperationException("Incompatible causal archive session.");
                if (!Walk(boundary.root)) return null;
            }
            return seen.Count;
        }

        private Location Write(Node? node)
        {
            if (node is not null)
            {
                if (known.TryGetValue(node, out var saved)) return saved;
                if (previewParent is { } parent && parent.known.TryGetValue(node, out saved)) return saved;
            }
            Location? left = null, right = null;
            if (node is { Uniform: false })
            {
                left = Write(node.Left);
                right = Write(node.Right);
            }
            if (pending.Count == RegionsPerPage) Flush();
            var location = new Location(pending.Count);
            var record = staging.AsSpan(PageHeader + location.Slot * PageRecord, PageRecord);
            record.Clear();
            record[0] = node is null ? (byte)0 : node.Uniform ? (byte)1 : (byte)2;
            record[1] = (byte)(node?.Height ?? 0);
            BinaryPrimitives.WriteUInt64LittleEndian(record[4..], node?.Origin ?? 0);
            if (record[0] == 1) BinaryPrimitives.WriteUInt64LittleEndian(record[12..], node!.Max);
            if (record[0] == 2)
            {
                EncodeLocation(record.Slice(20, 40), left!);
                EncodeLocation(record.Slice(60, 40), right!);
            }
            pending.Add(location);
            if (node is not null) known.Add(node, location);
            return location;
        }

        private static void EncodeLocation(Span<byte> destination, Location location)
        {
            BinaryPrimitives.WriteInt32LittleEndian(destination[4..], location.Slot);
            if (location.Page is not { } page) return;
            BinaryPrimitives.WriteInt32LittleEndian(destination, page.Length);
            Convert.FromHexString(page.Digest).CopyTo(destination[8..]);
        }

        private void Flush()
        {
            if (pending.Count == 0) return;
            "UCP0"u8.CopyTo(staging);
            session.TryWriteBytes(staging.AsSpan(4, 16));
            BinaryPrimitives.WriteInt32LittleEndian(staging.AsSpan(20), pending.Count);
            var fixedPage = staging.AsSpan(0, PageHeader + pending.Count * PageRecord);
            byte[]? packed = compact ? EncodeCompactPage(fixedPage) : null;
            var block = JournalStorageBlock.FromPublic(packed is not null && packed.Length < fixedPage.Length
                ? packed.AsSpan() : fixedPage);
            store.Put(block);
            foreach (var location in pending) location.Page = block.Reference;
            pending.Clear();
        }
    }

    private readonly record struct PageRegion(byte Kind, int Height, ulong Origin, ulong Counter,
        PublicPagePin? Left, PublicPagePin? Right);

    private static int PageCount(int length)
    {
        int bytes = length - PageHeader;
        if (bytes <= 0 || bytes % PageRecord != 0 || bytes / PageRecord > RegionsPerPage)
            throw new InvalidDataException("Invalid causal page extent.");
        return bytes / PageRecord;
    }

    private static PublicPagePin DecodeLocation(ReadOnlySpan<byte> bytes, PublicPagePin owner)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        int slot = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
        if (length == 0)
        {
            if (slot < 0 || slot >= owner.Slot || bytes[8..].IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Invalid local causal page reference.");
            return new(owner.Page, slot);
        }
        if (!ValidPageExtent(length) || slot < 0 || slot >= RegionsPerPage)
            throw new InvalidDataException("Invalid external causal page slot.");
        return new(new JournalStorageReference(JournalStorageKind.Public, length,
            Convert.ToHexString(bytes[8..])), slot);
    }

    private static bool ValidPageExtent(int length) =>
        length > PageHeader && length <= PageHeader + RegionsPerPage * PageRecord;

    private static void ValidatePagePin(PublicPagePin pin)
    {
        if (!ValidPageExtent(pin.Page.Length) || pin.Page.Kind != JournalStorageKind.Public ||
            pin.Slot < 0 || pin.Slot >= RegionsPerPage)
            throw new InvalidDataException("Invalid public causal page pin.");
    }

    private static void ValidatePage(ReadOnlySpan<byte> bytes, Guid session, PublicPagePin pin)
    {
        ValidatePagePin(pin);
        if (bytes.Length != pin.Page.Length || new Guid(bytes.Slice(4, 16)) != session)
            throw new InvalidDataException("Invalid causal page header.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]);
        if (count < 1 || count > RegionsPerPage || pin.Slot >= count)
            throw new InvalidDataException("Invalid causal page slot.");
        if (bytes[..4].SequenceEqual("UCP1"u8) || HasCounterPlane(bytes)) ValidateCompactPage(bytes, count);
        else if (!bytes[..4].SequenceEqual("UCP0"u8) || count != PageCount(bytes.Length))
            throw new InvalidDataException("Invalid causal page header.");
    }

    private static PageRegion DecodePageRegion(ReadOnlySpan<byte> bytes, PublicPagePin pin)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]);
        if (pin.Slot < 0 || pin.Slot >= count)
            throw new InvalidDataException("Invalid causal page slot.");
        if (bytes[..4].SequenceEqual("UCP1"u8) || HasCounterPlane(bytes)) return DecodeCompactRegion(bytes, pin, count);
        var record = bytes.Slice(PageHeader + pin.Slot * PageRecord, PageRecord);
        byte kind = record[0];
        int height = record[1];
        ulong origin = BinaryPrimitives.ReadUInt64LittleEndian(record[4..]);
        ulong counter = BinaryPrimitives.ReadUInt64LittleEndian(record[12..]);
        if (record[2] != 0 || record[3] != 0 || height > 64 || Align(origin, height) != origin)
            throw new InvalidDataException("Invalid causal page region.");
        if (kind == 2 && height > 0 && counter == 0)
            return new PageRegion(kind, height, origin, 0,
                DecodeLocation(record.Slice(20, 40), pin), DecodeLocation(record.Slice(60, 40), pin));
        if (record[20..].IndexOfAnyExcept((byte)0) < 0 &&
            (kind == 0 && height == 0 && origin == 0 && counter == 0 || kind == 1 && counter != 0))
            return new PageRegion(kind, height, origin, counter, null, null);
        throw new InvalidDataException("Invalid causal page record.");
    }

    private static bool SamePage(JournalStorageReference a, JournalStorageReference b) =>
        a.Kind == b.Kind && a.Length == b.Length && StringComparer.Ordinal.Equals(a.Digest, b.Digest);

    private readonly record struct PagePathResult(ulong Counter, PublicPagePin? Next, PageRegion Parent, bool Right);

    private static void RequirePageChild(PageRegion parent, PageRegion child, bool right)
    {
        if (child.Kind == 0 || child.Height >= parent.Height ||
            Align(child.Origin, parent.Height) != parent.Origin || InRight(child.Origin, parent.Height) != right)
            throw new InvalidDataException("Invalid causal page child.");
    }

    internal static PortableCausalBoundary RestoreClassifiedPublicPages(IJournalBlockStore store,
        Guid session, PublicPagePin pin) => RestorePages(store, session, pin, null, null);

    private static PortableCausalBoundary RestorePages(IJournalBlockStore store,
        Guid session, PublicPagePin pin, Func<PublicPagePin, Node?>? find,
        Action<PublicPagePin, Node>? remember)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(pin);
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        // Small operation-local cache; unlike a visited-page dictionary it
        // does not grow with archive size. Active ancestors can retain one
        // page each, bounded by the strictly decreasing u64 region height.
        const int cachePages = 8;
        var cache = new Dictionary<(string Digest, int Length), byte[]>();
        var order = new Queue<(string Digest, int Length)>(cachePages);

        byte[] ReadPage(PublicPagePin current)
        {
            ValidatePagePin(current);
            var key = (current.Page.Digest, current.Page.Length);
            if (cache.TryGetValue(key, out var saved)) return saved;
            byte[] owned = store.ReadPublic(current.Page, bytes =>
            {
                ValidatePage(bytes, session, current);
                return bytes.ToArray();
            });
            if (cache.Count == cachePages) cache.Remove(order.Dequeue());
            cache.Add(key, owned);
            order.Enqueue(key);
            return owned;
        }

        Node? ReadNode(PublicPagePin current, byte[] page, PageRegion? parent, bool right)
        {
            var region = DecodePageRegion(page, current);
            if (parent is { } p) RequirePageChild(p, region, right);
            if (region.Kind == 0) return null;
            if (find?.Invoke(current) is { } saved) return saved;
            if (region.Kind == 1)
            {
                var leaf = new Node(region.Origin, region.Height, region.Counter);
                remember?.Invoke(current, leaf);
                return leaf;
            }

            Node? Child(PublicPagePin child, bool side)
            {
                // A local edge borrows the same already authenticated
                // owned bytes, even if its page has since left the cache.
                if (SamePage(current.Page, child.Page))
                {
                    if (child.Slot >= current.Slot)
                        throw new InvalidDataException("Invalid same-page causal child slot.");
                    return ReadNode(child, page, region, side);
                }
                return ReadNode(child, ReadPage(child), region, side);
            }

            var result = Combine(Child(region.Left!, false), Child(region.Right!, true))!;
            if (result.Uniform || result.Origin != region.Origin || result.Height != region.Height)
                throw new InvalidDataException("Noncanonical causal page branch.");
            remember?.Invoke(current, result);
            return result;
        }
        return new(session, ReadNode(pin, ReadPage(pin), null, false));
    }

    internal static ulong ReadClassifiedPublicPageCounter(IJournalBlockStore store,
        Guid session, PublicPagePin pin, ulong dimension)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(pin);
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        PageRegion? parent = null;
        bool right = false;
        while (true)
        {
            ValidatePagePin(pin);
            // One authenticated borrow per consecutive run of local slots.
            // External references are returned to the caller; no provider
            // reentry and no borrowed span survives the callback.
            var result = store.ReadPublic(pin.Page, bytes =>
            {
                ValidatePage(bytes, session, pin);
                var current = pin;
                var region = DecodePageRegion(bytes, current);
                if (parent is { } previous) RequirePageChild(previous, region, right);
                while (region.Kind != 0 && Align(dimension, region.Height) == region.Origin)
                {
                    if (region.Kind == 1) return new PagePathResult(region.Counter, null, default, false);
                    bool nextRight = InRight(dimension, region.Height);
                    var childPin = (nextRight ? region.Right : region.Left)!;
                    if (!SamePage(current.Page, childPin.Page))
                        return new PagePathResult(0, childPin, region, nextRight);
                    // A same-page edge must be postorder, even if a forged
                    // record spells it as an external digest reference.
                    if (childPin.Slot >= current.Slot)
                        throw new InvalidDataException("Invalid same-page causal child slot.");
                    var child = DecodePageRegion(bytes, childPin);
                    RequirePageChild(region, child, nextRight);
                    current = childPin;
                    region = child;
                }
                return new PagePathResult(0, null, default, false);
            });
            if (result.Next is not { } next) return result.Counter;
            pin = next;
            parent = result.Parent;
            right = result.Right;
        }
    }
}
