using System.Buffers;

namespace Ubytec.Language.Portable;

internal enum CausalRelation { Equal, Before, After, Concurrent }
internal readonly record struct CausalComponent(ulong Dimension, ulong Counter);

/// <summary>Exact finite sparse vector in a single admitted session.
/// Dimension zero is the host admission context, not a missing value.
/// Absent components mean zero; dimensions are stable context ordinals,
/// never recycled memory slots. The global commit ordinal is not a lane.
/// </summary>
internal sealed partial class PortableVectorClock
{
    private readonly CausalComponent[] lanes;
    internal Guid Session { get; }
    internal ReadOnlySpan<CausalComponent> Components => lanes;

    private PortableVectorClock(Guid session, CausalComponent[] owned)
    {
        if (session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        Session = session; lanes = owned;
    }

    internal static PortableVectorClock Empty(Guid session) => new(session, []);

    // Only the trusted boundary projection hands ownership of a canonical
    // sorted array to this compatibility adapter.
    internal static PortableVectorClock FromBoundaryComponents(Guid session, CausalComponent[] owned)
    {
        ArgumentNullException.ThrowIfNull(owned);
        for (int i = 0; i < owned.Length; i++)
            if (owned[i].Counter == 0 || (i != 0 && owned[i - 1].Dimension >= owned[i].Dimension))
                throw new InvalidDataException("Invalid boundary component projection.");
        return new(session, owned);
    }

    // Only admitted PUBLIC lanes cross this managed boundary.
    internal static PortableVectorClock FromNativePublicCells(Guid session, ReadOnlySpan<ulong> cells)
    {
        if ((cells.Length & 1) != 0) throw new InvalidDataException("Invalid vector lane extent.");
        var owned = new CausalComponent[cells.Length / 2];
        for (int i = 0; i < owned.Length; i++)
        {
            ulong dimension = cells[i * 2], counter = cells[i * 2 + 1];
            if (counter == 0 || (i != 0 && dimension <= owned[i - 1].Dimension))
                throw new InvalidDataException("Invalid native public vector lane.");
            owned[i] = new(dimension, counter);
        }
        return new(session, owned);
    }

    // Exact match or complemented insertion index; ordinals span all u64.
    private int Find(ulong dimension)
    {
        int lo = 0, hi = lanes.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (lanes[mid].Dimension == dimension) return mid;
            if (lanes[mid].Dimension < dimension) lo = mid + 1;
            else hi = mid - 1;
        }
        return ~lo;
    }

    internal ulong Counter(ulong dimension)
    {
        int index = Find(dimension);
        return index >= 0 ? lanes[index].Counter : 0;
    }

