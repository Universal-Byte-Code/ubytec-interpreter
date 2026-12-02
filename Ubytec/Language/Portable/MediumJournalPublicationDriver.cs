using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

internal enum MediumPublicationProgress { Advanced, Complete, Failed }

/// <summary>Single-owner host driver for a fresh admitted native session.
/// The route and callbacks are trusted, bound to that session, and never
/// selected from guest data. Storage failures leave the pending turn
/// suspended; callback failures after native mutation are terminal.
/// </summary>
internal sealed class MediumJournalPublicationDriver : IDisposable
{
    private const int Width = PublicMediumJournalBridge.Width;
    internal delegate void ReadWindow(Span<ulong> destination);
    private readonly PublicMediumJournalBridge? clear;
    private readonly MixedMediumJournalBridge? mixed;
    private readonly ConfidentialJournalRoute? secret;
    private readonly Func<MediumReplayState> state;
    private readonly Func<ulong> advance, route;
    private readonly MediumJournalReplayDriver.ReadEdges edges;
    private readonly MediumJournalReplayDriver.ResolveEdges resolve;
    private readonly MediumJournalReplayDriver.ReadDependency publishedDependency;
    private MediumJournalReplayDriver.ReadDependency dependency;
    private ulong reboundOrdinal;
    private MediumCheckpointCatalogLease? ownedCheckpoint;
    private JournalHeadCheckpoint? ownedManifest;
    private Guid ownedRetirementJournal;
    private JournalHeadCheckpoint? ownedRetirementHead;

    // Borrowed only for synchronous host maintenance; never dispose or
    // retain across a rebind or driver disposal.
    internal (MediumCheckpointStore Checkpoint, JournalHeadCheckpoint Manifest)? ActiveRetainedCheckpoint =>
        ownedCheckpoint is null ? null : (ownedCheckpoint.Checkpoint, ownedManifest!);
    private readonly ReadWindow read;
    private readonly PublicMediumJournalReplay.CompareWindow acknowledgePublic, acknowledgeSecret;
    private ConfidentialPlaintextBuffer? pending;
    private MediumReplayState pendingState;
    private bool terminal, busy;
    internal ulong Acknowledged { get; private set; }

    internal MediumJournalPublicationDriver(PublicMediumJournalBridge bridge,
        Func<MediumReplayState> state, Func<ulong> advance, Func<ulong> route,
        MediumJournalReplayDriver.ReadEdges edges, MediumJournalReplayDriver.ResolveEdges resolve,
        ReadWindow read, PublicMediumJournalReplay.CompareWindow acknowledge, ulong recoveredOrdinal = 0,
        MediumJournalReplayDriver.ReadDependency? retainedDependency = null)
        : this(bridge, null, null, state, advance, route, edges, resolve, read, acknowledge, acknowledge, recoveredOrdinal, retainedDependency) { }

    internal MediumJournalPublicationDriver(MixedMediumJournalBridge bridge, ConfidentialJournalRoute secret,
        Func<MediumReplayState> state, Func<ulong> advance, Func<ulong> route,
        MediumJournalReplayDriver.ReadEdges edges, MediumJournalReplayDriver.ResolveEdges resolve,
        ReadWindow read, PublicMediumJournalReplay.CompareWindow acknowledgePublic,
        PublicMediumJournalReplay.CompareWindow acknowledgeSecret, ulong recoveredOrdinal = 0,
        MediumJournalReplayDriver.ReadDependency? retainedDependency = null)
        : this(null, bridge, secret, state, advance, route, edges, resolve, read, acknowledgePublic, acknowledgeSecret, recoveredOrdinal, retainedDependency) { }

