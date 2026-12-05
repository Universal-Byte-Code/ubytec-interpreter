using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // UCB0: session, kind, height, aligned origin; uniform counter or
    // two exact public block references. Internal reference format only.
    private const int BoundaryHeader = 30, BoundaryLeaf = 38, BoundaryBranch = 102;
    private readonly record struct StoredRegion(byte Kind, int Height, ulong Origin, ulong Counter,
        JournalStorageReference? Left, JournalStorageReference? Right);

    /// <summary>Experimental PUBLIC ONLY checkpoint. Caller must have
    /// classified the entire boundary (including implicit knowledge).
    /// Use a separate append-only archive: current journal GC does not
    /// trace these child references. A returned root is not an authenticated
    /// durable checkpoint until an external owner pins it and synchronizes
    /// publication. No secret hash, ciphertext or key enters this codec.</summary>
    internal JournalStorageReference StoreClassifiedPublic(IJournalBlockStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return StoreRegion(store, Session, root);
    }

    private static JournalStorageReference StoreRegion(IJournalBlockStore store, Guid session, Node? node)
    {
        byte kind = node is null ? (byte)0 : node.Uniform ? (byte)1 : (byte)2;
        byte[] bytes = new byte[kind == 0 ? BoundaryHeader : kind == 1 ? BoundaryLeaf : BoundaryBranch];
        "UCB0"u8.CopyTo(bytes);
        session.TryWriteBytes(bytes.AsSpan(4, 16));
        bytes[20] = kind;
        bytes[21] = (byte)(node?.Height ?? 0);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(22), node?.Origin ?? 0);
        if (kind == 1) BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(BoundaryHeader), node!.Max);
        else if (kind == 2)
        {
            WriteReference(bytes.AsSpan(BoundaryHeader, 36), StoreRegion(store, session, node!.Left));
            WriteReference(bytes.AsSpan(BoundaryHeader + 36, 36), StoreRegion(store, session, node.Right));
        }
        var block = JournalStorageBlock.FromPublic(bytes);
        store.Put(block);
        return block.Reference;
    }

    private static void WriteReference(Span<byte> destination, JournalStorageReference reference)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination, reference.Length);
        Convert.FromHexString(reference.Digest).CopyTo(destination[4..]);
    }

    private static JournalStorageReference ReadReference(ReadOnlySpan<byte> bytes)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (length is not (BoundaryLeaf or BoundaryBranch))
            throw new InvalidDataException("Invalid causal child extent.");
        return new(JournalStorageKind.Public, length, Convert.ToHexString(bytes[4..]));
    }

    private static StoredRegion ReadRegion(IJournalBlockStore store, Guid session, JournalStorageReference expected)
    {
        if (expected.Kind != JournalStorageKind.Public ||
            expected.Length is not (BoundaryHeader or BoundaryLeaf or BoundaryBranch))
            throw new InvalidDataException("Expected public causal region.");
        // Do not reenter a provider from its borrowed callback. Parse only
        // the current block; all child reads occur after this lease ends.
        return store.ReadPublic(expected, bytes =>
        {
            if (bytes.Length != expected.Length || !bytes[..4].SequenceEqual("UCB0"u8) ||
                new Guid(bytes.Slice(4, 16)) != session)
                throw new InvalidDataException("Invalid causal region identity.");
            byte kind = bytes[20];
            int height = bytes[21];
            ulong origin = BinaryPrimitives.ReadUInt64LittleEndian(bytes[22..]);
            if (height > 64 || Align(origin, height) != origin)
                throw new InvalidDataException("Invalid causal region alignment.");
            if (kind == 0 && bytes.Length == BoundaryHeader && height == 0 && origin == 0)
                return new StoredRegion(kind, height, origin, 0, null, null);
            if (kind == 1 && bytes.Length == BoundaryLeaf)
            {
                ulong counter = BinaryPrimitives.ReadUInt64LittleEndian(bytes[BoundaryHeader..]);
                if (counter != 0) return new StoredRegion(kind, height, origin, counter, null, null);
            }
            if (kind == 2 && bytes.Length == BoundaryBranch && height > 0)
                return new StoredRegion(kind, height, origin, 0,
                    ReadReference(bytes.Slice(BoundaryHeader, 36)), ReadReference(bytes.Slice(BoundaryHeader + 36, 36)));
            throw new InvalidDataException("Invalid causal region encoding.");
        });
    }

    private static void RequireChild(StoredRegion parent, StoredRegion child, bool right)
    {
        if (child.Kind == 0 || child.Height >= parent.Height ||
            Align(child.Origin, parent.Height) != parent.Origin || InRight(child.Origin, parent.Height) != right)
            throw new InvalidDataException("Invalid causal region child.");
    }

    // Full validation for a trusted root reference. Heights strictly
    // decrease, so cycles and excessive recursive depth are impossible.
    // The full restored surface is resident; for bounded point queries use
    // ReadClassifiedPublicCounter instead.
    internal static PortableCausalBoundary RestoreClassifiedPublic(IJournalBlockStore store,
        Guid session, JournalStorageReference pin)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(pin);
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        Node? ReadNode(StoredRegion region)
        {
            if (region.Kind == 0) return null;
            if (region.Kind == 1) return new Node(region.Origin, region.Height, region.Counter);
            var left = ReadRegion(store, session, region.Left!);
            var right = ReadRegion(store, session, region.Right!);
            RequireChild(region, left, false); RequireChild(region, right, true);
            var combined = Combine(ReadNode(left), ReadNode(right))!;
            if (combined.Uniform || combined.Height != region.Height || combined.Origin != region.Origin)
                throw new InvalidDataException("Noncanonical causal branch.");
            return combined;
        }
        return new(session, ReadNode(ReadRegion(store, session, pin)));
    }

    // For an already admitted writer-generated pin. Authenticate each
    // accessed block and validate its extent. Not a full archive audit:
    // off-path descendants are not read. No full vector or subtree is loaded.
    internal static ulong ReadClassifiedPublicCounter(IJournalBlockStore store, Guid session,
        JournalStorageReference pin, ulong dimension)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(pin);
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        var region = ReadRegion(store, session, pin);
        while (region.Kind != 0 && Align(dimension, region.Height) == region.Origin)
        {
            if (region.Kind == 1) return region.Counter;
            bool right = InRight(dimension, region.Height);
            var child = ReadRegion(store, session, (right ? region.Right : region.Left)!);
            RequireChild(region, child, right);
            region = child;
        }
        return 0;
    }
}