    private void RequireSession(PortableVectorClock other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Session != other.Session) throw new InvalidOperationException("Incompatible causal sessions.");
    }

    // Only the emitting context advances. No carry between lanes.
    // Allocate the final extent exactly once; retain every prior vector.
    internal PortableVectorClock Tick(ulong dimension)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.VectorTick);
        int index = Find(dimension);
        if (index >= 0)
        {
            ulong counter = checked(lanes[index].Counter + 1);
            var next = (CausalComponent[])lanes.Clone();
            next[index] = new(dimension, counter);
            return new(Session, next);
        }
        index = ~index;
        var inserted = new CausalComponent[checked(lanes.Length + 1)];
        lanes.AsSpan(0, index).CopyTo(inserted);
        inserted[index] = new(dimension, 1);
        lanes.AsSpan(index).CopyTo(inserted.AsSpan(index + 1));
        return new(Session, inserted);
    }

    internal PortableVectorClock Join(PortableVectorClock other)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.VectorJoin);
        RequireSession(other);
        if (ReferenceEquals(this, other) || other.lanes.Length == 0) return this;
        if (lanes.Length == 0) return other;

        // A dominated predecessor contributes no new knowledge. Return the
        // immutable dominating input instead of allocating a redundant vector.
        // Count the exact union extent during the same ordered scan.
        bool less = false, greater = false;
        int i = 0, j = 0, count = 0;
        while (i < lanes.Length || j < other.lanes.Length)
        {
            count = checked(count + 1);
            if (j == other.lanes.Length || i < lanes.Length && lanes[i].Dimension < other.lanes[j].Dimension)
            { greater = true; i++; }
            else if (i == lanes.Length || other.lanes[j].Dimension < lanes[i].Dimension)
            { less = true; j++; }
            else
            {
                less |= lanes[i].Counter < other.lanes[j].Counter;
                greater |= lanes[i].Counter > other.lanes[j].Counter;
                i++; j++;
            }
        }
        if (!less) return this;
        if (!greater) return other;

        var merged = new CausalComponent[count];
        i = 0; j = 0;
        int k = 0;
        while (i < lanes.Length && j < other.lanes.Length)
        {
            if (lanes[i].Dimension < other.lanes[j].Dimension)
                merged[k++] = lanes[i++];
            else if (other.lanes[j].Dimension < lanes[i].Dimension)
                merged[k++] = other.lanes[j++];
            else
            {
                merged[k++] = new(lanes[i].Dimension, Math.Max(lanes[i].Counter, other.lanes[j].Counter));
                i++; j++;
            }
        }
        lanes.AsSpan(i).CopyTo(merged.AsSpan(k));
        k += lanes.Length - i;
        other.lanes.AsSpan(j).CopyTo(merged.AsSpan(k));
        return new(Session, merged);
    }

    internal CausalRelation Compare(PortableVectorClock other)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.VectorCompare);
        RequireSession(other);
        if (ReferenceEquals(this, other)) return CausalRelation.Equal;
        bool less = false, greater = false;
        int i = 0, j = 0;
        while (i < lanes.Length || j < other.lanes.Length)
        {
            if (j == other.lanes.Length || i < lanes.Length && lanes[i].Dimension < other.lanes[j].Dimension)
            { greater = true; i++; }
            else if (i == lanes.Length || other.lanes[j].Dimension < lanes[i].Dimension)
            { less = true; j++; }
            else
            {
                less |= lanes[i].Counter < other.lanes[j].Counter;
                greater |= lanes[i].Counter > other.lanes[j].Counter;
                i++; j++;
            }
            if (less && greater) return CausalRelation.Concurrent;
        }
        return less ? CausalRelation.Before : greater ? CausalRelation.After : CausalRelation.Equal;
    }

    // Materialize the exact vector of a semantic event from the already
    // admitted immediate predecessors. The caller must supply ALL causal
    // edges, including local order; this is not an authority check.
    internal static PortableVectorClock Commit(PortableRuntimeEventId id,
        IEnumerable<PortableVectorClock> predecessors)
    {
        if (id.Context.Session == Guid.Empty) throw new ArgumentException("Missing causal session.");
        PortableVectorClock? joined = null;
        foreach (var predecessor in predecessors)
        {
            ArgumentNullException.ThrowIfNull(predecessor);
            if (predecessor.Session != id.Context.Session)
                throw new InvalidOperationException("Incompatible causal sessions.");
            joined = joined is null ? predecessor : joined.Join(predecessor);
        }
        var value = joined ?? Empty(id.Context.Session);
        if (id.Sequence == 0 || value.Counter(id.Context.Ordinal) != id.Sequence - 1)
            throw new InvalidDataException("Missing, future or inconsistent local predecessor.");
        return value.Tick(id.Context.Ordinal);
    }

    // UVC0: magic, session GUID, canonical unsigned LEB128 count, then
    // sorted dimension gaps and nonzero absolute counters. Self-contained;
    // no historical baseline, scalar carry, or signed ZigZag semantics.
    // These are classified causal bytes, not an authorization to publish
    // them. Confidential vectors must use a protected storage boundary.
    internal byte[] Encode()
    {
        var writer = new ArrayBufferWriter<byte>();
        "UVC0"u8.CopyTo(writer.GetSpan(4)); writer.Advance(4);
        Session.TryWriteBytes(writer.GetSpan(16)); writer.Advance(16);
        WriteVar(writer, (ulong)lanes.Length);
        ulong previous = 0;
        foreach (var lane in lanes)
        {
            WriteVar(writer, lane.Dimension - previous);
            WriteVar(writer, lane.Counter);
            previous = lane.Dimension;
        }
        return writer.WrittenSpan.ToArray();
    }

    internal static PortableVectorClock Decode(ReadOnlySpan<byte> bytes, Guid admittedSession)
    {
        if (admittedSession == Guid.Empty || bytes.Length < 21 || !bytes[..4].SequenceEqual("UVC0"u8) ||
            new Guid(bytes.Slice(4, 16)) != admittedSession)
            throw new InvalidDataException("Invalid causal vector identity.");
        int offset = 20;
        ulong count = ReadVar(bytes, ref offset);
        // Every pair occupies at least two bytes: bound allocation by input,
        // not an arbitrary context quota or attacker-supplied count.
        if (count > (ulong)(bytes.Length - offset) / 2)
            throw new InvalidDataException("Truncated causal vector.");
        var lanes = new CausalComponent[(int)count];
        ulong previous = 0;
        for (int i = 0; i < lanes.Length; i++)
        {
            ulong gap = ReadVar(bytes, ref offset);
            ulong counter = ReadVar(bytes, ref offset);
            if ((i != 0 && gap == 0) || gap > ulong.MaxValue - previous || counter == 0)
                throw new InvalidDataException("Noncanonical causal component.");
            previous += gap;
            lanes[i] = new(previous, counter);
        }
        if (offset != bytes.Length) throw new InvalidDataException("Trailing causal bytes.");
        return new(admittedSession, lanes);
    }

    internal static void WriteVar(IBufferWriter<byte> writer, ulong value)
    {
        do
        {
            byte b = (byte)(value & 127);
            value >>= 7;
            writer.GetSpan(1)[0] = (byte)(b | (value != 0 ? 128 : 0));
            writer.Advance(1);
        } while (value != 0);
    }

    internal static ulong ReadVar(ReadOnlySpan<byte> bytes, ref int offset)
    {
        ulong value = 0;
        for (int i = 0; i < 10; i++)
        {
            if (offset >= bytes.Length) throw new InvalidDataException("Truncated causal varint.");
            byte b = bytes[offset++];
            if (i == 9 && b > 1) throw new InvalidDataException("Overflowing causal varint.");
            value |= (ulong)(b & 127) << (7 * i);
            if ((b & 128) == 0)
            {
                if (i != 0 && b == 0) throw new InvalidDataException("Noncanonical causal varint.");
                return value;
            }
        }
        throw new InvalidDataException("Overflowing causal varint.");
    }
}
