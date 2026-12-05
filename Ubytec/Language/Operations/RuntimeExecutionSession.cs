using Ubytec.Language.Portable;

namespace Ubytec.Language.Operations;

/// <summary>Shared run-to-completion orchestration for admitted, non-blocking
/// managed interpreters. The representation supplies its own preparation,
/// commit policy and result projection. Only the coordinator orders turns.</summary>
internal static class RuntimeExecutionSession
{
    internal sealed record Outcome<TResult>(IReadOnlyList<TResult> Results,
        PortableTemporalSnapshot Snapshot, IReadOnlyList<PortablePublishedEvent> Events)
    {
        // Trusted diagnostic, not snapshot/replay state or guest authority.
        internal int IndexedCausalEvents { get; init; }
        internal long CausalFrontierReuses { get; init; }
        internal long CausalSerialPreparationRounds { get; init; }
        internal long CausalParallelPreparationRounds { get; init; }
        internal int OperationalPeriodHints { get; init; }
        internal int OperationalPeriodHintHits { get; init; }
        internal int PredictedInstructionPages { get; init; }
        internal int InstructionPredictionFallbacks { get; init; }
        internal int LearnedLongInstructionPeriods { get; init; }
        internal int LongestLearnedInstructionPeriod { get; init; }
        internal long InstructionGeometryHits { get; init; }
        internal long LocalCausalAdvanceHits { get; init; }
        internal long AdaptiveTrainingRounds { get; init; }
        internal long AdaptiveHistoryResumes { get; init; }
        internal long AdaptiveSerialGapRounds { get; init; }
        internal long StableRoundDispatches { get; init; }
    }

    internal static Outcome<TResult> Run<TEntry, TState, TProposal, TResult>(
        PortableTemporalCoordinator coordinator, PortableLoadedInstanceId loaded,
        IReadOnlyList<TEntry> entries, Func<PortableRuntimeContextId, TEntry, TState> create,
        Func<TState, TProposal> prepare, Action<PortableTurnKey, TState, TProposal> commit,
        Func<TState, TResult> result, bool parallel, Action<PortableTemporalCoordinator>? beforeRound = null,
        bool copyEvents = true,
        Func<int, Func<int, TResult>, IReadOnlyList<TResult>>? collectResults = null,
        Action? retireResidences = null, Func<PortableRuntimeContextId>? admitContext = null,
        Action<IReadOnlyList<PortableRuntimeContextId>>? admitResources = null,
        Func<bool>? resolveQuiescence = null, bool persistentParallel = false,
        Func<TState, bool>? tryExclusiveRegion = null)
    {
        using var sessionProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.Session);
        if (entries.Count == 0 || coordinator.LiveCount != 0)
            throw new InvalidOperationException("Session requires a fresh coordinator and at least one entry.");
        // Admission order is also the external result order. Repeated entry
        // points are distinct contexts, never deduplicated.
        var states = new TState[entries.Count];
        var participants = new PortableRuntimeContextId[entries.Count];
        for (int i = 0; i < states.Length; i++)
        {
            var context = admitContext is null ? coordinator.CreateContext() : admitContext();
            states[i] = create(context, entries[i]);
            participants[i] = context;
        }
        var dispatch = new RuntimeParticipantDispatch<TState>(participants, states);
        admitResources?.Invoke(Array.AsReadOnly(participants));
        // One immutable dispatch pair for the entire session, not two
        // new capturing delegates on every logical round.
        Func<PortableTurnKey, TProposal> prepareRound = key => prepare(dispatch.Resolve(key.Context));
        Action<PortableTurnKey, TProposal> commitRound =
            (key, proposal) => commit(key, dispatch.Resolve(key.Context), proposal);
        using var roundPlan = new PortableTemporalCoordinator.RoundPlan<TProposal>(
            persistentParallel && parallel && Environment.ProcessorCount > 1);
        while (coordinator.LiveCount != 0)
        {
            // Only a closed, serial, single-participant session without an
            // external round observer may offer an exclusive region.
            if (tryExclusiveRegion is not null && !parallel && states.Length == 1 &&
                beforeRound is null && tryExclusiveRegion(states[0]))
                continue;
            beforeRound?.Invoke(coordinator);
            var progress = coordinator.RunScalarRound(prepareRound, commitRound, parallel, roundPlan);
            if (progress == PortableRoundState.Quiescent && resolveQuiescence?.Invoke() != true)
                throw new InvalidOperationException("Managed execution unexpectedly quiesced.");
        }
        // Failed rounds deliberately do not unload live activations or publish
        // a successful session outcome. Normal completion proves retirement.
        if (retireResidences is null) coordinator.Identity.Unload(loaded);
        else retireResidences();
        var snapshot = coordinator.Capture();
        IReadOnlyList<TResult>? results = null;
        try
        {
            using var resultProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.ResultProjection);
            results = collectResults is null
                ? Array.AsReadOnly(states.Select(result).ToArray())
                : collectResults(states.Length, i => result(states[i]));
            // The snapshot already owns an exact immutable public prefix.
            // Reuse it only if result callbacks have not advanced the ledger.
            IReadOnlyList<PortablePublishedEvent> events = Array.Empty<PortablePublishedEvent>();
            if (copyEvents)
                events = (snapshot.Trace as PortableSnapshotTrace)?.SharePublicEvents(coordinator.Events.Count)
                    ?? Array.AsReadOnly(coordinator.Events.ToArray());
            return new(results, snapshot, events)
            { IndexedCausalEvents = coordinator.Publication.VerifiedCausalCount,
                CausalFrontierReuses = coordinator.CausalFrontierReuses,
                CausalSerialPreparationRounds = coordinator.CausalSerialPreparationRounds,
                CausalParallelPreparationRounds = coordinator.CausalParallelPreparationRounds,
                OperationalPeriodHints = coordinator.Publication.OperationalPeriodHints,
                OperationalPeriodHintHits = coordinator.Publication.OperationalPeriodHintHits,
                PredictedInstructionPages = coordinator.Publication.PredictedInstructionPageCount,
                InstructionPredictionFallbacks = coordinator.Publication.InstructionPredictionFallbackCount,
                LearnedLongInstructionPeriods = coordinator.Publication.LearnedLongInstructionPeriods,
                LongestLearnedInstructionPeriod = coordinator.Publication.LongestLearnedInstructionPeriod,
                InstructionGeometryHits = coordinator.Publication.InstructionGeometryHits,
                LocalCausalAdvanceHits = coordinator.Publication.LocalCausalAdvanceHits,
                AdaptiveTrainingRounds = roundPlan.AdaptiveTrainingRounds,
                AdaptiveHistoryResumes = roundPlan.AdaptiveHistoryResumes,
                AdaptiveSerialGapRounds = roundPlan.AdaptiveSerialGapRounds,
                StableRoundDispatches = coordinator.StableRoundDispatches };
        }
        catch
        {
            try { (results as IDisposable)?.Dispose(); }
            finally { snapshot.Dispose(); }
            throw;
        }
    }
}
