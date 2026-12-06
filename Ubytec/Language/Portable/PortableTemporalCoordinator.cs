using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Identity of a proposed primary turn.</summary>
/// <param name="Round">Coordinator round.</param>
/// <param name="Context">Proposing runtime context.</param>
[CLSCompliant(false)]
public readonly record struct PortableTurnKey(ulong Round, PortableRuntimeContextId Context);
/// <summary>Kinds of primary turn proposals.</summary>
public enum PortableTurnKind
{
    /// <summary>Yield without requesting another effect.</summary>
    Yield,
    /// <summary>Request a clock observation.</summary>
    SampleClock,
    /// <summary>Request a timer wait.</summary>
    SleepUntil,
    /// <summary>Request creation of a context.</summary>
    Spawn,
    /// <summary>Request context termination.</summary>
    Terminate,
    /// <summary>Read a shared cell.</summary>
    SharedRead,
    /// <summary>Write a shared cell.</summary>
    SharedWrite,
    /// <summary>Atomically add to a shared cell.</summary>
    SharedAdd,
    /// <summary>Conditionally replace a shared cell.</summary>
    SharedCompareExchange,
    /// <summary>Send through an admitted channel.</summary>
    Send,
    /// <summary>Receive through an admitted channel.</summary>
    Receive,
    /// <summary>Request an authorized confidentiality release.</summary>
    Declassify
}
/// <summary>Worker proposal; the coordinator independently admits effects.</summary>
/// <param name="Key">Turn identity.</param>
/// <param name="Kind">Requested operation.</param>
/// <param name="Value">Operation-specific scalar operand.</param>
/// <param name="ClockGrant">Requested clock grant for a spawned context.</param>
/// <param name="TimerGrant">Requested timer grant for a spawned context.</param>
/// <param name="Shared">Shared operation operands, if applicable.</param>
/// <param name="Message">Channel operation operands, if applicable.</param>
/// <param name="Release">Requested release capability, if applicable.</param>
/// <param name="ReleaseSlot">Requested release slot, if applicable.</param>
[CLSCompliant(false)]
public readonly record struct PortableTurnProposal(PortableTurnKey Key, PortableTurnKind Kind,
    ulong Value = 0, bool ClockGrant = false, bool TimerGrant = false,
    PortableSharedRequest? Shared = null, PortableMessageRequest? Message = null,
    PortableDeclassificationCapability? Release = null, uint? ReleaseSlot = null);
/// <summary>Outcome of one coordinator round.</summary>
public enum PortableRoundState
{
    /// <summary>The round made progress.</summary>
    Progressed,
    /// <summary>No currently eligible work can progress.</summary>
    Quiescent,
    /// <summary>No live contexts remain.</summary>
    Terminated
}
/// <summary>Kinds of host admissions recorded for replay.</summary>
public enum PortableAdmissionKind
{
    /// <summary>Admit a timer clock sample.</summary>
    TimerSample,
    /// <summary>Cancel a wait.</summary>
    CancelWait,
    /// <summary>Cancel a context.</summary>
    CancelContext,
    /// <summary>Revoke clock access.</summary>
    RevokeClock,
    /// <summary>Admit a confidentiality revocation.</summary>
    RevokeConfidential,
    /// <summary>Admit a nominal capability revocation.</summary>
    RevokeNominalCapability
}
/// <summary>Ordered host admission for deterministic replay.</summary>
/// <param name="Ordinal">Admission ordinal.</param>
/// <param name="Round">Round at which admission takes effect.</param>
/// <param name="Kind">Admission kind.</param>
/// <param name="Value">Kind-specific encoded operand.</param>
[CLSCompliant(false)]
public readonly record struct PortableJournalEntry(ulong Ordinal, ulong Round, PortableAdmissionKind Kind, ulong Value);
/// <summary>Admitted clock observation.</summary>
/// <param name="Round">Coordinator round.</param>
/// <param name="ContextOrdinal">Observing context ordinal.</param>
/// <param name="Nanoseconds">Observed clock reading in nanoseconds.</param>
/// <param name="RequestOrdinal">Associated request ordinal.</param>
[CLSCompliant(false)]
public readonly record struct PortableClockObservation(ulong Round, ulong ContextOrdinal, ulong Nanoseconds, ulong RequestOrdinal);
/// <summary>Clock reading in a specific domain.</summary>
/// <param name="Domain">Clock domain identity.</param>
/// <param name="Nanoseconds">Reading in nanoseconds.</param>
[CLSCompliant(false)]
public readonly record struct PortableClockInstant(Guid Domain, ulong Nanoseconds);
/// <summary>Clock identity and declared source characteristics.</summary>
/// <param name="Id">Clock domain identity.</param>
/// <param name="Source">Clock source descriptor.</param>
/// <param name="ResolutionNanoseconds">Reported resolution, if known.</param>
/// <param name="ExcludesSuspend">Whether suspend is excluded, if known.</param>
[CLSCompliant(false)]
public sealed record PortableClockDomain(Guid Id, string Source, ulong? ResolutionNanoseconds, bool? ExcludesSuspend);
/// <summary>Fixed-duration advancement with retained remainder.</summary>
/// <param name="Steps">Number of steps selected.</param>
/// <param name="Remainder">Unconsumed duration.</param>
[CLSCompliant(false)]
public readonly record struct PortableFixedSteps(ulong Steps, ulong Remainder)
{
    /// <summary>Advance by whole fixed-duration steps, bounded by the supplied cap.</summary>
    public static PortableFixedSteps Advance(ulong accumulator, ulong elapsed, ulong duration, ulong cap)
    {
        if (duration == 0) throw new ArgumentOutOfRangeException(nameof(duration));
        ulong total = checked(accumulator + elapsed);
        ulong steps = Math.Min(total / duration, cap);
        return new(steps, total - steps * duration);
    }
}

internal readonly record struct PortableSnapshotClockPolicy(string Source, ulong? ResolutionNanoseconds, bool? ExcludesSuspend)
{
    internal string Project() => JsonSerializer.Serialize(new { Source, ResolutionNanoseconds, ExcludesSuspend });
}

/// <summary>Captured semantic replay state; not a portable authority token.</summary>
/// <param name="Round">Captured coordinator round.</param>
/// <param name="Trace">Projected committed event trace.</param>
/// <param name="Contexts">Captured context state.</param>
/// <param name="Journal">Committed admissions.</param>
/// <param name="Observations">Recorded clock observations.</param>
/// <param name="Pending">Pending admissions.</param>
/// <param name="ClockPolicy">Clock source policy projection.</param>
/// <param name="Resources">Captured resource state.</param>
[CLSCompliant(false)]
public sealed record PortableTemporalSnapshot(ulong Round, IReadOnlyList<string> Trace,
    IReadOnlyList<string> Contexts, IReadOnlyList<PortableJournalEntry> Journal,
    IReadOnlyList<PortableClockObservation> Observations, IReadOnlyList<PortableJournalEntry> Pending,
    string ClockPolicy, IReadOnlyList<string> Resources) : IDisposable
{
    private string? legacyClockPolicy = ClockPolicy;
    private PortableSnapshotClockPolicy? typedClockPolicy;
    /// <summary>Canonical clock policy projection used in replay comparisons.</summary>
    public string ClockPolicy
    {
        get => typedClockPolicy is { } policy ? policy.Project() : legacyClockPolicy!;
        init { legacyClockPolicy = value; typedClockPolicy = null; }
    }

    internal PortableSnapshotClockPolicy? TypedClockPolicy => typedClockPolicy;

    internal PortableTemporalSnapshot(ulong round, IReadOnlyList<string> trace,
        IReadOnlyList<string> contexts, IReadOnlyList<PortableJournalEntry> journal,
        IReadOnlyList<PortableClockObservation> observations, IReadOnlyList<PortableJournalEntry> pending,
        PortableSnapshotClockPolicy policy, IReadOnlyList<string> resources)
        : this(round, trace, contexts, journal, observations, pending, "", resources)
    {
        typedClockPolicy = policy;
        legacyClockPolicy = null;
    }

    internal bool SameClockPolicy(PortableTemporalSnapshot other) =>
        typedClockPolicy is { } a && other.typedClockPolicy is { } b
            ? a == b : string.Equals(ClockPolicy, other.ClockPolicy, StringComparison.Ordinal);

    // Trusted replay metadata; not guest authority or a portable signature.
    internal string? NominalPolicyDigest { get; init; }

    // Record copies share the trace owner, if any. Dispose only after all
    // trusted replay consumers have finished reading that trace.
    /// <summary>Release any owned trace and snapshot backing stores after replay consumers finish.</summary>
    public void Dispose()
    {
        try { (Trace as IDisposable)?.Dispose(); }
        finally
        {
            try { (Journal as IDisposable)?.Dispose(); }
            finally
            {
                try { (Pending as IDisposable)?.Dispose(); }
                finally
                {
                    try { (Resources as IDisposable)?.Dispose(); }
                    finally { (Contexts as IDisposable)?.Dispose(); }
                }
            }
        }
    }
}

