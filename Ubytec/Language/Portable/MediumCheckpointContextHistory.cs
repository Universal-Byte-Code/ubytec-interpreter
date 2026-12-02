using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

/// <summary>Capture-time causal scheduler projection. Retains the exact
/// 11-cell state per admitted context and reconstructs the frozen round
/// frontier from the independently reconstructed transport queues.
/// Immediate dependency clocks come from authenticated earlier rows.
/// No guest instruction execution or event-count-sized resident index.</summary>
internal sealed class MediumCheckpointContextHistory : IDisposable
{
    private readonly ConfidentialPlaintextBuffer state;
    private readonly int contexts;
    private readonly ulong fuel;
    private ulong last, round, cursor, live;
    internal delegate ulong DependencyClock(ulong ordinal);

    internal MediumCheckpointContextHistory(int contexts, ulong fuel, ConfidentialPlaintextMemory memory)
    {
        if (contexts is < 1 or > 128 || fuel == 0)
            throw new InvalidDataException("Invalid checkpoint context history admission.");
        this.contexts = contexts; this.fuel = fuel;
        state = new(checked(contexts * 11 * sizeof(ulong)), memory);
        state.Span.Clear();
        live = (ulong)contexts;
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Checkpoint scheduler causal history differs.");
    }

    private static bool Active(ulong phase) => phase is 1 or 6;

    private void Freeze(MediumCheckpointTransportHistory transport, Span<ulong> cells)
    {
        Require(live != 0 && round != ulong.MaxValue);
        ++round;
        cursor = 0;
        int ready = 0;
        for (int i = 0; i < contexts; ++i)
        {
            var row = cells.Slice(i * 11, 11);
            ulong disposition = 0;
            if (row[0] == 1) disposition = 1;
            else if (row[0] == 6)
            {
                ulong peer = row[6];
                Require(peer >= 1 && peer <= (ulong)contexts && peer != (ulong)i + 1);
                if (transport.Pending(peer, (ulong)i + 1, row[9])) disposition = 1;
                else if (!Active(cells[checked((int)(peer - 1) * 11)])) disposition = 2;
            }
            row[8] = disposition;
            if (disposition != 0) ++ready;
        }
        if (ready != 0) return;
        for (int i = 0; i < contexts; ++i)
            if (cells[i * 11] == 6)
            {
                cells[i * 11 + 8] = 3;
                ++ready;
            }
        Require(ready != 0);
    }

    // Trusted seed from the previously authenticated complete manifest.
    // Preserve the frozen eligibility mask even for contexts that have
    // already run during this round. Recomputing it would change ordering.
    internal void Seed(ReadOnlySpan<ulong> frontier, ReadOnlySpan<ulong> image)
    {
        Require(last == 0 && frontier.Length == 11 && image.Length == contexts * 11 &&
            frontier[0] >= (ulong)contexts && frontier[2] <= (ulong)contexts &&
            frontier[3] <= (ulong)contexts && frontier[4] == fuel && frontier[9] == (ulong)contexts);
        ulong ordinal = frontier[0], remaining = ordinal, active = 0;
        Require(frontier[1] != 0 || (frontier[3] == 0 && ordinal == (ulong)contexts &&
            frontier[2] == (ulong)contexts));
        for (int i = 0; i < contexts; ++i)
        {
            var row = image.Slice(i * 11, 11);
            Require(row[0] is 1 or 2 or 3 or 5 or 6 or 7);
            Require(row[1] <= fuel && row[2] != 0 && row[2] <= remaining &&
                row[3] >= row[2] && row[3] <= row[10] && row[10] <= ordinal && row[8] <= 3);
            if (row[0] == 6)
                Require(row[6] >= 1 && row[6] <= (ulong)contexts && row[6] != (ulong)i + 1 &&
                    row[7] == row[10] && row[9] is 514 or 521);
            else Require(row[6] == 0 && row[7] == 0 && row[9] == 0);
            if (row[0] != 2) Require(row[4] == 0 && row[5] == 0);
            for (int j = 0; j < i; ++j) Require(row[10] != image[j * 11 + 10]);
            remaining -= row[2];
            if (Active(row[0])) ++active;
        }
        Require(remaining == 0 && active == frontier[2]);
        image.CopyTo(MemoryMarshal.Cast<byte, ulong>(state.Span));
        last = ordinal; round = frontier[1]; live = frontier[2]; cursor = frontier[3];
    }

