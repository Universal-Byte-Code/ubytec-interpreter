using System.Buffers.Binary;
using System.Collections;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Kinds of coordinator-owned semantic effects.</summary>
public enum PortableTemporalEffectKind
{
    /// <summary>Admitted clock observation.</summary>
    ClockSample,
    /// <summary>Admitted timer clock sample.</summary>
    TimerSample,
    /// <summary>Registration of a timer wait.</summary>
    TimerRegister,
    /// <summary>Expiration of a registered timer.</summary>
    TimerExpire,
    /// <summary>Cancellation of a registered timer.</summary>
    TimerCancel,
    /// <summary>Creation of a runtime context.</summary>
    ContextCreated,
    /// <summary>Termination of a runtime context.</summary>
    ContextTerminated,
    /// <summary>Cancellation of a runtime context.</summary>
    ContextCancelled,
    /// <summary>Admission of a cancellation request.</summary>
    CancelAdmission,
    /// <summary>Admitted yield.</summary>
    Yield,
    /// <summary>Read from a scalar shared location.</summary>
    SharedRead,
    /// <summary>Write to a scalar shared location.</summary>
    SharedWrite,
    /// <summary>Atomic addition to a shared location.</summary>
    SharedAdd,
    /// <summary>Scalar compare-exchange attempt.</summary>
    SharedCompareExchange,
    /// <summary>Committed channel send.</summary>
    MessageSend,
    /// <summary>Committed channel delivery.</summary>
    MessageReceive,
    /// <summary>Cancellation of a receive wait.</summary>
    ReceiveCancel,
    /// <summary>Admission of clock revocation.</summary>
    ClockRevokeAdmission,
    /// <summary>Revocation of a context clock grant.</summary>
    ClockGrantRevoked,
    /// <summary>Entry into a managed source invocation.</summary>
    SourceActivationEnter,
    /// <summary>Normal source invocation exit.</summary>
    SourceActivationLeave,
    /// <summary>Aborted source invocation cleanup.</summary>
    SourceActivationAbort,
    /// <summary>Entry into a dynamic lexical scope.</summary>
    ScopeEnter,
    /// <summary>Exit from a dynamic lexical scope.</summary>
    ScopeLeave,
    /// <summary>Managed source statement event.</summary>
    SourceStatement,
    /// <summary>Managed source expression event.</summary>
    SourceExpression,
    /// <summary>Managed source fault event.</summary>
    SourceFault,
    /// <summary>Applied confidentiality revocation.</summary>
    ConfidentialRevocation,
    /// <summary>Admission of confidentiality revocation.</summary>
    ConfidentialRevokeAdmission,
    /// <summary>Admitted explicit confidentiality release.</summary>
    Declassify,
    /// <summary>Entry into a typed invocation.</summary>
    TypedActivationEnter,
    /// <summary>Normal typed invocation exit.</summary>
    TypedActivationLeave,
    /// <summary>Aborted typed invocation cleanup.</summary>
    TypedActivationAbort,
    /// <summary>Admitted typed instruction event.</summary>
    TypedInstruction,
    /// <summary>Typed call event.</summary>
    TypedCall,
    /// <summary>Typed execution fault.</summary>
    TypedFault,
    /// <summary>Receive that found no available message.</summary>
    MessageReceiveEmpty,
    /// <summary>Registration of a receive wait.</summary>
    MessageReceiveWait,
    /// <summary>Retirement of a scalar shared location.</summary>
    SharedRetire,
    /// <summary>Invalidation of a receive.</summary>
    MessageReceiveInvalidated,
    /// <summary>Creation of a scalar shared location.</summary>
    SharedCreate,
    /// <summary>Read from an aggregate shared location.</summary>
    AggregateRead,
    /// <summary>Write to an aggregate shared location.</summary>
    AggregateWrite,
    /// <summary>Retirement of an aggregate location.</summary>
    AggregateRetire,
    /// <summary>Creation of an aggregate location.</summary>
    AggregateCreate,
    /// <summary>Admission of nominal capability revocation.</summary>
    NominalCapabilityRevokeAdmission,
    /// <summary>Surrender of a nominal capability.</summary>
    NominalCapabilitySurrender,
    /// <summary>Nominal capability query.</summary>
    NominalCapabilityQuery
}
/// <summary>Separates diagnostic observations from semantic runtime events.</summary>
public enum PortableEventDomain
{
    /// <summary>Diagnostic observation domain.</summary>
    Diagnostic,
    /// <summary>Committed semantic effect domain.</summary>
    Semantic
}
/// <summary>Information-flow label for event projection.</summary>
public enum PortableEventVisibility
{
    /// <summary>Payload may appear in the public projection.</summary>
    Public,
    /// <summary>Public projection retains order and causal metadata but omits payload.</summary>
    Secret
}

/// <summary>Resident-local identity in the event's session and context.
/// Digest identifies the admitted artifact, not the dynamic instance.</summary>
[CLSCompliant(false)]
public sealed record PortableTypedActivationSite(ulong InstanceOrdinal, ulong ActivationOrdinal,
    uint FunctionIndex, string ArtifactDigest);
/// <summary>Instruction ordinal in the original local function, not a byte offset.
/// Opcode is the canonical recursive ISA encoding in hexadecimal.</summary>
[CLSCompliant(false)]
public sealed record PortableTypedInstructionSite(PortableTypedActivationSite Activation,
    int InstructionOrdinal, string Opcode);
/// <summary>Typed event attribution to an activation and optional instruction or callee.</summary>
[CLSCompliant(false)]
public sealed record PortableTypedEventData(PortableTypedActivationSite Activation,
    PortableTypedInstructionSite? Instruction = null, PortableTypedActivationSite? Callee = null);

/// <summary>Coordinator-owned effect; unlike an instruction event, it need not have an activation.</summary>
[CLSCompliant(false)]
public sealed record PortableTemporalEffect(PortableRuntimeEventId Id, PortableTemporalEffectKind Kind,
    ulong Round, ulong Value, IReadOnlyList<PortableRuntimeEventId> Dependencies, ulong Auxiliary = 0,
    PortableSharedEffectData? Shared = null, PortableMessageEffectData? Message = null,
    PortableTypedEventData? Typed = null,
    PortableDesignationMessageEffectData? DesignationMessage = null,
    Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType? ReferentType = null,
    PortableAggregateEffectData? Aggregate = null,
    PortableAggregateMessageEffectData? AggregateMessage = null,
    PortableAggregateValueMessageEffectData? AggregateValueMessage = null)
{
    // Common instruction effects need none of the resource payloads.
    // Store rare independent fields together, not as a discriminated union:
    // public records may legitimately contain several at the same time.
    private sealed record ResourceFields(PortableSharedEffectData? Shared = null,
        PortableMessageEffectData? Message = null,
        PortableDesignationMessageEffectData? DesignationMessage = null,
        Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType? ReferentType = null,
        PortableAggregateEffectData? Aggregate = null,
        PortableAggregateMessageEffectData? AggregateMessage = null,
        PortableAggregateValueMessageEffectData? AggregateValueMessage = null);
    private static ResourceFields? Normalize(ResourceFields value) =>
        value.Shared is null &&
        value.Message is null &&
        value.DesignationMessage is null &&
        value.ReferentType is null &&
        value.Aggregate is null &&
        value.AggregateMessage is null &&
        value.AggregateValueMessage is null ? null : value;

    private readonly ResourceFields? resources =
        Shared is null &&
        Message is null &&
        DesignationMessage is null &&
        ReferentType is null &&
        Aggregate is null &&
        AggregateMessage is null &&
        AggregateValueMessage is null ? null :
        new(Shared, Message, DesignationMessage, ReferentType, Aggregate, AggregateMessage, AggregateValueMessage);

    /// <summary>Optional scalar shared-resource effect metadata.</summary>
    public PortableSharedEffectData? Shared
    {
        get => resources?.Shared;
        init => resources = value is null && resources is null ? null :
            Normalize((resources ?? new ResourceFields()) with { Shared = value });
    }

    /// <summary>Optional scalar channel effect metadata.</summary>
    public PortableMessageEffectData? Message
    {
        get => resources?.Message;
        init => resources = value is null && resources is null ? null :
            Normalize((resources ?? new ResourceFields()) with { Message = value });
    }

    /// <summary>Optional designation transport metadata.</summary>
    public PortableDesignationMessageEffectData? DesignationMessage
    {
        get => resources?.DesignationMessage;
        init => resources = value is null && resources is null ? null :
            Normalize((resources ?? new ResourceFields()) with { DesignationMessage = value });
    }

    /// <summary>Optional primitive type of the referenced value.</summary>
    public Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType? ReferentType
    {
        get => resources?.ReferentType;
        init => resources = value is null && resources is null ? null :
            Normalize((resources ?? new ResourceFields()) with { ReferentType = value });
    }

    /// <summary>Optional aggregate resource effect metadata.</summary>
    public PortableAggregateEffectData? Aggregate
    {
        get => resources?.Aggregate;
        init => resources = value is null && resources is null ? null :
            Normalize((resources ?? new ResourceFields()) with { Aggregate = value });
    }

    /// <summary>Optional aggregate designation message metadata.</summary>
    public PortableAggregateMessageEffectData? AggregateMessage
    {
        get => resources?.AggregateMessage;
        init => resources = value is null && resources is null ? null :
            Normalize((resources ?? new ResourceFields()) with { AggregateMessage = value });
    }

    /// <summary>Optional aggregate value message metadata.</summary>
    public PortableAggregateValueMessageEffectData? AggregateValueMessage
    {
        get => resources?.AggregateValueMessage;
        init => resources = value is null && resources is null ? null :
            Normalize((resources ?? new ResourceFields()) with { AggregateValueMessage = value });
    }
}

/// <summary>Scalar executor boundary and accounting metadata.</summary>
[CLSCompliant(false)]
public sealed record PortableScalarEventData(ulong Round, PortableScalarBoundaryKind Kind,
    ulong Fuel, PortableInstructionOccurrence? Occurrence, ulong? Result,
    uint? TargetFunction = null, string? FaultReason = null);