    private MediumJournalPublicationDriver(PublicMediumJournalBridge? clear, MixedMediumJournalBridge? mixed,
        ConfidentialJournalRoute? secret, Func<MediumReplayState> state, Func<ulong> advance, Func<ulong> route,
        MediumJournalReplayDriver.ReadEdges edges, MediumJournalReplayDriver.ResolveEdges resolve,
        ReadWindow read, PublicMediumJournalReplay.CompareWindow acknowledgePublic,
        PublicMediumJournalReplay.CompareWindow acknowledgeSecret, ulong recoveredOrdinal,
        MediumJournalReplayDriver.ReadDependency? retainedDependency)
    {
        if ((clear is null) == (mixed is null) || (mixed is null) != (secret is null))
            throw new ArgumentException("Exactly one admitted publication mode is required.");
        if (secret is not null && secret.Memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentException("Confidential publication requires protected memory.");
        this.clear = clear; this.mixed = mixed; this.secret = secret;
        this.state = state ?? throw new ArgumentNullException(nameof(state));
        this.advance = advance ?? throw new ArgumentNullException(nameof(advance));
        this.route = route ?? throw new ArgumentNullException(nameof(route));
        this.edges = edges ?? throw new ArgumentNullException(nameof(edges));
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        this.read = read ?? throw new ArgumentNullException(nameof(read));
        this.acknowledgePublic = acknowledgePublic ?? throw new ArgumentNullException(nameof(acknowledgePublic));
        this.acknowledgeSecret = acknowledgeSecret ?? throw new ArgumentNullException(nameof(acknowledgeSecret));
        if (retainedDependency is not null && recoveredOrdinal == 0)
            throw new InvalidOperationException("Retained dependencies require a recovered prefix.");
        publishedDependency =
            clear is not null ? clear.TryReadDependency : mixed!.TryReadDependency;
        dependency = retainedDependency ?? publishedDependency;
        if ((clear?.CleanCheckpoint ?? mixed!.CleanCheckpoint).LastOrdinal != recoveredOrdinal)
            throw new InvalidOperationException("Publication frontier differs from the admitted continuation.");
        var initial = state();
        if (initial.LastOrdinal != recoveredOrdinal || initial.Count != 0 ||
            (recoveredOrdinal == 0 ? initial.Status != 0 : initial.Status != 1))
            throw new InvalidOperationException("Publication requires an exact clean continuation.");
        Acknowledged = recoveredOrdinal;
    }

    // The legacy overload borrows a host-owned checkpoint. A successful
    // change releases any former catalog-owned lease; failure changes
    // neither the resolver nor its ownership.
    internal void RebindRetainedDependencies(FileJournalHeadStore source,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint intent,
        MediumCheckpointStore checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        BeginRebind();
        try
        {
            if (ReferenceEquals(ownedCheckpoint?.Checkpoint, checkpoint))
                throw new InvalidOperationException("Cannot borrow the driver's own checkpoint.");
            RebindCore(source, retirement, intent, checkpoint);
            ReplaceOwned(null, null);
        }
        finally { busy = false; }
    }

    // Catalog resolution and validation occur under the same exclusive
    // driver guard as the swap. The caller supplies independent admission
    // and current authority, not a layout reconstructed from the record.
    internal void RebindRetainedDependencies(FileJournalHeadStore source,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint intent,
        MediumCheckpointCatalog catalog, MediumCheckpointLayout layout,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority? authority = null,
        Func<Guid, JournalHeadCheckpoint, bool>? authorizeState = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(retirement);
        BeginRebind();
        MediumCheckpointCatalogLease? candidate = null;
        try
        {
            if (!Same(intent, retirement.RecoverLatest(intent)))
                throw new InvalidOperationException("Dependency rebind retirement head is stale.");
            var record = retirement.Read(intent)
                ?? throw new InvalidOperationException("Dependency rebind requires a published retirement intent.");
            candidate = catalog.Resolve(record, layout, memory, authority, authorizeState);
            RebindCore(source, retirement, intent, candidate.Checkpoint);
            var accepted = candidate;
            candidate = null;
            ReplaceOwned(accepted, record.Manifest, retirement.JournalId, intent);
        }
        finally
        {
            try { candidate?.Dispose(); }
            finally { busy = false; }
        }
    }

    private void BeginRebind()
    {
        if (terminal || busy || pending is not null)
            throw new InvalidOperationException("Publication is not at an idle boundary.");
        busy = true;
    }

    private void ReplaceOwned(MediumCheckpointCatalogLease? next, JournalHeadCheckpoint? manifest,
        Guid retirementJournal = default, JournalHeadCheckpoint? retirementHead = null)
    {
        var old = ownedCheckpoint;
        ownedCheckpoint = next;
        ownedManifest = manifest;
        ownedRetirementJournal = retirementJournal;
        ownedRetirementHead = retirementHead;
        old?.Dispose();
    }

    private void RebindCore(FileJournalHeadStore source, MediumJournalRetirementLog retirement,
        JournalHeadCheckpoint intent, MediumCheckpointStore checkpoint)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(retirement);
        var current = state();
        var frontier = clear?.CleanCheckpoint ?? mixed!.CleanCheckpoint;
        Guid journal = clear?.JournalId ?? mixed!.JournalId;
        if (current.Status != 1 || current.Count != 0 ||
            current.LastOrdinal != Acknowledged || frontier.LastOrdinal != Acknowledged ||
            Acknowledged <= reboundOrdinal || source.JournalId != journal ||
            retirement.SourceJournal != journal)
            throw new InvalidOperationException("Dependency rebind requires the exact acknowledged frontier.");
        if (!Same(intent, retirement.RecoverLatest(intent)))
            throw new InvalidOperationException("Dependency rebind retirement head is stale.");
        var record = retirement.Read(intent)
            ?? throw new InvalidOperationException("Dependency rebind requires a published retirement intent.");
        if (!Same(record.Source, frontier))
            throw new InvalidDataException("Dependency rebind checkpoint is not the current publication frontier.");
        checkpoint.RequireRetirementAnchor(journal, frontier, record.CheckpointId, record.Manifest);
        _ = checkpoint.RequireReplayAncestor(record.Manifest, source, frontier);
        // Never chain resolvers or fall back to retired prefix payloads.
        var replacement = checkpoint.BindRetainedClockReader(record.Manifest, journal,
            frontier, secret, publishedDependency);
        if (state() != current || !Same(frontier, clear?.CleanCheckpoint ?? mixed!.CleanCheckpoint) ||
            !Same(intent, retirement.RecoverLatest(intent)) || source.ReadNext(frontier) is not null)
            throw new InvalidOperationException("Publication or retirement frontier advanced during rebind.");
        dependency = replacement;
        reboundOrdinal = Acknowledged;
    }