/// <summary>Managed semantic coordinator; trusted host calls are serialized. Workers return values,
/// never authority. One primary turn proposal; synthetic delivery is coordinator-owned.
/// Finite event/context bounds also bound all event counters and Lamport clocks below u64 exhaustion.
/// This is not a native protection boundary or the complete temporal profile.</summary>
public sealed partial class PortableTemporalCoordinator : IDisposable
{
    private sealed record Timer(ulong Deadline, PortablePublishedEvent Registration);
    private sealed class Context(bool clock, bool timer)
    {
        internal bool Clock { get; set; } = clock;
        internal bool Timer { get; } = timer;
        internal string Status = "Live";
        // Monotonic context-level information-flow label, not access authority.
        internal PortableEventVisibility Visibility = PortableEventVisibility.Public;
    }

    private readonly SortedDictionary<ulong, Context> _contexts = new();
    private readonly SortedSet<ulong> _live = new();
    // Cached structural participant order, not cached readiness or authority.
    // Membership changes invalidate it before the next frontier is captured.
    private ulong[]? _liveTopology;
    private ulong[] LiveTopology() => _liveTopology ??= _live.ToArray();
    // A round certificate is only an optimization hint. Its exact live
    // participant identity, round and current readiness guards are checked
    // by the serial coordinator before reuse.
    private ulong[]? _stableRoundParticipants;
    private ulong _stableRound;
    private int _stableLocalCommits;
    private bool _collectStableRound;
    private bool _disableCausalFrontierReuse;
    private bool _disableStableRoundDispatch = true;
    internal long StableRoundDispatches { get; private set; }

