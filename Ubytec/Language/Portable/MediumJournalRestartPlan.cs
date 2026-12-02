namespace Ubytec.Language.Portable;

/// <summary>Restart selection under independent source and retention pins.
/// An intent is treated as a permanent lower bound even if its physical
/// sweep never started. A missing or denied anchor is fatal, not permission
/// to fall back to replay from genesis. The host resolves checkpoint IDs
/// through its trusted registry and retains ownership of all opened stores.
/// </summary>
internal sealed class MediumJournalRestartPlan
{
    private readonly FileJournalHeadStore source;
    private readonly MediumJournalRetirementLog retirement;
    private readonly MediumCheckpointStore? checkpoint;
    private readonly ConfidentialMediumReplayAuthority? authority;
    private readonly MediumJournalRetirementRecord? record;
    private bool begun;

    private MediumJournalRestartPlan(FileJournalHeadStore source,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint target,
        JournalHeadCheckpoint retirementHead, MediumJournalRetirementRecord? record,
        MediumCheckpointStore? checkpoint, ConfidentialMediumReplayAuthority? authority)
    {
        this.source = source;
        this.retirement = retirement;
        this.checkpoint = checkpoint;
        this.authority = authority;
        this.record = record;
        Target = target;
        RetirementHead = retirementHead;
    }

    internal JournalHeadCheckpoint Target { get; }
    internal JournalHeadCheckpoint RetirementHead { get; }
    internal ulong RetiredThrough => record?.Through ?? 0;
    internal ulong ReplayFrom => record?.Source.LastOrdinal ?? 0;
    internal Guid? CheckpointId => record?.CheckpointId;
    internal JournalHeadCheckpoint? Manifest => record?.Manifest;
    internal NativeMediumJournalMode AdmissionMode => checkpoint is null
        ? (authority is null ? NativeMediumJournalMode.PublicReplay : NativeMediumJournalMode.ConfidentialReplay)
        : (authority is null ? NativeMediumJournalMode.Public : NativeMediumJournalMode.Confidential);

    private static bool Same(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    // Exclusive custody is required from selection through replay and
    // publication. No directory enumeration or historical row reads.
    internal static MediumJournalRestartPlan Select(FileJournalHeadStore source,
        JournalHeadCheckpoint sourceMinimum, MediumJournalRetirementLog retirement,
        JournalHeadCheckpoint retirementMinimum,
        Func<MediumJournalRetirementRecord, MediumCheckpointStore?> resolveCheckpoint,
        ConfidentialMediumReplayAuthority? authority = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sourceMinimum);
        ArgumentNullException.ThrowIfNull(retirement);
        ArgumentNullException.ThrowIfNull(retirementMinimum);
        ArgumentNullException.ThrowIfNull(resolveCheckpoint);
        if (source.RowWidth != PublicMediumJournalBridge.Width ||
            source.JournalId != retirement.SourceJournal)
            throw new InvalidDataException("Restart retirement journal identity differs.");

        var admitted = source.OpenCheckpoint(sourceMinimum.Generation, sourceMinimum.Digest);
        if (!Same(admitted, sourceMinimum))
            throw new InvalidDataException("Restart source minimum pin differs.");
        var target = MediumJournalRecovery.RecoverLatest(source, admitted.Generation, admitted.Digest);
        var retirementHead = retirement.RecoverLatest(retirementMinimum);
        var record = retirement.Read(retirementHead);
        MediumCheckpointStore? checkpoint = null;
        if (record is not null)
        {
            if (record.Through > record.Source.LastOrdinal ||
                record.Source.LastOrdinal > target.LastOrdinal || record.Source.Generation > target.Generation)
                throw new InvalidDataException("Retirement anchor exceeds recovered source head.");
            checkpoint = resolveCheckpoint(record)
                ?? throw new InvalidDataException("Required retirement checkpoint is unavailable.");
            checkpoint.RequireRetirementAnchor(source.JournalId, record.Source, record.CheckpointId, record.Manifest);
            var basis = checkpoint.RequireReplayAncestor(record.Manifest, source, target);
            if (!Same(basis, record.Source))
                throw new InvalidDataException("Restart checkpoint ancestry differs.");
            // Bind the exact protection authority before reporting a viable
            // plan. This does not open or consume any historical row.
            _ = checkpoint.BindReplayClockReader(record.Manifest, source, target, authority,
                (_, _) => throw new InvalidOperationException("Restart selection cannot read suffix rows."), out _);
        }

        return new(source, retirement, target, retirementHead, record, checkpoint, authority);
    }

    // One-shot binding. Reject stale plans before any native mutation.
    // The host creates the fresh native session using AdmissionMode.
    // Keep source, retirement, checkpoint and evidence stores alive for
    // recovery and subsequent publication; this plan borrows them.
    internal MediumJournalReplayDriver Begin(NativeMediumJournalSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (begun) throw new InvalidOperationException("Restart plan already consumed.");
        if (source.ReadNext(Target) is not null ||
            !Same(retirement.RecoverLatest(RetirementHead), RetirementHead))
            throw new InvalidOperationException("Restart plan is stale.");
        begun = true;
        if (checkpoint is not null)
            return session.RecoverFromCheckpoint(source, Target, checkpoint, record!.Manifest, authority);
        return authority is null
            ? session.Recover(new PublicMediumJournalReplay(source, Target))
            : session.Recover(new ConfidentialMediumJournalReplay(source, Target, authority));
    }
}
