namespace Ubytec.Language.Portable;

// The three authenticated minima are one external durability transaction.
// They are not a persisted format or a rollback-proof service themselves.
internal sealed record MediumJournalMaintenancePins(JournalHeadCheckpoint Source,
    JournalHeadCheckpoint Vector, JournalHeadCheckpoint Retirement);

/// <summary>Single-owner, opt-in orchestration of the soft maintenance
/// cycle. No guest turn is executed by TryMaintain. Step may be used
/// instead of plain driver.Step, but maintenance can always be deferred.
/// The host supplies independently trusted minima, a synchronous durable
/// (idempotent) pin transaction, and the complete external root inventory.
/// The shared provider still must be exclusively owned by this process.
/// </summary>
internal sealed class MediumJournalMaintenanceCoordinator
{
    private readonly MediumJournalPublicationDriver driver;
    private readonly FileJournalHeadStore source, vectors;
    private readonly MediumJournalRetirementLog retirement;
    private readonly IJournalDirectoryBarrier barrier;
    private readonly Func<MediumJournalMaintenancePins, JournalHeadCheckpoint> maintain;
    private readonly Action<MediumJournalMaintenancePins> persist;
    private readonly Action<JournalLiveReferenceIndex>? externalRoots;
    private readonly string scratch;
    private readonly bool sweepEnabled;
    private readonly JournalRetirementFilterOptions? filterOptions;
    private JournalHeadCheckpoint? swept;

    internal MediumJournalMaintenancePins Minima { get; private set; }