    internal void EnableStableRoundDispatch()
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Execution already started.");
        _disableStableRoundDispatch = false;
    }
    internal long CausalFrontierReuses { get; private set; }
    private bool _disableCausalAdaptivePreparation;
    private bool _resetAdaptivePreparationHistory;
    private bool _disableAdaptiveRecheckBackoff;
    private bool _disableAdaptiveGapSerial;
    internal void DisableAdaptiveGapSerial()
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Execution already started.");
        _disableAdaptiveGapSerial = true;
    }
    internal void DisableAdaptiveRecheckBackoff()
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Execution already started.");
        _disableAdaptiveRecheckBackoff = true;
    }
    internal void DisableAdaptivePreparationHistory()
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Execution already started.");
        _resetAdaptivePreparationHistory = true;
    }
    internal long CausalSerialPreparationRounds { get; private set; }
    internal long CausalParallelPreparationRounds { get; private set; }

    internal void DisableCausalAdaptivePreparation()
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Execution already started.");
        _disableCausalAdaptivePreparation = true;
    }

    internal void DisableCausalFrontierReuse()
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Execution already started.");
        _disableCausalFrontierReuse = true;
    }

    private bool NoParticipantWaits() =>
        _timers.Count == 0 && _typedWaits.Count == 0 && _blocked.Count == 0;

    // R3: read-only scheduler bound for an experimental public typed region.
    // This is NOT a transferable admission receipt: the owner must recompute
    // it at the boundary immediately before executing a certified region.
    // No instruction, activation, fuel, or publication state is changed here.
    internal const int AffineCycleQuantum = 4096;

    internal int GetExclusiveTypedRegionBudget(PortableRuntimeContextId context, int requested, int remainingFuel,
        bool affineCycle = false)
    {
        RequireBoundary();
        if (requested < 0 || remainingFuel < 0)
            throw new ArgumentOutOfRangeException(requested < 0 ? nameof(requested) : nameof(remainingFuel));
        if (requested == 0 || remainingFuel == 0 ||
            context.Session != Session || _live.Count != 1 || !_live.Contains(context.Ordinal) ||
            !NoParticipantWaits() || _source is not null || _replay is not null ||
            _nominalAuthority is not null || _confidentialRevocations is not null)
            return 0;
        var participant = _contexts[context.Ordinal];
        if (participant.Clock || participant.Timer || participant.Visibility != PortableEventVisibility.Public)
            return 0;

        // Each candidate instruction consumes one primary event and one round.
        // Leave lifecycle/fault handling to the ordinary path at the next cut.
        int experimentalQuantum = affineCycle ? AffineCycleQuantum : 256;
        int budget = Math.Min(experimentalQuantum, Math.Min(requested, remainingFuel));
        budget = Math.Min(budget, _maxEvents - Publication.EventCount);
        ulong beforeObservation = ulong.MaxValue - Round;
        if (_admissions.NextRound is ulong admission)
        {
            if (admission <= Round) return 0;
            beforeObservation = Math.Min(beforeObservation, admission - Round - 1);
        }
        return (int)Math.Min((ulong)budget, beforeObservation);
    }

    private bool CanReuseStableRound(bool eligible) =>
        eligible && !_disableCausalFrontierReuse &&
        _stableRoundParticipants is { Length: > 1 } participants &&
        ReferenceEquals(participants, _liveTopology) && _stableRound == Round &&
        _admissions.PendingCount == 0 && NoParticipantWaits();
    private readonly Dictionary<ulong, Timer> _timers = new();
    private readonly Func<ulong>? _source;
    private readonly Queue<PortableClockObservation>? _replay;
    private readonly List<PortableClockObservation> _observations = new();
    private readonly PortableAdmissionHistory _admissions = new();
    private readonly int _maxContexts, _maxEvents;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private ulong? _lastSample;
    private bool _inRound, _failed, _started;
    private PortableTurnKey? _committing;
    private ConfidentialRevocationSchedule? _confidentialRevocations;
    private IReadOnlySet<uint>? _confidentialSlots;
    private PortableNominalRuntimeAuthority? _nominalAuthority;
    private string? _nominalPolicyDigest;
    private PortableRuntimeEventId? _lastNominalAdmission;

    internal void ConfigureNominalRevocations(PortableNominalRuntimeAuthority bank, string policyDigest)
    {
        RequireBoundary();
        if (_started || _nominalAuthority is not null)
            throw new InvalidOperationException("Nominal authority domain already configured or started.");
        _nominalAuthority = bank;
        _nominalPolicyDigest = policyDigest;
    }

    // All turns after an admitted policy change are ordered after that
    // change. Context zero's event chain orders earlier revocations too.
    private PortableRuntimeEventId[] NominalAdmissionDependencies() =>
        _lastNominalAdmission is { } admission ? [admission] : Array.Empty<PortableRuntimeEventId>();

    internal void ConfigureConfidentialRevocations(ConfidentialRevocationSchedule schedule, IReadOnlySet<uint> slots)
    {
        RequireBoundary();
        if (_started || _confidentialRevocations is not null)
            throw new InvalidOperationException("Confidential authority domain already configured or started.");
        _confidentialRevocations = schedule;
        _confidentialSlots = slots.ToHashSet();
    }

    internal PortableRuntimeIdentity Identity { get; } = new();
    internal PortableEventPublication Publication { get; }
    /// <summary>Identity of the coordinator's runtime session.</summary>
    public Guid Session => Identity.Session;
    /// <summary>Clock domain and source policy associated with this session.</summary>
    [CLSCompliant(false)]
    public PortableClockDomain ClockDomain { get; }
    /// <summary>Current logical coordinator round.</summary>
    [CLSCompliant(false)]
    public ulong Round { get; private set; }
    /// <summary>Trusted-host ledger, including secret payloads.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<PortablePublishedEvent> Events => Publication.Events;
    /// <summary>Return the public causal timeline without secret payloads.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<PortableOrderedEvent> ProjectPublicTimeline() => Publication.ProjectPublicTimeline();

    // Trusted experimental configuration only; it never changes the
    // scheduler, journal, public projection or guest-visible authorities.
    internal void EnableCausalVerification() => EnableCausalIndex(PortableLiveCausalMode.Verify);

    internal void EnableCausalIndex(PortableLiveCausalMode mode)
    {
        RequireBoundary();
        Publication.EnableCausalIndex(mode);
    }

    /// <summary>Trusted-host issuance authority over the committed prefix at this boundary.
    /// Never hand the authority itself to an observer; hand out only its capabilities.</summary>
    public PortableEventObservationAuthority CreateObservationAuthority()
    {
        RequireBoundary();
        return new PortableEventObservationAuthority(Events);
    }
    /// <summary>Admitted clock observations in recorded order.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<PortableClockObservation> Observations => _observations.AsReadOnly();
    /// <summary>Trusted-host view of committed admissions for replay.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<PortableJournalEntry> Journal => _admissions.Committed;
    /// <summary>Number of live contexts.</summary>
    public int LiveCount => _live.Count;
    /// <summary>Number of registered timer waits.</summary>
    public int SuspendedCount => _timers.Count;

    /// <summary>Create a bounded coordinator with either a live clock source or recorded replay observations.</summary>
    [CLSCompliant(false)]
    public PortableTemporalCoordinator(int maxEvents = 100_000, int maxContexts = 128,
        Func<ulong>? source = null, IEnumerable<PortableClockObservation>? replay = null,
        PortableClockDomain? clockPolicy = null, int maxLocations = 1024,
        int maxChannels = 1024, int maxMessages = 4096)
    {
        if (maxEvents <= 0 || maxContexts <= 0 || maxLocations <= 0 || maxChannels <= 0 || maxMessages <= 0 ||
            (source is not null && replay is not null))
            throw new ArgumentException("Invalid coordinator configuration.");
        _maxContexts = maxContexts;
        _maxEvents = maxEvents;
        _maxLocations = maxLocations;
        _maxChannels = maxChannels;
        _maxMessages = maxMessages;
        _source = source;
        if (replay is not null)
        {
            var bounded = replay.Take(maxEvents == int.MaxValue ? maxEvents : maxEvents + 1).ToArray();
            if (bounded.Length > maxEvents) throw new InvalidDataException("Replay observation limit.");
            _replay = new(bounded);
        }
        ClockDomain = clockPolicy is null
            ? new(Session, "explicit-monotonic-ns", null, null)
            : clockPolicy with { Id = Session };
        Publication = new PortableEventPublication(Session, maxEvents, PortableEventDomain.Semantic);
    }

    /// <summary>Retire the trusted ledger key. A disposed coordinator cannot resume.</summary>
    public void Dispose()
    {
        if (Environment.CurrentManagedThreadId != _owner || _inRound)
            throw new InvalidOperationException("Coordinator must retire outside an active round on its owner thread.");
        _failed = true;
        try { Publication.Dispose(); }
        finally
        {
            try { _admissions.Dispose(); }
            finally { RetireResources(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public long Seconds; public long Nanoseconds; }

    [DllImport("libc", EntryPoint = "clock_getres", SetLastError = true)]
    private static extern int ClockGetResolution(int clockId, out Timespec resolution);

    /// <summary>Create a coordinator using a monotonic clock on 64-bit Linux.</summary>
    public static PortableTemporalCoordinator LiveLinux(int maxEvents = 100_000, int maxContexts = 128)
    {
        if (!OperatingSystem.IsLinux() || IntPtr.Size != 8)
            throw new PlatformNotSupportedException("64-bit Linux monotonic domain required.");
        if (ClockGetResolution(1, out var resolution) != 0 || resolution.Seconds < 0 ||
            resolution.Nanoseconds is < 0 or >= 1_000_000_000)
            throw new InvalidOperationException("CLOCK_MONOTONIC resolution unavailable.");
        ulong ns = checked((ulong)resolution.Seconds * 1_000_000_000UL + (ulong)resolution.Nanoseconds);
        if (ns == 0) throw new InvalidOperationException("Invalid clock resolution.");
        long origin = Stopwatch.GetTimestamp();
        // Tick conversion granularity, not measured host clock precision.
        return new(maxEvents, maxContexts, () =>
        {
            long ticks = checked(Stopwatch.GetTimestamp() - origin);
            if (ticks < 0) throw new InvalidDataException("Host clock regressed.");
            return checked((ulong)((UInt128)(ulong)ticks * 1_000_000_000 / (ulong)Stopwatch.Frequency));
        }, clockPolicy: new(Guid.Empty, $"linux-stopwatch-{Stopwatch.Frequency}-ticks-per-second", ns, true));
    }

    /// <summary>Resolve a previously admitted clock observation by request ordinal.</summary>
    [CLSCompliant(false)]
    public PortableClockInstant Instant(ulong requestOrdinal)
    {
        RequireBoundary();
        if (requestOrdinal == 0 || requestOrdinal > (ulong)_observations.Count)
            throw new InvalidDataException("Unknown observation in this session.");
        return new(Session, _observations[(int)requestOrdinal - 1].Nanoseconds);
    }

    /// <summary>Compute elapsed nanoseconds between ordered readings in the same nonempty clock domain.</summary>
    [CLSCompliant(false)]
    public static ulong Elapsed(PortableClockInstant first, PortableClockInstant second)
    {
        if (first.Domain == Guid.Empty || first.Domain != second.Domain || second.Nanoseconds < first.Nanoseconds)
            throw new InvalidDataException("Incompatible clock instants.");
        return second.Nanoseconds - first.Nanoseconds;
    }

    private PortableRuntimeContextId Id(ulong ordinal) => new(Session, ordinal);
    private void RequireBoundary()
    {
        if (Environment.CurrentManagedThreadId != _owner || _inRound)
            throw new InvalidOperationException("Only the coordinator owner between rounds may admit work.");
        if (_failed) throw new InvalidOperationException("Coordinator aborted.");
    }

    private PortableEventVisibility ContextVisibility(ulong context) =>
        context == 0 ? PortableEventVisibility.Public : _contexts[context].Visibility;

    private static PortableEventVisibility JoinVisibility(PortableEventVisibility a, PortableEventVisibility b) =>
        a == PortableEventVisibility.Secret || b == PortableEventVisibility.Secret
            ? PortableEventVisibility.Secret : PortableEventVisibility.Public;

    private void RequireResourceFlow(ulong context, PortableEventVisibility destination)
    {
        if (ContextVisibility(context) == PortableEventVisibility.Secret && destination == PortableEventVisibility.Public)
            throw new UnauthorizedAccessException("Confidential context cannot interact with a public resource.");
    }

    private void RaiseContextVisibility(ulong context, PortableEventVisibility observed) =>
        _contexts[context].Visibility = JoinVisibility(ContextVisibility(context), observed);

    private PortablePublishedEvent Publish(ulong context, PortableTemporalEffectKind kind, ulong value,
        ulong auxiliary = 0, params PortableRuntimeEventId[] dependencies) =>
        PublishClassified(PortableEventVisibility.Public, context, kind, value, auxiliary, dependencies);

    private PortablePublishedEvent PublishClassified(PortableEventVisibility visibility, ulong context,
        PortableTemporalEffectKind kind, ulong value, ulong auxiliary = 0, params PortableRuntimeEventId[] dependencies)
    {
        Publication.RequireCapacity();
        // Publication snapshots every nonempty caller-owned dependency array
        // before admission. Do not wrap the empty array and force an otherwise
        // unnecessary effect clone on ordinary scope, yield and lifecycle turns.
        return Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(Id(context)), kind,
            Round, value, dependencies.Length == 0 ? Array.Empty<PortableRuntimeEventId>() : dependencies, auxiliary),
            JoinVisibility(visibility, ContextVisibility(context)));
    }

    private PortableRuntimeContextId Create(ulong parent, bool clock, bool timer)
    {
        if (_contexts.Count >= _maxContexts) throw new InvalidOperationException("Session context limit.");
        Publication.RequireCapacity();
        var id = Identity.CreateContext();
        var created = Publish(parent, PortableTemporalEffectKind.ContextCreated, id.Ordinal,
            (clock ? 1UL : 0UL) | (timer ? 2UL : 0UL));
        Publication.RegisterCreation(id, created.Id);
        _contexts.Add(id.Ordinal, new(clock, timer));
        _live.Add(id.Ordinal);
        _liveTopology = null;
        return id;
    }

    /// <summary>Admit an initial context with optional clock and timer grants, before execution starts.</summary>
    [CLSCompliant(false)]
    public PortableRuntimeContextId CreateContext(bool clock = false, bool timer = false)
    {
        RequireBoundary();
        if (_started) throw new InvalidOperationException("Initial admission closed; use Spawn.");
        return Create(0, clock, timer);
    }

    // Host-only admission of a subsequent typed batch, at quiescence.
    // Keep one identity domain and publication ledger across batches.
    internal void RequireTypedBatchCapacity(int contexts, int events)
    {
        RequireBoundary();
        if (_live.Count != 0 || contexts <= 0 || contexts > _maxContexts - _contexts.Count)
            throw new InvalidOperationException("Typed batch requires an idle coordinator with available context capacity.");
        Publication.RequireCapacity(events);
    }

    internal PortableRuntimeContextId CreateTypedBatchContext()
    {
        RequireBoundary();
        return Create(0, false, false);
    }

    private void Terminate(ulong ordinal, bool cancelled, PortableRuntimeEventId[]? dependencies = null, ulong retainedSource = 0,
        PortableEventVisibility visibility = PortableEventVisibility.Public)
    {
        Publication.RequireCapacity();
        Identity.RequireInactive(Id(ordinal));
        PublishClassified(visibility, ordinal, cancelled ? PortableTemporalEffectKind.ContextCancelled : PortableTemporalEffectKind.ContextTerminated,
            retainedSource, 0, dependencies ?? Array.Empty<PortableRuntimeEventId>());
        Identity.RetireContext(Id(ordinal));
        _live.Remove(ordinal);
        _liveTopology = null;
        RetireInboundMessages(ordinal);
        _timers.Remove(ordinal);
        _blocked.Remove(ordinal);
        ClearTypedWait(ordinal);
        _contexts[ordinal].Status = cancelled ? "Cancelled" : "Terminated";
    }

    /// <summary>Queue an explicit external entry before its boundary. No late insertion or implicit host time.</summary>
    [CLSCompliant(false)]
    public void QueueAdmission(PortableJournalEntry entry)
    {
        RequireBoundary();
        if (_started && _live.Count == 0) throw new InvalidOperationException("Session terminated.");
        int count = _admissions.Count;
        if (count >= _maxEvents || entry.Ordinal != (ulong)count + 1 || entry.Round <= Round ||
            (_admissions.PendingCount != 0 && entry.Round < _admissions.LastRound) || !Enum.IsDefined(typeof(PortableAdmissionKind), entry.Kind))
            throw new InvalidDataException("Invalid journal order, boundary or limit.");
        if (entry.Kind == PortableAdmissionKind.RevokeConfidential)
        {
            var (slot, _) = ConfidentialRevocationSchedule.Decode(entry.Value);
            if (_confidentialSlots?.Contains(slot) != true)
                throw new InvalidDataException("Unknown confidential admission domain or target.");
        }
        if (entry.Kind == PortableAdmissionKind.RevokeNominalCapability &&
            _nominalAuthority?.HasJournalSlot(entry.Value) != true)
            throw new InvalidDataException("Unknown nominal admission domain or target.");
        _admissions.Append(entry);
    }

    private void ValidateSample(ulong value)
    {
        if (_lastSample is ulong last && value < last) throw new InvalidDataException("Clock regressed.");
    }

    private ulong NextObservationOrdinal => checked((ulong)_observations.Count + 1);
    private void Observe(ulong context, PortableTemporalEffectKind kind, ulong value, ulong admissionOrdinal = 0)
    {
        ValidateSample(value);
        var due = _timers.Where(pair => pair.Value.Deadline <= value)
            .OrderBy(pair => pair.Value.Deadline).ThenBy(pair => pair.Value.Registration.CommitSequence)
            .ThenBy(pair => pair.Key).ToArray();
        Publication.RequireCapacity(checked(1 + due.Length));
        ulong ordinal = NextObservationOrdinal;
        var row = new PortableClockObservation(Round, context, value, ordinal);
        if (_replay is not null && (!_replay.TryPeek(out var expected) || expected != row))
            throw new InvalidDataException("Missing or mismatched replay observation.");
        // Counts of all allocated semantic events and causal predecessors are bounded by maxEvents.
        // Preflight the complete deterministic batch before mutating state or allocating an event.
        var sample = Publish(context, kind, value, admissionOrdinal == 0 ? ordinal : admissionOrdinal);
        _lastSample = value;
        _observations.Add(row);
        foreach (var pair in due)
        {
            Publish(pair.Key, PortableTemporalEffectKind.TimerExpire, value, 0, pair.Value.Registration.Id, sample.Id);
            _timers.Remove(pair.Key);
        }
        _replay?.Dequeue();
    }

    private void Sample(ulong context)
    {
        if (!_contexts[context].Clock) throw new UnauthorizedAccessException("Clock not granted.");
        Publication.RequireCapacity();
        ulong value;
        if (_replay is not null)
        {
            if (!_replay.TryPeek(out var row) || row.Round != Round || row.ContextOrdinal != context ||
                row.RequestOrdinal != NextObservationOrdinal)
                throw new InvalidDataException("Missing or mismatched clock replay request.");
            value = row.Nanoseconds;
        }
        else value = _source?.Invoke() ?? throw new InvalidOperationException("No clock adapter admitted.");
        Observe(context, PortableTemporalEffectKind.ClockSample, value);
    }

    private void Admit(PortableJournalEntry entry)
    {
        if (_live.Count == 0) throw new InvalidDataException("No admissions after termination.");
        if (entry.Kind == PortableAdmissionKind.RevokeNominalCapability)
        {
            if (_nominalAuthority is not { } bank || !bank.HasJournalSlot(entry.Value))
                throw new InvalidDataException("Unknown nominal admission target.");
            var nominalAdmission = Publish(0, PortableTemporalEffectKind.NominalCapabilityRevokeAdmission,
                entry.Value, entry.Ordinal);
            bank.RevokeJournalSlot(entry.Value);
            _lastNominalAdmission = nominalAdmission.Id;
            return;
        }
        if (entry.Kind == PortableAdmissionKind.RevokeConfidential)
        {
            var (slot, kind) = ConfidentialRevocationSchedule.Decode(entry.Value);
            if (_confidentialSlots?.Contains(slot) != true || _confidentialRevocations is null)
                throw new InvalidDataException("Unknown confidential admission target.");
            // Record authority input before updating policy and preparing any turn.
            PublishClassified(PortableEventVisibility.Secret, 0, PortableTemporalEffectKind.ConfidentialRevokeAdmission, entry.Value, entry.Ordinal);
            _confidentialRevocations.Apply(slot, Round, kind);
            return;
        }
        if (entry.Kind == PortableAdmissionKind.TimerSample)
        {
            Observe(0, PortableTemporalEffectKind.TimerSample, entry.Value, entry.Ordinal);
            return;
        }
        ulong target = entry.Value;
        if (!_live.Contains(target)) throw new InvalidDataException("Admission target is not live.");
        if (entry.Kind == PortableAdmissionKind.RevokeClock)
        {
            if (!_contexts[target].Clock) throw new InvalidDataException("Clock grant is not active.");
            Publication.RequireCapacity(2);
            var revoke = Publish(0, PortableTemporalEffectKind.ClockRevokeAdmission, target, entry.Ordinal);
            Publish(target, PortableTemporalEffectKind.ClockGrantRevoked, 0, 0, revoke.Id);
            _contexts[target].Clock = false;
            return;
        }
        _timers.TryGetValue(target, out var timer);
        bool receiving = _blocked.TryGetValue(target, out var retained);
        if (entry.Kind == PortableAdmissionKind.CancelWait && timer is null && !receiving)
            throw new InvalidDataException("No pending wait to cancel.");
        if (entry.Kind == PortableAdmissionKind.CancelContext) Identity.RequireInactive(Id(target));
        Publication.RequireCapacity(2);
        var admission = Publish(0, PortableTemporalEffectKind.CancelAdmission, target, entry.Ordinal);
        var deps = timer is null ? new[] { admission.Id } : new[] { timer.Registration.Id, admission.Id };
        if (entry.Kind == PortableAdmissionKind.CancelContext) Terminate(target, true, deps,
            receiving ? retained.Peer.Ordinal : 0);
        else if (timer is not null)
        {
            Publish(target, PortableTemporalEffectKind.TimerCancel, timer.Deadline, 0, deps);
            _timers.Remove(target);
        }
        else
        {
            Publish(target, PortableTemporalEffectKind.ReceiveCancel, retained.Peer.Ordinal, 0, deps);
            _blocked.Remove(target);
        }
    }

    private void Commit(PortableTurnProposal proposal)
    {
        ulong ordinal = proposal.Key.Context.Ordinal;
        var context = _contexts[ordinal];
        bool shared = proposal.Kind is PortableTurnKind.SharedRead or PortableTurnKind.SharedWrite or PortableTurnKind.SharedAdd or PortableTurnKind.SharedCompareExchange;
        bool message = proposal.Kind is PortableTurnKind.Send or PortableTurnKind.Receive;
        if (shared != proposal.Shared.HasValue || message != proposal.Message.HasValue ||
            (proposal.Kind == PortableTurnKind.Declassify) != (proposal.Release is not null || proposal.ReleaseSlot.HasValue) ||
            (proposal.Release is not null && proposal.ReleaseSlot.HasValue) ||
            proposal.Kind != PortableTurnKind.Spawn && (proposal.ClockGrant || proposal.TimerGrant) ||
            proposal.Kind != PortableTurnKind.SleepUntil && proposal.Value != 0)
            throw new InvalidDataException("Noncanonical turn proposal.");
        // Clock observations and timer deadlines affect shared scheduling;
        // spawning can amplify a secret control decision into a new public
        // context. Until labeled versions exist, fail closed before effects.
        if (context.Visibility == PortableEventVisibility.Secret &&
            proposal.Kind is PortableTurnKind.SampleClock or PortableTurnKind.SleepUntil or PortableTurnKind.Spawn)
            throw new UnauthorizedAccessException("Confidential context cannot use public clock, timer or spawn effects.");
        switch (proposal.Kind)
        {
            case PortableTurnKind.Yield: Publish(ordinal, PortableTemporalEffectKind.Yield, 0); break;
            case PortableTurnKind.SampleClock: Sample(ordinal); break;
            case PortableTurnKind.SleepUntil:
                if (!context.Timer) throw new UnauthorizedAccessException("Timer not granted.");
                var registration = Publish(ordinal, PortableTemporalEffectKind.TimerRegister, proposal.Value);
                _timers.Add(ordinal, new(proposal.Value, registration));
                break;
            case PortableTurnKind.Spawn:
                if (proposal.ClockGrant && !context.Clock || proposal.TimerGrant && !context.Timer)
                    throw new UnauthorizedAccessException("Spawn cannot amplify grants.");
                Create(ordinal, proposal.ClockGrant, proposal.TimerGrant);
                break;
            case PortableTurnKind.Terminate: Terminate(ordinal, false); break;
            case PortableTurnKind.SharedRead:
            case PortableTurnKind.SharedWrite:
            case PortableTurnKind.SharedAdd:
            case PortableTurnKind.SharedCompareExchange:
                CommitShared(ordinal, proposal.Kind, proposal.Shared!.Value); break;
            case PortableTurnKind.Declassify:
                CommitDeclassification(proposal.Key,
                    proposal.Release ?? ResolveReleaseSlot(proposal.Key, proposal.ReleaseSlot!.Value),
                    requireUInt64Resource: proposal.ReleaseSlot.HasValue);
                break;
            case PortableTurnKind.Send:
            case PortableTurnKind.Receive:
                CommitMessage(ordinal, proposal.Kind, proposal.Message!.Value); break;
            default: throw new InvalidDataException("Unknown primary effect.");
        }
    }

    /// <summary>Prepare and commit one round; optional parallel preparation does not change coordinator-owned admission.</summary>
    [CLSCompliant(false)]
    public PortableRoundState RunRound(Func<PortableTurnKey, PortableTurnProposal> prepare, bool parallel = false)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        return RunCore(key => _blocked.TryGetValue(key.Context.Ordinal, out var request)
            ? new PortableTurnProposal(key, PortableTurnKind.Receive, Message: request)
            : prepare(key), (key, proposal) =>
        {
            if (proposal.Key != key) throw new InvalidDataException("Stale or foreign turn proposal.");
            Commit(proposal);
        }, parallel, (key, proposal) =>
        {
            if (proposal.Key != key) throw new InvalidDataException("Stale or foreign turn proposal.");
        });
    }

    // Internal verified interpreter bridge. Exactly one primary ledger event per turn.
    // No external callback may directly mutate identity/publication or use this bridge.
    internal PortableRoundState RunScalarRound<T>(Func<PortableTurnKey, T> prepare,
        Action<PortableTurnKey, T> commit, bool parallel, RoundPlan<T>? plan = null) =>
        RunCore(prepare, commit, parallel, requirePrimary: true, plan: plan);

    // R3c: experimental exclusive scheduler interval. Every logical round
    // still receives a fresh key, prepares and commits exactly one primary
    // event through the original adapter. Only redundant frontier construction
    // and boundary traversal are omitted. No observer callback is permitted.
    // R5: synchronously admit a certified region at an owner boundary.
    // No callbacks, external observations or additional participants are
    // permitted between identity reservation, publication and round advance.
    internal int TryCommitExclusiveNopInterval(PortableActivationId activation,
        int pc, int requested, int remainingFuel, PortableTypedRegionPlan? certificatePlan = null) =>
        TryCommitExclusiveLocalInterval(activation, null, pc, requested, remainingFuel, certificatePlan);

    internal int TryCommitExclusiveLocalInterval(PortableActivationId activation,
        PortableTypedRegionPlan? scalarPlan, int pc, int requested, int remainingFuel,
        PortableTypedRegionPlan? certificatePlan = null)
    {
        var context = activation.Context;
        int count = GetExclusiveTypedRegionBudget(context, requested, remainingFuel);
        if (count < 2 || !TypedCanProgress(context.Ordinal) || _lastNominalAdmission is not null)
            return 0;
        // A prepared scalar workspace has an exact extent; it cannot be
        // shortened after evaluation. Refuse rather than publish a prefix
        // inconsistent with the proposed state.
        if (scalarPlan is not null && count != requested) return 0;
        if (scalarPlan is not null && certificatePlan is not null && !ReferenceEquals(scalarPlan, certificatePlan))
            throw new InvalidOperationException("Regional certificate belongs to another execution plan.");
        PortableRuntimeEventId first;
        ReadOnlyMemory<string> opcodes = default;
        var site = certificatePlan is not null
            ? Identity.PreviewTypedCertifiedInterval(activation, certificatePlan, pc, count,
                scalarPlan is not null, out first, out opcodes)
            : scalarPlan is null
                ? Identity.PreviewTypedNopInterval(activation, pc, count, out first)
                : Identity.PreviewTypedScalarInterval(activation, scalarPlan, pc, count, out first, out opcodes);
        ulong endRound = checked(Round + (ulong)count);
        _inRound = true;
        try
        {
            if (!Publication.TryPublishLocalInterval(first, checked(Round + 1), site, pc, count, opcodes))
                return 0;
            Identity.CompleteTypedNopInterval(activation, first, count);
            Round = endRound;
            _started = true;
            _stableRoundParticipants = null;
            _stableLocalCommits = 0;
            _collectStableRound = false;
            return count;
        }
        catch { _failed = true; throw; }
        finally { _inRound = false; }
    }

    // A whole-cycle proposal may only commit its exact prepared extent.
    // The same exclusive observation boundary applies to every virtual round.
    internal int TryCommitExclusiveAffineCycle(PortableActivationId activation,
        PortableTypedRegionPlan plan, int pc, int period, int requested, int remainingFuel, bool pair = false)
    {
        var context = activation.Context;
        int count = GetExclusiveTypedRegionBudget(context, requested, remainingFuel, affineCycle: true);
        if (count != requested || period is < 3 or > 256 || count < period * 2 || count % period != 0 ||
            !TypedCanProgress(context.Ordinal) || _lastNominalAdmission is not null)
            return 0;
        var site = Identity.PreviewTypedAffineCycle(activation, plan, pc, period, count,
            out var first, out var opcodes, pair);
        ulong endRound = checked(Round + (ulong)count);
        _inRound = true;
        try
        {
            if (!Publication.TryPublishLocalInterval(first, checked(Round + 1), site, pc, count,
                opcodes, periodic: true))
                return 0;
            Identity.CompleteTypedNopInterval(activation, first, count);
            Round = endRound;
            _started = true;
            _stableRoundParticipants = null;
            _stableLocalCommits = 0;
            _collectStableRound = false;
            return count;
        }
        catch { _failed = true; throw; }
        finally { _inRound = false; }
    }

    internal int RunExclusiveTypedRegion<T>(PortableRuntimeContextId context, int requested,
        int remainingFuel, Func<int, bool> continues, Func<T> prepare,
        Action<PortableTurnKey, T> commit)
    {
        int count = GetExclusiveTypedRegionBudget(context, requested, remainingFuel);
        if (count < 2 || !TypedCanProgress(context.Ordinal) || !continues(0)) return 0;
        _started = true;
        _stableRoundParticipants = null;
        _stableLocalCommits = 0;
        _collectStableRound = false;
        int completed = 0;
        _inRound = true;
        try
        {
            for (int i = 0; i < count; i++)
            {
                // Unexpected fault, lifecycle change or stale frame closes
                // the interval at its actual committed prefix.
                if (i != 0 && (!continues(i) || _live.Count != 1 ||
                    !_live.Contains(context.Ordinal) || !NoParticipantWaits()))
                    break;
                Round = checked(Round + 1);
                var key = new PortableTurnKey(Round, context);
                var proposal = prepare();
                CommitTurn(key, proposal, commit, requirePrimary: true);
                completed++;
            }
            return completed;
        }
        catch { _failed = true; throw; }
        finally { _inRound = false; _collectStableRound = false; }
    }

    // Secret control never lowers a context label when its frame returns.
    // Called only by the verified serial scalar commit participant.
    internal PortableEventVisibility ClassifyScalarTurn(PortableTurnKey key, PortableEventVisibility observed)
    {
        RequireCommitTurn(key);
        PortableResourceCipher.ValidateVisibility(observed);
        RaiseContextVisibility(key.Context.Ordinal, observed);
        return ContextVisibility(key.Context.Ordinal);
    }

    internal PortableEventVisibility ScalarResultVisibility(PortableRuntimeContextId context)
    {
        RequireBoundary();
        if (context.Session != Session || context.Ordinal == 0 || !_contexts.ContainsKey(context.Ordinal) ||
            _live.Contains(context.Ordinal))
            throw new InvalidOperationException("Result requires a retired context in this session.");
        return ContextVisibility(context.Ordinal);
    }

    internal void RevokeConfidentialScalar(PortableTurnKey key, uint slot)
    {
        ClassifyScalarTurn(key, PortableEventVisibility.Secret);
        PublishClassified(PortableEventVisibility.Secret, key.Context.Ordinal, PortableTemporalEffectKind.ConfidentialRevocation, slot);
    }

    internal void TerminateScalar(PortableTurnKey key, PortableEventVisibility visibility = PortableEventVisibility.Public)
    {
        RequireCommitTurn(key);
        Terminate(key.Context.Ordinal, false, visibility: visibility);
    }

    // Source execution is a trusted serial commit participant in the same
    // ordered frontier as scalar execution. It never invokes nested rounds.
    private void RequireCommitTurn(PortableTurnKey key)
    {
        if (!_inRound || Environment.CurrentManagedThreadId != _owner || _committing != key ||
            key.Round != Round || key.Context.Session != Session || !_live.Contains(key.Context.Ordinal))
            throw new InvalidOperationException("Transition requires the current committed coordinator turn.");
        Publication.RequireCapacity();
    }

    // The source and typed adapters currently admit public execution
    // only. They must never publish an unlabelled payload or mutate a
    // public resource after a context has observed confidential control.
    // The scalar confidential adapter uses its own labelled boundaries.
    private void RequirePublicInterpreterTurn(PortableTurnKey key)
    {
        RequireCommitTurn(key);
        if (ContextVisibility(key.Context.Ordinal) != PortableEventVisibility.Public)
            throw new UnauthorizedAccessException("Public interpreter cannot execute a confidential context.");
    }

    internal PortableActivationId EnterSource(PortableTurnKey key,
        PortableLoadedInstanceId instance, uint function)
    {
        RequirePublicInterpreterTurn(key);
        Identity.RequireManagedSource(instance);
        var entry = Identity.EnterObserved(key.Context, instance, function);
        Publication.Publish(new PortableTemporalEffect(entry.Id, PortableTemporalEffectKind.SourceActivationEnter,
            key.Round, entry.Activation.Ordinal, [], function));
        return entry.Activation;
    }

    internal void LeaveSource(PortableTurnKey key, PortableActivationId activation, bool aborted)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context) throw new InvalidOperationException("Foreign activation.");
        Identity.RequireCurrentSource(activation);
        var exit = Identity.CloseObserved(activation, aborted);
        Publication.Publish(new PortableTemporalEffect(exit.Id, aborted
            ? PortableTemporalEffectKind.SourceActivationAbort : PortableTemporalEffectKind.SourceActivationLeave,
            key.Round, activation.Ordinal, [], exit.FunctionIndex));
    }

    // One primary event for a call: the caller occurrence and new callee
    // activation are distinct identities within the same committed boundary.
    internal PortableActivationId EnterTyped(PortableTurnKey key, PortableLoadedInstanceId instance,
        uint function, PortableActivationId? caller = null, int? callerPc = null)
    {
        RequirePublicInterpreterTurn(key);
        Identity.RequireManagedTyped(instance);
        if (caller.HasValue != callerPc.HasValue || caller is { } c && c.Context != key.Context)
            throw new InvalidOperationException("Invalid typed call attribution.");
        PortableTypedInstructionSite? call = caller is { } from
            ? Identity.CurrentTypedInstruction(from, callerPc!.Value) : null;
        if (call is not null && call.Opcode != "60")
            throw new InvalidDataException("Typed call boundary requires an admitted CALL occurrence.");
        var entry = Identity.EnterObserved(key.Context, instance, function);
        var callee = Identity.CurrentTypedActivation(entry.Activation);
        Publication.Publish(new PortableTemporalEffect(entry.Id, call is null
            ? PortableTemporalEffectKind.TypedActivationEnter : PortableTemporalEffectKind.TypedCall,
            key.Round, entry.Activation.Ordinal, NominalAdmissionDependencies(), function,
            Typed: call is null ? new(callee) : new(call.Activation, call, callee)));
        return entry.Activation;
    }

    internal void LeaveTyped(PortableTurnKey key, PortableActivationId activation, bool aborted)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context) throw new InvalidOperationException("Foreign typed activation.");
        var site = Identity.CurrentTypedActivation(activation);
        var exit = Identity.CloseObserved(activation, aborted);
        Publication.Publish(new PortableTemporalEffect(exit.Id, aborted
            ? PortableTemporalEffectKind.TypedActivationAbort : PortableTemporalEffectKind.TypedActivationLeave,
            key.Round, activation.Ordinal, [], exit.FunctionIndex, Typed: new(site)));
    }

    // Admission, not evidence of successful completion: a failed instruction
    // may be followed by a separate fault boundary and ordered unwinding.
    internal PortableCausalContinuation AdmitTypedInstruction(PortableTurnKey key, PortableActivationId activation, int pc,
        PortableTypedRegionPlan.Region? hotRegion = null) =>
        AdmitTypedInstruction(key, activation, pc, out _, hotRegion);

    internal PortableCausalContinuation AdmitTypedInstruction(PortableTurnKey key, PortableActivationId activation, int pc,
        out PortableRuntimeEventId occurrence, PortableTypedRegionPlan.Region? hotRegion = null)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context) throw new InvalidOperationException("Foreign typed activation.");
        var typed = Identity.CurrentTypedInstructionEvent(activation, pc, hotRegion);
        var id = Identity.AllocateEffect(key.Context);
        var evidence = Publication.PublishTypedInstruction(id, key.Round, typed, NominalAdmissionDependencies());
        if (_collectStableRound && evidence == PortableCausalContinuation.StableLocalBase)
            _stableLocalCommits++;
        occurrence = id;
        return evidence;
    }

    internal void CommitCapabilitySurrender(PortableTurnKey key, PortableActivationId activation,
        int pc, int slot, Func<bool> surrender)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context || slot < 0)
            throw new InvalidDataException("Invalid capability surrender boundary.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        if (site.Opcode != Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Surrender).Encode()))
            throw new InvalidDataException("Capability surrender requires its exact instruction.");
        Publication.RequireCapacity();
        bool changed = surrender();
        Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.NominalCapabilitySurrender, key.Round, (ulong)slot,
            NominalAdmissionDependencies(), changed ? 1UL : 0UL, Typed: new(site.Activation, site)));
    }

    internal bool CommitCapabilityQuery(PortableTurnKey key, PortableActivationId activation,
        int pc, int slot, Func<bool> query)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context || slot < 0)
            throw new InvalidDataException("Invalid capability query boundary.");
        var site = Identity.CurrentTypedInstruction(activation, pc);
        if (site.Opcode != Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.CapabilityActive).Encode()))
            throw new InvalidDataException("Capability query requires its exact instruction.");
        Publication.RequireCapacity();
        bool active = query();
        Publication.Publish(new PortableTemporalEffect(Identity.AllocateEffect(key.Context),
            PortableTemporalEffectKind.NominalCapabilityQuery, key.Round, (ulong)slot,
            NominalAdmissionDependencies(), active ? 1UL : 0UL, Typed: new(site.Activation, site)));
        return active;
    }

    internal void RecordTypedFault(PortableTurnKey key)
    {
        RequirePublicInterpreterTurn(key);
        Publish(key.Context.Ordinal, PortableTemporalEffectKind.TypedFault, 0, 0, NominalAdmissionDependencies());
        ClearTypedWait(key.Context.Ordinal);
    }

    // All admitted execution representations share the same scope ledger.
    internal PortableScopeInstanceId EnterScope(PortableTurnKey key, PortableActivationId activation,
        PortableEventVisibility visibility = PortableEventVisibility.Public)
    {
        RequireCommitTurn(key);
        if (activation.Context != key.Context) throw new InvalidOperationException("Foreign activation.");
        var scope = Identity.EnterScope(activation);
        PublishClassified(visibility, key.Context.Ordinal, PortableTemporalEffectKind.ScopeEnter, scope.Ordinal, activation.Ordinal);
        return scope;
    }

    internal void LeaveScope(PortableTurnKey key, PortableScopeInstanceId scope,
        PortableEventVisibility visibility = PortableEventVisibility.Public)
    {
        RequireCommitTurn(key);
        if (scope.Activation.Context != key.Context) throw new InvalidOperationException("Foreign scope.");
        Identity.LeaveScope(scope);
        PublishClassified(visibility, key.Context.Ordinal, PortableTemporalEffectKind.ScopeLeave, scope.Ordinal, scope.Activation.Ordinal);
    }

    internal void AdmitSourceStatement(PortableTurnKey key, PortableActivationId activation, int pc)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context) throw new InvalidOperationException("Foreign activation.");
        Identity.RequireCurrentSource(activation, pc);
        Publish(key.Context.Ordinal, PortableTemporalEffectKind.SourceStatement, checked((ulong)pc), activation.Ordinal);
    }

    internal void RecordSourceExpression(PortableTurnKey key, PortableActivationId activation, int steps)
    {
        RequirePublicInterpreterTurn(key);
        if (activation.Context != key.Context || steps < 0) throw new InvalidOperationException("Invalid expression boundary.");
        Identity.RequireCurrentSource(activation);
        Publish(key.Context.Ordinal, PortableTemporalEffectKind.SourceExpression, checked((ulong)steps), activation.Ordinal);
    }

    internal void RecordSourceFault(PortableTurnKey key)
    {
        RequirePublicInterpreterTurn(key);
        Publish(key.Context.Ordinal, PortableTemporalEffectKind.SourceFault, 0);
    }

    internal void TerminateSource(PortableTurnKey key, bool aborted)
    {
        RequirePublicInterpreterTurn(key);
        Terminate(key.Context.Ordinal, aborted);
    }

    private bool AnyProgress(bool reuseTopology = false)
    {
        if (_live.Count == 1) return CanProgress(_live.Min);
        if (reuseTopology)
        {
            foreach (ulong context in LiveTopology())
                if (CanProgress(context)) return true;
        }
        else
            foreach (ulong context in _live)
                if (CanProgress(context)) return true;
        return false;
    }

    // Session-local topology plan. Only capacity and participant ordering
    // are reused; every round constructs fresh dynamic keys and reevaluates
    // readiness after admissions. Proposals cannot survive the commit barrier.
    // Host-only cost policy: alternate real preparations on successive
    // stable rounds, never repeat a guest preparation to benchmark it.
    // Time selects the physical execution strategy, not guest semantics.
    internal sealed class StablePreparationPolicy(bool recheckBackoff = true)
    {
        internal const int TrialRounds = 8;
        internal const int RecheckRounds = 128;
        private int trials, exploitation;
        private long serialTicks, parallelTicks;
        internal const int MaximumRecheckRounds = 2048;
        private bool preferSerial, hasWinner, decisiveSerial;
        internal bool CanUseSerialGap => !IsTrial && decisiveSerial;
        internal int RecheckInterval { get; private set; } = RecheckRounds;
        internal bool IsTrial => trials < TrialRounds;
        internal bool ChooseSerial => IsTrial ? (trials & 1) == 0 : preferSerial;

        internal void Complete(bool serial, long elapsed)
        {
            if (IsTrial)
            {
                if (serial) serialTicks += Math.Max(0, elapsed);
                else parallelTicks += Math.Max(0, elapsed);
                if (++trials == TrialRounds)
                {
                    bool winner = serialTicks <= parallelTicks;
                    long faster = Math.Min(serialTicks, parallelTicks);
                    long slower = Math.Max(serialTicks, parallelTicks);
                    // Only repeated, decisive host timing wins extend the
                    // exploitation interval. Division avoids overflow.
                    bool decisive = slower > 0 && faster <= slower / 2;
                    RecheckInterval = recheckBackoff && hasWinner && winner == preferSerial && decisive
                        ? Math.Min(MaximumRecheckRounds, RecheckInterval * 2) : RecheckRounds;
                    preferSerial = winner;
                    decisiveSerial = winner && decisive;
                    hasWinner = true;
                }
            }
            else if (++exploitation == RecheckInterval) BeginTrial();
        }

        private void BeginTrial()
        {
            trials = exploitation = 0;
            serialTicks = parallelTicks = 0;
        }

        internal void Reset()
        {
            BeginTrial();
            preferSerial = hasWinner = decisiveSerial = false;
            RecheckInterval = RecheckRounds;
        }
    }

    internal sealed class RoundPlan<T>(bool persistentParallel = false) : IDisposable
    {
        internal PortableTurnKey[] Frontier = [];
        internal T[] Proposals = [];
        private PortableRoundPairWorker<T>? pairWorker;
        private StablePreparationPolicy? adaptive;
        private ulong[]? adaptiveParticipants;
        private int pausedRounds;
        internal const int MaximumPreparationPause = 32;
        internal long AdaptiveTrainingRounds { get; private set; }
        internal long AdaptiveHistoryResumes { get; private set; }
        internal long AdaptiveSerialGapRounds { get; private set; }
        private bool disposed;

        internal void ResetAdaptivePreparation()
        {
            adaptiveParticipants = null;
            pausedRounds = 0;
            adaptive?.Reset();
        }

        // Cost observations are not causal certificates. Retain the
        // physical strategy's bounded history across short gaps only
        // while the exact live membership is unchanged. No proposal or
        // readiness decision can be reused by this mechanism.
        internal void PauseAdaptivePreparation(ulong[]? participants)
        {
            if (adaptiveParticipants is null) return;
            if (!ReferenceEquals(adaptiveParticipants, participants) ||
                ++pausedRounds >= MaximumPreparationPause)
                ResetAdaptivePreparation();
        }

        internal bool PrepareAdaptive(ulong[] participants, int count,
            Func<PortableTurnKey, T> prepare, bool recheckBackoff = true)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ReferenceEquals(adaptiveParticipants, participants))
            {
                adaptiveParticipants = participants;
                (adaptive ??= new(recheckBackoff)).Reset();
            }
            else if (pausedRounds != 0) AdaptiveHistoryResumes++;
            pausedRounds = 0;
            var policy = adaptive!;
            bool serial = policy.ChooseSerial;
            bool training = policy.IsTrial;
            long started = training ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (serial)
                PrepareSerialBatch(count, prepare);
            else if (!TryPrepareParallel(count, prepare))
                PrepareParallel(Frontier, Proposals, count, prepare);
            policy.Complete(serial, training ? System.Diagnostics.Stopwatch.GetTimestamp() - started : 0);
            if (training) AdaptiveTrainingRounds++;
            return serial;
        }

        private void PrepareSerialBatch(int count, Func<PortableTurnKey, T> prepare)
        {
            // All proposals precede validation and commit. Preserve the
            // parallel-mode failure contract, even on a serial host path.
            List<Exception>? errors = null;
            for (int i = 0; i < count; ++i)
                try { Proposals[i] = prepare(Frontier[i]); }
                catch (Exception error) { (errors ??= []).Add(error); }
            if (errors is not null) throw new AggregateException(errors);
        }

        // A paused cost policy is not a readiness certificate. The caller
        // has already rebuilt the full frontier and checked admissions and
        // waits. Reuse only a decisive serial preference, not old proposals
        // or a training sample; the bounded pause continues to age.
        internal bool TryPrepareSerialGap(ulong[] participants, int count,
            Func<PortableTurnKey, T> prepare)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (pausedRounds == 0 || !ReferenceEquals(adaptiveParticipants, participants) ||
                count != participants.Length || count < 2 || adaptive?.CanUseSerialGap != true)
                return false;
            PrepareSerialBatch(count, prepare);
            AdaptiveSerialGapRounds++;
            return true;
        }

        internal void Reserve(int count)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Frontier.Length >= count) return;
            Frontier = new PortableTurnKey[count];
            Proposals = new T[count];
        }

        // Specialize the recurrent one/two-participant topology only.
        // Wider frontiers retain the generic parallel scheduler.
        internal bool TryPrepareParallel(int count, Func<PortableTurnKey, T> prepare)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!persistentParallel || count > 2 || count < 1) return false;
            if (count == 1)
            {
                try { Proposals[0] = prepare(Frontier[0]); }
                catch (Exception error) { throw new AggregateException(error); }
            }
            else
                (pairWorker ??= new()).Prepare(Frontier, Proposals, prepare);
            return true;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            pairWorker?.Dispose();
            pairWorker = null;
            Array.Clear(Proposals);
        }
    }

    // Keep the worker closure out of RunCore, including its serial fast path.
    private static void PrepareParallel<T>(PortableTurnKey[] frontier, T[] proposals,
        int count, Func<PortableTurnKey, T> prepare) =>
        Parallel.For(0, count, i => proposals[i] = prepare(frontier[i]));

    private void CommitTurn<T>(PortableTurnKey key, T proposal,
        Action<PortableTurnKey, T> commit, bool requirePrimary)
    {
        _committing = key;
        try
        {
            int before = requirePrimary ? Publication.EventCount : 0;
            commit(key, proposal);
            if (requirePrimary && (Publication.EventCount != before + 1 ||
                Publication.LastEventId.Context != key.Context))
                throw new InvalidDataException("Interpreter must commit exactly one primary boundary.");
        }
        finally { _committing = null; }
    }

    // Enter only after the general boundary check and the exact preceding
    // frontier certificate have succeeded. No admissions, timers, waits,
    // external validators or membership changes can be skipped. All keys
    // are fresh and the preparation barrier remains in force.
    private PortableRoundState RunStableTypedRound<T>(ulong[] participants, RoundPlan<T> plan,
        Func<PortableTurnKey, T> prepare, Action<PortableTurnKey, T> commit,
        bool parallel, bool adaptivePrepare)
    {
        Round = checked(Round + 1);
        _inRound = true;
        _stableRoundParticipants = null;
        _stableLocalCommits = 0;
        _collectStableRound = true;
        int count = participants.Length;
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Frontier))
        {
            plan.Reserve(count);
            for (int i = 0; i < count; ++i)
                plan.Frontier[i] = new PortableTurnKey(Round, Id(participants[i]));
            CausalFrontierReuses++;
            StableRoundDispatches++;
        }

        try
        {
            using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Prepare))
            {
                if (parallel)
                {
                    if (adaptivePrepare)
                    {
                        if (plan.PrepareAdaptive(participants, count, prepare,
                                recheckBackoff: !_disableAdaptiveRecheckBackoff))
                            CausalSerialPreparationRounds++;
                        else CausalParallelPreparationRounds++;
                    }
                    else if (!plan.TryPrepareParallel(count, prepare))
                        PrepareParallel(plan.Frontier, plan.Proposals, count, prepare);
                }
                else
                    for (int i = 0; i < count; ++i)
                        plan.Proposals[i] = prepare(plan.Frontier[i]);
            }
            // No external validator is admitted on this route. The
            // interpreter's own exact one-primary-event guard still runs.
            using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Commit))
                for (int i = 0; i < count; ++i)
                    CommitTurn(plan.Frontier[i], plan.Proposals[i], commit, requirePrimary: true);
        }
        finally { Array.Clear(plan.Proposals, 0, count); }

        CertifyStableRound(participants, count);
        if (_live.Count != 0) return PortableRoundState.Progressed;
        if (_admissions.PendingCount != 0) throw new InvalidDataException("Unused journal after termination.");
        return PortableRoundState.Terminated;
    }

    private void CertifyStableRound(ulong[]? participants, int count)
    {
        if (_collectStableRound && participants is { Length: > 1 } captured &&
            ReferenceEquals(captured, _liveTopology) && count == captured.Length &&
            _stableLocalCommits == count && NoParticipantWaits() &&
            _admissions.PendingCount == 0)
        {
            _stableRoundParticipants = captured;
            _stableRound = Round;
        }
    }

    private PortableRoundState RunCore<T>(Func<PortableTurnKey, T> prepare, Action<PortableTurnKey, T> commit, bool parallel,
        Action<PortableTurnKey, T>? validate = null, bool requirePrimary = false, RoundPlan<T>? plan = null)
    {
        using var roundProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Round);
        ArgumentNullException.ThrowIfNull(prepare);
        RequireBoundary();
        if (_live.Count == 0)
        {
            if (_admissions.PendingCount != 0) throw new InvalidDataException("Unused journal after termination.");
            return PortableRoundState.Terminated;
        }
        bool useStableRound = CanReuseStableRound(requirePrimary && plan is not null);
        bool adaptivePrepare = useStableRound && parallel && !_disableCausalAdaptivePreparation &&
            Environment.ProcessorCount > 1;
        if (!adaptivePrepare && plan is not null)
        {
            if (!_resetAdaptivePreparationHistory && parallel && !_disableCausalAdaptivePreparation &&
                requirePrimary && _admissions.PendingCount == 0 && NoParticipantWaits())
                plan.PauseAdaptivePreparation(_liveTopology);
            else plan.ResetAdaptivePreparation();
        }
        if (!useStableRound && _admissions.PendingCount == 0 && !AnyProgress(plan is not null))
            return PortableRoundState.Quiescent;
        _started = true;
        try
        {
            if (useStableRound && !_disableStableRoundDispatch && requirePrimary &&
                validate is null && plan is not null && _stableRoundParticipants is { } certified)
                return RunStableTypedRound(certified, plan, prepare, commit, parallel, adaptivePrepare);

            ulong next = checked(Round + 1);
            if (_admissions.NextRound is ulong future && !AnyProgress(plan is not null)) next = future;
            Round = next;
            _inRound = true;
            _stableRoundParticipants = null; // consume the preceding certificate
            _stableLocalCommits = 0;
            _collectStableRound = requirePrimary && plan is not null && !_disableCausalFrontierReuse && _live.Count > 1;
            while (_admissions.NextRound == Round)
            {
                Admit(_admissions.ReadNext());
                _admissions.CommitNext();
            }
            PortableTurnKey[] frontier = [];
            int frontierCount = 0;
            PortableTurnKey? single = null;
            ulong[]? capturedParticipants = null;
            using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Frontier))
            {
                // Capture after admissions: a timer, cancellation or grant
                // may have changed eligibility since the initial check.
                if (!parallel && _live.Count == 1)
                {
                    ulong context = _live.Min;
                    if (!_timers.ContainsKey(context) && TypedCanProgress(context))
                        single = new PortableTurnKey(Round, Id(context));
                }
                else
                {
                    if (plan is null)
                    {
                        frontier = _live.Where(c => !_timers.ContainsKey(c) && TypedCanProgress(c))
                            .Select(c => new PortableTurnKey(Round, Id(c))).ToArray();
                        frontierCount = frontier.Length;
                    }
                    else
                    {
                        var participants = LiveTopology();
                        capturedParticipants = participants;
                        plan.Reserve(participants.Length);
                        frontier = plan.Frontier;
                        if (useStableRound)
                        {
                            // The certificate and empty wait/admission sets
                            // prove the existing readiness predicates true.
                            // The owner still constructs fresh round keys in
                            // the original sorted order; workers are unchanged.
                            foreach (ulong context in participants)
                                frontier[frontierCount++] = new PortableTurnKey(Round, Id(context));
                            CausalFrontierReuses++;
                        }
                        else
                            foreach (ulong context in participants)
                                if (!_timers.ContainsKey(context) && TypedCanProgress(context))
                                    frontier[frontierCount++] = new PortableTurnKey(Round, Id(context));
                    }
                    if (!parallel && frontierCount == 1) single = frontier[0];
                }
            }
            // The coordinator owns the sorted, unique frontier. Each worker
            // writes exactly its assigned slot; arrival order has no authority.
            // Prepare the entire batch before validating or committing anything.
            // A serial single-context round needs no proposal collection.
            if (single is { } key)
            {
                T proposal;
                using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Prepare))
                    proposal = prepare(key);
                using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Validate))
                    validate?.Invoke(key, proposal);
                using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Commit))
                    CommitTurn(key, proposal, commit, requirePrimary);
            }
            else if (frontierCount != 0)
            {
                T[] proposals = plan?.Proposals ?? new T[frontierCount];
                try
                {
                    using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Prepare))
                    {
                        if (parallel)
                        {
                            if (adaptivePrepare && capturedParticipants is not null)
                            {
                                if (plan!.PrepareAdaptive(capturedParticipants, frontierCount, prepare,
                                        recheckBackoff: !_disableAdaptiveRecheckBackoff))
                                    CausalSerialPreparationRounds++;
                                else CausalParallelPreparationRounds++;
                            }
                            else if (!(!_disableAdaptiveGapSerial && !_resetAdaptivePreparationHistory &&
                                !_disableCausalAdaptivePreparation && requirePrimary &&
                                Environment.ProcessorCount > 1 && capturedParticipants is not null &&
                                _admissions.PendingCount == 0 && NoParticipantWaits() &&
                                plan?.TryPrepareSerialGap(capturedParticipants, frontierCount, prepare) == true) &&
                                plan?.TryPrepareParallel(frontierCount, prepare) != true)
                                PrepareParallel(frontier, proposals, frontierCount, prepare);
                        }
                        else
                            for (int i = 0; i < frontierCount; ++i) proposals[i] = prepare(frontier[i]);
                    }
                    // Validate all external proposal identities before any commit.
                    using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Validate))
                        for (int i = 0; i < frontierCount; ++i)
                            validate?.Invoke(frontier[i], proposals[i]);
                    using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Commit))
                        for (int i = 0; i < frontierCount; ++i)
                            CommitTurn(frontier[i], proposals[i], commit, requirePrimary);
                }
                finally
                {
                    // Workers have joined even on failure. Do not retain
                    // speculative operands, authority receipts or secrets.
                    if (plan is not null) Array.Clear(proposals, 0, frontierCount);
                }
            }
            // Publish only after every proposal was committed successfully.
            // A skipped, terminated, blocked or externally ordered participant
            // prevents the next round from acquiring the fast path.
            CertifyStableRound(capturedParticipants, frontierCount);
            if (_live.Count == 0)
            {
                if (_admissions.PendingCount != 0) throw new InvalidDataException("Unused journal after termination.");
                return PortableRoundState.Terminated;
            }
            return PortableRoundState.Progressed;
        }
        catch { _failed = true; throw; }
        finally { _inRound = false; _collectStableRound = false; }
    }

    /// <summary>Full trusted-host replay snapshot; not a public projection.</summary>
    [CLSCompliant(false)]
    public PortableTemporalSnapshot Capture()
    {
        using var captureProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Capture);
        RequireBoundary();
        PortableSnapshotTrace? trace = null;
        PortableProtectedSequence<PortableJournalEntry>? journal = null, pending = null;
        PortableSnapshotContexts? contexts = null;
        try
        {
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.CaptureTrace))
            trace = new PortableSnapshotTrace(Events);
        contexts = new PortableSnapshotContexts();
        foreach (var pair in _contexts)
        {
            ulong? deadline = _timers.TryGetValue(pair.Key, out var timer) ? timer.Deadline : null;
            contexts.Add(new(pair.Key, pair.Value.Status, pair.Value.Clock,
                pair.Value.Timer, deadline, pair.Value.Visibility));
        }
        contexts.Seal();
        var policy = new PortableSnapshotClockPolicy(ClockDomain.Source, ClockDomain.ResolutionNanoseconds, ClockDomain.ExcludesSuspend);
        journal = _admissions.CopyCommitted();
        pending = _admissions.CopyPending();
        return new(Round, trace, contexts,
            journal, Array.AsReadOnly(_observations.ToArray()),
            pending, policy, CaptureResources()) { NominalPolicyDigest = _nominalPolicyDigest };
        }
        catch
        {
            trace?.Dispose();
            contexts?.Dispose();
            journal?.Dispose();
            pending?.Dispose();
            throw;
        }
    }

    /// <summary>Require complete replay observation consumption and equivalence of the captured semantic state.</summary>
    [CLSCompliant(false)]
    public void VerifyReplayComplete(PortableTemporalSnapshot expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        RequireBoundary();
        if (_replay is null || _replay.Count != 0) throw new InvalidDataException("Replay has unused observations or no replay source.");
        using var actual = Capture();
        if (actual.Round != expected.Round || !actual.SameClockPolicy(expected) ||
            !string.Equals(actual.NominalPolicyDigest, expected.NominalPolicyDigest, StringComparison.Ordinal) ||
            !PortableSnapshotTrace.ReplayEquals(actual.Trace, expected.Trace) || !PortableSnapshotContexts.ReplayEquals(actual.Contexts, expected.Contexts) ||
            !actual.Journal.SequenceEqual(expected.Journal) || !actual.Observations.SequenceEqual(expected.Observations) ||
            !actual.Pending.SequenceEqual(expected.Pending) || !PortableSnapshotResources.ReplayEquals(actual.Resources, expected.Resources))
            throw new InvalidDataException("Replay trace or final state mismatch.");
    }
}
