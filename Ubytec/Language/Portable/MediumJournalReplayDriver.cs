namespace Ubytec.Language.Portable;

// Snapshot of the trusted private continuation, not a guest assertion.
internal readonly record struct MediumReplayState(ulong Status, ulong LastOrdinal, ulong Count);
internal enum MediumReplayProgress { Advanced, Complete, Diverged, PrefixMatched }

/// <summary>Single-owner host orchestration of the bounded native replay
/// handshake. The admitted native session and historical cursor must be
/// bound to the same executable and initial state by the trusted caller.
/// Native callbacks borrow spans synchronously and never retain them.
/// </summary>
internal sealed class MediumJournalReplayDriver
{
    private const int Width = PublicMediumJournalBridge.Width;
    internal delegate bool ReadDependency(ulong ordinal, Span<ulong> destination);
    internal delegate void ReadEdges(Span<ulong> fourOrdinals);
    internal delegate bool ResolveEdges(ReadOnlySpan<ulong> fourRows);
    private readonly PublicMediumJournalReplay? clear;
    private readonly ConfidentialMediumJournalReplay? secret;
    private readonly Func<MediumReplayState> state;
    private readonly Func<ulong> advance;
    private readonly ReadEdges edges;
    private readonly ResolveEdges resolve;
    private readonly PublicMediumJournalReplay.CompareWindow compare;
    private readonly ReadDependency dependency;
    private bool terminal, busy;
    private readonly bool stopAtPrefix;
    internal bool PrefixMatched { get; private set; }
    internal JournalHeadCheckpoint Checkpoint => clear?.Checkpoint ?? secret!.Checkpoint;
    internal Guid JournalId => clear?.JournalId ?? secret!.JournalId;

    internal MediumJournalReplayDriver(PublicMediumJournalReplay cursor,
        Func<MediumReplayState> state, Func<ulong> advance, ReadEdges edges,
        ResolveEdges resolve, PublicMediumJournalReplay.CompareWindow compare, bool stopAtPrefix = false,
        ulong initialMatched = 0, ReadDependency? retainedDependency = null)
        : this(cursor, null, state, advance, edges, resolve, compare, stopAtPrefix, initialMatched, retainedDependency) { }

    internal MediumJournalReplayDriver(ConfidentialMediumJournalReplay cursor,
        Func<MediumReplayState> state, Func<ulong> advance, ReadEdges edges,
        ResolveEdges resolve, PublicMediumJournalReplay.CompareWindow compare, bool stopAtPrefix = false,
        ulong initialMatched = 0, ReadDependency? retainedDependency = null)
        : this(null, cursor, state, advance, edges, resolve, compare, stopAtPrefix, initialMatched, retainedDependency) { }

    private MediumJournalReplayDriver(PublicMediumJournalReplay? clear,
        ConfidentialMediumJournalReplay? secret, Func<MediumReplayState> state,
        Func<ulong> advance, ReadEdges edges, ResolveEdges resolve,
        PublicMediumJournalReplay.CompareWindow compare, bool stopAtPrefix,
        ulong initialMatched, ReadDependency? retainedDependency)
    {
        if ((clear is null) == (secret is null))
            throw new ArgumentException("Exactly one admitted replay cursor is required.");
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(advance);
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(compare);
        this.clear = clear; this.secret = secret; this.state = state; this.stopAtPrefix = stopAtPrefix;
        this.advance = advance; this.edges = edges; this.resolve = resolve; this.compare = compare;
        dependency = retainedDependency ?? (clear is not null ? clear.TryReadDependency : secret!.TryReadDependency);
        if (Matched != initialMatched || (initialMatched == 0 && retainedDependency is not null))
            throw new InvalidOperationException("Replay driver cursor frontier differs.");
        if (initialMatched != 0)
        {
            var initial = state();
            if (initial.LastOrdinal != initialMatched || initial.Count != 0 || initial.Status != 1 ||
                retainedDependency is null || !stopAtPrefix)
                throw new InvalidOperationException("Replay driver requires an exact restored cursor.");
        }
    }

    internal ulong Matched => clear?.Matched ?? secret!.Matched;

    private MediumReplayProgress Diverge()
    {
        terminal = true;
        return MediumReplayProgress.Diverged;
    }

    // One transition only. There is no global step or history-size budget.
    // Failed storage reads precede native mutation and can retry Step.
    // Terminal failures require the host to discard the native session.
    internal MediumReplayProgress Step()
    {
        if (terminal || busy) throw new InvalidOperationException("Replay driver is not active.");
        busy = true;
        try
        {
            var s = state();
            switch (s.Status)
            {
                case 0:
                case 1:
                    if (s.LastOrdinal != Matched || s.Count != 0) return Diverge();
                    if (stopAtPrefix && Matched == Checkpoint.LastOrdinal)
                    {
                        if (!(clear?.Complete(s.LastOrdinal) ?? secret!.Complete(s.LastOrdinal))) return Diverge();
                        terminal = true; PrefixMatched = true;
                        return MediumReplayProgress.PrefixMatched;
                    }
                    ulong status;
                    try { status = advance(); }
                    catch { terminal = true; throw; }
                    if (status is not (2 or 4 or 5) || state().Status != status)
                        return Diverge();
                    return MediumReplayProgress.Advanced;
                case 4:
                    if (Matched == ulong.MaxValue || s.LastOrdinal != Matched + 1 || s.Count != 1)
                        return Diverge();
                    Span<ulong> ordinals = stackalloc ulong[4];
                    ordinals.Clear();
                    edges(ordinals);
                    Span<ulong> rows = stackalloc ulong[4 * Width];
                    rows.Clear();
                    for (int i = 0; i < 4; i++)
                    {
                        if (ordinals[i] == 0) continue;
                        if (ordinals[i] > Matched || !dependency(ordinals[i], rows.Slice(i * Width, Width)))
                            return Diverge();
                    }
                    try
                    {
                        if (!resolve(rows) || state().Status != 5) return Diverge();
                    }
                    catch { terminal = true; throw; }
                    return MediumReplayProgress.Advanced;
                case 5:
                    if (s.Count == 0 || s.Count > 128 || s.Count > ulong.MaxValue - Matched ||
                        s.LastOrdinal != Matched + s.Count || (Matched != 0 && s.Count != 1))
                        return Diverge();
                    bool matched;
                    try
                    {
                        matched = clear is not null
                            ? clear.Match((int)s.Count, compare)
                            : secret!.Match((int)s.Count, Matched != 0, compare);
                    }
                    catch
                    {
                        if (clear?.Diverged == true || secret?.Diverged == true) terminal = true;
                        throw;
                    }
                    if (!matched) return Diverge();
                    try
                    {
                        var next = state();
                        if (next.Status != 1 || next.LastOrdinal != Matched || next.Count != 0)
                            return Diverge();
                    }
                    catch { terminal = true; throw; }
                    return MediumReplayProgress.Advanced;
                case 2:
                    terminal = true;
                    if (s.Count != 0) return MediumReplayProgress.Diverged;
                    return (clear?.Complete(s.LastOrdinal) ?? secret!.Complete(s.LastOrdinal))
                        ? MediumReplayProgress.Complete : MediumReplayProgress.Diverged;
                default:
                    return Diverge();
            }
        }
        finally { busy = false; }
    }
}
