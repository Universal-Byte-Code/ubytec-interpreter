using System.Buffers;

namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    // An exact overwrite of an aligned region, including zero (absence).
    // No implicit tick or monotonicity assumption: adjacent committed
    // events may be concurrent. Patches are disjoint and sorted.
    internal readonly record struct RegionPatch(ulong Origin, int Height, ulong Counter);

    internal RegionPatch[]? TryRegionDelta(PortableCausalBoundary baseline, int maxPatches = 8)
    {
        RequireSession(baseline);
        if (maxPatches < 1) throw new ArgumentOutOfRangeException(nameof(maxPatches));
        var changes = new List<RegionPatch>();
        int visited = 0;
        bool Emit(ulong origin, int height, ulong counter)
        {
            if (changes.Count == maxPatches) return false;
            changes.Add(new(origin, height, counter));
            return true;
        }

        bool Walk(Node? before, Node? after)
        {
            // Search budget is an encoding policy. Failure selects a full
            // root, never rejects an event or limits its causal history.
            if (++visited > 512) return false;
            if (ReferenceEquals(before, after)) return true;
            if (after is null) return Emit(before!.Origin, before.Height, 0);
            if (after.Uniform && (before is null || Contains(after, before)))
            {
                if (before is { Uniform: true } && before.Height == after.Height &&
                    before.Origin == after.Origin && before.Max == after.Max) return true;
                return Emit(after.Origin, after.Height, after.Max);
            }
            if (before is null)
                return Walk(null, after.Left) && Walk(null, after.Right);
            int height = Math.Max(Math.Max(before.Height, after.Height),
                EnclosingHeight(before.Origin, after.Origin));
            if (height == 0) return Emit(after.Origin, 0, after.Max);
            return Walk(Part(before, height, false), Part(after, height, false)) &&
                Walk(Part(before, height, true), Part(after, height, true));
        }

        return Walk(baseline.root, root) ? changes.ToArray() : null;
    }

    private static Node? Part(Node node, int height, bool right)
    {
        if (node.Height == height)
            return node.Uniform ? Half(node, right) : right ? node.Right : node.Left;
        return InRight(node.Origin, height) == right ? node : null;
    }

    private static Node? ReplaceRegion(Node? node, RegionPatch patch)
    {
        Node? replacement = patch.Counter == 0 ? null : new Node(patch.Origin, patch.Height, patch.Counter);
        if (node is null) return replacement;
        if (patch.Height >= node.Height && Align(node.Origin, patch.Height) == patch.Origin)
            return replacement;
        if (node.Height <= patch.Height || Align(patch.Origin, node.Height) != node.Origin)
            return replacement is null ? node : Combine(node, replacement);
        bool right = InRight(patch.Origin, node.Height);
        Node? left = node.Uniform ? Half(node, false) : node.Left;
        Node? other = node.Uniform ? Half(node, true) : node.Right;
        return right ? Combine(left, ReplaceRegion(other, patch))
            : Combine(ReplaceRegion(left, patch), other);
    }

    private static void ValidatePatches(ReadOnlySpan<RegionPatch> patches)
    {
        UInt128 end = 0;
        foreach (var patch in patches)
        {
            if (patch.Height < 0 || patch.Height > 64 ||
                Align(patch.Origin, patch.Height) != patch.Origin || (UInt128)patch.Origin < end)
                throw new InvalidDataException("Overlapping or misaligned causal patch.");
            end = (UInt128)patch.Origin + ((UInt128)1 << patch.Height);
        }
    }

    internal PortableCausalBoundary ApplyRegionDelta(ReadOnlySpan<RegionPatch> patches)
    {
        ValidatePatches(patches);
        var node = root;
        foreach (var patch in patches) node = ReplaceRegion(node, patch);
        return new(Session, node);
    }

    internal static bool TryPatchedCounter(ReadOnlySpan<RegionPatch> patches, ulong dimension, out ulong counter)
    {
        ValidatePatches(patches);
        foreach (var patch in patches)
            if (Align(dimension, patch.Height) == patch.Origin)
            {
                counter = patch.Counter;
                return true;
            }
        counter = 0;
        return false;
    }

    internal static byte[] EncodeRegionDelta(ReadOnlySpan<RegionPatch> patches)
    {
        ValidatePatches(patches);
        var writer = new ArrayBufferWriter<byte>();
        PortableVectorClock.WriteVar(writer, (ulong)patches.Length);
        foreach (var patch in patches)
        {
            PortableVectorClock.WriteVar(writer, (ulong)patch.Height);
            if (patch.Height != 64) PortableVectorClock.WriteVar(writer, patch.Origin >> patch.Height);
            PortableVectorClock.WriteVar(writer, patch.Counter);
        }
        return writer.WrittenSpan.ToArray();
    }

    internal static RegionPatch[] DecodeRegionDelta(ReadOnlySpan<byte> bytes)
    {
        int offset = 0;
        ulong count = PortableVectorClock.ReadVar(bytes, ref offset);
        if (count > (ulong)(bytes.Length - offset) / 2)
            throw new InvalidDataException("Truncated causal patch.");
        var patches = new RegionPatch[checked((int)count)];
        for (int i = 0; i < patches.Length; ++i)
        {
            ulong height = PortableVectorClock.ReadVar(bytes, ref offset);
            if (height > 64) throw new InvalidDataException("Invalid causal patch height.");
            ulong origin = 0;
            if (height != 64)
            {
                ulong unit = PortableVectorClock.ReadVar(bytes, ref offset);
                if (unit > (ulong.MaxValue >> (int)height))
                    throw new InvalidDataException("Invalid causal patch origin.");
                origin = unit << (int)height;
            }
            patches[i] = new(origin, (int)height, PortableVectorClock.ReadVar(bytes, ref offset));
        }
        if (offset != bytes.Length) throw new InvalidDataException("Trailing causal patch bytes.");
        ValidatePatches(patches);
        return patches;
    }
}