/// <summary>One committed runtime event. Sequence is the coordinator order, not host arrival time.</summary>
[CLSCompliant(false)]
public sealed record PortablePublishedEvent(
    ulong CommitSequence, ulong LogicalTime, PortableRuntimeEventId Id,
    PortableLifecycleEvent? Lifecycle, PortableRuntimeEvent? Instruction, PortableRuntimeFault? Fault,
    PortableRuntimeEventId? Dependency, PortableTemporalEffect? Effect = null,
    PortableEventDomain Domain = PortableEventDomain.Diagnostic, PortableScalarEventData? Scalar = null,
    PortableObservedScopeEvent? Scope = null)
{
    // A semantic event normally shares its full identity with its effect.
    // Store it once. Preserve the independent public record fields even
    // for externally constructed mismatches or with-expressions.
    private sealed record EffectIdentity(PortableRuntimeEventId Id, PortableTemporalEffect Effect);

    private static object PackIdentity(PortableRuntimeEventId id, PortableTemporalEffect? effect)
    {
        if (effect is null) return id;
        if (effect.Id == id) return effect;
        return new EffectIdentity(id, effect);
    }

    private readonly object identity = PackIdentity(Id, Effect);

    /// <summary>Committed event identity.</summary>
    public PortableRuntimeEventId Id
    {
        get => identity switch
        {
            PortableTemporalEffect effect => effect.Id,
            EffectIdentity pair => pair.Id,
            _ => (PortableRuntimeEventId)identity
        };
        init => identity = PackIdentity(value, Effect);
    }

    /// <summary>Optional coordinator-owned semantic effect.</summary>
    public PortableTemporalEffect? Effect
    {
        get => identity switch
        {
            PortableTemporalEffect effect => effect,
            EffectIdentity pair => pair.Effect,
            _ => null
        };
        init => identity = PackIdentity(Id, value);
    }

    // Ordinary semantic effects have no separate observation. A single
    // diagnostic observation stays boxed directly; only multiple independent
    // observations need a composite record. Every representation is canonical
    // so synthesized record equality and with-expressions remain structural.
    private sealed record ObservationFields(PortableRuntimeEventId? Dependency,
        PortableLifecycleEvent? Lifecycle,
        PortableRuntimeEvent? Instruction,
        PortableRuntimeFault? Fault,
        PortableObservedScopeEvent? Scope);

    private static object? Pack(PortableRuntimeEventId? dependency,
        PortableLifecycleEvent? lifecycle,
        PortableRuntimeEvent? instruction,
        PortableRuntimeFault? fault,
        PortableObservedScopeEvent? scope)
    {
        int count = (dependency is null ? 0 : 1) +
            (lifecycle is null ? 0 : 1) +
            (instruction is null ? 0 : 1) +
            (fault is null ? 0 : 1) +
            (scope is null ? 0 : 1);
        if (count > 1)
            return new ObservationFields(dependency, lifecycle, instruction, fault, scope);
        return (object?)dependency ?? (object?)lifecycle ?? (object?)instruction ?? (object?)fault ?? (object?)scope;
    }

    private readonly object? observations = Pack(Dependency, Lifecycle, Instruction, Fault, Scope);

    /// <summary>Optional additional causal predecessor.</summary>
    public PortableRuntimeEventId? Dependency
    {
        get => observations is ObservationFields fields ? fields.Dependency :
            observations is PortableRuntimeEventId single ? single : null;
        init => observations = Pack(value, Lifecycle, Instruction, Fault, Scope);
    }

    /// <summary>Optional invocation lifecycle observation.</summary>
    public PortableLifecycleEvent? Lifecycle
    {
        get => observations is ObservationFields fields ? fields.Lifecycle :
            observations is PortableLifecycleEvent single ? single : null;
        init => observations = Pack(Dependency, value, Instruction, Fault, Scope);
    }

    /// <summary>Optional verified instruction observation.</summary>
    public PortableRuntimeEvent? Instruction
    {
        get => observations is ObservationFields fields ? fields.Instruction :
            observations is PortableRuntimeEvent single ? single : null;
        init => observations = Pack(Dependency, Lifecycle, value, Fault, Scope);
    }

    /// <summary>Optional runtime fault observation.</summary>
    public PortableRuntimeFault? Fault
    {
        get => observations is ObservationFields fields ? fields.Fault :
            observations is PortableRuntimeFault single ? single : null;
        init => observations = Pack(Dependency, Lifecycle, Instruction, value, Scope);
    }

    /// <summary>Optional dynamic scope observation.</summary>
    public PortableObservedScopeEvent? Scope
    {
        get => observations is ObservationFields fields ? fields.Scope :
            observations is PortableObservedScopeEvent single ? single : null;
        init => observations = Pack(Dependency, Lifecycle, Instruction, Fault, value);
    }

    /// <summary>Information-flow label used by public projection.</summary>
    public PortableEventVisibility Visibility { get; init; } = PortableEventVisibility.Public;

    // A secret event is still an event in the same order. The unprivileged
    // projection includes causal identities, never its semantic payload.
    /// <summary>Project causal order and expose payload only for public events.</summary>
    public PortableOrderedEvent ProjectPublic()
    {
        var edges = Effect?.Dependencies ?? Array.Empty<PortableRuntimeEventId>();
        // External records may contain caller-owned collections. Only the
        // canonical empty array can be reused without a defensive copy.
        IReadOnlyList<PortableRuntimeEventId> projected =
            ReferenceEquals(edges, Array.Empty<PortableRuntimeEventId>())
                ? Dependency is { } single
                    ? Array.AsReadOnly(new[] { single })
                    : Array.Empty<PortableRuntimeEventId>()
                : Array.AsReadOnly(edges
                    .Concat(Dependency is { } cause ? new[] { cause } : Array.Empty<PortableRuntimeEventId>())
                    .Distinct().ToArray());
        return new(CommitSequence, LogicalTime, Id, Visibility, projected,
            Visibility == PortableEventVisibility.Public ? this : null);
    }
}

/// <summary>Public structural view, not authority to retrieve a secret event.
/// Counts, identities, logical time and causal topology are intentionally visible.</summary>
[CLSCompliant(false)]
public sealed record PortableOrderedEvent(ulong CommitSequence, ulong LogicalTime, PortableRuntimeEventId Id,
    PortableEventVisibility Visibility, IReadOnlyList<PortableRuntimeEventId> Dependencies,
    PortablePublishedEvent? PublicEvent);

// One reference, either a public event whose frozen dependencies already
// equal its projection, or the independent structural record. No secret
// plaintext is ever a valid backing for this view. The default is absence.
// A hot, public, dependency-free instruction needs neither a published
// event object nor an effect object during admission. This row owns only
// immutable metadata and its optional thread-safe exported record cache.
// No live coordinator, authority, mutable activation or key is retained.
internal sealed class PortableDeferredInstruction(ulong commit, ulong logical,
    PortableRuntimeEventId id, ulong round, PortableTypedEventData typed)
{
    internal ulong CommitSequence => commit;
    internal ulong LogicalTime => logical;
    internal PortableRuntimeEventId Id => id;
    private PortablePublishedEvent? exported;
    internal bool IsMaterialized => System.Threading.Volatile.Read(ref exported) is not null;
    internal PortablePublishedEvent Read()
    {
        var current = System.Threading.Volatile.Read(ref exported);
        if (current is not null) return current;
        var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.TypedInstruction,
            round, (ulong)typed.Instruction!.InstructionOrdinal, Array.Empty<PortableRuntimeEventId>(),
            typed.Activation.ActivationOrdinal, Typed: typed);
        var value = new PortablePublishedEvent(commit, logical, id, null, null, null, null,
            effect, PortableEventDomain.Semantic);
        return System.Threading.Interlocked.CompareExchange(ref exported, value, null) ?? value;
    }
}

// Dense public instruction rows share a session and a commit-position
// origin. The immutable data columns have no individual object headers.
// Only the optional exported cache is mutable and it never owns a ledger.
internal sealed class PortableDeferredInstructionPage
{
    private readonly Guid session;
    private readonly int start;

    internal PortableDeferredInstructionPage(Guid session, int start,
        PortableDeferredInstructionPage? previous = null)
    {
        this.session = session;
        this.start = start;
        if (previous is not null && previous.Session == session &&
            (long)previous.Start + Size == start && !previous.predicting &&
            System.Threading.Volatile.Read(ref previous.data) is AffineRows region)
        {
            data = region;
            predicting = true;
            StartedWithPrediction = true;
        }
        else data = new Row[Size];
    }
    internal const int Shift = 5;
    internal const int Size = 1 << Shift;
    internal const int Mask = Size - 1;
    private Guid Session => session;
    private int Start => start;
    internal readonly record struct Coordinates(ulong Context, ulong Sequence, ulong Logical, ulong Round)
    {
        // Unsigned modular arithmetic reconstructs all 64 bits, including
        // decreasing coordinates. Every candidate is verified before use.
        internal Coordinates Difference(Coordinates basis) => new(
            PortableAffineMath.ResidualModular(Context, basis.Context),
            PortableAffineMath.ResidualModular(Sequence, basis.Sequence),
            PortableAffineMath.ResidualModular(Logical, basis.Logical),
            PortableAffineMath.ResidualModular(Round, basis.Round));
        internal Coordinates Advance(Coordinates stride, ulong n) => new(
            PortableAffineMath.AdvanceModular(Context, stride.Context, n),
            PortableAffineMath.AdvanceModular(Sequence, stride.Sequence, n),
            PortableAffineMath.AdvanceModular(Logical, stride.Logical, n),
            PortableAffineMath.AdvanceModular(Round, stride.Round, n));
    }
    internal readonly record struct Row(Coordinates Position, PortableTypedEventData Typed);

    internal sealed class AffinePattern(Coordinates[] strides, PortableTypedEventData[] sites)
    {
        internal Coordinates Stride(int lane) => strides[lane];
        internal int SitePeriod => sites.Length;
        internal PortableTypedEventData Site(ulong offset) => sites[(int)(offset % (ulong)sites.Length)];
        private Coordinates[] Geometry => strides;
        internal bool SharesGeometryWith(AffinePattern other) => ReferenceEquals(Geometry, other.Geometry);
        internal bool Matches(ReadOnlySpan<Coordinates> candidate, ReadOnlySpan<Row> rows, int sitePeriod)
        {
            if (!candidate.SequenceEqual(strides) || sites.Length != sitePeriod) return false;
            for (int i = 0; i < sitePeriod; ++i)
                if (!ReferenceEquals(sites[i], rows[i].Typed)) return false;
            return true;
        }

        internal static AffinePattern Create(ReadOnlySpan<Coordinates> candidate,
            ReadOnlySpan<Row> rows, int sitePeriod) =>
            Create(candidate.ToArray(), rows, sitePeriod);

        // A geometry leaf contains only modular increments. Occurrence
        // metadata remains bound to this exact pattern and activation.
        internal static AffinePattern Create(Coordinates[] geometry,
            ReadOnlySpan<Row> rows, int sitePeriod)
        {
            var sites = new PortableTypedEventData[sitePeriod];
            for (int i = 0; i < sitePeriod; ++i) sites[i] = rows[i].Typed;
            return new(geometry, sites);
        }
    }

    // A session-local, bounded direct-mapped memo. A hash is only a lookup
    // hint; exact strides and exact site references authorize reuse.
    // Eviction never mutates patterns already owned by sealed pages.
    internal sealed class PatternMemo(bool shareGeometry = true)
    {
        internal const int Capacity = 16;
        private readonly PortableTopologyMemoTable<AffinePattern> patterns = new(Capacity);
        private PortableTopologyMemoTable<Coordinates[]>? geometryLeaves;
        internal long Hits { get; private set; }
        internal long Misses { get; private set; }
        internal long GeometryHits { get; private set; }
        internal long GeometryMisses { get; private set; }
        internal int Occupied { get; private set; }