    private MediumJournalMaintenanceCoordinator(MediumJournalPublicationDriver driver,
        FileJournalHeadStore source, FileJournalHeadStore vectors, MediumJournalRetirementLog retirement,
        MediumJournalMaintenancePins minima, IJournalDirectoryBarrier barrier,
        Func<MediumJournalMaintenancePins, JournalHeadCheckpoint> maintain,
        Action<MediumJournalMaintenancePins> persist, string scratch, bool sweepEnabled,
        Action<JournalLiveReferenceIndex>? externalRoots, JournalRetirementFilterOptions? filterOptions)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(vectors);
        ArgumentNullException.ThrowIfNull(retirement);
        ArgumentNullException.ThrowIfNull(minima);
        ArgumentNullException.ThrowIfNull(barrier);
        ArgumentNullException.ThrowIfNull(persist);
        ArgumentException.ThrowIfNullOrWhiteSpace(scratch);
        if (source.JournalId != retirement.SourceJournal ||
            source.JournalId == vectors.JournalId ||
            vectors.RowWidth != MediumJournalVectorArchive.ArchiveWidth)
            throw new InvalidDataException("Maintenance coordinator journal identities differ.");
        if (sweepEnabled)
        {
            var custody = source.Custody
                ?? throw new InvalidOperationException("Physical maintenance requires provider custody.");
            retirement.RequireCustody(custody);
            if (!ReferenceEquals(vectors.Custody, custody))
                throw new InvalidOperationException("Vector provider custody differs.");
            ArgumentNullException.ThrowIfNull(externalRoots);
        }
        this.driver = driver; this.source = source; this.vectors = vectors;
        this.retirement = retirement; Minima = minima; this.barrier = barrier;
        this.maintain = maintain; this.persist = persist;
        this.scratch = scratch; this.sweepEnabled = sweepEnabled; this.externalRoots = externalRoots; this.filterOptions = filterOptions;
    }

    internal static MediumJournalMaintenanceCoordinator Public(NativeMediumJournalSession session,
        MediumJournalPublicationDriver driver, FileJournalHeadStore source, FileJournalHeadStore vectors,
        MediumCheckpointCatalog catalog, MediumJournalRetirementLog retirement, MediumJournalMaintenancePins minima,
        MediumJournalCheckpointCadence cadence, MediumJournalRetention retention, ConfidentialPlaintextMemory memory,
        int recordsPerChunk, int byteBudget, IJournalDirectoryBarrier barrier,
        Action<MediumJournalMaintenancePins> persist, string scratch,
        bool sweep = false, Action<JournalLiveReferenceIndex>? externalRoots = null,
        NativeMediumJournalSession.InvokeEntry? native = null,
        JournalStorageAccess nativeAccess = JournalStorageAccess.Buffered, string? stagingDirectory = null,
        JournalRetirementFilterOptions? filterOptions = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.RequirePublicationDriver(driver);
        return new(driver, source, vectors, retirement, minima, barrier,
            pins => driver.MaintainIfDue(session, source, vectors, pins.Vector, catalog, retirement,
                pins.Retirement, cadence, retention, memory, recordsPerChunk, byteBudget,
                native, nativeAccess, stagingDirectory), persist, scratch,
            sweep && retention.Mode != MediumJournalRetentionMode.Full, externalRoots, filterOptions);
    }

    internal static MediumJournalMaintenanceCoordinator Protected(NativeMediumJournalSession session,
        MediumJournalPublicationDriver driver, FileJournalHeadStore source, FileJournalHeadStore vectors,
        MediumCheckpointCatalog catalog, MediumJournalRetirementLog retirement, MediumJournalMaintenancePins minima,
        MediumJournalCheckpointCadence cadence, MediumJournalRetention retention, ConfidentialPlaintextMemory memory,
        ConfidentialMediumReplayAuthority authority, NativeMediumJournalSession.InvokeEntry native,
        int publicCapacity, IConfidentialKemEncapsulator sender, Func<Guid, JournalHeadCheckpoint, bool> authorizeState,
        IJournalDirectoryBarrier barrier, Action<MediumJournalMaintenancePins> persist, string scratch,
        bool sweep = false, Action<JournalLiveReferenceIndex>? externalRoots = null, int recordsPerSegment = 1, JournalRetirementFilterOptions? filterOptions = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.RequirePublicationDriver(driver);
        return new(driver, source, vectors, retirement, minima, barrier,
            pins => driver.MaintainIfDue(session, source, vectors, pins.Vector, catalog, retirement,
                pins.Retirement, cadence, retention, memory, authority, native, publicCapacity, sender,
                authorizeState, recordsPerSegment), persist, scratch,
            sweep && retention.Mode != MediumJournalRetentionMode.Full, externalRoots, filterOptions);
    }

    private static bool Same(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    private void Tick(bool retrySweep)
    {
        var frontier = driver.RequireMaintenanceFrontier(source);
        // Verify the exact independently held source minimum before
        // capturing or publishing any new retirement intent.
        var admitted = source.OpenCheckpoint(Minima.Source.Generation, Minima.Source.Digest);
        if (!Same(admitted, Minima.Source) ||
            !Same(MediumJournalRecovery.RecoverLatest(source, admitted.Generation, admitted.Digest), frontier))
            throw new InvalidDataException("Maintenance source minimum differs.");
        var admittedVector = vectors.OpenCheckpoint(Minima.Vector.Generation, Minima.Vector.Digest);
        if (!Same(admittedVector, Minima.Vector))
            throw new InvalidDataException("Maintenance vector minimum differs.");
        var intent = maintain(Minima);
        var vector = MediumJournalRecovery.RecoverDerivedLatest(source, frontier, vectors, Minima.Vector);
        var record = retirement.Read(intent);
        if (!Same(intent, retirement.RecoverLatest(Minima.Retirement)) ||
            !Same(frontier, driver.RequireMaintenanceFrontier(source)))
            throw new InvalidOperationException("Maintenance frontier changed.");
        if (record is not null)
        {
            var active = driver.ActiveRetainedCheckpoint
                ?? throw new InvalidOperationException("Maintenance intent has no active checkpoint.");
            var descriptor = active.Checkpoint.DescribeReopen(active.Manifest);
            if (!Same(descriptor.Manifest, record.Manifest) || !Same(descriptor.Source, record.Source) ||
                descriptor.Vector.LastOrdinal != record.Source.LastOrdinal ||
                descriptor.Vector.Generation > vector.Generation)
                throw new InvalidDataException("Maintenance checkpoint vector binding differs.");
            var basis = vectors.OpenCheckpoint(descriptor.Vector.Generation, descriptor.Vector.Digest);
            if (!Same(basis, descriptor.Vector) ||
                !Same(MediumJournalRecovery.RecoverDerivedLatest(source, frontier, vectors, basis), vector))
                throw new InvalidDataException("Maintenance vector frontier does not extend the active checkpoint.");
        }
        var next = new MediumJournalMaintenancePins(frontier, vector, intent);

        void PersistExact()
        {
            // Validate and synchronize all three stores BEFORE committing
            // the external tuple. Failure leaves the previous in-memory
            // minima intact; an uncertain external write must be retried
            // idempotently by the host.
            source.SynchronizeCheckpoint(frontier, barrier);
            vectors.SynchronizeCheckpoint(vector, barrier);
            retirement.SynchronizeCheckpoint(intent, barrier);
            persist(next);
            Minima = next;
        }

        bool changed = !Same(Minima.Vector, vector) || !Same(Minima.Retirement, intent);
        if (sweepEnabled && record is not null && Same(record.Source, frontier) &&
            (retrySweep || swept is null || !Same(swept, intent)))
        {
            driver.SweepActiveRetainedPrefix(source, retirement, intent, scratch, barrier,
                (sourcePin, retirementPin) =>
                {
                    if (!Same(sourcePin, frontier) || !Same(retirementPin, intent))
                        throw new InvalidDataException("Sweep minimum tuple differs.");
                    PersistExact();
                },
                live =>
                {
                    // The coordinator owns this vector pin's liveness for
                    // the duration of the sweep. Other consumers are
                    // covered by registered roots and the external hook.
                    live.MarkSelfContainedHead(vectors, vector);
                    externalRoots!(live);
                }, filterOptions);
            swept = intent; // only after the entire sweep succeeds
        }
        else if (changed)
        {
            using var custody = source.EnterProviderOperation();
            PersistExact();
        }
    }

    internal bool TryMaintain(bool retrySweep = false) =>
        driver.TryRunMaintenance(() => Tick(retrySweep));

    internal MediumPublicationProgress Step() =>
        driver.StepWithMaintenance(() => Tick(false));
}
