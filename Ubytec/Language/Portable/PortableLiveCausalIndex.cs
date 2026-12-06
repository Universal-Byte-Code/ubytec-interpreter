namespace Ubytec.Language.Portable;

// Trusted, opt-in shadow of the finite, well-founded committed occurrence
// graph of PortableEventPublication. Not a general temporal topology engine:
// commit positions are realization ranks, not universal temporal coordinates.
// No payloads, guest authority, persistence, or scheduling decisions enter
// this index. The trusted adapter can use conservative post-commit evidence
// to select an already admissible local planning specialization.
// Sparse vectors remain an independent oracle during integration.
internal enum PortableLiveCausalMode { Disabled, Sparse, Adaptive, Verify }

// Neither StableLocalBase nor Boundary is a proof of future independence.
// It describes the just-admitted occurrence, not a permission to execute.
internal enum PortableCausalContinuation : byte { Unavailable, StableLocalBase, Boundary }

internal sealed class PortableLiveCausalIndex(Guid session, PortableLiveCausalMode mode,
    bool reuseDominatedBase = true, bool reuseLastCompletion = true)
{
    internal readonly record struct Surface(PortableCompositeCausalBoundary? Symbolic, PortableCausalBoundary? Radix,
        PortableHierarchicalCausalBoundary? Hierarchy = null)
    {
        internal bool IsEmpty => Symbolic is null && Radix is null && Hierarchy is null;
        internal ulong Counter(ulong dimension) => Hierarchy is { } hierarchy ? hierarchy.Counter(dimension) :
            Symbolic is { } symbolic ? symbolic.Counter(dimension) : Radix?.Counter(dimension) ?? 0;
        internal PortableCausalBoundary ToRadix(Guid session) => Hierarchy is { } hierarchy ? hierarchy.ToRadix() :
            Symbolic is { } symbolic ? symbolic.ToRadix() : Radix ?? PortableCausalBoundary.Empty(session);
        private PortableHierarchicalCausalBoundary ToHierarchy(Guid session, PortableCausalTopologyMemo? memo) =>
            Hierarchy ?? (Symbolic is { } symbolic
                ? PortableHierarchicalCausalBoundary.Empty(session, memo).JoinComposite(symbolic)
                : PortableHierarchicalCausalBoundary.Empty(session, memo).JoinRadix(Radix ?? PortableCausalBoundary.Empty(session)));
        internal Surface Join(Surface other, Guid session, PortableCausalTopologyMemo? memo = null)
        {
            if (IsEmpty) return other;
            if (other.IsEmpty) return this;
            if (Symbolic is { } a && other.Symbolic is { } b && a.TryJoin(b) is { } joined)
                return new(joined, null);
            if (Radix is { } left && other.Radix is { } right)
                return new(null, left.Join(right));
            // Preserve incompatible lattices as sealed symbolic blocks.
            // Never expand a sparse progression just because the active
            // composite has exceeded its representation budget.
            if (Hierarchy is null && other.Hierarchy is not null) return other.Join(this, session, memo);
            var hierarchy = ToHierarchy(session, memo);
            if (other.Symbolic is { } block) hierarchy = hierarchy.JoinComposite(block);
            else if (other.Radix is { } radix) hierarchy = hierarchy.JoinRadix(radix);
            else hierarchy = hierarchy.JoinHierarchy(other.Hierarchy!);
            return new(null, null, hierarchy);
        }

        // Materialize the source row's implicit local coordinate only at
        // a cross-context join (or an explicit verification boundary).
        internal Surface Include(PortableRuntimeEventId id, PortableCausalTopologyMemo? memo = null)
        {
            ulong known = Counter(id.Context.Ordinal);
            if (known > id.Sequence)
                throw new InvalidDataException("Causal base contains a future local event.");
            if (known == id.Sequence) return this;
            var point = PortableSymbolicCausalBoundary.Create(id.Context.Session, 1, 0,
                [new(id.Context.Ordinal, (UInt128)id.Context.Ordinal + 1, id.Sequence)]);
            return Join(new(new PortableCompositeCausalBoundary(point), null), id.Context.Session, memo);
        }
    }

    // A chain of fresh, increasing context identities can carry its
    // entire exact history as a finite arithmetic progression of unit
    // counters. Prefix length is derived from the admitted context identity.
    internal readonly record struct AffinePrefix(ulong First, ulong Step, ulong Length)
    {
        internal ulong Last => PortableAffineMath.AdvanceChecked(First, Step, checked(Length - 1));
        internal ulong Counter(ulong dimension) =>
            dimension >= First && dimension <= Last &&
            PortableAffineMath.TryNormalize(First, Step, dimension, out _) ? 1UL : 0UL;
        internal AffinePrefix? Extend(ulong dimension)
        {
            ulong last = Last;
            if (dimension <= last) return null;
            ulong step = dimension - last;
            return Length == 1 || Step == step ? new(First, step, checked(Length + 1)) : null;
        }
        internal Surface ToSurface(Guid session)
        {
            ulong residue = First % Step;
            UInt128 start = (First - residue) / Step;
            var part = PortableSymbolicCausalBoundary.Create(session, Step, residue,
                [new(start, start + Length, 1)]);
            return new(new PortableCompositeCausalBoundary(part), null);
        }
    }

    // State is an immutable causal base. The row identity supplies its
    // exact local counter; local-only advances share the base verbatim.
    // Affine is an alternate COMPLETE surface, not an additional edge.
    // A nonzero sequence certifies that the entire base equals the exact
    // completion of one admitted event in this session. A mixed base has
    // no such certificate. These two cells live only with base changes.
    internal readonly record struct BaseOrigin(ulong Dimension, ulong Sequence)
    {
        internal static BaseOrigin Of(PortableRuntimeEventId id) => new(id.Context.Ordinal, id.Sequence);
    }

    // A certified base is exactly the completion of its origin. On that
    // dimension its counter is therefore the admitted sequence, not merely
    // a lower bound. Empty and mixed bases keep the ordinary surface path.
    private static ulong BaseCounter(in Surface state, BaseOrigin origin, ulong dimension) =>
        origin.Sequence != 0 && origin.Dimension == dimension ? origin.Sequence : state.Counter(dimension);

    internal readonly record struct Row(PortableRuntimeEventId Id, Surface State, PortableVectorClock? Oracle,
        bool BaseChanged = false, AffinePrefix? Affine = null, BaseOrigin Origin = default)
    {
        internal ulong Counter(ulong dimension) => dimension == Id.Context.Ordinal
            ? Id.Sequence : Affine is { } prefix ? prefix.Counter(dimension) : BaseCounter(State, Origin, dimension);
        internal Surface Complete(PortableCausalTopologyMemo? memo = null) =>
            Affine is { } prefix ? prefix.ToSurface(Id.Context.Session) : State.Include(Id, memo);
    }
    // Session-local geometry cache. No causal values or identities are
    // shared through it; bounded eviction never invalidates existing plans.
    private readonly PortableCausalTopologyMemo? topologyMemo =
        mode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify ? new(64) : null;
    // A materialized committed source is immutable. Reuse it across
    // consumers without retaining a second event-indexed history. This
    // direct-mapped cache has exact identity checks on every hit.
    private const int CompletionCacheSlots = 64;
    private readonly record struct Completion(PortableRuntimeEventId Id, Surface State);
    private Completion[]? completions;
    private int lastCompletionSlot;
    internal long LastCompletionReuses { get; private set; }
    internal long CompletionHits { get; private set; }
    internal long CompletionMisses { get; private set; }

    private Surface CompleteCommitted(Row row)
    {
        if (row.Id.Context.Session != session || row.Id.Sequence == 0)
            throw new InvalidDataException("Invalid causal completion identity.");
        var cache = completions ??= new Completion[CompletionCacheSlots];
        ulong hash = unchecked(row.Id.Context.Ordinal * 11400714819323198485UL ^
            row.Id.Sequence * 14029467366897019727UL);
        int slot = (int)((hash ^ (hash >> 32)) & (CompletionCacheSlots - 1));
        ref var entry = ref cache[slot];
        lastCompletionSlot = slot;
        if (entry.Id == row.Id)
        {
            CompletionHits++;
            return entry.State;
        }
        CompletionMisses++;
        var result = row.Complete(topologyMemo);
        entry = new(row.Id, result);
        return result;
    }

    private readonly bool useSurface = mode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify;
    private readonly bool useOracle = mode is PortableLiveCausalMode.Sparse or PortableLiveCausalMode.Verify;
    // The local coordinate is an affine function of the admitted local
    // sequence. Store only discontinuities of the external causal base.
    // A context with no external knowledge needs no history entry at all.
    private readonly record struct Change(ulong Sequence, Surface State, BaseOrigin Origin);
    private struct BaseHistory(Change first)
    {
        private readonly Change initial = first;
        private List<Change>? tail;
        internal Change At(ulong sequence)
        {
            if (sequence < initial.Sequence) return default;
            if (tail is null) return initial;
            if (sequence >= tail[^1].Sequence) return tail[^1];
            int lo = 0, hi = tail.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (tail[mid].Sequence <= sequence) lo = mid + 1;
                else hi = mid;
            }
            return lo == 0 ? initial : tail[lo - 1];
        }
        internal void Append(Change change)
        {
            if (change.Sequence <= (tail is null ? initial.Sequence : tail[^1].Sequence))
                throw new InvalidDataException("Nonmonotonic causal base change.");
            (tail ??= []).Add(change);
        }
    }

    private Dictionary<ulong, BaseHistory>? histories;

    internal PortableCausalContinuation LocalContinuationBoundary => useSurface
        ? PortableCausalContinuation.Boundary : PortableCausalContinuation.Unavailable;

    // Called only after Append succeeds. No new lookup, allocation, join or
    // frontier walk: the surface admission already computed this evidence.
    internal PortableCausalContinuation ClassifyLocalContinuation(Row row, PortableAdmittedOrder previous)
    {
        if (!useSurface) return PortableCausalContinuation.Unavailable;
        return previous.IsPresent && row.Id.Context == previous.Id.Context &&
            row.Affine is null && !row.BaseChanged
            ? PortableCausalContinuation.StableLocalBase : PortableCausalContinuation.Boundary;
    }

    // Index by actual identity geometry, not adjacency in global commit
    // order. Every stored progression member was explicitly admitted.
    // Roots are excluded from the directory; a root may seed many branches.
    // Bound the number of stride probes, not events or individuals:
    // unsupported new strides use the exact general representation.
    private const int AffineStrideBudget = 16;
    private readonly Dictionary<ulong, Dictionary<ulong, SortedList<ulong, AffinePrefix>>> affineFamilies = [];
    internal int StoredAffineRuns { get; private set; }

    private AffinePrefix? FindAffine(PortableAdmittedOrder order)
    {
        if (order.Id.Sequence != 1) return null;
        ulong dimension = order.Id.Context.Ordinal;
        foreach (var (step, residues) in affineFamilies)
        {
            if (!residues.TryGetValue(dimension % step, out var runs)) continue;
            var keys = runs.Keys;
            int lo = 0, hi = keys.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (keys[mid] <= dimension) lo = mid + 1;
                else hi = mid;
            }
            if (lo == 0) continue;
            var run = runs.Values[lo - 1];
            if (dimension > run.Last) continue;
            // Each coordinate in this range with matching residue is an
            // actual committed member; no gap, approximation or alias.
            return run with { Length = checked((dimension - run.First) / step + 1) };
        }
        return null;
    }

    private AffinePrefix? TryAffine(PortableAdmittedOrder order, PortableAdmittedOrder latest)
    {
        // A predecessor covering all other edges must be at least as
        // recent in the admitted topological order as any of those edges.
        if (order.Id.Sequence != 1 || !latest.IsPresent || latest.Id.Sequence != 1) return null;
        var parent = Resolve(latest);
        AffinePrefix prefix;
        if (parent.Affine is { } existing) prefix = existing;
        else if (parent.State.IsEmpty) prefix = new(parent.Id.Context.Ordinal, 1, 1);
        else return null;
        if (prefix.Extend(order.Id.Context.Ordinal) is not { } next) return null;
        if (!affineFamilies.ContainsKey(next.Step) && affineFamilies.Count >= AffineStrideBudget)
            return null;
        // Exact proof of the complete incoming union. Independent branches
        // and any unexpected counter use the general causal representation.
        // All edge identities were validated by the owning publication
        // ledger. Coverage can use the identities without resolving rows.
        for (int i = 0; i < order.Dependencies.Count; ++i)
        {
            var edge = order.Dependencies[i];
            if (prefix.Counter(edge.Context.Ordinal) < edge.Sequence) return null;
        }
        return next;
    }

    private void AppendAffine(AffinePrefix prefix)
    {
        if (!affineFamilies.TryGetValue(prefix.Step, out var residues))
            affineFamilies.Add(prefix.Step, residues = []);
        ulong residue = prefix.First % prefix.Step;
        if (!residues.TryGetValue(residue, out var runs))
            residues.Add(residue, runs = new());
        ulong firstMember = checked(prefix.First + prefix.Step);
        if (runs.TryGetValue(firstMember, out var existing))
        {
            if (existing.Length + 1 != prefix.Length)
                throw new InvalidDataException("Nonmonotonic affine causal extension.");
            runs[firstMember] = prefix;
            return;
        }
        if (prefix.Length != 2) throw new InvalidDataException("Missing affine causal prefix.");
        // Fresh admitted identities prohibit overlapping stored members,
        // even if distinct progressions share a root or spatial envelope.
        runs.Add(firstMember, prefix);
        StoredAffineRuns++;
    }
    // Keep an independent event-indexed sparse oracle in Sparse/Verify.
    // Adaptive itself never allocates a per-event causal row.
    private readonly List<(PortableRuntimeEventId Id, PortableVectorClock Clock)>? oracles =
        mode is PortableLiveCausalMode.Sparse or PortableLiveCausalMode.Verify ? [] : null;
    private readonly PortableCausalFrontier frontier = new(session);
    private int committedCount;
    internal int Count => committedCount;
    internal int StoredBases { get; private set; }
    internal PortableRuntimeEventId[] Frontier() => frontier.Snapshot();

    private void ValidateOrder(PortableAdmittedOrder order)
    {
        if (order.Id.Context.Session != session || order.CommitSequence == 0 ||
            order.CommitSequence > (ulong)committedCount || order.Id.Sequence == 0)
            throw new InvalidDataException("Unknown live causal predecessor.");
    }

    private Row Resolve(PortableAdmittedOrder order)
    {
        ValidateOrder(order);
        return ResolveValidated(order);
    }

    private Row ResolveValidated(PortableAdmittedOrder order)
    {
        // The owner supplies only exact committed orders from its existing
        // identity index; do not duplicate that index in Adaptive.
        PortableVectorClock? oracle = null;
        if (oracles is not null)
        {
            var stored = oracles[checked((int)order.CommitSequence - 1)];
            if (stored.Id != order.Id) throw new InvalidDataException("Live causal identity disagrees with ledger.");
            oracle = stored.Clock;
        }
        Change basis = default;
        if (histories is not null && histories.TryGetValue(order.Id.Context.Ordinal, out var history))
            basis = history.At(order.Id.Sequence);
        return new(order.Id, basis.State, oracle, Affine: useSurface ? FindAffine(order) : null,
            Origin: basis.Origin);
    }

    internal long DominatedBaseReplacements { get; private set; }

    // Fan-out often requests the identical committed source repeatedly.
    // Probe the last materialized cache slot directly, before resolving a
    // history row or hashing the identity again. Only the exact admitted
    // source identity and a same-lane origin (or an empty base) authorize
    // replacement. Other origins and cache misses take the general path.
    private bool TryReuseLastCompletion(ref Surface state, ref BaseOrigin origin, PortableRuntimeEventId source)
    {
        if (!reuseDominatedBase || !reuseLastCompletion || completions is null) return false;
        ref var entry = ref completions[lastCompletionSlot];
        if (entry.Id != source) return false;
        bool empty = state.IsEmpty;
        if (!empty && (origin.Sequence == 0 || origin.Dimension != source.Context.Ordinal ||
            origin.Sequence > source.Sequence)) return false;
        state = entry.State;
        origin = BaseOrigin.Of(source);
        CompletionHits++;
        LastCompletionReuses++;
        if (!empty) DominatedBaseReplacements++;
        return true;
    }

    private void MergeSource(ref Surface state, ref BaseOrigin origin, Row source)
    {
        if (reuseDominatedBase)
        {
            // Coverage of an admitted event entails coverage of its whole
            // causal past. Identity + exact local counter is sufficient;
            // neither commit recency nor equal geometry is a proof.
            bool empty = state.IsEmpty;
            if (empty || (origin.Sequence != 0 && source.Counter(origin.Dimension) >= origin.Sequence))
            {
                state = CompleteCommitted(source);
                origin = BaseOrigin.Of(source.Id);
                if (!empty) DominatedBaseReplacements++;
                return;
            }
        }
        state = state.Join(CompleteCommitted(source), session, topologyMemo);
        origin = default;
    }

    // The local-only typed admission owns an exact empty incoming edge
    // list and has already checked the previous event identity. At sequence
    // >= 3 the predecessor cannot be a fresh affine prefix (those exist
    // only at sequence 1); sequence 2 has already normalized such a base.
    // No new base change is possible. Keep the sparse/Verify path independent.
    internal bool TryPrepareLocalAdvance(PortableRuntimeEventId id,
        ulong commitSequence, PortableRuntimeEventId previous, ulong previousCommitSequence)
    {
        if (mode != PortableLiveCausalMode.Adaptive || id.Sequence < 3) return false;
        if (id.Context.Session != session || commitSequence != (ulong)committedCount + 1 ||
            previous.Context != id.Context || previous.Sequence != id.Sequence - 1 ||
            previousCommitSequence == 0 || previousCommitSequence > (ulong)committedCount)
            throw new InvalidDataException("Invalid local causal advance.");
        return true;
    }

    internal long LocalAdvanceHits { get; private set; }

    internal void AppendLocalAdvance(PortableRuntimeEventId id, ulong commitSequence,
        PortableRuntimeEventId previous)
    {
        if (mode != PortableLiveCausalMode.Adaptive || id.Sequence < 3 ||
            commitSequence != (ulong)committedCount + 1)
            throw new InvalidDataException("Invalid local causal append.");
        frontier.AdvanceAdmitted(id, previous, Array.Empty<PortableRuntimeEventId>());
        // ResolveValidated will recover the unchanged base from its
        // existing change history; no per-event causal record is needed.
        committedCount++;
        LocalAdvanceHits++;
    }

    // R4d: only Adaptive can skip the independent per-event oracle.
    // The publication owner must prove an exact committed predecessor,
    // a contiguous global and local interval, and canonical empty edges
    // throughout. The local base after sequence two is already normalized.
    internal bool TryPrepareLocalInterval(PortableRuntimeEventId first,
        ulong firstCommit, PortableRuntimeEventId previous, ulong previousCommit, int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (!TryPrepareLocalAdvance(first, firstCommit, previous, previousCommit))
            return false;
        _ = checked(committedCount + count);
        _ = checked(first.Sequence + (ulong)(count - 1));
        _ = checked(LocalAdvanceHits + count);
        return true;
    }

    internal void AppendLocalInterval(PortableRuntimeEventId first,
        ulong firstCommit, PortableRuntimeEventId previous, ulong previousCommit, int count)
    {
        if (!TryPrepareLocalInterval(first, firstCommit, previous, previousCommit, count))
            throw new InvalidOperationException("Local causal interval requires the adaptive normalized base.");
        int next = checked(committedCount + count);
        long hits = checked(LocalAdvanceHits + count);
        frontier.AdvanceAdmittedLocalInterval(first, previous, count);
        committedCount = next;
        LocalAdvanceHits = hits;
    }

    internal Row Prepare(PortableAdmittedOrder order, PortableAdmittedOrder previous,
        PortableAdmittedOrder latest, Func<PortableRuntimeEventId, PortableAdmittedOrder> resolve)
    {
        if (order.Id.Context.Session != session || order.CommitSequence != (ulong)committedCount + 1)
            throw new InvalidDataException("Live causal order disagrees with ledger.");
        ulong dimension = order.Id.Context.Ordinal;
        if (order.Id.Sequence == 0 ||
            (!previous.IsPresent ? 0UL : previous.Id.Sequence) != order.Id.Sequence - 1 ||
            (previous.IsPresent && previous.Id.Context != order.Id.Context))
            throw new InvalidDataException("Live causal predecessor sequence mismatch.");
        Row local = !previous.IsPresent ? default : Resolve(previous);
        // A later event in a previously fresh affine context inherits
        // its original complete prefix as a normal immutable base. Store
        // that transition even if there is no new external dependency.
        bool baseChanged = useSurface && local.Affine is not null;
        Surface state = useSurface ? baseChanged ? CompleteCommitted(local) : local.State : default;
        BaseOrigin origin = reuseDominatedBase && useSurface
            ? baseChanged ? BaseOrigin.Of(local.Id) : local.Origin : default;
        // The publication owner selects the latest explicit predecessor
        // while validating edges and computing logical time. No second
        // ledger scan is needed. Commit order alone never proves coverage.
        if ((!latest.IsPresent) != (order.Dependencies.Count == 0) ||
            (latest.IsPresent && (latest.Id.Context.Session != session ||
                latest.CommitSequence == 0 || latest.CommitSequence >= order.CommitSequence)))
            throw new InvalidDataException("Invalid admitted causal seed.");
        AffinePrefix? affine = useSurface ? TryAffine(order, latest) : null;
        PortableVectorClock? oracle = useOracle ? local.Oracle ?? PortableVectorClock.Empty(session) : null;
        if (useSurface && affine is null && order.Dependencies.Count > 1 &&
            latest.IsPresent && latest.Id.Context != order.Id.Context &&
            BaseCounter(state, origin, latest.Id.Context.Ordinal) < latest.Id.Sequence)
        {
            if (!TryReuseLastCompletion(ref state, ref origin, latest.Id))
                MergeSource(ref state, ref origin, Resolve(latest));
            baseChanged = true;
        }
        // Adaptive does not even resolve an already-covered edge's row.
        // Verify independently joins ALL sparse predecessors in original
        // order. No edge is deleted from the ledger or the frontier.
        if (useOracle || (useSurface && affine is null))
            for (int i = 0; i < order.Dependencies.Count; ++i)
            {
                var edge = order.Dependencies[i];
                bool merge = useSurface && affine is null && edge.Context != order.Id.Context &&
                    BaseCounter(state, origin, edge.Context.Ordinal) < edge.Sequence;
                if (!merge && !useOracle) continue;
                // In Adaptive the admitted edge plus exact cached completion
                // is sufficient. Verify must still resolve and join its
                // independent sparse predecessor, even on a surface hit.
                if (merge && !useOracle && TryReuseLastCompletion(ref state, ref origin, edge))
                {
                    baseChanged = true;
                    continue;
                }
                // The exact immediately previous local row was already
                // resolved. Reuse it for explicit local edges, including in
                // the independent sparse join; older local edges still resolve.
                var row = previous.IsPresent && previous.Id == edge ? local :
                    Resolve(latest.IsPresent && latest.Id == edge ? latest : resolve(edge));
                if (useOracle) oracle = oracle!.Join(row.Oracle!);
                if (merge)
                {
                    if (!useOracle || !TryReuseLastCompletion(ref state, ref origin, edge))
                        MergeSource(ref state, ref origin, row);
                    baseChanged = true;
                }
            }
        // Retain the physical surface check at the local sequence safety
        // boundary, independent of the certificate fast path.
        if ((useSurface && state.Counter(dimension) > order.Id.Sequence - 1) ||
            (useOracle && oracle!.Counter(dimension) != order.Id.Sequence - 1))
            throw new InvalidDataException("Live causal predecessor sequence mismatch.");
        if (useOracle) oracle = oracle!.Tick(dimension);
        var result = new Row(order.Id, state, oracle, baseChanged, affine, origin);
        // Only verification materializes both representations.
        if (mode == PortableLiveCausalMode.Verify)
        {
            if (origin.Sequence != 0 && state.Counter(origin.Dimension) != origin.Sequence)
                throw new InvalidDataException("Live causal base origin differs from physical surface.");
            if (result.Complete().ToRadix(session).ToVector().Compare(oracle!) != CausalRelation.Equal)
                throw new InvalidDataException("Adaptive live causal surface differs from sparse oracle.");
        }
        return result;
    }

    internal void Append(Row row, PortableAdmittedOrder order, PortableAdmittedOrder previous)
    {
        // All edges were admitted and resolved before publication. Include
        // implicit local order, even when absent from the public edge list.
        if (row.Id != order.Id || order.CommitSequence != (ulong)committedCount + 1 ||
            (oracles is not null && oracles.Count != committedCount))
            throw new InvalidDataException("Live causal append disagrees with ledger.");
        frontier.AdvanceAdmitted(row.Id, previous.IsPresent ? previous.Id : (PortableRuntimeEventId?)null, order.Dependencies);
        if (row.Affine is { } prefix)
            AppendAffine(prefix);
        else if (row.BaseChanged)
        {
            var change = new Change(row.Id.Sequence, row.State, row.Origin);
            var map = histories ??= new();
            if (map.TryGetValue(row.Id.Context.Ordinal, out var history))
            {
                history.Append(change);
                map[row.Id.Context.Ordinal] = history;
            }
            else map.Add(row.Id.Context.Ordinal, new(change));
            StoredBases++;
        }
        if (oracles is not null) oracles.Add((row.Id, row.Oracle!));
        committedCount++;
    }

    // Only the well-founded publication contract permits this pruning:
    // each concrete occurrence's predecessors are already committed.
    // Rank is a strictly increasing witness along admitted edges, not
    // an axiom about abstract cyclic or non-well-founded temporal graphs.
    // Rank alone never establishes reachability.
    private CausalRelation CompareWellFoundedAdmission(PortableAdmittedOrder a, PortableAdmittedOrder b)
    {
        if (a.Id == b.Id) return CausalRelation.Equal;
        if (a.CommitSequence == b.CommitSequence)
            throw new InvalidDataException("Distinct causal identities share a commit position.");
        bool forward = a.CommitSequence < b.CommitSequence;
        var earlier = forward ? a : b;
        var later = forward ? b : a;
        if (earlier.Id.Context == later.Id.Context)
        {
            if (earlier.Id.Sequence >= later.Id.Sequence)
                throw new InvalidDataException("Local causal order disagrees with commit order.");
            return forward ? CausalRelation.Before : CausalRelation.After;
        }
        bool covered = ResolveValidated(later).Counter(earlier.Id.Context.Ordinal) >= earlier.Id.Sequence;
        return !covered ? CausalRelation.Concurrent : forward ? CausalRelation.Before : CausalRelation.After;
    }

    // The owner must supply exact committed occurrences from this ledger.
    // The reference path is bidirectional finite-vector comparison, NOT
    // a fallback implementation for cyclic/non-well-founded topology.
    internal CausalRelation CompareWellFoundedCommitted(PortableAdmittedOrder a, PortableAdmittedOrder b,
        bool useAdmissionOrder = true)
    {
        ValidateOrder(a);
        ValidateOrder(b);
        if (mode == PortableLiveCausalMode.Adaptive && useAdmissionOrder)
            return CompareWellFoundedAdmission(a, b);
        var left = ResolveValidated(a);
        var right = ResolveValidated(b);
        if (left.Id == right.Id) return CausalRelation.Equal;
        if (!useSurface) return left.Oracle!.Compare(right.Oracle!);
        bool before = right.Counter(left.Id.Context.Ordinal) >= left.Id.Sequence;
        bool after = left.Counter(right.Id.Context.Ordinal) >= right.Id.Sequence;
        if (before && after) throw new InvalidDataException("Cyclic live causal stamps.");
        var actual = before ? CausalRelation.Before : after ? CausalRelation.After : CausalRelation.Concurrent;
        if (useOracle && actual != left.Oracle!.Compare(right.Oracle!))
            throw new InvalidDataException("Live causal relation differs from sparse oracle.");
        if (mode == PortableLiveCausalMode.Verify && actual != CompareWellFoundedAdmission(a, b))
            throw new InvalidDataException("Admission-order relation differs from bidirectional causal relation.");
        return actual;
    }
}
