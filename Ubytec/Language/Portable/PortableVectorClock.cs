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

    internal ulong Counter(ulong dimension)
    {
        int lo = 0, hi = lanes.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (lanes[mid].Dimension == dimension) return lanes[mid].Counter;
            if (lanes[mid].Dimension < dimension) lo = mid + 1;
            else hi = mid - 1;
        }
        return 0;
    }

    private void RequireSession(PortableVectorClock other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Session != other.Session) throw new InvalidOperationException("Incompatible causal sessions.");
    }

    // Only the emitting context advances. No carry between lanes.
    internal PortableVectorClock Tick(ulong dimension)
    {
        var next = new List<CausalComponent>(lanes.Length);
        bool inserted = false;
        foreach (var lane in lanes)
        {
            if (!inserted && dimension <= lane.Dimension)
            {
                next.Add(new(dimension, dimension == lane.Dimension ? checked(lane.Counter + 1) : 1));
                inserted = true;
                if (dimension == lane.Dimension) continue;
            }
            next.Add(lane);
        }
        if (!inserted) next.Add(new(dimension, 1));
        return new(Session, next.ToArray());
    }

    internal PortableVectorClock Join(PortableVectorClock other)
    {
        RequireSession(other);
        var merged = new List<CausalComponent>();
        int i = 0, j = 0;
        while (i < lanes.Length || j < other.lanes.Length)
        {
            if (j == other.lanes.Length || i < lanes.Length && lanes[i].Dimension < other.lanes[j].Dimension)
                merged.Add(lanes[i++]);
            else if (i == lanes.Length || other.lanes[j].Dimension < lanes[i].Dimension)
                merged.Add(other.lanes[j++]);
            else
            {
                merged.Add(new(lanes[i].Dimension, Math.Max(lanes[i].Counter, other.lanes[j].Counter)));
                i++; j++;
            }
        }
        return new(Session, merged.ToArray());
    }

    internal CausalRelation Compare(PortableVectorClock other)
    {
        RequireSession(other);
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
        var value = Empty(id.Context.Session);
        foreach (var predecessor in predecessors) value = value.Join(predecessor);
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

    private static void WriteVar(IBufferWriter<byte> writer, ulong value)
    {
        do
        {
            byte b = (byte)(value & 127);
            value >>= 7;
            writer.GetSpan(1)[0] = (byte)(b | (value != 0 ? 128 : 0));
            writer.Advance(1);
        } while (value != 0);
    }

    private static ulong ReadVar(ReadOnlySpan<byte> bytes, ref int offset)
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