        internal AffinePattern Intern(ReadOnlySpan<Coordinates> candidate,
            ReadOnlySpan<Row> rows, int sitePeriod)
        {
            var hash = new HashCode();
            hash.Add(candidate.Length);
            hash.Add(sitePeriod);
            foreach (var stride in candidate) hash.Add(stride);
            for (int i = 0; i < sitePeriod; ++i)
                hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(rows[i].Typed));
            var prior = patterns.Probe(unchecked((uint)hash.ToHashCode()), out int slot);
            if (prior is not null && prior.Matches(candidate, rows, sitePeriod))
            {
                Hits++;
                return prior;
            }
            Misses++;
            // Full-pattern hits retain their original fast path. On a
            // miss, intern geometry independently of exact site references.
            Coordinates[] geometry;
            if (shareGeometry)
            {
                geometry = PortableTopologyLeaf<Coordinates>.Intern(
                    geometryLeaves ??= new(Capacity), candidate, out bool hit);
                if (hit) GeometryHits++;
                else GeometryMisses++;
            }
            else geometry = candidate.ToArray();
            var pattern = AffinePattern.Create(geometry, rows, sitePeriod);
            if (prior is null) Occupied++;
            patterns.Publish(slot, pattern);
            return pattern;
        }

    }

    // A region owns only its original basis and immutable pattern.
    // Every extending page points directly to this root, never to the
    // preceding page. Both lane and site phase are relative to the original
    // region, independent of physical page boundaries.
    private sealed class AffineRows(int originStart, Coordinates[] basis, AffinePattern pattern)
    {
        internal Row Read(int pageStart, int slot)
        {
            ulong offset = (ulong)(pageStart - originStart) + (ulong)slot;
            ulong step = PortableAffineMath.SplitPeriod(offset, basis.Length, out int lane);
            return new(basis[lane].Advance(pattern.Stride(lane), step), pattern.Site(offset));
        }

        internal int LanePeriod => basis.Length;
        internal int SitePeriod => pattern.SitePeriod;
        internal bool SharesGeometryWith(AffineRows other) => pattern.SharesGeometryWith(other.Pattern);
        private AffinePattern Pattern => pattern;

        internal bool CanExtend(int pageStart, AffinePattern candidate, ReadOnlySpan<Row> rows)
        {
            if (pageStart < originStart || (pageStart - originStart) % Size != 0) return false;
            ulong offset = (ulong)(pageStart - originStart);
            // Preserve the cheap proof when both phases agree and the
            // page-local pattern was already interned exactly.
            if (ReferenceEquals(pattern, candidate) &&
                offset % (ulong)basis.Length == 0 &&
                offset % (ulong)pattern.SitePeriod == 0)
            {
                for (int lane = 0; lane < basis.Length; ++lane)
                    if (Read(pageStart, lane).Position != rows[lane].Position) return false;
                return true;
            }
            // Rotated patterns need not have the same intern identity.
            // Compare every committed row, not just its hash or first lane.
            for (int slot = 0; slot < Size; ++slot)
            {
                var expected = Read(pageStart, slot);
                if (expected.Position != rows[slot].Position ||
                    !ReferenceEquals(expected.Typed, rows[slot].Typed)) return false;
            }
            return true;
        }
    }

    private sealed class SparseRows(uint mask, Row[] rows)
    {
        internal Row Read(int slot)
        {
            uint bit = 1u << slot;
            if ((mask & bit) == 0) throw new InvalidDataException("Missing deferred instruction row.");
            return rows[System.Numerics.BitOperations.PopCount(mask & (bit - 1))];
        }
    }

    private object data;
    private uint committed;
    private bool predicting;
    internal bool StartedWithPrediction { get; }
    internal bool PredictionFallback { get; private set; }
    internal bool CompletedPrediction { get; private set; }
    private PortablePublishedEvent?[]? exported;

    private Row[] RestoreCommittedRows(AffineRows region)
    {
        var rows = new Row[Size];
        for (int i = 0; i < Size; ++i)
            if ((committed & (1u << i)) != 0) rows[i] = region.Read(start, i);
        return rows;
    }

    internal void Write(int slot, PortableRuntimeEventId id, ulong logical, ulong round,
        PortableTypedEventData typed)
    {
        if ((uint)slot >= Size || (committed & (1u << slot)) != 0)
            throw new InvalidOperationException("Deferred instruction row is already committed or outside its page.");
        if (id.Context.Session != session)
            throw new InvalidDataException("Foreign deferred instruction identity.");
        var actual = new Row(new(id.Context.Ordinal, id.Sequence, logical, round), typed);
        if (predicting && data is AffineRows region)
        {
            var expected = region.Read(start, slot);
            if (actual.Position == expected.Position && ReferenceEquals(actual.Typed, expected.Typed))
                return;
            // Reconstruct only admitted rows. An uncommitted failed
            // preparation is not part of any snapshot or causal history.
            var restored = RestoreCommittedRows(region);
            restored[slot] = actual;
            predicting = false;
            PredictionFallback = true;
            System.Threading.Volatile.Write(ref data, restored);
            return;
        }
        if (data is not Row[] rows)
            throw new InvalidOperationException("Deferred instruction page is sealed.");
        rows[slot] = actual;
    }

    internal void MarkCommitted(int slot) => committed |= 1u << slot;

    // Serial writer only. Readers can continue using an old immutable
    // array or the new immutable representation; the export cache stays
    // on the owning page and is never replaced by compaction.
    internal bool Seal(PatternMemo? memo = null, PortableDeferredInstructionPage? previous = null)
    {
        if (predicting && data is AffineRows predicted)
        {
            predicting = false;
            if (committed == uint.MaxValue)
            {
                CompletedPrediction = true;
                ExtendsAffineRegion = true;
                return true;
            }
            // A closed page with gaps must retain exact occupancy.
            // A partial page may still serve already captured readers.
            PredictionFallback = true;
            System.Threading.Volatile.Write(ref data, RestoreCommittedRows(predicted));
        }
        if (data is not Row[] rows) return false;
        int occupied = System.Numerics.BitOperations.PopCount(committed);
        object? compressed = null;
        if (occupied == Size)
        {
            int period = 0;
            Span<Coordinates> candidate = stackalloc Coordinates[8];
            // Retain the common power-of-two probes first, then test
            // the remaining bounded lane periods. At least four cycles
            // fit for every admitted lane period.
            ReadOnlySpan<int> periods = [1, 2, 4, 8, 3, 5, 6, 7];
            foreach (int p in periods)
            {
                for (int lane = 0; lane < p; ++lane)
                    candidate[lane] = rows[lane + p].Position.Difference(rows[lane].Position);
                bool exact = true;
                for (int slot = p * 2; slot < Size && exact; ++slot)
                {
                    int lane = slot % p;
                    exact = rows[slot].Position == rows[lane].Position.Advance(candidate[lane], (ulong)(slot / p));
                }
                if (exact) { period = p; break; }
            }
            if (period != 0)
            {
                int sitePeriod = Size;
                for (int p = 1; p <= Size / 2; ++p)
                {
                    bool exact = true;
                    for (int i = p; i < Size && exact; ++i)
                        exact = ReferenceEquals(rows[i].Typed, rows[i % p].Typed);
                    if (exact) { sitePeriod = p; break; }
                }
                var pattern = memo is null
                    ? AffinePattern.Create(candidate[..period], rows, sitePeriod)
                    : memo.Intern(candidate[..period], rows, sitePeriod);
                if (previous is not null && previous.Session == session &&
                    (long)previous.Start + Size == start &&
                    System.Threading.Volatile.Read(ref previous.data) is AffineRows region &&
                    region.CanExtend(start, pattern, rows))
                {
                    compressed = region;
                    ExtendsAffineRegion = true;
                }
                else
                {
                    var basis = new Coordinates[period];
                    for (int i = 0; i < period; ++i) basis[i] = rows[i].Position;
                    compressed = new AffineRows(start, basis, pattern);
                }
            }
        }
        else if (occupied > 0 && occupied <= Size - 4)
        {
            var compact = new Row[occupied];
            int next = 0;
            for (int slot = 0; slot < Size; ++slot)
                if ((committed & (1u << slot)) != 0) compact[next++] = rows[slot];
            compressed = new SparseRows(committed, compact);
        }
        if (compressed is null) return false;
        System.Threading.Volatile.Write(ref data, compressed);
        return true;
    }

    // Learn longer metadata periods from already committed dense pages.
    // Probe only cold, locally aperiodic pages, never the successful short
    // predictor. The caller supplies an exact contiguous suffix, at most
    // sixteen pages. No old page or exported event is rewritten.
    internal const int MaximumLearnedSitePeriod = 256;
    internal const int LearningPageBudget = 2 * MaximumLearnedSitePeriod / Size;
    internal bool NeedsLongPeriodLearning =>
        !CompletedPrediction && !ExtendsAffineRegion && committed == uint.MaxValue &&
        System.Threading.Volatile.Read(ref data) is AffineRows region && region.SitePeriod == Size;

    internal bool IsDenseCommittedPage(Guid expectedSession, int expectedStart) =>
        session == expectedSession && start == expectedStart && committed == uint.MaxValue &&
        !predicting && System.Threading.Volatile.Read(ref data) is AffineRows;

    private static Row WindowRow(ReadOnlySpan<PortableDeferredInstructionPage?> pages, int offset) =>
        pages[offset >> Shift]!.ReadRow(offset & Mask);

    internal int TryLearnLongPeriod(ReadOnlySpan<PortableDeferredInstructionPage?> pages,
        int suggestedPeriod = 0)
    {
        if (!NeedsLongPeriodLearning || pages.Length is < 2 or > LearningPageBudget ||
            !ReferenceEquals(pages[^1], this)) return 0;
        int origin = pages[0]!.Start;
        for (int p = 0; p < pages.Length; ++p)
            if (pages[p]?.IsDenseCommittedPage(session, origin + p * Size) != true) return 0;
        int count = pages.Length * Size;
        var last = WindowRow(pages, count - 1).Typed;
        int lanes = ((AffineRows)data).LanePeriod;
        Span<Coordinates> basis = stackalloc Coordinates[8];
        Span<Coordinates> strides = stackalloc Coordinates[8];
        // Coordinate period is still bounded to the already supported
        // eight lanes. Derive from the oldest observed row, not from a
        // predicted future row, and verify the entire observed suffix.
        for (int i = 0; i < lanes; ++i)
        {
            basis[i] = WindowRow(pages, i).Position;
            strides[i] = WindowRow(pages, i + lanes).Position.Difference(basis[i]);
        }
        for (int i = 0; i < count; ++i)
            if (WindowRow(pages, i).Position !=
                basis[i % lanes].Advance(strides[i % lanes], (ulong)(i / lanes))) return 0;

        int limit = Math.Min(MaximumLearnedSitePeriod, count / 2);
        int firstPeriod = suggestedPeriod == 0 ? Size / 2 + 1 : suggestedPeriod;
        if (suggestedPeriod != 0) limit = Math.Min(limit, suggestedPeriod);
        for (int period = firstPeriod; period <= limit; ++period)
        {
            if (!ReferenceEquals(last, WindowRow(pages, count - 1 - period).Typed)) continue;
            bool exact = true;
            for (int i = period; i < count && exact; ++i)
                exact = ReferenceEquals(WindowRow(pages, i).Typed, WindowRow(pages, i % period).Typed);
            if (!exact) continue;
            // Allocate only on successful discovery. The region has a
            // page-aligned historical origin and exact occurrence refs.
            var sites = new PortableTypedEventData[period];
            for (int i = 0; i < period; ++i) sites[i] = WindowRow(pages, i).Typed;
            var pattern = new AffinePattern(strides[..lanes].ToArray(), sites);
            var learned = new AffineRows(origin, basis[..lanes].ToArray(), pattern);
            // Readers holding this page can use either exact immutable
            // representation. The page's lazy export cache is unchanged.
            System.Threading.Volatile.Write(ref data, learned);
            return period;
        }
        return 0;
    }

    internal bool IsAffine => !predicting && System.Threading.Volatile.Read(ref data) is AffineRows;
    internal bool ExtendsAffineRegion { get; private set; }
    internal bool SharesAffineRegionWith(PortableDeferredInstructionPage other) =>
        System.Threading.Volatile.Read(ref data) is AffineRows region &&
        ReferenceEquals(region, System.Threading.Volatile.Read(ref other.data));
    internal bool SharesAffineGeometryWith(PortableDeferredInstructionPage other) =>
        System.Threading.Volatile.Read(ref data) is AffineRows a &&
        System.Threading.Volatile.Read(ref other.data) is AffineRows b && a.SharesGeometryWith(b);
    private Row ReadRow(int slot) => System.Threading.Volatile.Read(ref data) switch
    {
        Row[] rows => rows[slot],
        AffineRows affine => affine.Read(start, slot),
        SparseRows sparse => sparse.Read(slot),
        _ => throw new InvalidDataException("Unknown deferred instruction page.")
    };

    internal ulong CommitSequence(int slot) => (ulong)start + (ulong)slot + 1;
    internal ulong LogicalTime(int slot) => ReadRow(slot).Position.Logical;
    internal PortableRuntimeEventId Id(int slot)
    {
        var row = ReadRow(slot).Position;
        return new(new PortableRuntimeContextId(session, row.Context), row.Sequence);
    }

    // Resolve both structural coordinates from the same immutable row.
    // No typed payload is exported or materialized.
    internal void ReadIdentityAndLogicalTime(int slot, out PortableRuntimeEventId id, out ulong logical)
    {
        var row = ReadRow(slot).Position;
        id = new(new PortableRuntimeContextId(session, row.Context), row.Sequence);
        logical = row.Logical;
    }

    internal bool IsMaterialized(int slot)
    {
        var cache = System.Threading.Volatile.Read(ref exported);
        return cache is not null && System.Threading.Volatile.Read(ref cache[slot]) is not null;
    }

    internal PortablePublishedEvent Read(int slot)
    {
        var cache = System.Threading.Volatile.Read(ref exported);
        if (cache is null)
        {
            var created = new PortablePublishedEvent?[Size];
            cache = System.Threading.Interlocked.CompareExchange(ref exported, created, null) ?? created;
        }
        var current = System.Threading.Volatile.Read(ref cache[slot]);
        if (current is not null) return current;
        var row = ReadRow(slot);
        var position = row.Position;
        var id = new PortableRuntimeEventId(new(session, position.Context), position.Sequence);
        var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.TypedInstruction,
            position.Round, (ulong)row.Typed.Instruction!.InstructionOrdinal, Array.Empty<PortableRuntimeEventId>(),
            row.Typed.Activation.ActivationOrdinal, Typed: row.Typed);
        var value = new PortablePublishedEvent(CommitSequence(slot), position.Logical, id,
            null, null, null, null, effect, PortableEventDomain.Semantic);
        return System.Threading.Interlocked.CompareExchange(ref cache[slot], value, null) ?? value;
    }
}

