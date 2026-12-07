namespace Ubytec.Language.Portable;

/// <summary>A soft checkpoint cadence, never an instruction/event quota.
/// A host may defer maintenance and continue publishing indefinitely.
/// Full retention does not require retirement checkpoints. The cadence
/// is measured from the preceding authenticated checkpoint, not from a
/// mutable in-memory counter, so a restart cannot reset progress.</summary>
internal readonly record struct MediumJournalCheckpointCadence
{
    internal ulong Interval { get; }

    internal MediumJournalCheckpointCadence(ulong interval)
    {
        if (interval == 0) throw new ArgumentOutOfRangeException(nameof(interval));
        Interval = interval;
    }

    internal bool IsDue(ulong committed, ulong checkpointOrdinal,
        ulong retiredThrough, MediumJournalRetention retention)
    {
        if (checkpointOrdinal > committed || retiredThrough > checkpointOrdinal)
            throw new InvalidDataException("Invalid checkpoint cadence frontier.");
        return Interval != 0 && retention.RequestedThrough(committed) > retiredThrough &&
            committed - checkpointOrdinal >= Interval;
    }
}

internal readonly record struct MediumCheckpointPublication(
    Guid CheckpointId, JournalHeadCheckpoint Manifest, JournalHeadCheckpoint RetirementHead);

