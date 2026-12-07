namespace Ubytec.Language.Portable;

// Exact mapping from dense, one-based local sequences to global positions.
// A stable affine prefix has constant storage, even with interleaved
// contexts. After the first deviation, fixed local-sequence blocks either
// encode their own affine progression or retain exact positions.
// Lookup remains O(1); irregular input cannot create a run per event.
internal sealed class PortableContextEventIndex
{
    internal const int BlockShift = 6;
    internal const int BlockSize = 1 << BlockShift;
    private const int BlockMask = BlockSize - 1;
    private int first, stride, prefix, last = -1;
    private List<Block>? tail;

    private struct Block
    {
        internal int First, Stride;
        internal int[]? Positions;

        internal readonly int Resolve(int offset) =>
            Positions is { } exact ? exact[offset] : checked(First + Stride * offset);

        internal void Append(int offset, int position)
        {
            if (Positions is { } exact)
            {
                exact[offset] = position;
                return;
            }
            if (offset == 0) { First = position; return; }
            if (offset == 1) { Stride = position - First; return; }
            if ((long)First + (long)Stride * offset == position) return;
            // Expand only this block, not the affine prefix or other blocks.
            var expanded = new int[BlockSize];
            for (int i = 0; i < offset; i++) expanded[i] = Resolve(i);
            expanded[offset] = position;
            Positions = expanded;
        }
    }

    internal int Count { get; private set; }
    internal int Last => last;
    // Publication-owned structural head, independent of historical
    // position encoding. Updated only after the row enters the ledger.
    internal ulong CommittedLogicalTime { get; set; }
    internal int AffinePrefixLength => prefix;
    internal int TailBlocks => tail?.Count ?? 0;
    internal int ExplicitBlocks => tail?.Count(block => block.Positions is not null) ?? 0;

    internal void Append(int position)
    {
        if (position <= last)
            throw new InvalidDataException("Global event positions must increase strictly.");
        int next = checked(Count + 1);
        if (tail is null)
        {
            if (Count == 0)
            {
                first = position;
                prefix = next;
            }
            else if (Count == 1)
            {
                stride = position - first;
                prefix = next;
            }
            else if ((long)first + (long)stride * Count == position)
                prefix = next;
            else
                tail = new List<Block>();
        }
        if (tail is not null)
        {
            int offset = Count - prefix;
            int blockIndex = offset >> BlockShift;
            int slot = offset & BlockMask;
            if (slot == 0) tail.Add(default);
            var block = tail[blockIndex];
            block.Append(slot, position);
            tail[blockIndex] = block;
        }
        last = position;
        Count = next;
    }

    // R4a: admit an already validated contiguous global interval.
    // The usual exclusive context (stride one) extends in constant work.
    // Irregular histories retain the exact existing block encoding.
    // Validate the entire extent before changing the logical count.
    internal void AppendContiguous(int start, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return;
        if (start <= last)
            throw new InvalidDataException("Global event positions must increase strictly.");
        int end = checked(start + (count - 1));
        int next = checked(Count + count);
        if (tail is null)
        {
            if (Count == 0)
            {
                first = start;
                if (count > 1) stride = 1;
                prefix = Count = next;
                last = end;
                return;
            }
            if (Count == 1 && (count == 1 || start == last + 1))
            {
                stride = start - first;
                prefix = Count = next;
                last = end;
                return;
            }
            if (stride == 1 && (long)last + 1 == start)
            {
                prefix = Count = next;
                last = end;
                return;
            }
        }
        // Do not guess the topology of a noncontiguous existing history.
        for (int i = 0; i < count; ++i) Append(start + i);
    }

    internal bool TryResolve(ulong sequence, out int position)
    {
        if (sequence == 0 || sequence > (ulong)Count)
        {
            position = -1;
            return false;
        }
        int offset = (int)(sequence - 1);
        if (offset < prefix)
            position = checked(first + stride * offset);
        else
        {
            offset -= prefix;
            position = tail![offset >> BlockShift].Resolve(offset & BlockMask);
        }
        return true;
    }
}