    // Opt-in synchronous physical maintenance. The caller must exclusively
    // own ALL users of the underlying provider for this entire operation.
    // persistMinimum must durably retain BOTH exact pins outside the
    // rollback domain before returning. markAllOtherLive must inventory
    // every remaining provider root (including sidecars, older heads,
    // external readers and shared journals). Neither obligation is
    // inferred from an empty callback or from an authenticated log.
    // The guard excludes Step, Rebind and Dispose on this driver; it is
    // not a cross-provider concurrency lock. A partial sweep is retryable
    // at this boundary, and does not roll back the committed intent.
    internal void SweepActiveRetainedPrefix(FileJournalHeadStore source,
        MediumJournalRetirementLog retirement, JournalHeadCheckpoint intent,
        string scratchDirectory, IJournalDirectoryBarrier barrier,
        Action<JournalHeadCheckpoint, JournalHeadCheckpoint> persistMinimum,
        Action<JournalLiveReferenceIndex> markAllOtherLive)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(retirement);
        ArgumentNullException.ThrowIfNull(barrier);
        ArgumentNullException.ThrowIfNull(persistMinimum);
        ArgumentNullException.ThrowIfNull(markAllOtherLive);
        BeginRebind();
        try
        {
            var custody = source.Custody
                ?? throw new InvalidOperationException("Live sweep requires a shared provider custody domain.");
            retirement.RequireCustody(custody);
            using var exclusive = custody.EnterSweep();
            var active = ownedCheckpoint
                ?? throw new InvalidOperationException("Sweep requires a catalog-owned active checkpoint.");
            var current = state();
            var frontier = clear?.CleanCheckpoint ?? mixed!.CleanCheckpoint;
            Guid journal = clear?.JournalId ?? mixed!.JournalId;
            if (ownedRetirementHead is null || !Same(intent, ownedRetirementHead) ||
                retirement.JournalId != ownedRetirementJournal || retirement.SourceJournal != journal ||
                source.JournalId != journal || current.Status != 1 || current.Count != 0 ||
                current.LastOrdinal != Acknowledged || frontier.LastOrdinal != Acknowledged ||
                reboundOrdinal != Acknowledged)
                throw new InvalidOperationException("Sweep requires the exact active retirement boundary.");
            void RequireUnchanged()
            {
                if (state() != current || !Same(frontier, clear?.CleanCheckpoint ?? mixed!.CleanCheckpoint) ||
                    !Same(intent, retirement.RecoverLatest(intent)) || source.ReadNext(frontier) is not null)
                    throw new InvalidOperationException("Sweep frontier advanced during maintenance.");
            }
            RequireUnchanged();
            var record = retirement.Read(intent)
                ?? throw new InvalidDataException("Missing active retirement intent.");
            if (!Same(record.Source, frontier) || ownedManifest is null || !Same(record.Manifest, ownedManifest))
                throw new InvalidDataException("Sweep anchor differs from active dependencies.");
            active.Checkpoint.RequireRetirementAnchor(journal, frontier, record.CheckpointId, record.Manifest);
            _ = active.Checkpoint.RequireReplayAncestor(record.Manifest, source, frontier);
            // Do not invoke the deletion primitive if trusted minimum-pin
            // persistence fails or the caller changes an admitted frontier.
            persistMinimum(frontier, intent);
            RequireUnchanged();
            retirement.SweepOffline(intent, source, active.Checkpoint, scratchDirectory, barrier, live =>
            {
                markAllOtherLive(live);
                RequireUnchanged();
            });
        }
        finally { busy = false; }
    }

    private static bool Same(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    private MediumPublicationProgress Fail()
    {
        terminal = true;
        return MediumPublicationProgress.Failed;
    }

    internal MediumPublicationProgress Step()
    {
        if (terminal || busy) throw new InvalidOperationException("Publication driver is not active.");
        busy = true;
        try
        {
            var s = state();
            if (pending is not null && s != pendingState) return Fail();
            switch (s.Status)
            {
                case 0:
                case 1:
                    if (s.LastOrdinal != Acknowledged || s.Count != 0) return Fail();
                    try
                    {
                        ulong status = advance();
                        if (status is not (2 or 4 or 5) || state().Status != status) return Fail();
                    }
                    catch { terminal = true; throw; }
                    return MediumPublicationProgress.Advanced;
                case 4:
                    if (Acknowledged == ulong.MaxValue || s.LastOrdinal != Acknowledged + 1 || s.Count != 1)
                        return Fail();
                    Span<ulong> ordinals = stackalloc ulong[4];
                    ordinals.Clear(); edges(ordinals);
                    Span<ulong> evidence = stackalloc ulong[4 * Width];
                    evidence.Clear();
                    for (int i = 0; i < 4; i++)
                    {
                        if (ordinals[i] == 0) continue;
                        if (ordinals[i] > Acknowledged ||
                            !dependency(ordinals[i], evidence.Slice(i * Width, Width))) return Fail();
                    }
                    try
                    {
                        if (!resolve(evidence) || state().Status != 5) return Fail();
                    }
                    catch { terminal = true; throw; }
                    return MediumPublicationProgress.Advanced;
                case 5:
                    if (s.Count == 0 || s.Count > 128 || s.Count > ulong.MaxValue - Acknowledged ||
                        s.LastOrdinal != Acknowledged + s.Count || (Acknowledged != 0 && s.Count != 1))
                        return Fail();
                    bool privateTurn = secret is not null && Acknowledged != 0;
                    if (route() != (privateTurn ? 2UL : 1UL)) return Fail();
                    if (pending is null)
                    {
                        var owner = new ConfidentialPlaintextBuffer((int)s.Count * Width * sizeof(ulong),
                            secret?.Memory ?? ConfidentialPlaintextMemory.Managed);
                        try
                        {
                            read(MemoryMarshal.Cast<byte, ulong>(owner.Span));
                            if (secret is not null) owner.SealReadOnly();
                            pendingState = s; pending = owner;
                        }
                        catch { owner.Dispose(); throw; }
                    }
                    var rows = MemoryMarshal.Cast<byte, ulong>(pending.ReadOnlySpan);
                    // Exact snapshot and route survive a failed/uncertain write.
                    var checkpoint = clear is not null ? clear.Publish(rows, s.LastOrdinal)
                        : privateTurn ? mixed!.PublishSecret(rows, s.LastOrdinal, secret!)
                        : mixed!.PublishPublic(rows, s.LastOrdinal);
                    if (checkpoint.LastOrdinal != s.LastOrdinal) return Fail();
                    try
                    {
                        bool ok = privateTurn
                            ? mixed!.AcknowledgeSecret(s.LastOrdinal, (row, ordinal) => acknowledgeSecret(row, ordinal))
                            : acknowledgePublic(rows, s.LastOrdinal);
                        if (!ok) return Fail();
                        if (!privateTurn) mixed?.ConfirmAcknowledged(s.LastOrdinal);
                        var next = state();
                        if (next.Status != 1 || next.LastOrdinal != s.LastOrdinal || next.Count != 0) return Fail();
                        var retired = pending; pending = null; retired.Dispose();
                        Acknowledged = s.LastOrdinal;
                    }
                    catch { terminal = true; throw; }
                    return MediumPublicationProgress.Advanced;
                case 2:
                    terminal = true;
                    return s.Count == 0 && s.LastOrdinal == Acknowledged &&
                        (clear?.PublishedOrdinal ?? mixed!.PublishedOrdinal) == Acknowledged
                        ? MediumPublicationProgress.Complete : MediumPublicationProgress.Failed;
                default: return Fail();
            }
        }
        finally { busy = false; }
    }

    public void Dispose()
    {
        if (busy) throw new InvalidOperationException("Cannot dispose an active publication step.");
        terminal = true;
        var retired = pending; pending = null;
        dependency = publishedDependency;
        try { retired?.Dispose(); }
        finally { ReplaceOwned(null, null); }
    }
}