/// <summary>Explicit maintenance at a clean, acknowledged native boundary.
/// Vector extension is host-owned and must already cover the exact source
/// pin. New IDs are allocated for each attempt; interruption may leave an
/// unreferenced checkpoint but never a retirement head without its durable
/// catalog entry. Nothing is physically removed and no guest turn runs.
/// </summary>
internal static class MediumJournalCheckpointMaintenance
{
    private static bool Same(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    private static MediumCheckpointPredecessor? RequireBoundary(
        NativeMediumJournalSession session, FileJournalHeadStore source, JournalHeadCheckpoint frontier,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint expected,
        MediumCheckpointStore? previous, JournalHeadCheckpoint? previousPin, bool confidential)
    {
        if (source.JournalId != retirement.SourceJournal ||
            !Same(expected, retirement.RecoverLatest(expected)))
            throw new InvalidOperationException("Checkpoint maintenance retirement frontier differs.");
        session.RequireCheckpointVisibility(confidential);
        var state = session.Snapshot();
        if (state.Status != 1 || state.Count != 0 || state.LastOrdinal != frontier.LastOrdinal ||
            !Same(source.OpenCheckpoint(frontier.Generation, frontier.Digest), frontier) ||
            source.ReadNext(frontier) is not null)
            throw new InvalidOperationException("Checkpoint maintenance requires a clean acknowledged boundary.");
        var record = retirement.Read(expected);
        if (record is null)
        {
            if (previous is not null || previousPin is not null)
                throw new InvalidOperationException("No preceding retirement checkpoint.");
            return null;
        }
        if (previous is null || previousPin is null || !Same(previousPin, record.Manifest) ||
            record.Source.LastOrdinal >= frontier.LastOrdinal)
            throw new InvalidOperationException("Incremental maintenance requires the exact preceding anchor.");
        previous.RequireRetirementAnchor(source.JournalId, record.Source, record.CheckpointId, previousPin);
        _ = previous.RequireReplayAncestor(previousPin, source, frontier);
        return previous.DescribePredecessor(previousPin);
    }

    internal static bool IsDue(NativeMediumJournalSession session, MediumJournalRetirementLog retirement,
        JournalHeadCheckpoint expected, MediumJournalCheckpointCadence cadence, MediumJournalRetention retention)
    {
        var state = session.Snapshot();
        if (state.Status != 1 || state.Count != 0 || !Same(expected, retirement.RecoverLatest(expected)))
            return false;
        var record = retirement.Read(expected);
        return cadence.IsDue(state.LastOrdinal, record?.Source.LastOrdinal ?? 0,
            record?.Through ?? 0, retention);
    }

    // Opportunistic maintenance: a caller may defer this without changing
    // guest execution. Archive progress can survive a failed attempt, but
    // only successful Capture publishes a retirement intent. Reopen from a
    // trusted archive minimum after an uncertain append.
    internal static MediumCheckpointPublication? CaptureIfDue(
        NativeMediumJournalSession session, FileJournalHeadStore source, JournalHeadCheckpoint frontier,
        MediumJournalVectorArchive archive, MediumCheckpointCatalog catalog,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint expected,
        MediumJournalCheckpointCadence cadence, MediumJournalRetention retention,
        ConfidentialPlaintextMemory memory, int recordsPerChunk, int byteBudget,
        MediumCheckpointStore? previous = null, JournalHeadCheckpoint? previousPin = null,
        NativeMediumJournalSession.InvokeEntry? native = null,
        JournalStorageAccess nativeAccess = JournalStorageAccess.Buffered, string? stagingDirectory = null)
    {
        if (!IsDue(session, retirement, expected, cadence, retention)) return null;
        _ = RequireBoundary(session, source, frontier, retirement, expected, previous, previousPin, false);
        archive.RequireCheckpointSource(source, frontier);
        archive.RequireRetainedPrefix(previous, previousPin);
        _ = session.DescribeCheckpointLayout(source, frontier, memory);
        archive.Extend(frontier.LastOrdinal, recordsPerChunk, byteBudget, native, nativeAccess, stagingDirectory);
        var publication = Capture(session, source, frontier, archive, catalog, retirement, expected, retention,
            memory, previous, previousPin);
        // A tail threshold may fall inside a segment. A registered
        // checkpoint without a new intent is not an active retirement anchor.
        return Same(publication.RetirementHead, expected) ? null : publication;
    }

    internal static MediumCheckpointPublication? CaptureIfDue(
        NativeMediumJournalSession session, FileJournalHeadStore source, JournalHeadCheckpoint frontier,
        ConfidentialMediumVectorArchive archive, MediumCheckpointCatalog catalog,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint expected,
        MediumJournalCheckpointCadence cadence, MediumJournalRetention retention,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority authority,
        IConfidentialKemEncapsulator sender, Func<Guid, JournalHeadCheckpoint, bool> authorizeState,
        MediumCheckpointStore? previous = null, JournalHeadCheckpoint? previousPin = null)
    {
        if (!IsDue(session, retirement, expected, cadence, retention)) return null;
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(authorizeState);
        _ = RequireBoundary(session, source, frontier, retirement, expected, previous, previousPin, true);
        archive.RequireCheckpointSource(source, frontier, memory);
        archive.RequireEvidenceAuthority(authority);
        archive.RequireRetainedPrefix(previous, previousPin);
        _ = session.DescribeCheckpointLayout(source, frontier, memory);
        archive.Extend(frontier.LastOrdinal, sender);
        var publication = Capture(session, source, frontier, archive, catalog, retirement, expected, retention,
            memory, authority, sender, authorizeState, previous, previousPin);
        return Same(publication.RetirementHead, expected) ? null : publication;
    }

    internal static MediumCheckpointPublication Capture(
        NativeMediumJournalSession session, FileJournalHeadStore source, JournalHeadCheckpoint frontier,
        MediumJournalVectorArchive archive, MediumCheckpointCatalog catalog,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint expected, MediumJournalRetention retention,
        ConfidentialPlaintextMemory memory, MediumCheckpointStore? previous = null,
        JournalHeadCheckpoint? previousPin = null)
    {
        var predecessor = RequireBoundary(session, source, frontier, retirement, expected, previous, previousPin, false);
        archive.RequireCheckpointSource(source, frontier);
        if (archive.Checkpoint.LastOrdinal != frontier.LastOrdinal)
            throw new InvalidOperationException("Checkpoint maintenance requires complete vector coverage.");
        var layout = session.DescribeCheckpointLayout(source, frontier, memory);
        Guid checkpointId = Guid.NewGuid(), evidenceId = Guid.NewGuid();
        using var evidence = catalog.OpenEvidence(evidenceId, frontier, archive.Checkpoint,
            layout.Contexts, layout, memory);
        var evidencePin = session.BuildCheckpointCausalEvidence(source, frontier, memory, archive, evidence);
        using var checkpoint = catalog.OpenCheckpoint(checkpointId, frontier, archive.Checkpoint,
            evidence, evidencePin, layout, memory, predecessor: predecessor);
        var manifest = checkpoint.Build(source, session, archive, previous, previousPin);
        var intent = catalog.PublishRetirement(retirement, expected, source, frontier,
            checkpoint, manifest, retention, layout, memory);
        return new(checkpointId, manifest, intent);
    }

    internal static MediumCheckpointPublication Capture(
        NativeMediumJournalSession session, FileJournalHeadStore source, JournalHeadCheckpoint frontier,
        ConfidentialMediumVectorArchive archive, MediumCheckpointCatalog catalog,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint expected, MediumJournalRetention retention,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority authority,
        IConfidentialKemEncapsulator sender, Func<Guid, JournalHeadCheckpoint, bool> authorizeState,
        MediumCheckpointStore? previous = null, JournalHeadCheckpoint? previousPin = null)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(authorizeState);
        var predecessor = RequireBoundary(session, source, frontier, retirement, expected, previous, previousPin, true);
        archive.RequireCheckpointSource(source, frontier, memory);
        archive.RequireEvidenceAuthority(authority);
        if (archive.Checkpoint.LastOrdinal != frontier.LastOrdinal)
            throw new InvalidOperationException("Checkpoint maintenance requires complete protected vector coverage.");
        var layout = session.DescribeCheckpointLayout(source, frontier, memory);
        Guid checkpointId = Guid.NewGuid(), evidenceId = Guid.NewGuid();
        using var evidence = catalog.OpenEvidence(evidenceId, frontier, archive.Checkpoint,
            archive.LaneCapacity, layout, memory, authority);
        var evidencePin = session.BuildCheckpointCausalEvidence(source, frontier, memory, archive, evidence, sender);
        using var checkpoint = catalog.OpenCheckpoint(checkpointId, frontier, archive.Checkpoint,
            evidence, evidencePin, layout, memory, authority, authorizeState, predecessor);
        var manifest = checkpoint.Build(source, session, archive, sender, previous, previousPin);
        var intent = catalog.PublishRetirement(retirement, expected, source, frontier,
            checkpoint, manifest, retention, layout, memory, authority, authorizeState);
        return new(checkpointId, manifest, intent);
    }
}