// R4b: immutable descriptor of an already certified, public straight-line
// NOP interval. No dynamic admission authority is conveyed by this type.
// The coordinator/ledger must establish the origin and exact extent before
// exposing it. Logical coordinates require no row array or event objects.
internal class PortableDeferredInstructionSegment
{
    private static readonly string Opcode = Convert.ToHexString(
        PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Nop, 0).Encode());
    private readonly PortableRuntimeEventId first;
    private readonly ulong logical, round;
    private readonly PortableTypedActivationSite activation;
    private readonly int firstPc;
    private readonly ReadOnlyMemory<string> opcodes;
    private readonly bool periodic;
    private PortablePublishedEvent?[]? exported;

    internal int Start { get; }
    internal int Count { get; }

    internal PortableDeferredInstructionSegment(int start, int count, PortableRuntimeEventId first,
        ulong logical, ulong round, PortableTypedActivationSite activation, int firstPc,
        ReadOnlyMemory<string> opcodes, bool periodic = false)
    {
        ArgumentNullException.ThrowIfNull(activation);
        int limit = periodic ? PortableTemporalCoordinator.AffineCycleQuantum : 256;
        if (start < 0 || count < 1 || count > limit || firstPc < 0 ||
            first.Context.Session == Guid.Empty || first.Context.Ordinal == 0 ||
            first.Sequence == 0 || logical == 0 || round == 0 ||
            (periodic ? opcodes.Length is < 2 or > 256 || count % opcodes.Length != 0 :
                !opcodes.IsEmpty && opcodes.Length != count))
            throw new InvalidDataException("Invalid virtual instruction interval.");
        // Preflight all arithmetic before exposing even the first row.
        _ = checked(start + count);
        _ = checked(firstPc + (periodic ? opcodes.Length : count) - 1);
        ulong last = (uint)(count - 1);
        _ = checked(first.Sequence + last);
        _ = checked(logical + last);
        _ = checked(round + last);
        Start = start;
        Count = count;
        this.first = first;
        this.logical = logical;
        this.round = round;
        this.activation = activation;
        this.firstPc = firstPc;
        this.opcodes = opcodes;
        this.periodic = periodic;
    }

    private void RequireSlot(int slot)
    {
        if ((uint)slot >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(slot));
    }

    internal int Slot(int position)
    {
        if (position < Start || position - Start >= Count)
            throw new ArgumentOutOfRangeException(nameof(position));
        return position - Start;
    }

    internal ulong CommitSequence(int slot)
    {
        RequireSlot(slot);
        return (ulong)Start + (uint)slot + 1;
    }

    internal ulong LogicalTime(int slot)
    {
        RequireSlot(slot);
        return logical + (uint)slot;
    }

    internal PortableRuntimeEventId Id(int slot)
    {
        RequireSlot(slot);
        return new(first.Context, first.Sequence + (uint)slot);
    }

    internal bool IsMaterialized(int slot)
    {
        RequireSlot(slot);
        var cache = System.Threading.Volatile.Read(ref exported);
        return cache is not null && System.Threading.Volatile.Read(ref cache[slot]) is not null;
    }

    internal PortablePublishedEvent Read(int slot)
    {
        RequireSlot(slot);
        var cache = System.Threading.Volatile.Read(ref exported);
        if (cache is null)
        {
            var created = new PortablePublishedEvent?[Count];
            cache = System.Threading.Interlocked.CompareExchange(ref exported, created, null) ?? created;
        }
        var current = System.Threading.Volatile.Read(ref cache[slot]);
        if (current is not null) return current;
        var id = Id(slot);
        int offset = periodic ? slot % opcodes.Length : slot;
        int pc = firstPc + offset;
        var typed = new PortableTypedEventData(activation, new(activation, pc,
            opcodes.IsEmpty ? Opcode : opcodes.Span[offset]));
        var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.TypedInstruction,
            round + (uint)slot, (ulong)pc, Array.Empty<PortableRuntimeEventId>(),
            activation.ActivationOrdinal, Typed: typed);
        var value = new PortablePublishedEvent(CommitSequence(slot), LogicalTime(slot), id,
            null, null, null, null, effect, PortableEventDomain.Semantic);
        return System.Threading.Interlocked.CompareExchange(ref cache[slot], value, null) ?? value;
    }
}

// The uniform NOP representation needs no reference to a resident table.
internal sealed class PortableDeferredNopSegment(int start, int count, PortableRuntimeEventId first,
    ulong logical, ulong round, PortableTypedActivationSite activation, int firstPc)
    : PortableDeferredInstructionSegment(start, count, first, logical, round, activation, firstPc, default)
{ }

internal readonly struct PortableAdmittedOrder
{
    private readonly object? backing;

    private readonly int slot;
    private PortableAdmittedOrder(object backing, int slot = 0)
    {
        this.backing = backing;
        this.slot = slot;
    }
    // Storage remains one reference per event. Its logical position
    // supplies the slot when reconstructing a transient order handle.
    internal object Storage => backing ?? throw new InvalidDataException("Absent journal order.");
    internal static PortableAdmittedOrder FromStorage(object backing, int position) =>
        new(backing, backing is PortableDeferredInstructionSegment segment ? segment.Slot(position) :
            position & PortableDeferredInstructionPage.Mask);
    internal static PortableAdmittedOrder FromPublic(PortablePublishedEvent entry)
    {
        if (entry.Visibility != PortableEventVisibility.Public || entry.Dependency is not null)
            throw new InvalidDataException("Direct order requires an admitted public event without a separate predecessor.");
        return new(entry);
    }
    internal static PortableAdmittedOrder FromProjection(PortableOrderedEvent order) => new(order);
    internal static PortableAdmittedOrder FromDeferredInstruction(PortableDeferredInstruction row) => new(row);
    internal static PortableAdmittedOrder FromDeferredPage(PortableDeferredInstructionPage page, int slot) =>
        new(page, slot);
    internal bool IsDeferredInstruction => backing is PortableDeferredInstruction or PortableDeferredInstructionPage or PortableDeferredInstructionSegment;
    internal bool IsEventMaterialized => backing switch
    {
        PortableDeferredInstruction row => row.IsMaterialized,
        PortableDeferredInstructionPage page => page.IsMaterialized(slot),
        PortableDeferredInstructionSegment segment => segment.IsMaterialized(slot),
        _ => true
    };
    internal bool IsPresent => backing is not null;
    internal bool IsMaterialized => backing is PortableOrderedEvent;
    internal ulong CommitSequence => backing switch
    {
        PortablePublishedEvent entry => entry.CommitSequence,
        PortableDeferredInstruction row => row.CommitSequence,
        PortableDeferredInstructionPage page => page.CommitSequence(slot),
        PortableDeferredInstructionSegment segment => segment.CommitSequence(slot),
        _ => ((PortableOrderedEvent)backing!).CommitSequence
    };
    internal ulong LogicalTime => backing switch
    {
        PortablePublishedEvent entry => entry.LogicalTime,
        PortableDeferredInstruction row => row.LogicalTime,
        PortableDeferredInstructionPage page => page.LogicalTime(slot),
        PortableDeferredInstructionSegment segment => segment.LogicalTime(slot),
        _ => ((PortableOrderedEvent)backing!).LogicalTime
    };
    internal PortableRuntimeEventId Id => backing switch
    {
        PortablePublishedEvent entry => entry.Id,
        PortableDeferredInstruction row => row.Id,
        PortableDeferredInstructionPage page => page.Id(slot),
        PortableDeferredInstructionSegment segment => segment.Id(slot),
        _ => ((PortableOrderedEvent)backing!).Id
    };
    internal void ReadIdentityAndLogicalTime(out PortableRuntimeEventId id, out ulong logical)
    {
        if (backing is PortableDeferredInstructionPage page)
        {
            page.ReadIdentityAndLogicalTime(slot, out id, out logical);
            return;
        }
        id = Id;
        logical = LogicalTime;
    }
    internal IReadOnlyList<PortableRuntimeEventId> Dependencies => backing switch
    {
        PortablePublishedEvent entry => entry.Effect?.Dependencies ?? Array.Empty<PortableRuntimeEventId>(),
        PortableDeferredInstruction or PortableDeferredInstructionPage or PortableDeferredInstructionSegment => Array.Empty<PortableRuntimeEventId>(),
        _ => ((PortableOrderedEvent)backing!).Dependencies
    };
    internal PortablePublishedEvent? PublicEvent => backing switch
    {
        PortablePublishedEvent entry => entry,
        PortableDeferredInstruction row => row.Read(),
        PortableDeferredInstructionPage page => page.Read(slot),
        PortableDeferredInstructionSegment segment => segment.Read(slot),
        _ => ((PortableOrderedEvent)backing!).PublicEvent
    };
    internal PortableOrderedEvent Materialize() => backing is PortableOrderedEvent order
        ? order : new(CommitSequence, LogicalTime, Id, PortableEventVisibility.Public, Dependencies, PublicEvent);
}

