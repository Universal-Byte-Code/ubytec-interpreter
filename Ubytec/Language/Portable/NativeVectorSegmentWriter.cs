namespace Ubytec.Language.Portable;

/// <summary>Trusted host adapter for the autonomous UVS0 record codec.
/// Public vectors only: record staging is mapped or buffered, while
/// lane arrays and full-record work frames remain managed.
/// A caller-supplied invoker is not a loader or a guest-callable ABI.
/// </summary>
internal sealed unsafe class NativeVectorSegmentWriter : PortableVectorClock.Segment.IWriter
{
    private readonly NativeMediumJournalSession.InvokeEntry invoke;
    private readonly Guid session;
    private readonly byte[] identity;
    private readonly ulong first;
    private readonly int budget;
    private readonly PublicJournalStagingBuffer records;
    private int used;
    private ulong[]? previous;
    private int previousCount;
    private bool sealedWriter, failed, busy, disposed;
    public int Count { get; private set; }

    internal NativeVectorSegmentWriter(NativeMediumJournalSession.InvokeEntry invoke,
        Guid session, ulong first, int budget,
        JournalStorageAccess access = JournalStorageAccess.Buffered, string? stagingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (session == Guid.Empty || first == 0 || budget < 22)
            throw new ArgumentException("Invalid native vector segment writer.");
        this.invoke = invoke; this.session = session;
        identity = session.ToByteArray();
        this.first = first; this.budget = budget;
        records = new(stagingDirectory, access, budget);
    }

    private static ulong Address(void* ptr) => unchecked((ulong)(nuint)ptr);
    private static int VarSize(ulong value)
    {
        int count = 1;
        while ((value >>= 7) != 0) count++;
        return count;
    }

    private void Enter()
    {
        if (sealedWriter || failed || busy || disposed)
            throw new InvalidOperationException("Native vector writer is unavailable.");
        busy = true;
    }

    public bool TryAppend(PortableVectorClock value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Session != session) throw new InvalidDataException("Mixed causal session.");
        Enter();
        try
        {
            if (Count == int.MaxValue || (ulong)Count > ulong.MaxValue - first)
                return false;
            int laneCount = value.Components.Length;
            var cells = new ulong[Math.Max(1, checked(laneCount * 2))];
            int i = 0;
            foreach (var lane in value.Components)
            {
                cells[i++] = lane.Dimension;
                cells[i++] = lane.Counter;
            }
            fixed (ulong* prior = previous)
            fixed (ulong* candidate = cells)
            fixed (byte* id = identity)
            {
                Span<ulong> plan = stackalloc ulong[7];
                plan[0] = Address(prior);
                plan[1] = (ulong)(previous?.Length ?? 0);
                plan[2] = (ulong)previousCount;
                plan[3] = Address(candidate);
                plan[4] = (ulong)cells.Length;
                plan[5] = (ulong)laneCount;
                plan[6] = 0;
                ulong body = invoke("TemporalTypedVectorSegmentRecordPlan", plan);
                if (body < 2)
                    throw new InvalidDataException("Native vector record sizing failed.");
                ulong header = invoke("TemporalTypedVectorSegmentHeaderSize", [first, (ulong)Count + 1]);
                if (header != (ulong)(20 + VarSize(first) + VarSize((ulong)Count + 1)))
                    throw new InvalidDataException("Native segment header size mismatch.");
                int available = budget - used;
                if (header > (ulong)available || body > (ulong)available - header ||
                    (ulong)VarSize(body) > (ulong)available - header - body)
                    return false;
                int extent = checked((int)body + VarSize(body));
                plan[6] = 1;
                ulong tag = invoke("TemporalTypedVectorSegmentRecordPlan", plan);
                if (tag is < 1 or > 3 || (previous is null && tag != 1))
                    throw new InvalidDataException("Invalid native record mode.");
                // Only full records require the temporary UVC1 frame.
                byte[] work = tag == 1 ? new byte[checked((int)body + 19)] : [];
                Span<byte> destination = records.Bytes.Slice(used, extent);
                fixed (byte* dest = destination)
                fixed (byte* scratch = work)
                {
                    ulong written = invoke("TemporalTypedVectorSegmentRecordWrite",
                        [plan[0], plan[1], plan[2], plan[3], plan[4], plan[5],
                         Address(id), Address(dest), (ulong)extent, Address(scratch), (ulong)work.Length]);
                    if (written != (ulong)extent || destination[VarSize(body)] != tag - 1)
                        throw new InvalidDataException("Native vector record write mismatch.");
                }
                used += extent;
            }
            previous = cells;
            previousCount = laneCount;
            Count++;
            return true;
        }
        catch
        {
            // Unexpected native failure may have dirtied uncommitted
            // capacity. Never publish or reuse an uncertain writer.
            failed = true;
            throw;
        }
        finally { busy = false; }
    }

    public byte[] Seal()
    {
        Enter();
        try
        {
            if (Count == 0) throw new InvalidOperationException("Empty native vector segment.");
            int header = 20 + VarSize(first) + VarSize((ulong)Count);
            byte[] result = new byte[checked(header + used)];
            fixed (byte* id = identity)
            fixed (byte* output = result)
            {
                if (invoke("TemporalTypedVectorSegmentHeaderWrite",
                    [Address(id), first, (ulong)Count, Address(output), (ulong)header]) != (ulong)header)
                    throw new InvalidDataException("Native segment header write mismatch.");
            }
            records.Bytes[..used].CopyTo(result.AsSpan(header));
            sealedWriter = true;
            previous = null;
            return result;
        }
        catch { failed = true; throw; }
        finally { busy = false; }
    }
    // Archive publication uses a small stack header and borrows the
    // exact staged record span. No array proportional to the segment
    // is created here. On uncertain publication reopen the head.
    internal JournalHeadCheckpoint Publish(FileJournalHeadStore heads,
        JournalHeadCheckpoint expected, ReadOnlySpan<byte> archivePrefix)
    {
        Enter();
        try
        {
            if (Count == 0 || archivePrefix.Length != 44 ||
                !archivePrefix[..4].SequenceEqual("VJA0"u8) ||
                heads.RowWidth != MediumJournalVectorArchive.ArchiveWidth)
                throw new InvalidOperationException("Invalid native vector archive publication.");
            int header = 20 + VarSize(first) + VarSize((ulong)Count);
            Span<byte> prefix = stackalloc byte[44 + header];
            archivePrefix.CopyTo(prefix);
            fixed (byte* id = identity)
            fixed (byte* output = prefix)
            {
                if (invoke("TemporalTypedVectorSegmentHeaderWrite",
                    [Address(id), first, (ulong)Count, Address(output + 44), (ulong)header]) != (ulong)header)
                    throw new InvalidDataException("Native segment header write mismatch.");
            }
            var committed = heads.AppendPublicParts(expected, first, (ulong)Count, prefix, records.Bytes[..used]);
            sealedWriter = true;
            previous = null;
            return committed;
        }
        catch { failed = true; throw; }
        finally { busy = false; }
    }

    public void Dispose()
    {
        if (disposed) return;
        if (busy) throw new InvalidOperationException("Native vector writer is active.");
        disposed = true;
        previous = null;
        records.Dispose();
    }
}
