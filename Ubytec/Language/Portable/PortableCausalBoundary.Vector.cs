namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // Rehydrate an admitted public vector in linear work over its occupied
    // components (at most 64 partition levels), without ticking counters
    // repeatedly. Input is already canonical, including extreme ordinals.
    internal static PortableCausalBoundary FromVector(PortableVectorClock vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        return new(vector.Session, Build(vector.Components));
    }

    private static Node? Build(ReadOnlySpan<CausalComponent> lanes)
    {
        if (lanes.IsEmpty) return null;
        if (lanes.Length == 1) return new Node(lanes[0].Dimension, 0, lanes[0].Counter);
        int height = EnclosingHeight(lanes[0].Dimension, lanes[^1].Dimension);
        ulong pivot = Align(lanes[0].Dimension, height) | (1UL << (height - 1));
        int lo = 1, hi = lanes.Length - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (lanes[mid].Dimension < pivot) lo = mid + 1;
            else hi = mid;
        }
        return Combine(Build(lanes[..lo]), Build(lanes[lo..]));
    }

    // Expand only at the legacy wire/native compatibility boundary.
    // The persistent index itself does not impose an array-sized history
    // quota. Existing vector codecs still require an addressable array.
    internal PortableVectorClock ToVector()
    {
        var lanes = new CausalComponent[checked((int)Occupied(root))];
        int offset = 0;
        Fill(root, lanes, ref offset);
        return PortableVectorClock.FromBoundaryComponents(Session, lanes);
    }

    private static UInt128 Occupied(Node? node) =>
        node is null ? 0 : node.Uniform ? (UInt128)1 << node.Height
            : Occupied(node.Left) + Occupied(node.Right);

    private static void Fill(Node? node, Span<CausalComponent> target, ref int offset)
    {
        if (node is null) return;
        if (node.Uniform)
        {
            int count = checked((int)((UInt128)1 << node.Height));
            for (int i = 0; i < count; i++)
                target[offset++] = new(node.Origin + (ulong)i, node.Max);
            return;
        }
        Fill(node.Left, target, ref offset);
        Fill(node.Right, target, ref offset);
    }
}