/// <summary>
/// Serial reference publication ledger. Caller supplies an already admitted order; this class is
/// not a deterministic scheduler and must never arbitrate parallel requests by arrival time.
/// Logical time tracks local order and an explicitly named, previously committed dependency.
/// This is a finite occurrence-publication regime: every causal predecessor must
/// already be admitted. Recurring contexts are allowed with distinct occurrences.
/// Its commit rank is not a universal temporal order or a topology declaration.
/// </summary>
[CLSCompliant(false)]
public sealed class PortableEventPublication(Guid session, int maxEvents = 100_000,
    PortableEventDomain domain = PortableEventDomain.Diagnostic) : IDisposable
{
    private readonly Dictionary<ulong, PortableContextEventIndex> _indices = new();

    // Small fan-in is common. Keep the full exact identities inline in a
    // single immutable collection, instead of an array plus a wrapper.
    // These are private storage shapes, not a new identity or replay format.
    private sealed class SingleDependency(PortableRuntimeEventId value) : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => 1;
        public PortableRuntimeEventId this[int index] => index == 0 ? value :
            throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<PortableRuntimeEventId> GetEnumerator() { yield return value; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class PairDependencies(PortableRuntimeEventId first, PortableRuntimeEventId second)
        : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => 2;
        public PortableRuntimeEventId this[int index] => index switch
        {
            0 => first, 1 => second, _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
        public IEnumerator<PortableRuntimeEventId> GetEnumerator()
        {
            yield return first;
            yield return second;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // The token owns only the session GUID, never the ledger, cipher or
    // mutable state. Exported dependency collections can outlive the ledger.
    internal sealed class DependencySession(Guid id)
    {
        internal Guid Id { get; } = id;
    }

    private readonly record struct LocalDependency(ulong Context, ulong Sequence)
    {
        internal LocalDependency(PortableRuntimeEventId id) : this(id.Context.Ordinal, id.Sequence) { }
        internal PortableRuntimeEventId Expand(DependencySession session) =>
            new(new PortableRuntimeContextId(session.Id, Context), Sequence);
    }

    private sealed class LocalSingleDependency(DependencySession session, LocalDependency value)
        : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => 1;
        public PortableRuntimeEventId this[int index] => index == 0 ? value.Expand(session) :
            throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<PortableRuntimeEventId> GetEnumerator() { yield return value.Expand(session); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class LocalPairDependencies(DependencySession session, LocalDependency first,
        LocalDependency second) : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => 2;
        public PortableRuntimeEventId this[int index] => index switch
        {
            0 => first.Expand(session), 1 => second.Expand(session),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
        public IEnumerator<PortableRuntimeEventId> GetEnumerator()
        {
            yield return first.Expand(session);
            yield return second.Expand(session);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class LocalManyDependencies(DependencySession session, LocalDependency[] owned)
        : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => owned.Length;
        public PortableRuntimeEventId this[int index] => (uint)index < (uint)owned.Length
            ? owned[index].Expand(session) : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<PortableRuntimeEventId> GetEnumerator()
        {
            for (int i = 0; i < owned.Length; ++i) yield return owned[i].Expand(session);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // A compact coordinate is lossless when both ordinals fit in 32 bits.
    // Wide ordinals are never truncated; the full-width shape remains valid.
    private readonly record struct NarrowDependency(ulong Bits)
    {
        internal static bool Fits(PortableRuntimeEventId id) =>
            id.Context.Ordinal <= uint.MaxValue && id.Sequence <= uint.MaxValue;
        internal NarrowDependency(PortableRuntimeEventId id) :
            this(((ulong)checked((uint)id.Context.Ordinal) << 32) | checked((uint)id.Sequence)) { }
        internal LocalDependency Widen() => new(Bits >> 32, Bits & uint.MaxValue);
        internal PortableRuntimeEventId Expand(DependencySession session) => Widen().Expand(session);
    }

    private sealed class NarrowSingleDependency(DependencySession session, NarrowDependency value)
        : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => 1;
        public PortableRuntimeEventId this[int index] => index == 0 ? value.Expand(session) :
            throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<PortableRuntimeEventId> GetEnumerator() { yield return value.Expand(session); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class NarrowPairDependencies(DependencySession session, NarrowDependency first,
        NarrowDependency second) : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => 2;
        public PortableRuntimeEventId this[int index] => index switch
        {
            0 => first.Expand(session), 1 => second.Expand(session),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
        public IEnumerator<PortableRuntimeEventId> GetEnumerator()
        {
            yield return first.Expand(session);
            yield return second.Expand(session);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class NarrowManyDependencies(DependencySession session, NarrowDependency[] owned)
        : IReadOnlyList<PortableRuntimeEventId>
    {
        public int Count => owned.Length;
        public PortableRuntimeEventId this[int index] => (uint)index < (uint)owned.Length
            ? owned[index].Expand(session) : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<PortableRuntimeEventId> GetEnumerator()
        {
            for (int i = 0; i < owned.Length; ++i) yield return owned[i].Expand(session);
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Random access stays O(1): each residual is relative to the first
    // coordinate, not to the previous residual. No mutable ledger is retained.
    private sealed class DeltaDependencies(DependencySession session, NarrowDependency origin,
        byte[] residuals, int width) : IReadOnlyList<PortableRuntimeEventId>
    {
        internal int ResidualWidth => width;
        public int Count => residuals.Length / width + 1;
        public PortableRuntimeEventId this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                if (index == 0) return origin.Expand(session);
                var bytes = residuals.AsSpan((index - 1) * width, width);
                long contextDelta = width switch
                {
                    1 => 0,
                    2 => unchecked((sbyte)bytes[0]),
                    _ => BinaryPrimitives.ReadInt16LittleEndian(bytes)
                };
                long sequenceDelta = width == 4 ? BinaryPrimitives.ReadInt16LittleEndian(bytes[2..]) :
                    unchecked((sbyte)bytes[width - 1]);
                var basis = origin.Widen();
                return new LocalDependency(
                    checked((ulong)((long)basis.Context + contextDelta)),
                    checked((ulong)((long)basis.Sequence + sequenceDelta))).Expand(session);
            }
        }
        public IEnumerator<PortableRuntimeEventId> GetEnumerator()
        {
            for (int i = 0; i < Count; ++i) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static IReadOnlyList<PortableRuntimeEventId>? TryPackDeltas(
        DependencySession session, ReadOnlySpan<NarrowDependency> source)
    {
        // Leave small fan-in alone: the extra base and width fields must
        // amortize their own cost. Bound this optimization's scratch use.
        if (source.Length < 8) return null;
        var basis = source[0].Widen();
        int width = 1;
        for (int i = 1; i < source.Length; ++i)
        {
            var value = source[i].Widen();
            long dc = (long)value.Context - (long)basis.Context;
            long ds = (long)value.Sequence - (long)basis.Sequence;
            if (dc < short.MinValue || dc > short.MaxValue ||
                ds < short.MinValue || ds > short.MaxValue) return null;
            if (dc < sbyte.MinValue || dc > sbyte.MaxValue ||
                ds < sbyte.MinValue || ds > sbyte.MaxValue) width = 4;
            else if (dc != 0 && width == 1) width = 2;
        }
        var residuals = new byte[checked((source.Length - 1) * width)];
        for (int i = 1; i < source.Length; ++i)
        {
            var value = source[i].Widen();
            long dc = (long)value.Context - (long)basis.Context;
            long ds = (long)value.Sequence - (long)basis.Sequence;
            var bytes = residuals.AsSpan((i - 1) * width, width);
            if (width == 4)
            {
                BinaryPrimitives.WriteInt16LittleEndian(bytes, checked((short)dc));
                BinaryPrimitives.WriteInt16LittleEndian(bytes[2..], checked((short)ds));
            }
            else
            {
                if (width == 2) bytes[0] = unchecked((byte)checked((sbyte)dc));
                bytes[width - 1] = unchecked((byte)checked((sbyte)ds));
            }
        }
        return new DeltaDependencies(session, source[0], residuals, width);
    }

    // Test/benchmark observation only, never a guest-visible format contract.
    internal static int DependencyResidualWidth(IReadOnlyList<PortableRuntimeEventId> value) =>
        value is DeltaDependencies delta ? delta.ResidualWidth : 0;

    private DependencySession? _dependencySession;
    private DependencySession LocalSession => _dependencySession ??= new(session);

    private static IReadOnlyList<PortableRuntimeEventId> FreezeSingle(PortableRuntimeEventId value,
        DependencySession? token, bool narrow = true)
    {
        if (token is null || value.Context.Session != token.Id) return new SingleDependency(value);
        return narrow && NarrowDependency.Fits(value)
            ? new NarrowSingleDependency(token, new(value)) : new LocalSingleDependency(token, new(value));
    }

    private static IReadOnlyList<PortableRuntimeEventId> FreezePair(PortableRuntimeEventId first,
        PortableRuntimeEventId second, DependencySession? token, bool narrow)
    {
        if (token is null || first.Context.Session != token.Id || second.Context.Session != token.Id)
            return new PairDependencies(first, second);
        return narrow && NarrowDependency.Fits(first) && NarrowDependency.Fits(second)
            ? new NarrowPairDependencies(token, new(first), new(second))
            : new LocalPairDependencies(token, new(first), new(second));
    }

    private static IReadOnlyList<PortableRuntimeEventId> FreezeMany(PortableRuntimeEventId[] source,
        DependencySession? token, bool ownsSource, bool narrow, bool deltas)
    {
        if (token is not null)
        {
            if (narrow)
            {
                // Stack scratch avoids a transient full coordinate array on
                // the compressed path. Larger fan-in keeps the previous
                // allocation policy; no unbounded stack or extra array.
                NarrowDependency[]? backing = deltas && source.Length is >= 8 and <= 128
                    ? null : new NarrowDependency[source.Length];
                Span<NarrowDependency> compact = backing is null
                    ? stackalloc NarrowDependency[source.Length] : backing;
                for (int i = 0; i < source.Length; ++i)
                {
                    var value = source[i];
                    if (value.Context.Session != token.Id)
                        return Array.AsReadOnly(ownsSource ? source : source.ToArray());
                    if (!NarrowDependency.Fits(value))
                    {
                        // Promote only once; previously captured coordinates
                        // are widened exactly, without reading them again.
                        var wide = new LocalDependency[source.Length];
                        for (int j = 0; j < i; ++j) wide[j] = compact[j].Widen();
                        wide[i] = new(value);
                        for (int j = i + 1; j < source.Length; ++j)
                        {
                            value = source[j];
                            if (value.Context.Session != token.Id)
                                return Array.AsReadOnly(ownsSource ? source : source.ToArray());
                            wide[j] = new(value);
                        }
                        return new LocalManyDependencies(token, wide);
                    }
                    compact[i] = new(value);
                }
                if (backing is null && TryPackDeltas(token, compact) is { } compressed)
                    return compressed;
                return new NarrowManyDependencies(token, backing ?? compact.ToArray());
            }
            var packed = new LocalDependency[source.Length];
            for (int i = 0; i < source.Length; ++i)
            {
                var value = source[i];
                // Never normalize a foreign identity into the current session.
                // Keep full IDs for ordinary admission to reject as before.
                if (value.Context.Session != token.Id)
                    return Array.AsReadOnly(ownsSource ? source : source.ToArray());
                packed[i] = new(value);
            }
            return new LocalManyDependencies(token, packed);
        }
        return Array.AsReadOnly(ownsSource ? source : source.ToArray());
    }

    internal static IReadOnlyList<PortableRuntimeEventId> FreezeDependencies(
        IReadOnlyList<PortableRuntimeEventId> source, DependencySession? token = null, bool narrow = true,
        bool deltas = true)
    {
        // Only these closed private representations are known immutable.
        // Never trust a caller's IReadOnlyList or its reported small Count.
        if (source is SingleDependency or PairDependencies or LocalSingleDependency or
            LocalPairDependencies or LocalManyDependencies or NarrowSingleDependency or
            NarrowPairDependencies or NarrowManyDependencies or DeltaDependencies) return source;
        if (source is PortableRuntimeEventId[] array)
        {
            return array.Length switch
            {
                0 => Array.Empty<PortableRuntimeEventId>(),
                1 => FreezeSingle(array[0], token, narrow),
                2 => FreezePair(array[0], array[1], token, narrow),
                _ => FreezeMany(array, token, false, narrow, deltas)
            };
        }
        var owned = source.ToArray();
        return owned.Length switch
        {
            0 => Array.Empty<PortableRuntimeEventId>(),
            1 => FreezeSingle(owned[0], token, narrow),
            2 => FreezePair(owned[0], owned[1], token, narrow),
            _ => FreezeMany(owned, token, true, narrow, deltas)
        };
    }

    private bool TryGetOrder(PortableRuntimeEventId id, out PortableAdmittedOrder order)
    {
        if (id.Context.Session == session && _indices.TryGetValue(id.Context.Ordinal, out var index) &&
            index.TryResolve(id.Sequence, out int position))
        {
            order = _events[position];
            return true;
        }
        order = default;
        return false;
    }
    // The hot journal stores one order reference per event. Ciphertext is
    // an independent sparse column: public-only pages reserve no payload slots.
    // Dense confidential pages retain ordinary indexed reference storage.
    internal sealed class OrderJournal
    {
        // Keep the original typed-array storage on the default route.
        // Segmented storage is chosen before the first publication, never
        // by migrating or copying an already committed history.
        private readonly PortableJournalPages<object> storage = new();
        private PortableSegmentedJournalPages<object>? segmented;
        internal void EnableSegments()
        {
            if (Count != 0) throw new InvalidOperationException("Publication already started.");
            segmented ??= new();
        }
        internal int Count => segmented?.Count ?? storage.Count;
        internal PortableAdmittedOrder this[int position]
        {
            get => PortableAdmittedOrder.FromStorage(segmented is { } runs ? runs[position] : storage[position], position);
            set
            {
                if (segmented is { } runs) runs[position] = value.Storage;
                else storage[position] = value.Storage;
            }
        }
        internal void Add(PortableAdmittedOrder order)
        {
            if (segmented is { } runs) runs.Add(order.Storage);
            else storage.Add(order.Storage);
        }
        internal int StoredReferences => segmented?.StoredReferences ?? storage.Count;
        // Only an already validated segment with the exact next commit
        // origin can extend this logical journal. Admission/index/causal
        // updates remain the responsibility of the publication owner.
        internal void AddSegment(PortableDeferredInstructionSegment segment)
        {
            ArgumentNullException.ThrowIfNull(segment);
            if (segment.Start != Count)
                throw new InvalidDataException("Virtual segment does not extend the committed prefix.");
            if (segmented is not { } runs)
                throw new InvalidOperationException("Segment storage is not enabled.");
            runs.AddRepeated(segment, segment.Count);
        }
        internal IReadOnlyList<PortableAdmittedOrder> CapturePrefix() => new Prefix(segmented is { } runs ? runs.CapturePrefix() : storage.CapturePrefix());

        private sealed class Prefix(IReadOnlyList<object> rows) : IReadOnlyList<PortableAdmittedOrder>
        {
            public int Count => rows.Count;
            public PortableAdmittedOrder this[int position] =>
                PortableAdmittedOrder.FromStorage(rows[position], position);
            public IEnumerator<PortableAdmittedOrder> GetEnumerator()
            {
                for (int i = 0; i < Count; ++i) yield return this[i];
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }

    private readonly OrderJournal _events = new();
    private PortableDeferredInstructionPage? _instructionPage;
    private int _instructionPageStart = -1;
    private int _instructionPageCount;
    internal int DeferredInstructionPageCount => _instructionPageCount;
    private bool _individualInstructionRows;
    private bool _uncompressedInstructionPages;
    private bool _unmemoizedInstructionPatterns;
    private bool _independentInstructionGeometry;
    private bool _independentInstructionRegions;
    private bool _nonpredictiveInstructionPages;
    private bool _disableLongInstructionPeriods;
    private bool _disableOperationalPeriodHints;
    private int _suggestedInstructionPeriod, _suggestedPeriodPosition;
    internal int OperationalPeriodHints { get; private set; }
    internal int OperationalPeriodHintHits { get; private set; }

    internal void DisableOperationalPeriodHints()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _disableOperationalPeriodHints = true;
    }

    // Trusted serial commit observation only. The distance is expressed in
    // actual global journal positions, not local PC or logical time.
    // The suggestion cannot affect the ledger until every observed row
    // and every subsequent prediction has been checked exactly.
    internal void SuggestOperationalPeriod(int period)
    {
        if (_disableOperationalPeriodHints || _disableLongInstructionPeriods ||
            _nonpredictiveInstructionPages || _independentInstructionRegions ||
            _unmemoizedInstructionPatterns || _uncompressedInstructionPages ||
            period is <= PortableDeferredInstructionPage.Size / 2 or
                > PortableDeferredInstructionPage.MaximumLearnedSitePeriod) return;
        _suggestedInstructionPeriod = period;
        _suggestedPeriodPosition = _events.Count;
        OperationalPeriodHints++;
    }

    private PortableDeferredInstructionPage?[]? _longPeriodWindow;
    private PortableDeferredInstructionPage? _lastAffinePage;
    internal int LearnedLongInstructionPeriods { get; private set; }
    internal int LongestLearnedInstructionPeriod { get; private set; }

    internal void DisableLongInstructionPeriods()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _disableLongInstructionPeriods = true;
    }

    private void LearnLongInstructionPeriod(PortableDeferredInstructionPage page)
    {
        if (_disableLongInstructionPeriods || _nonpredictiveInstructionPages ||
            _independentInstructionRegions || _unmemoizedInstructionPatterns ||
            !page.NeedsLongPeriodLearning) return;
        const int size = PortableDeferredInstructionPage.Size;
        // A bounded probe every four pages amortizes negative learning.
        // No allocations or probes occur on the successful predictor.
        if ((_instructionPageStart / size & 3) != 3) return;
        var window = _longPeriodWindow ??= new PortableDeferredInstructionPage?[
            PortableDeferredInstructionPage.LearningPageBudget];
        int first = window.Length;
        for (int start = _instructionPageStart; start >= 0 && first != 0; start -= size)
        {
            if (_events[start].Storage is not PortableDeferredInstructionPage prior ||
                !prior.IsDenseCommittedPage(session, start)) break;
            window[--first] = prior;
        }
        try
        {
            var observed = window.AsSpan(first);
            int period = 0;
            int hint = _suggestedInstructionPeriod;
            if (hint > 0 && _events.Count - _suggestedPeriodPosition <=
                2 * PortableDeferredInstructionPage.MaximumLearnedSitePeriod)
            {
                // Check the shortest page-aligned suffix covering two
                // complete cycles. Old startup or phase-change rows do
                // not unnecessarily delay a correctly hinted predictor.
                int requiredPages = (2 * hint + size - 1) / size;
                if (observed.Length >= requiredPages)
                {
                    period = page.TryLearnLongPeriod(observed[^requiredPages..], hint);
                    if (period != 0) OperationalPeriodHintHits++;
                }
            }
            if (period == 0) period = page.TryLearnLongPeriod(observed);
            if (period != 0)
            {
                LearnedLongInstructionPeriods++;
                LongestLearnedInstructionPeriod = Math.Max(LongestLearnedInstructionPeriod, period);
            }
        }
        finally { Array.Clear(window, first, window.Length - first); }
    }
    internal int PredictedInstructionPageCount { get; private set; }
    internal int InstructionPredictionFallbackCount { get; private set; }

    internal void DisableInstructionPagePrediction()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _nonpredictiveInstructionPages = true;
    }
    internal int ExtendedInstructionPageCount { get; private set; }
    internal void DisableInstructionRegionExtension()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _independentInstructionRegions = true;
    }
    private PortableDeferredInstructionPage.PatternMemo? _instructionPatterns;
    internal long InstructionPatternHits => _instructionPatterns?.Hits ?? 0;
    internal long InstructionPatternMisses => _instructionPatterns?.Misses ?? 0;
    internal long InstructionGeometryHits => _instructionPatterns?.GeometryHits ?? 0;
    internal long InstructionGeometryMisses => _instructionPatterns?.GeometryMisses ?? 0;
    internal void DisableInstructionGeometrySharing()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _independentInstructionGeometry = true;
    }

    internal void DisableInstructionPatternMemo()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _unmemoizedInstructionPatterns = true;
    }
    internal int AffineInstructionPageCount { get; private set; }
    internal int CompactedInstructionPageCount { get; private set; }

    internal void DisableInstructionPageCompaction()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _uncompressedInstructionPages = true;
    }

    private void SealInstructionPage()
    {
        if (_uncompressedInstructionPages || _instructionPage is null) return;
        bool fallbackBefore = _instructionPage.PredictionFallback;
        bool sealedPage = _instructionPage.Seal(_unmemoizedInstructionPatterns ? null : (_instructionPatterns ??= new(!_independentInstructionGeometry)),
            _independentInstructionRegions ? null : _lastAffinePage);
        if (!fallbackBefore && _instructionPage.PredictionFallback) InstructionPredictionFallbackCount++;
        if (sealedPage)
        {
            if (_instructionPage.CompletedPrediction) PredictedInstructionPageCount++;
            CompactedInstructionPageCount++;
            if (_instructionPage.IsAffine)
            {
                AffineInstructionPageCount++;
                if (_instructionPage.ExtendsAffineRegion) ExtendedInstructionPageCount++;
                LearnLongInstructionPeriod(_instructionPage);
                _lastAffinePage = _instructionPage;
            }
        }
    }

    internal void EnableIndividualInstructionRows()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _individualInstructionRows = true;
    }

    private PortableAdmittedOrder PrepareInstructionRow(PortableRuntimeEventId id, ulong logical,
        ulong round, PortableTypedEventData typed)
    {
        int position = _events.Count;
        if (_individualInstructionRows)
            return PortableAdmittedOrder.FromDeferredInstruction(
                new PortableDeferredInstruction((ulong)position + 1, logical, id, round, typed));
        int start = position & ~PortableDeferredInstructionPage.Mask;
        if (_instructionPageStart != start)
        {
            SealInstructionPage();
            _instructionPage = new PortableDeferredInstructionPage(session, start,
                _uncompressedInstructionPages || _independentInstructionRegions ||
                _unmemoizedInstructionPatterns || _nonpredictiveInstructionPages ? null : _lastAffinePage);
            _instructionPageStart = start;
            _instructionPageCount++;
        }
        int slot = position & PortableDeferredInstructionPage.Mask;
        // An unsuccessful causal preparation can overwrite this uncommitted
        // slot on retry. No published prefix can yet reference that slot.
        bool fallbackBefore = _instructionPage!.PredictionFallback;
        _instructionPage.Write(slot, id, logical, round, typed);
        if (!fallbackBefore && _instructionPage.PredictionFallback) InstructionPredictionFallbackCount++;
        return PortableAdmittedOrder.FromDeferredPage(_instructionPage, slot);
    }
    private Dictionary<int, PortableEncryptedEventPayload?[]>? _secretPages;
    internal int SecretStoragePageCount => _secretPages?.Count ?? 0;

    private void StoreSecret(int position, PortableEncryptedEventPayload secret)
    {
        int page = position >> PortableJournalPages<PortableAdmittedOrder>.PageShift;
        int slot = position & (PortableJournalPages<PortableAdmittedOrder>.PageSize - 1);
        var pages = _secretPages ??= new();
        if (!pages.TryGetValue(page, out var rows))
        {
            rows = new PortableEncryptedEventPayload?[PortableJournalPages<PortableAdmittedOrder>.PageSize];
            pages.Add(page, rows);
        }
        rows[slot] = secret;
    }

    private PortableEncryptedEventPayload ReadSecret(int position)
    {
        int page = position >> PortableJournalPages<PortableAdmittedOrder>.PageShift;
        int slot = position & (PortableJournalPages<PortableAdmittedOrder>.PageSize - 1);
        if (_secretPages is not null && _secretPages.TryGetValue(page, out var rows) &&
            rows[slot] is { } secret) return secret;
        throw new InvalidDataException("Missing encrypted journal payload.");
    }
    // Serial publication owns this scratch. Retain only small fan-in
    // capacity; larger admitted graphs use temporary scratch, not a quota.
    private HashSet<PortableRuntimeEventId>? _projectionSeen;
    private PortableLiveCausalIndex? _causal;
    private Func<PortableRuntimeEventId, PortableAdmittedOrder>? _resolveCausalOrder;
    private bool _eagerOrderProjection;

    // Internal differential control: retain the original eager allocation
    // policy without exposing a guest mode or changing causal semantics.
    internal void EnableEagerOrderProjection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _eagerOrderProjection = true;
    }

    internal bool IsOrderMaterialized(int index) => _events[index].IsMaterialized;
    internal bool IsDeferredInstruction(int index) => _events[index].IsDeferredInstruction;
    internal bool IsEventMaterialized(int index) => _events[index].IsEventMaterialized;
    private bool _eagerInstructionEvents;
    internal void EnableEagerInstructionEvents()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _eagerInstructionEvents = true;
    }

    internal void EnableCausalVerification() => EnableCausalIndex(PortableLiveCausalMode.Verify);

    internal void EnableCausalIndex(PortableLiveCausalMode mode, bool reuseDominatedBase = true,
        bool reuseLastCompletion = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (mode is not (PortableLiveCausalMode.Sparse or PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (domain != PortableEventDomain.Semantic || _events.Count != 0 || _causal is not null)
            throw new InvalidOperationException("Causal indexing must be enabled before semantic publication.");
        _causal = new(session, mode, reuseDominatedBase, reuseLastCompletion);
        _resolveCausalOrder = RequireOrder;
    }

    private PortableAdmittedOrder RequireOrder(PortableRuntimeEventId id) =>
        TryGetOrder(id, out var order) ? order : throw new InvalidDataException("Unknown committed causal identity.");

    private bool _disableLocalCausalAdvance;
    private bool _disableFusedPredecessorRead;
    private bool _disableGeneralPredecessorReuse;
    private bool _generalContextHead;

    internal void EnableGeneralContextHead()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _generalContextHead = true;
    }

    internal void DisableGeneralPredecessorReuse()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _disableGeneralPredecessorReuse = true;
    }

    internal void DisableFusedPredecessorRead()
    {
        if (_events.Count != 0) throw new InvalidOperationException("Configure before publication.");
        _disableFusedPredecessorRead = true;
    }
    internal void DisableLocalCausalAdvance()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _disableLocalCausalAdvance = true;
    }
    internal long LocalCausalAdvanceHits => _causal?.LocalAdvanceHits ?? 0;

    private bool _disableCausalPlanningFeedback;
    internal void DisableCausalPlanningFeedback()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _disableCausalPlanningFeedback = true;
    }

    internal int VerifiedCausalCount => _causal?.Count ?? 0;
    internal int StoredCausalBases => _causal?.StoredBases ?? 0;
    internal int StoredCausalAffineRuns => _causal?.StoredAffineRuns ?? 0;
    internal long CausalBaseReplacements => _causal?.DominatedBaseReplacements ?? 0;
    internal long CausalLastCompletionReuses => _causal?.LastCompletionReuses ?? 0;
    internal (long Hits, long Misses) CausalCompletionCache =>
        (_causal?.CompletionHits ?? 0, _causal?.CompletionMisses ?? 0);
    internal CausalRelation CompareCausal(PortableRuntimeEventId a, PortableRuntimeEventId b,
        bool useAdmissionOrder = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (_causal ?? throw new InvalidOperationException("Causal verification is disabled."))
            .CompareWellFoundedCommitted(RequireOrder(a), RequireOrder(b), useAdmissionOrder);
    }
    internal PortableRuntimeEventId[] CausalFrontier()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (_causal ?? throw new InvalidOperationException("Causal verification is disabled.")).Frontier();
    }
    private AesGcm? _cipher;
    private ulong _nonceOrdinal;
    private bool _disposed;
    private readonly Dictionary<PortableRuntimeContextId, PortableRuntimeEventId> _creation = new();
    /// <summary>Domain of this publication ledger.</summary>
    public PortableEventDomain Domain => domain;
    internal int PendingCreationCount => _creation.Count;

    internal void RegisterCreation(PortableRuntimeContextId context, PortableRuntimeEventId cause)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (context.Session != session || !TryGetOrder(cause, out _) || _indices.ContainsKey(context.Ordinal))
            throw new InvalidDataException("Invalid creation dependency.");
        _creation.Add(context, cause);
    }

    // Full events are a trusted-host, decrypt-on-demand view. No secret
    // plaintext is retained by the publication ledger or its causal indices.
    private EventView? _eventView;
    /// <summary>Trusted-host full event view, including on-demand secret payload access.</summary>
    public IReadOnlyList<PortablePublishedEvent> Events => _eventView ??= new EventView(this);
    /// <summary>Materialize a public ordered projection with secret payloads omitted.</summary>
    public IReadOnlyList<PortableOrderedEvent> ProjectPublicTimeline()
    {
        var projected = new PortableOrderedEvent[_events.Count];
        for (int i = 0; i < projected.Length; i++)
            projected[i] = MaterializeOrderAt(i);
        return Array.AsReadOnly(projected);
    }

    // Preserve stable exported record identity across repeated projections.
    // The serial ledger keeps this record only once someone requests it.
    private PortableOrderedEvent MaterializeOrderAt(int index)
    {
        var stored = _events[index];
        var order = stored.Materialize();
        if (!stored.IsMaterialized)
            _events[index] = PortableAdmittedOrder.FromProjection(order);
        return order;
    }

    internal int EventCount => _events.Count;
    internal PortableOrderedEvent LastOrder => MaterializeOrderAt(_events.Count - 1);
    // The serial publication owner already has the exact admitted ID.
    // Keep only its two session-relative coordinates, never a payload,
    // a page reference, or a duplicate row per event.
    private ulong _lastContextOrdinal, _lastSequence;
    private bool _disableLastEventIdentity;
    private bool _contextHeadCoordinates = domain == PortableEventDomain.Semantic;
    internal void DisableContextHeadCoordinates()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _contextHeadCoordinates = false;
    }
    internal void DisableLastEventIdentity()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_events.Count != 0) throw new InvalidOperationException("Publication already started.");
        _disableLastEventIdentity = true;
    }

    internal PortableRuntimeEventId LastEventId =>
        _disableLastEventIdentity || _events.Count == 0
            ? _events[_events.Count - 1].Id
            : new(new PortableRuntimeContextId(session, _lastContextOrdinal), _lastSequence);

    private void AppendOrder(PortableAdmittedOrder order, PortableRuntimeEventId id)
    {
        _events.Add(order);
        // Keep the header synchronized with the visible journal prefix,
        // before any later causal append or page sealing.
        if (!_disableLastEventIdentity)
        {
            _lastContextOrdinal = id.Context.Ordinal;
            _lastSequence = id.Sequence;
        }
    }

    // Resolve only an already committed event in this exact session.
    internal PortablePublishedEvent ReadCommitted(PortableRuntimeEventId id)
    {
        if (!TryGetOrder(id, out var order))
            throw new UnauthorizedAccessException("Unknown source event.");
        return Read(checked((int)order.CommitSequence - 1));
    }

    private PortablePublishedEvent Read(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var order = _events[index];
        return order.PublicEvent ?? ReadSecret(index).Open(_cipher!, order.Materialize());
    }

    // Only the exact ledger view can supply a certified public prefix.
    // A caller-owned list (even an immutable-looking one) is copied normally.
    internal static IReadOnlyList<PortablePublishedEvent>? CapturePublicPrefix(
        IReadOnlyList<PortablePublishedEvent> source) =>
        source is EventView view ? view.CapturePublicPrefix() : null;

    private sealed class PublicPrefix(IReadOnlyList<PortableAdmittedOrder> rows)
        : IReadOnlyList<PortablePublishedEvent>
    {
        public int Count => rows.Count;
        public PortablePublishedEvent this[int index] => rows[index].PublicEvent ??
            throw new InvalidDataException("Nonpublic event in public prefix.");
        public IEnumerator<PortablePublishedEvent> GetEnumerator()
        {
            for (int i = 0; i < Count; ++i) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class EventView(PortableEventPublication owner) : IReadOnlyList<PortablePublishedEvent>
    {
        internal IReadOnlyList<PortablePublishedEvent>? CapturePublicPrefix()
        {
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            return owner._secretPages is null ? new PublicPrefix(owner._events.CapturePrefix()) : null;
        }
        public int Count => owner.EventCount;
        public PortablePublishedEvent this[int index] => owner.Read(index);
        public IEnumerator<PortablePublishedEvent> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private PortableEncryptedEventPayload Encrypt(PortablePublishedEvent entry, PortableOrderedEvent order)
    {
        if (_cipher is null)
        {
            Span<byte> key = stackalloc byte[32];
            try
            {
                RandomNumberGenerator.Fill(key);
                _cipher = new AesGcm(key, 16);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        // Consume a nonce even if encryption throws. Retrying a failed
        // publication never reuses a nonce under the same ledger key.
        _nonceOrdinal = checked(_nonceOrdinal + 1);
        return PortableEncryptedEventPayload.Seal(_cipher, entry, order, _nonceOrdinal);
    }

    /// <summary>Retire the ledger key and secret payload backing while preserving public causal metadata.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _causal = null;
        _resolveCausalOrder = null;
        _creation.Clear();
        _cipher?.Dispose();
        _cipher = null;
        // Keep the payload-free causal history available after key retirement.
        _secretPages?.Clear();
        _secretPages = null;
    }

    /// <summary>Commit a lifecycle observation and optional causal dependency.</summary>
    public PortablePublishedEvent Publish(PortableLifecycleEvent value, PortableRuntimeEventId? dependency = null) =>
        Commit(value.Id, value, null, null, dependency);
    /// <summary>Commit an instruction observation and optional causal dependency.</summary>
    public PortablePublishedEvent Publish(PortableRuntimeEvent value, PortableRuntimeEventId? dependency = null) =>
        Commit(value.Id, null, value, null, dependency);
    /// <summary>Commit a fault observation and optional causal dependency.</summary>
    public PortablePublishedEvent Publish(PortableRuntimeFault value, PortableRuntimeEventId? dependency = null) =>
        Commit(value.Id, null, null, value, dependency);

    internal PortablePublishedEvent Publish(PortableObservedScopeEvent value) =>
        Commit(value.Id, null, null, null, null, scope: value);

    internal PortablePublishedEvent PublishScalar(PortableLifecycleEvent value, PortableScalarEventData data,
        PortableEventVisibility visibility = PortableEventVisibility.Public) =>
        Commit(value.Id, value, null, null, null, scalar: data, visibility: visibility);
    internal PortablePublishedEvent PublishScalar(PortableRuntimeEvent value, PortableScalarEventData data,
        PortableEventVisibility visibility = PortableEventVisibility.Public) =>
        Commit(value.Id, null, value, null, null, scalar: data, visibility: visibility);

    internal PortablePublishedEvent Publish(PortableTemporalEffect value,
        PortableEventVisibility visibility = PortableEventVisibility.Public) =>
        Commit(value.Id, null, null, null, null, value, visibility: visibility);

    internal void RequireCapacity(int count = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count < 0 || maxEvents <= 0 || count > maxEvents - _events.Count)
            throw new InvalidOperationException("Publication resource limit reached.");
    }

    private bool _regionalNopPublication;
    internal int PublishedNopSegments { get; private set; }
    internal long PublishedVirtualNops { get; private set; }
    internal int PublishedScalarSegments { get; private set; }
    internal long PublishedVirtualScalarInstructions { get; private set; }
    internal int StoredOrderReferences => _events.StoredReferences;

    // Trusted experimental configuration, before any semantic admission.
    // Sparse and Verify remain independent scalar publication oracles.
    internal void EnableRegionalNopPublication()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (domain != PortableEventDomain.Semantic || _events.Count != 0)
            throw new InvalidOperationException("Configure regional semantic publication before admission.");
        _events.EnableSegments();
        _regionalNopPublication = true;
    }

    // Only the trusted coordinator may supply this already certified NOP
    // extent. This is a storage/admission primitive, not an instruction
    // verifier or authority receipt. The caller must separately prove the
    // live activation, static NOPs, observation boundary and fuel budget.
    // Unsupported configurations fall back without modifying the ledger.
    internal bool TryPublishNopInterval(PortableRuntimeEventId first, ulong firstRound,
        PortableTypedActivationSite activation, int firstPc, int count) =>
        TryPublishLocalInterval(first, firstRound, activation, firstPc, count, default);

    // Nonempty opcode memory is a slice of the identity owner's immutable
    // resident table. The caller has already checked the exact static
    // operation extent and prepared every public scalar result.
    internal bool TryPublishLocalInterval(PortableRuntimeEventId first, ulong firstRound,
        PortableTypedActivationSite activation, int firstPc, int count, ReadOnlyMemory<string> opcodes,
        bool periodic = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_regionalNopPublication || _causal is not { } causal ||
            _disableLocalCausalAdvance || _disableCausalPlanningFeedback ||
            !_contextHeadCoordinates || _eagerOrderProjection || _eagerInstructionEvents ||
            _individualInstructionRows || _secretPages is not null || _creation.ContainsKey(first.Context))
            return false;
        if (count < 2 || count > (periodic ? PortableTemporalCoordinator.AffineCycleQuantum : 256))
            throw new ArgumentOutOfRangeException(nameof(count));
        if (first.Context.Session != session || first.Context.Ordinal == 0)
            throw new InvalidDataException("Foreign virtual instruction interval.");
        RequireCapacity(count);
        if (!_indices.TryGetValue(first.Context.Ordinal, out var index) ||
            first.Sequence < 3)
            return false;
        var previous = new PortableRuntimeEventId(first.Context, (ulong)index.Count);
        if (first.Sequence != checked(previous.Sequence + 1))
            throw new InvalidDataException("Virtual instruction sequence is duplicated or has a gap.");
        int start = _events.Count;
        ulong firstCommit = (ulong)start + 1;
        ulong previousCommit = (ulong)index.Last + 1;
        if (!causal.TryPrepareLocalInterval(first, firstCommit, previous, previousCommit, count))
            return false;
        ulong logical = checked(index.CommittedLogicalTime + 1);
        var segment = new PortableDeferredInstructionSegment(start, count, first, logical, firstRound,
            activation, firstPc, opcodes, periodic);
        bool nop = opcodes.IsEmpty;
        int nextSegments = checked((nop ? PublishedNopSegments : PublishedScalarSegments) + 1);
        long nextVirtual = checked((nop ? PublishedVirtualNops : PublishedVirtualScalarInstructions) + count);
        // Close the scalar page even when the interval starts in its
        // interior. No later scalar append may reuse that sealed page.
        SealInstructionPage();
        _instructionPage = null;
        _instructionPageStart = -1;
        _lastAffinePage = null;
        _suggestedInstructionPeriod = 0;
        _events.AddSegment(segment);
        index.AppendContiguous(start, count);
        index.CommittedLogicalTime = segment.LogicalTime(count - 1);
        if (!_disableLastEventIdentity)
        {
            _lastContextOrdinal = first.Context.Ordinal;
            _lastSequence = segment.Id(count - 1).Sequence;
        }
        causal.AppendLocalInterval(first, firstCommit, previous, previousCommit, count);
        if (nop)
        {
            PublishedNopSegments = nextSegments;
            PublishedVirtualNops = nextVirtual;
        }
        else
        {
            PublishedScalarSegments = nextSegments;
            PublishedVirtualScalarInstructions = nextVirtual;
        }
        return true;
    }

    // Only the coordinator's already-admitted public instruction path may
    // use this entrypoint. First-context creation, explicit policy edges
    // and eager differential mode use the ordinary semantic admission path.
    internal PortableCausalContinuation PublishTypedInstruction(PortableRuntimeEventId id, ulong round,
        PortableTypedEventData typed, IReadOnlyList<PortableRuntimeEventId> dependencies)
    {
        if (typed.Instruction is not { } site || site.InstructionOrdinal < 0 ||
            site.Activation != typed.Activation || typed.Callee is not null)
            throw new InvalidDataException("Invalid typed instruction metadata.");
        if (_eagerOrderProjection || _eagerInstructionEvents ||
            !ReferenceEquals(dependencies, Array.Empty<PortableRuntimeEventId>()) ||
            _creation.ContainsKey(id.Context))
        {
            Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.TypedInstruction,
                round, (ulong)site.InstructionOrdinal, dependencies, typed.Activation.ActivationOrdinal,
                Typed: typed));
            // Creation, explicit edges and eager publication do not issue
            // a local-only certificate. Retain the ordinary planning path.
            return _disableCausalPlanningFeedback ? PortableCausalContinuation.Unavailable :
                _causal?.LocalContinuationBoundary ?? PortableCausalContinuation.Unavailable;
        }
        using var publicationProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Publish);
        RequireCapacity();
        if (domain != PortableEventDomain.Semantic || id.Context.Session != session || id.Context.Ordinal == 0)
            throw new InvalidDataException("Invalid deferred instruction identity or domain.");
        PortableContextEventIndex? index;
        PortableAdmittedOrder last = default;
        PortableRuntimeEventId previousId;
        ulong logical;
        bool useHead = _contextHeadCoordinates;
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PublicationCausality))
        {
            _indices.TryGetValue(id.Context.Ordinal, out index);
            ulong previousLogical = 0;
            previousId = default;
            if (useHead)
            {
                if (index is not null)
                {
                    previousId = new(id.Context, (ulong)index.Count);
                    previousLogical = index.CommittedLogicalTime;
                }
            }
            else
            {
                last = index is null ? default : _events[index.Last];
                if (last.IsPresent)
                {
                    if (_disableFusedPredecessorRead)
                        previousId = last.Id;
                    else
                        last.ReadIdentityAndLogicalTime(out previousId, out previousLogical);
                }
            }
            if (id.Sequence != checked(previousId.Sequence + 1))
                throw new InvalidDataException("Event sequence is duplicated or has a gap.");
            if (!useHead && _disableFusedPredecessorRead && last.IsPresent) previousLogical = last.LogicalTime;
            logical = checked(previousLogical + 1);
        }
        PortableAdmittedOrder order;
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PublicationProjection))
            order = PrepareInstructionRow(id, logical, round, typed);
        var causal = _causal;
        // Only this canonical empty-edge deferred instruction path may
        // issue the local advance. No guessed metadata or scheduler hint
        // participates in the causal proof.
        bool localAdvance = !_disableLocalCausalAdvance && causal is not null &&
            index is not null && causal.TryPrepareLocalAdvance(id, (ulong)_events.Count + 1,
                previousId, useHead ? (ulong)index.Last + 1 : last.CommitSequence);
        // Verify, Sparse and new causal bases still reconstruct the
        // exact predecessor for the original independent causal checks.
        if (useHead && causal is not null && !localAdvance && index is not null)
            last = _events[index.Last];
        var causalRow = causal is null || localAdvance ? default :
            causal.Prepare(order, last, default, _resolveCausalOrder!);
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PublicationStorage))
        {
            int position = _events.Count;
            if (index is null)
            {
                index = new PortableContextEventIndex();
                _indices.Add(id.Context.Ordinal, index);
            }
            index.Append(position);
            AppendOrder(order, id);
            if (useHead) index.CommittedLogicalTime = logical;
            if (!_individualInstructionRows)
                _instructionPage!.MarkCommitted(position & PortableDeferredInstructionPage.Mask);
            if (localAdvance) causal!.AppendLocalAdvance(id, (ulong)position + 1, previousId);
            else causal?.Append(causalRow, order, last);
            if ((position & PortableDeferredInstructionPage.Mask) == PortableDeferredInstructionPage.Mask)
                SealInstructionPage();
        }
        return _disableCausalPlanningFeedback || causal is null
            ? PortableCausalContinuation.Unavailable : localAdvance
                ? PortableCausalContinuation.StableLocalBase : causal.ClassifyLocalContinuation(causalRow, last);
    }

    private PortablePublishedEvent Commit(PortableRuntimeEventId id, PortableLifecycleEvent? lifecycle,
        PortableRuntimeEvent? instruction, PortableRuntimeFault? fault, PortableRuntimeEventId? dependency,
        PortableTemporalEffect? effect = null, PortableScalarEventData? scalar = null,
        PortableObservedScopeEvent? scope = null, PortableEventVisibility visibility = PortableEventVisibility.Public)
    {
        using var publicationProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Publish);
        RequireCapacity();
        if (visibility is not (PortableEventVisibility.Public or PortableEventVisibility.Secret))
            throw new InvalidDataException("Unknown event visibility.");
        if (domain == PortableEventDomain.Semantic && (fault is not null || scope is not null || effect is null && scalar is null))
            throw new InvalidDataException("Diagnostic observations require explicit semantic mediation.");
        if (domain == PortableEventDomain.Diagnostic && (effect is not null || scalar is not null))
            throw new InvalidDataException("Semantic events cannot enter a diagnostic ledger.");
        if (id.Context.Session != session || (id.Context.Ordinal == 0 && effect is null))
            throw new InvalidDataException("Event belongs to another session or invalid context.");
        if (effect is null)
        {
            var activation = lifecycle?.Activation ?? instruction?.Activation ?? scope?.Activation ?? fault!.Value.Activation;
            var instance = lifecycle?.Instance ?? instruction?.Instance ?? scope?.Instance ?? fault!.Value.Instance;
            if (activation.Context != id.Context || activation.Ordinal == 0 ||
                instance.Session != session || instance.Ordinal == 0)
                throw new InvalidDataException("Event identity domains disagree.");
        }
        ulong logical;
        PortableContextEventIndex? index;
        PortableAdmittedOrder last;
        var causal = _causal;
        PortableAdmittedOrder latestDependency = default;
        bool distinctEffectEdges = true;
        bool normalizedCreationEdges = false;
        bool admittedCreation = false;
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PublicationCausality))
        {
        _indices.TryGetValue(id.Context.Ordinal, out index);
        last = index is null ? default : _events[index.Last];
        PortableRuntimeEventId previousId = default;
        ulong previousLogical = 0;
        bool reusePrevious = !_disableGeneralPredecessorReuse && last.IsPresent;
        if (reusePrevious)
        {
            // The context index owns the exact dense sequence and committed
            // logical coordinate. Retain the order handle for explicit edges
            // and independent causal seed selection, not for decoding them.
            if (_generalContextHead && _contextHeadCoordinates && index is not null)
            {
                previousId = new(id.Context, (ulong)index.Count);
                previousLogical = index.CommittedLogicalTime;
            }
            else last.ReadIdentityAndLogicalTime(out previousId, out previousLogical);
        }
        if (id.Sequence != checked((reusePrevious ? previousId.Sequence : last.IsPresent ? last.Id.Sequence : 0) + 1))
            throw new InvalidDataException("Event sequence is duplicated or has a gap.");
        logical = reusePrevious ? previousLogical : last.IsPresent ? last.LogicalTime : 0;
        if (!last.IsPresent && _creation.TryGetValue(id.Context, out var creation))
        {
            admittedCreation = true;
            if (effect is not null)
            {
                // Creation normalization owns its result and already proves
                // stable distinctness. Do not snapshot or hash it a second time.
                var edges = effect.Dependencies;
                var normalized = ReferenceEquals(edges, Array.Empty<PortableRuntimeEventId>())
                    ? FreezeSingle(creation, LocalSession)
                    : FreezeDependencies(edges.Append(creation).Distinct().ToArray(), LocalSession);
                effect = effect with { Dependencies = normalized };
                normalizedCreationEdges = true;
            }
            else if (dependency is null || dependency == creation) dependency = creation;
            else throw new InvalidDataException("First lifecycle event must include creation dependency.");
        }
        if (dependency is { } predecessor)
        {
            PortableAdmittedOrder cause;
            bool samePrevious = last.IsPresent &&
                (reusePrevious ? previousId : last.Id) == predecessor;
            if (samePrevious) cause = last;
            else if (!TryGetOrder(predecessor, out cause))
                throw new InvalidDataException("Dependency has not committed.");
            // The local predecessor's exact logical coordinate is already
            // included. Still retain its explicit edge and causal seed.
            if (!reusePrevious || !samePrevious)
                logical = Math.Max(logical, cause.LogicalTime);
            if (causal is not null) latestDependency = cause;
        }
        // A canonical empty array cannot contain mutable dependency data.
        // Reuse the immutable effect itself in this common case. Do not
        // trust an arbitrary caller-owned collection merely because it
        // currently reports Count == 0 or implements IReadOnlyList.
        if (effect is not null && !normalizedCreationEdges &&
            !ReferenceEquals(effect.Dependencies, Array.Empty<PortableRuntimeEventId>()))
        {
            var dependencies = FreezeDependencies(effect.Dependencies, LocalSession);
            if (!ReferenceEquals(dependencies, effect.Dependencies))
                effect = effect with { Dependencies = dependencies };
        }
        if (effect is not null)
        {
            var edges = effect.Dependencies;
            // Prove distinctness during the mandatory identity walk. Only
            // the ledger-owned frozen list may subsequently be shared.
            // Two edges need only one exact comparison, not hash-table
            // initialization and clearing. Creation edges are already distinct.
            bool checkDistinct = dependency is null && !normalizedCreationEdges;
            if (checkDistinct && edges.Count == 2)
                distinctEffectEdges = edges[0] != edges[1];
            HashSet<PortableRuntimeEventId>? seen = checkDistinct && edges.Count > 2
                ? edges.Count <= 1024 ? (_projectionSeen ??= new()) : new()
                : null;
            try
            {
                for (int i = 0; i < edges.Count; ++i)
                {
                    var edge = edges[i];
                    PortableAdmittedOrder cause;
                    bool samePrevious = last.IsPresent &&
                        (reusePrevious ? previousId : last.Id) == edge;
                    if (samePrevious) cause = last;
                    else if (!TryGetOrder(edge, out cause))
                        throw new InvalidDataException("Effect dependency has not committed.");
                    if (!reusePrevious || !samePrevious)
                        logical = Math.Max(logical, cause.LogicalTime);
                    if (causal is not null && (!latestDependency.IsPresent ||
                        cause.CommitSequence > latestDependency.CommitSequence))
                        latestDependency = cause;
                    if (seen is not null && distinctEffectEdges && !seen.Add(edge))
                        distinctEffectEdges = false;
                }
            }
            finally
            {
                // In particular, never contaminate the next admission
                // after a failed validation halfway through an edge list.
                seen?.Clear();
            }
        }
        }
        PortablePublishedEvent entry;
        PortableAdmittedOrder order;
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PublicationProjection))
        {
        entry = new PortablePublishedEvent((ulong)_events.Count + 1, checked(logical + 1),
            id, lifecycle, instruction, fault, dependency, effect, domain, scalar, scope) { Visibility = visibility };
        // A committed effect's dependency list is now immutable and
        // distinctness was proven during admission. Share it directly;
        // duplicates or separate predecessors need stable distinct projection.
        bool direct = dependency is null && distinctEffectEdges;
        order = direct && visibility == PortableEventVisibility.Public && !_eagerOrderProjection
            ? PortableAdmittedOrder.FromPublic(entry)
            : PortableAdmittedOrder.FromProjection(direct
                ? new PortableOrderedEvent(entry.CommitSequence, entry.LogicalTime, entry.Id, visibility,
                    effect?.Dependencies ?? Array.Empty<PortableRuntimeEventId>(),
                    visibility == PortableEventVisibility.Public ? entry : null)
                : entry.ProjectPublic());
        }
        // Only the already-public structural graph is passed to the shadow.
        // Do not open encrypted payloads or export a new causal observation API.
        var causalRow = causal is null ? default : causal.Prepare(order, last, latestDependency, _resolveCausalOrder!);
        PortableEncryptedEventPayload? secret;
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PublicationEncryption))
            secret = visibility == PortableEventVisibility.Secret ? Encrypt(entry, order.Materialize()) : null;
        // Encryption and validation complete before the structural event
        // becomes visible. The serial coordinator owns publication order.
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.PublicationStorage))
        {
            int position = _events.Count;
            if (index is null)
            {
                index = new PortableContextEventIndex();
                _indices.Add(id.Context.Ordinal, index);
            }
            index.Append(position);
            if (secret is not null) StoreSecret(position, secret);
            AppendOrder(order, id);
            if (_contextHeadCoordinates) index.CommittedLogicalTime = entry.LogicalTime;
            causal?.Append(causalRow, order, last);
            // Once the first event commits, the creation edge lives in the
            // immutable journal. Failed admission must retain the pending edge.
            if (admittedCreation) _creation.Remove(id.Context);
        }
        return entry;
    }
}
