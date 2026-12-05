namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // Greatest lower bound in the componentwise causal lattice. Missing
    // dimensions are zero. Intersection works on actual dyadic extents,
    // preserving shared nodes and never enumerating uniform dimensions.
    internal PortableCausalBoundary Meet(PortableCausalBoundary other)
    {
        RequireSession(other);
        var common = MeetNodes(root, other.root);
        return ReferenceEquals(common, root) ? this : ReferenceEquals(common, other.root)
            ? other : new(Session, common);
    }

    private static Node? MeetNodes(Node? a, Node? b)
    {
        if (a is null || b is null) return null;
        if (ReferenceEquals(a, b)) return a;
        if (a.Height < b.Height) (a, b) = (b, a);
        if (!Contains(a, b)) return null;
        if (a.Min >= b.Max) return b;
        if (a.Height == b.Height && b.Min >= a.Max) return a;
        if (a.Uniform) return Cap(b, a.Max);
        if (b.Uniform && a.Height == b.Height) return Cap(a, b.Max);
        if (a.Height != b.Height)
            return MeetNodes(InRight(b.Origin, a.Height) ? a.Right : a.Left, b);
        var left = MeetNodes(a.Left, b.Left);
        var right = MeetNodes(a.Right, b.Right);
        if (ReferenceEquals(left, a.Left) && ReferenceEquals(right, a.Right)) return a;
        if (ReferenceEquals(left, b.Left) && ReferenceEquals(right, b.Right)) return b;
        return Combine(left, right);
    }

    private static Node Cap(Node node, ulong ceiling)
    {
        if (node.Max <= ceiling) return node;
        if (node.Min >= ceiling) return new Node(node.Origin, node.Height, ceiling);
        return Combine(Cap(node.Left!, ceiling), Cap(node.Right!, ceiling))!;
    }

    // Absolute uplift values: maximum with the common base, rather than
    // arbitrary replacement or addition. Cannot erase causal evidence.
    internal PortableCausalBoundary ApplyMetaDelta(ReadOnlySpan<RegionPatch> patches)
    {
        ValidatePatches(patches);
        Node? overlay = null;
        foreach (var patch in patches)
        {
            if (patch.Counter == 0) throw new InvalidDataException("Zero causal uplift.");
            overlay = Join(overlay, new Node(patch.Origin, patch.Height, patch.Counter));
        }
        // Join maintains canonical extents even for unevenly spaced patches.
        return new(Session, Join(root, overlay));
    }
}
