using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Read-only, single-owner replay cursor over an independently
/// pinned public journal snapshot. Only bounded segments and the current
/// native window are read. The store is never appended to by replay.
/// Confidential descriptors are explicitly rejected for full-row replay.
/// </summary>
internal sealed class PublicMediumJournalReplay
{
    private const int Width = PublicMediumJournalBridge.Width;
    private readonly FileJournalHeadStore heads;
    private readonly JournalHeadCheckpoint checkpoint;
    private bool diverged, completed;

    internal PublicMediumJournalReplay(FileJournalHeadStore heads, JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(pin);
        if (heads.RowWidth != Width)
            throw new InvalidDataException("Invalid medium replay row width.");
        this.heads = heads;
        checkpoint = heads.OpenCheckpoint(pin.Generation, pin.Digest);
    }

    internal Guid JournalId => heads.JournalId;

    // Only the trusted native restoration path may seed a cursor. Its
    // dependency reader remains bounded by the matched suffix.
    internal MediumJournalReplayDriver.ReadDependency BeginCheckpointSuffix(
        MediumCheckpointStore store, JournalHeadCheckpoint manifest, out JournalHeadCheckpoint basis)
    {
        RequireActive();
        if (Matched != 0)
            throw new InvalidOperationException("Checkpoint replay cursor already advanced.");
        var reader = store.BindReplayClockReader(manifest, heads, checkpoint,
            null, TryReadDependency, out basis);
        Matched = basis.LastOrdinal;
        return reader;
    }

    internal ulong Matched { get; private set; }
    internal ulong ExpectedLast => checkpoint.LastOrdinal;
    internal JournalHeadCheckpoint Checkpoint => checkpoint;
    internal bool Diverged => diverged;

    private void RequireActive()
    {
        if (diverged || completed)
            throw new InvalidOperationException("Replay cursor is no longer active.");
    }

    private void Read(ulong ordinal, Span<ulong> destination)
    {
        var range = heads.FindRange(checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing pinned replay range.");
        var block = heads.ReadBlock(range.Block);
        if (ConfidentialJournalRange.IsDescriptor(block) || block.Reference.Kind != JournalStorageKind.Public)
            throw new UnauthorizedAccessException("Public replay cannot admit a secret range.");
        if (!new PublicJournalSegment.Reader(block, Width, range.First, range.Last - range.First + 1)
            .TryRead(ordinal, destination) || destination[4] != ordinal || destination[3] == 0)
            throw new InvalidDataException("Invalid pinned replay row.");
    }

    // Only already matched history can supply causal evidence.
    internal bool TryReadDependency(ulong ordinal, Span<ulong> destination)
    {
        RequireActive();
        if (destination.Length != Width) throw new ArgumentException("Wrong replay dependency width.");
        if (ordinal == 0 || ordinal > Matched) return false;
        Read(ordinal, destination);
        if (destination[3] == ulong.MaxValue)
            throw new InvalidDataException("Exhausted dependency clock.");
        return true;
    }

    // Caller owns a bounded disjoint window (initial roots or one turn).
    // No advancement until the native comparator confirms that exact window.
    internal void ReadExpected(Span<ulong> destination)
    {
        RequireActive();
        if (destination.IsEmpty || destination.Length % Width != 0 ||
            destination.Length / Width > 128 ||
            (ulong)(destination.Length / Width) > ExpectedLast - Matched)
            throw new InvalidDataException("Replay window exceeds pinned history.");
        for (int i = 0; i < destination.Length / Width; i++)
            Read(Matched + (ulong)i + 1, destination.Slice(i * Width, Width));
    }

    internal delegate bool CompareWindow(ReadOnlySpan<ulong> expected, ulong lastOrdinal);

    internal bool Match(int count, CompareWindow compare)
    {
        RequireActive();
        ArgumentNullException.ThrowIfNull(compare);
        if (count < 1 || count > 128 || (ulong)count > ExpectedLast - Matched)
        {
            diverged = true;
            return false;
        }
        // Public rows only. A storage exception before comparison leaves
        // the cursor unchanged, allowing the same suspended turn to retry.
        ulong[] expected = new ulong[count * Width];
        ReadExpected(expected);
        ulong last = Matched + (ulong)count;
        // An exception from the native callback leaves its state uncertain.
        // Never allow a second comparison to advance this cursor.
        bool equal;
        try { equal = compare(expected, last); }
        catch { diverged = true; throw; }
        if (!equal) { diverged = true; return false; }
        Matched = last;
        return true;
    }

    internal bool Complete(ulong nativeLast)
    {
        RequireActive();
        if (nativeLast != Matched || Matched != ExpectedLast)
        {
            diverged = true;
            return false;
        }
        completed = true;
        return true;
    }
}