    // Must run before applying the same event to the transport/media
    // projections, so eligibility is frozen from the preceding state.
    // On any failure the entire provisional checkpoint must be discarded.
    internal void Apply(ReadOnlySpan<ulong> eventRow, MediumCheckpointTransportHistory transport,
        DependencyClock readClock)
    {
        Require(eventRow.Length == PublicMediumJournalBridge.Width && last != ulong.MaxValue &&
            eventRow[4] == last + 1 && eventRow[1] >= 1 && eventRow[1] <= (ulong)contexts);
        var cells = MemoryMarshal.Cast<byte, ulong>(state.Span);
        ulong context = eventRow[1], kind = eventRow[5], ordinal = eventRow[4];
        var row = cells.Slice(checked((int)(context - 1) * 11), 11);
        if (last < (ulong)contexts)
        {
            Require(kind == 8 && context == last + 1 && eventRow[0] == 0 &&
                eventRow[2] == 1 && eventRow[3] == 1 && eventRow[6] == 1 &&
                eventRow[8] == uint.MaxValue && eventRow[9] == fuel &&
                eventRow[10] == 0 && eventRow[11] == 0);
            foreach (int field in NativeMediumVectorProjector.EdgeFields)
                Require(eventRow[field] == 0);
            row[0] = 1; row[1] = fuel; row[2] = 1; row[3] = 1; row[10] = ordinal;
            last = ordinal;
            return;
        }
        Require(Active(row[0]) && row[2] != ulong.MaxValue &&
            eventRow[2] == row[2] + 1 && eventRow[13] == row[10] &&
            eventRow[12] == row[7]);
        // Advance exactly to the next eligible context. At a durable
        // boundary the cursor is immediately after the last committed
        // context; trailing inactive contexts have not yet been skipped.
        int next = (int)cursor;
        while (next < contexts && cells[next * 11 + 8] == 0) ++next;
        if (round == 0 || next == contexts)
        {
            Freeze(transport, cells);
            next = 0;
            while (next < contexts && cells[next * 11 + 8] == 0) ++next;
        }
        Require(next < contexts && context == (ulong)next + 1 && eventRow[0] == round);
        ulong disposition = row[8], priorPhase = row[0], waitPeer = row[6];
        Require(disposition is >= 1 and <= 3);
        if (disposition == 2) Require(kind == 13 && priorPhase == 6);
        if (disposition == 3) Require(kind == 14 && priorPhase == 6);
        if (disposition == 1) Require(kind != 14);
        ulong expectedFuel = row[1];
        if (disposition == 1 && row[7] == 0)
        {
            if (expectedFuel == 0) Require(kind == 7);
            else { Require(kind != 7); --expectedFuel; }
        }
        else Require(kind != 7);
        Require(eventRow[9] == expectedFuel);
        // A closed-peer edge must refer to the current terminal event
        // of a different context, not merely an earlier event there.
        ulong closedCommit = eventRow[14];
        if (closedCommit != 0)
        {
            Require(kind is 6 or 13);
            bool found = false;
            for (int i = 0; i < contexts; ++i)
                if ((ulong)i + 1 != context && !Active(cells[i * 11]) &&
                    cells[i * 11 + 10] == closedCommit &&
                    (priorPhase != 6 || (ulong)i + 1 == waitPeer))
                    found = true;
            Require(found);
        }
        else Require(kind != 13);
        if (kind == 14) Require(closedCommit == 0);
        // All immediate parents precede the event. Local and wait
        // predecessors are already authenticated by this projection.
        // Effect edges may refer arbitrarily far back; resolve without
        // retaining an unbounded in-memory event/clock dictionary.
        ulong maximum = row[3];
        foreach (int field in NativeMediumVectorProjector.EdgeFields)
        {
            ulong edge = eventRow[field];
            Require(edge < ordinal);
            if (edge == 0 || edge == row[10]) continue;
            ulong clock = readClock(edge);
            Require(clock != 0 && clock <= edge);
            maximum = Math.Max(maximum, clock);
        }
        Require(maximum != ulong.MaxValue && eventRow[3] == maximum + 1);
        ulong phase = kind switch
        {
            1 or 2 or 3 or >= 16 and <= 24 => 1,
            4 => 2,
            5 or 6 or 25 => 3,
            7 => 5,
            12 => 6,
            13 or 14 => 7,
            _ => 0
        };
        Require(phase != 0);
        if (priorPhase == 6)
            Require(kind is 6 or 13 or 14 or 17 or 24 or 25);
        if (kind == 12)
        {
            Require(priorPhase == 1 && eventRow[15] is 514 or 521 &&
                eventRow[17] >= 1 && eventRow[17] <= (ulong)contexts &&
                eventRow[17] != context && eventRow[23] == ordinal);
            row[6] = eventRow[17]; row[7] = ordinal; row[9] = eventRow[15];
        }
        else { row[6] = row[7] = row[9] = 0; }
        Require(kind == 4 || (eventRow[10] == 0 && eventRow[11] == 0));
        row[0] = phase; row[1] = expectedFuel; row[2] = eventRow[2]; row[3] = eventRow[3];
        row[4] = eventRow[10]; row[5] = eventRow[11]; row[10] = ordinal;
        if (!Active(phase)) --live;
        cursor = context;
        last = ordinal;
    }

    internal void Compare(MediumCheckpointSection section, ReadOnlySpan<ulong> cells)
    {
        if (section.Kind == MediumCheckpointSectionKind.Frontier)
            Require(cells.Length == 11 && cells[0] == last && cells[1] == round &&
                cells[2] == live && cells[3] == cursor && cells[4] == fuel && cells[9] == (ulong)contexts);
        else
            Require(section.Kind == MediumCheckpointSectionKind.Contexts &&
                cells.SequenceEqual(MemoryMarshal.Cast<byte, ulong>(state.ReadOnlySpan)));
    }

    public void Dispose() => state.Dispose();
}
