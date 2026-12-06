using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Id = Ubytec.Language.Portable.PortableScopedBindingInstanceId;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;
using Update = Ubytec.Language.Operations.EntityBindingStorage<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>.PreparedUpdate;
using SingleUpdate = Ubytec.Language.Operations.EntityBindingStorage<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>.SingleUpdate;

namespace Ubytec.Language.Portable;

internal readonly record struct PortableTypedPipeGrant(int Source, int Destination,
    Guid? SourceBinder = null, Guid? DestinationBinder = null, PrimitiveType PayloadType = PrimitiveType.UInt64, bool AllowCreated = false);
// Host-local common-medium declarations. Slots are per-context aliases
// of one admitted location; neither a slot nor a location is a guest value.
internal readonly record struct PortableTypedSharedGrant(int Context, int Slot, int Location,
    PortableSharedRights Rights, Guid? DomainBinder = null);
internal readonly record struct PortableTypedCreationGrant(int Context, Guid Binder, PortableSharedRights Rights, int Limit, PrimitiveType Primitive = PrimitiveType.UInt64);
internal readonly record struct PortableTypedDynamicResolutionGrant(int Context, Guid Binder, PortableSharedRights Rights, PrimitiveType Primitive = PrimitiveType.UInt64);
internal sealed record PortableTypedCommonMedium(IReadOnlyList<ulong> InitialValues,
    IReadOnlyList<PortableTypedSharedGrant> Grants, IReadOnlyList<PortableTypedCreationGrant>? Creations = null,
    IReadOnlyList<PortableTypedDynamicResolutionGrant>? DynamicResolution = null,
    IReadOnlyList<PrimitiveType>? InitialTypes = null)
{
    internal PrimitiveType TypeAt(int index) => InitialTypes?[index] ?? PrimitiveType.UInt64;
}

internal sealed record PortableTypedAggregateCreator(int Context, Guid Binder, PortableAggregateContract Contract, PortableSharedRights Rights, int Limit, IReadOnlyList<PortableTypedAggregateLeafGrant>? Leaves = null);
internal sealed record PortableTypedAggregateReceiver(int Context, Guid Binder, PortableAggregateContract Contract, PortableSharedRights Rights, IReadOnlyList<PortableTypedAggregateLeafGrant>? Leaves = null);
internal sealed record PortableTypedAggregateEdge(int Source, int Destination, Guid From, Guid To, PortableAggregateContract Contract, bool AllowCreated = true, bool Component = false);
internal sealed record PortableTypedAggregateResource(string Name, PortableAggregateContract Contract, PortableAggregateValue Initial);
internal sealed record PortableTypedAggregateLeafGrant(int Leaf, PortableSharedRights Rights);
internal sealed record PortableTypedAggregateSlot(int Context, int Slot, int Location, Guid Binder, PortableSharedRights Rights,
    IReadOnlyList<PortableTypedAggregateLeafGrant>? Leaves = null);
internal sealed record PortableTypedAggregateMedium(IReadOnlyList<PortableTypedAggregateCreator> Creators,
    IReadOnlyList<PortableTypedAggregateReceiver> Receivers, IReadOnlyList<PortableTypedAggregateEdge> Edges, int? ScalarMediumIndex = null,
    IReadOnlyList<PortableTypedAggregateResource>? Resources = null, IReadOnlyList<PortableTypedAggregateSlot>? Slots = null);

// Trusted input, resolved against the exact ownership receipt before round one.
internal sealed record PortableNominalRevocation(ulong Round, int Function, string Capability);

internal sealed record PortableTypedTemporalResult(RuntimeCellValue? Value, Exception? Fault)
{
    internal int RemainingFuel { get; init; }
    // Diagnostic only: a planning decision reused inside a recurrent region.
    internal long HotRegionContinuations { get; init; }
    internal long CausalRegionContinuations { get; init; }
    internal long StableCausalRegionVisits { get; init; }
    internal long CausalRegionMetadataHints { get; init; }
    internal long SharedCausalShapeHits { get; init; }
    internal long JointRegionReuses { get; init; }
    internal long OrdinaryTurnReceipts { get; init; }
    internal long OrdinaryLocalWorkspaceReceipts { get; init; }
    internal long SingleBindingReceipts { get; init; }
    internal long DesignationMemoHits { get; init; }
    internal long RegionalNopIntervals { get; init; }
    internal long RegionalNopInstructions { get; init; }
    internal long VirtualNopInstructions { get; init; }
    internal long VirtualNopIntervals { get; init; }
    internal long VirtualScalarInstructions { get; init; }
    internal long VirtualScalarIntervals { get; init; }
    internal long AffineIntervals { get; init; }
    internal long AffineArithmeticOperations { get; init; }
    internal long AffineCycleIntervals { get; init; }
    internal long AffineCycleIterations { get; init; }
    internal long AffineCycleInstructions { get; init; }
    internal long AffinePairCycleIntervals { get; init; }
    internal long AffinePairCycleInstructions { get; init; }
    internal long AffinePairCycleIterations { get; init; }
    internal long RegionalCertificateHits { get; init; }
    internal long RegionalCertificateMisses { get; init; }
    internal IReadOnlyList<PortableTypedResidence> Residences { get; init; } = [];
    internal IReadOnlyList<PortableLifecycleEvent> Activations { get; init; } = [];
}

/// <summary>Closed typed plan adapter over the common temporal execution
/// kernel. Preparation uses private stacks and binding overlays. Calls,
/// returns and lexical retirement are coordinator-owned transitions.</summary>
internal static class PortableTypedTemporal
{
    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> Run(
        IReadOnlyList<PortableTypedFunction> functions, IReadOnlyList<int> entries,
        int fuel = 100_000, int maxDepth = 128, int maxStack = 4096, bool parallel = false,
        IReadOnlyList<PortableTypedPipeGrant>? pipes = null, PortableTypedCommonMedium? medium = null,
        IReadOnlyList<PortableTypedCommonMedium>? media = null, PortableTypedAggregateMedium? aggregateMedium = null, IReadOnlyList<PortableTypedAggregateMedium>? aggregateMedia = null,
        IReadOnlyList<PortableTypedAggregateValueEdge>? aggregateValuePipes = null,
        IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null,
        int maxMessages = 4096, int maxIndividuals = int.MaxValue, int maxLoans = int.MaxValue,
        PortableLiveCausalMode causalMode = PortableLiveCausalMode.Disabled, bool specializeRegions = true,
        bool recurrentRegions = true, bool causalPlanningFeedback = true, bool causalShapeMemo = true,
        bool causalFrontierReuse = true, bool causalAdaptivePreparation = true,
        bool jointRegionPlanning = true, bool operationalPeriodHints = true,
        bool longInstructionPeriods = true, bool instructionGeometrySharing = true,
        bool localCausalAdvance = true, bool adaptivePreparationHistory = true,
        bool ordinaryTurnReceipts = true, bool ordinaryLocalWorkspaces = true,
        bool singleBindingReceipts = true, bool designationMemo = true, bool primitiveTypeMemo = true,
        bool fastLocalCommit = true, bool adaptiveRecheckBackoff = true,
        bool adaptiveGapSerial = true, bool stableRoundDispatch = false,
        bool publicBooleanMemo = true, bool swapLocalScratch = true,
        bool unchangedLocalStack = true, bool localStackSuffix = true,
        bool bindingStackSuffix = true, bool extendedStackSuffix = true, bool localStackRotation = true,
        bool indexedStackEdits = true, bool publicSmallIntegerMemo = false,
        bool inlineOperandStack = false, bool inlineMaterializationElision = true, bool directLocalCommit = false, bool directOrdinaryCommit = true, bool fusedPredecessorRead = true, bool generalPredecessorReuse = true, bool lastEventIdentity = true, bool contextHeadCoordinates = true, bool generalContextHead = false, bool structuralCommitQueries = false, bool certifiedRegionAdmission = false, bool certifiedRegionContinuation = false, bool directRegionEventIdentity = false, bool prevalidatedLocalCommit = false, bool regionalNopExecution = false, bool regionalNopPublication = false, bool regionalScalarPublication = false, bool regionalCertificates = false, bool regionalAffine = false, bool regionalAffineCycles = false, bool regionalAffinePairs = false)
    {
        if (maxMessages <= 0 || maxIndividuals <= 0 || maxLoans <= 0 || fuel is < 1 or > 1_000_000 || maxDepth is < 1 or > 128 ||
            entries.Count is < 1 or > 128 || functions.Count == 0 ||
            functions.Count > PortableTypedFlow.MaxInstructions ||
            functions.Sum(f => (long)f.Code.Count) > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Invalid typed temporal execution extent.");
        // Canonical binary roundtrip provides an owned immutable decoded plan,
        // with the same admission rules as the standalone typed executable.
        var referenced = functions.SelectMany(f => f.Bindings.Append(f.Result))
            .Where(t => t.IsAggregate).Select(t => t.AggregateFingerprint!).ToHashSet(StringComparer.Ordinal);
        var evidence = trustedAggregates?.Values.Where(c => referenced.Contains(c.Fingerprint)).ToArray();
        var payload = PortableTypedBinary.EncodePayload(new(PortableTypedBinary.NoEntry, functions, AggregateContracts: evidence));
        var decoded = PortableTypedBinary.DecodedPayload.Decode(payload, trustedAggregates);
        var plan = decoded.Plan;
        PortableNominalExecutionGate.RequireUnowned(plan.Functions, plan.AggregateContracts);
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
        var admitted = plan.Functions;
        var roots = entries.ToArray();
        var eventBound = EventBound(roots.Length, fuel, maxDepth, admitted);
        using var coordinator = new PortableTemporalCoordinator(maxEvents: eventBound, maxContexts: roots.Length,
            maxMessages: maxMessages);
        if (causalMode != PortableLiveCausalMode.Disabled) coordinator.EnableCausalIndex(causalMode);
        if ((regionalNopPublication || regionalScalarPublication) && causalMode == PortableLiveCausalMode.Adaptive &&
            !parallel && roots.Length == 1)
            coordinator.Publication.EnableRegionalNopPublication();
        if (!causalPlanningFeedback) coordinator.Publication.DisableCausalPlanningFeedback();
        if (!causalFrontierReuse) coordinator.DisableCausalFrontierReuse();
        if (!causalAdaptivePreparation) coordinator.DisableCausalAdaptivePreparation();
        if (!adaptivePreparationHistory) coordinator.DisableAdaptivePreparationHistory();
        if (!adaptiveRecheckBackoff) coordinator.DisableAdaptiveRecheckBackoff();
        if (!adaptiveGapSerial) coordinator.DisableAdaptiveGapSerial();
        if (stableRoundDispatch) coordinator.EnableStableRoundDispatch();
        if (!operationalPeriodHints) coordinator.Publication.DisableOperationalPeriodHints();
        if (!longInstructionPeriods) coordinator.Publication.DisableLongInstructionPeriods();
        if (!instructionGeometrySharing) coordinator.Publication.DisableInstructionGeometrySharing();
        if (!localCausalAdvance) coordinator.Publication.DisableLocalCausalAdvance();
        if (!fusedPredecessorRead) coordinator.Publication.DisableFusedPredecessorRead();
        if (!generalPredecessorReuse) coordinator.Publication.DisableGeneralPredecessorReuse();
        if (!lastEventIdentity) coordinator.Publication.DisableLastEventIdentity();
        if (!contextHeadCoordinates) coordinator.Publication.DisableContextHeadCoordinates();
        if (generalContextHead) coordinator.Publication.EnableGeneralContextHead();
        return RunAdmitted(coordinator, admitted, roots, fuel, maxDepth, maxStack, parallel, closedDigest: digest, pipes: pipes, medium: medium, media: media, aggregateMedium: aggregateMedium, aggregateMedia: aggregateMedia, aggregateValuePipes: aggregateValuePipes,
            maxIndividuals: maxIndividuals, maxLoans: maxLoans, decodedPayload: decoded, specializeRegions: specializeRegions, recurrentRegions: recurrentRegions,
            causalShapeMemo: causalPlanningFeedback && causalShapeMemo &&
                causalMode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify,
            jointRegionPlanning: causalPlanningFeedback && jointRegionPlanning &&
                causalMode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify,
            ordinaryTurnReceipts: ordinaryTurnReceipts, ordinaryLocalWorkspaces: ordinaryLocalWorkspaces,
            singleBindingReceipts: singleBindingReceipts, designationMemo: designationMemo,
            primitiveTypeMemo: primitiveTypeMemo, fastLocalCommit: fastLocalCommit,
            publicBooleanMemo: publicBooleanMemo, swapLocalScratch: swapLocalScratch,
            unchangedLocalStack: unchangedLocalStack, localStackSuffix: localStackSuffix,
            bindingStackSuffix: bindingStackSuffix, extendedStackSuffix: extendedStackSuffix,
            localStackRotation: localStackRotation, indexedStackEdits: indexedStackEdits,
            publicSmallIntegerMemo: publicSmallIntegerMemo, inlineOperandStack: inlineOperandStack,
            inlineMaterializationElision: inlineMaterializationElision, directLocalCommit: directLocalCommit, directOrdinaryCommit: directOrdinaryCommit, structuralCommitQueries: structuralCommitQueries, certifiedRegionAdmission: certifiedRegionAdmission, certifiedRegionContinuation: certifiedRegionContinuation, directRegionEventIdentity: directRegionEventIdentity, prevalidatedLocalCommit: prevalidatedLocalCommit,
            regionalNopExecution: regionalNopExecution, regionalNopPublication: regionalNopPublication,
            regionalScalarPublication: regionalScalarPublication, regionalCertificates: regionalCertificates,
            regionalAffine: regionalAffine, regionalAffineCycles: regionalAffineCycles, regionalAffinePairs: regionalAffinePairs);
    }

    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> RunOwnedModule(
        ReadOnlySpan<byte> image, PortableSourceNominalContracts nominal, PortableNominalCodeOwnership ownership,
        int contexts = 1, int fuel = 100_000, int maxDepth = 128, int maxStack = 4096, bool parallel = false,
        PortableNominalRuntimeAuthority? runtimeAuthority = null,
        IReadOnlyList<PortableNominalRevocation>? revocations = null,
        PortableTemporalSnapshot? expectedReplay = null)
    {
        if ((revocations is not null || expectedReplay is not null) && runtimeAuthority is not null ||
            revocations is not null && expectedReplay is not null)
            throw new InvalidDataException("Journaled nominal execution requires a fresh receipt-owned authority bank.");
        if (contexts is < 1 or > 128)
            throw new InvalidDataException("Invalid owned nominal context count.");
        var plan = PortableNominalAccessVerifier.Admit(image, nominal, ownership);
        var bank = runtimeAuthority ?? ownership.CreateRuntimeAuthority();
        bank.RequireReceipt(ownership);
        bank.RequirePlan(plan.Functions);
        if (plan.Entry == PortableTypedBinary.NoEntry)
            throw new InvalidDataException("Owned nominal library has no execution entry.");
        // Only the verified entry may be activated; arbitrary method
        // indices must not become independent execution roots.
        if (fuel is < 1 or > 1_000_000 || maxDepth is < 1 or > 128 || maxStack is < 1 or > 4096)
            throw new InvalidDataException("Invalid owned nominal execution extent.");
        int[] roots = Enumerable.Repeat(plan.Entry, contexts).ToArray();
        using var coordinator = new PortableTemporalCoordinator(maxEvents: EventBound(contexts, fuel, maxDepth, plan.Functions),
            maxContexts: contexts, replay: expectedReplay?.Observations);
        // Scheduled/replayed authority never shares mutable state with the
        // host. The coordinator alone applies its admission journal.
        if (revocations is not null || expectedReplay is not null)
        {
            coordinator.ConfigureNominalRevocations(bank, ownership.PolicyDigest);
            if (expectedReplay is not null)
            {
                if (!string.Equals(expectedReplay.NominalPolicyDigest, ownership.PolicyDigest, StringComparison.Ordinal))
                    throw new InvalidDataException("Nominal replay authority policy mismatch.");
                if (expectedReplay.Pending.Count != 0)
                    throw new InvalidDataException("Nominal replay requires a completed journal.");
                foreach (var entry in expectedReplay.Journal)
                {
                    if (entry.Kind != PortableAdmissionKind.RevokeNominalCapability)
                        throw new InvalidDataException("Unexpected admission in nominal authority replay.");
                    coordinator.QueueAdmission(entry);
                }
            }
            else
            {
                ulong ordinal = 0;
                foreach (var request in revocations!)
                    coordinator.QueueAdmission(new(++ordinal, request.Round,
                        PortableAdmissionKind.RevokeNominalCapability,
                        bank.JournalSlot(request.Function, request.Capability)));
            }
        }
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            PortableTypedBinary.EncodePayload(plan)));
        var outcome = RunAdmitted(coordinator, plan.Functions, roots, fuel, maxDepth, maxStack, parallel,
            closedDigest: digest, ownedAdmission: true, runtimeAuthority: bank);
        if (expectedReplay is not null)
        {
            try { coordinator.VerifyReplayComplete(expectedReplay); }
            catch { outcome.Snapshot.Dispose(); throw; }
        }
        return outcome;
    }

    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> RunProcessModule(
        ReadOnlySpan<byte> image, int fuel = 100_000, int maxDepth = 128, int maxStack = 4096,
        bool parallel = false, IReadOnlyDictionary<string, PortableAggregateContract>? trustedAggregates = null,
        int maxMessages = 4096, int maxIndividuals = int.MaxValue, int maxLoans = int.MaxValue,
        PortableLiveCausalMode causalMode = PortableLiveCausalMode.Disabled,
        bool closedReferenceOptimizations = false)
    {
        if (maxMessages <= 0 || maxIndividuals <= 0 || maxLoans <= 0)
            throw new InvalidDataException("Invalid typed resource budget.");
        byte[] snapshot = image.ToArray();
        var plan = PortableTypedBinary.DecodeModule(snapshot, trustedAggregates);
        PortableNominalExecutionGate.RequireUnowned(plan.Functions, plan.AggregateContracts);
        var topology = plan.Topology ?? throw new InvalidDataException("Typed binary has no process topology.");
        int[] roots = topology.Processes.Select(p => p.Function).ToArray();
        int bound = EventBound(roots.Length, fuel, maxDepth, plan.Functions);
        using var coordinator = new PortableTemporalCoordinator(maxEvents: bound, maxContexts: roots.Length,
            maxMessages: maxMessages);
        if (causalMode != PortableLiveCausalMode.Disabled) coordinator.EnableCausalIndex(causalMode);
        return RunAdmitted(coordinator, plan.Functions, roots, fuel, maxDepth, maxStack, parallel,
            closedDigest: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(snapshot)),
            pipes: topology.Pipes, media: topology.Media?.Select(m => m.Runtime()).ToArray(), aggregateMedia: topology.AllAggregateMedia(), aggregateValuePipes: topology.AggregateValuePipes,
            maxIndividuals: maxIndividuals, maxLoans: maxLoans,
            // Probe the closed reference policy only after the same binary and
            // topology admission. No replacement source, digest or authority.
            causalShapeMemo: closedReferenceOptimizations &&
                causalMode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify,
            jointRegionPlanning: closedReferenceOptimizations &&
                causalMode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify,
            ordinaryTurnReceipts: closedReferenceOptimizations,
            ordinaryLocalWorkspaces: closedReferenceOptimizations,
            singleBindingReceipts: closedReferenceOptimizations,
            designationMemo: closedReferenceOptimizations, primitiveTypeMemo: closedReferenceOptimizations,
            fastLocalCommit: closedReferenceOptimizations, publicBooleanMemo: closedReferenceOptimizations,
            swapLocalScratch: closedReferenceOptimizations, unchangedLocalStack: closedReferenceOptimizations,
            localStackSuffix: closedReferenceOptimizations, bindingStackSuffix: closedReferenceOptimizations,
            extendedStackSuffix: closedReferenceOptimizations, localStackRotation: closedReferenceOptimizations,
            indexedStackEdits: closedReferenceOptimizations, directOrdinaryCommit: closedReferenceOptimizations);
    }

    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> RunModules(
        IEnumerable<PortableLinkInput> modules, string entryModule, int contexts = 1,
        int fuel = 100_000, int maxDepth = 128, int maxStack = 4096, bool parallel = false)
    {
        var linked = PortableTypedModuleLinker.Link(modules, entryModule);
        int bound = EventBound(contexts, fuel, maxDepth, linked.Plan.Functions);
        using var coordinator = new PortableTemporalCoordinator(maxEvents: bound, maxContexts: contexts);
        return RunLinked(coordinator, linked, contexts, fuel, maxDepth, maxStack, parallel);
    }

    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> RunLinked(
        PortableTemporalCoordinator coordinator, PortableTypedLinkResult linked, int contexts,
        int fuel, int maxDepth, int maxStack, bool parallel,
        IReadOnlyDictionary<string, PortableTypedResidence>? persistent = null) =>
        RunAdmitted(coordinator, linked.Plan.Functions, Enumerable.Repeat(linked.Plan.Entry,
            CheckContexts(contexts)).ToArray(), fuel, maxDepth, maxStack, parallel, linked, persistent);

    private static int CheckContexts(int contexts) => contexts is >= 1 and <= 128
        ? contexts : throw new InvalidDataException("Typed temporal context limit.");

    private static bool MaySuspendReceive(IReadOnlyList<PortableTypedFunction> functions) =>
        functions.Any(f => f.Code.Any(i => i.Operation is PortableTypedOperation.Receive or
            PortableTypedOperation.ReceiveDesignation or PortableTypedOperation.ReceiveComponent or
            PortableTypedOperation.ReceiveAggregateValue));

    private static int EventBound(int contexts, int fuel, int maxDepth,
        IReadOnlyList<PortableTypedFunction> functions)
    {
        CheckContexts(contexts);
        if (fuel is < 1 or > 1_000_000 || maxDepth is < 1 or > 128)
            throw new InvalidDataException("Invalid typed temporal execution extent.");
        // One primary event per charged instruction. A CALL's primary
        // event is callee entry; its root scope enter/leave and activation
        // leave cost at most three additional events. Verified lexical
        // edges enter at most one nested region (including reentry);
        // total nested exits are bounded by total nested entries.
        // Each blocking receive can also publish one uncharged wait.
        // Retain the previous bounded lifecycle/fault reserve.
        long perInstruction = 1;
        if (functions.Any(f => f.Code.Any(i => i.Operation == PortableTypedOperation.Call)))
            perInstruction += 3;
        if (functions.Any(f => f.Lexical is { } layout && layout.Paths.Any(p => p.Count > 1)))
            perInstruction += 2;
        if (MaySuspendReceive(functions)) perInstruction++;
        long bound = (long)contexts * (perInstruction * fuel + (long)maxDepth * 130 + 8);
        if (bound > 4_000_000) throw new InvalidDataException("Typed temporal event budget.");
        return (int)bound;
    }

    private sealed record Site(PortableTypedLocalFunction Address, PortableTypedFunction Function,
        PortableTypedLexicalTopology Topology, PortableTypedRegionPlan? Regions);

    private sealed class Dispatch
    {
        internal readonly IReadOnlyList<PortableTypedBoundModule> Modules;
        internal readonly Site[] Sites;
        internal readonly IReadOnlyList<PortableTypedResidence> Residences;
        internal readonly bool JointRegionPlanning;
        internal readonly bool OrdinaryTurnReceipts;
        internal readonly bool OrdinaryLocalWorkspaces;
        internal readonly bool SingleBindingReceipts;
        internal readonly bool DesignationMemo;
        internal readonly bool PrimitiveTypeMemo;
        internal readonly bool FastLocalCommit;
        internal readonly bool DirectLocalCommit;
        internal readonly bool DirectOrdinaryCommit;
        internal readonly bool StructuralCommitQueries;
        internal readonly bool CertifiedRegionAdmission;
        internal readonly bool CertifiedRegionContinuation;
        internal readonly bool DirectRegionEventIdentity;
        internal readonly bool PrevalidatedLocalCommit;
        internal readonly bool SwapLocalScratch;
        internal readonly bool UnchangedLocalStack;
        internal readonly bool LocalStackSuffix;
        internal readonly bool BindingStackSuffix;
        internal readonly bool ExtendedStackSuffix;
        internal readonly bool LocalStackRotation;
        internal readonly bool IndexedStackEdits;
        internal readonly bool InlineOperandStack;
        internal readonly bool InlineMaterializationElision;

        internal Dispatch(PortableTemporalCoordinator coordinator, IReadOnlyList<PortableTypedFunction> functions,
            PortableTypedLinkResult? linked, IReadOnlyDictionary<string, PortableTypedResidence>? persistent,
            string? closedDigest, bool specializeRegions, bool recurrentRegions, bool causalShapeMemo,
            bool jointRegionPlanning, bool ordinaryTurnReceipts, bool ordinaryLocalWorkspaces, bool singleBindingReceipts,
            bool designationMemo, bool primitiveTypeMemo, bool fastLocalCommit, bool publicBooleanMemo, bool swapLocalScratch, bool unchangedLocalStack, bool localStackSuffix, bool bindingStackSuffix, bool extendedStackSuffix, bool localStackRotation, bool indexedStackEdits,
            bool publicSmallIntegerMemo, bool inlineOperandStack, bool inlineMaterializationElision, bool directLocalCommit, bool directOrdinaryCommit, bool structuralCommitQueries, bool certifiedRegionAdmission, bool certifiedRegionContinuation, bool directRegionEventIdentity, bool prevalidatedLocalCommit)
        {
            JointRegionPlanning = specializeRegions && recurrentRegions && jointRegionPlanning;
            OrdinaryTurnReceipts = specializeRegions && ordinaryTurnReceipts;
            OrdinaryLocalWorkspaces = OrdinaryTurnReceipts && ordinaryLocalWorkspaces;
            SingleBindingReceipts = OrdinaryLocalWorkspaces && singleBindingReceipts;
            DesignationMemo = specializeRegions && designationMemo;
            PrimitiveTypeMemo = specializeRegions && primitiveTypeMemo;
            FastLocalCommit = specializeRegions && fastLocalCommit;
            DirectLocalCommit = FastLocalCommit && directLocalCommit;
            DirectOrdinaryCommit = OrdinaryTurnReceipts && directOrdinaryCommit;
            StructuralCommitQueries = structuralCommitQueries;
            CertifiedRegionAdmission = certifiedRegionAdmission;
            CertifiedRegionContinuation = certifiedRegionContinuation;
            DirectRegionEventIdentity = directRegionEventIdentity;
            PrevalidatedLocalCommit = prevalidatedLocalCommit;
            SwapLocalScratch = specializeRegions && swapLocalScratch;
            UnchangedLocalStack = specializeRegions && unchangedLocalStack;
            LocalStackSuffix = specializeRegions && localStackSuffix;
            BindingStackSuffix = LocalStackSuffix && SingleBindingReceipts && bindingStackSuffix;
            ExtendedStackSuffix = LocalStackSuffix && extendedStackSuffix;
            LocalStackRotation = LocalStackSuffix && localStackRotation;
            IndexedStackEdits = LocalStackSuffix && indexedStackEdits;
            InlineOperandStack = specializeRegions && inlineOperandStack;
            InlineMaterializationElision = InlineOperandStack && inlineMaterializationElision;
            Modules = linked?.Modules ?? [new(new("", closedDigest ?? throw new InvalidDataException("Missing typed payload digest."),
                Array.AsReadOnly(Enumerable.Range(0, functions.Count).ToArray())), functions,
                new System.Collections.ObjectModel.ReadOnlyDictionary<int, PortableTypedLocalFunction>(
                    new Dictionary<int, PortableTypedLocalFunction>()))];
            Sites = new Site[functions.Count];
            var shapes = specializeRegions && recurrentRegions && causalShapeMemo
                ? new PortableTypedRegionPlan.ShapeMemo() : null;
            for (int m = 0; m < Modules.Count; m++)
            {
                var module = Modules[m];
                if (module.Functions.Count == 0 || module.Functions.Count != module.Map.Functions.Count)
                    throw new InvalidDataException("Invalid typed temporal residence extent.");
                for (int f = 0; f < module.Functions.Count; f++)
                {
                    int index = module.Map.Functions[f];
                    if ((uint)index >= (uint)Sites.Length || Sites[index] is not null)
                        throw new InvalidDataException("Invalid typed temporal residence partition.");
                    var local = module.Functions[f];
                    var projected = functions[index];
                    if (local.ArgumentCount != projected.ArgumentCount || local.Result != projected.Result ||
                        !local.Bindings.SequenceEqual(projected.Bindings) || !Equals(local.Lexical, projected.Lexical) ||
                        local.Code.Count != projected.Code.Count)
                        throw new InvalidDataException("Typed temporal resident declaration differs from projection.");
                    for (int pc = 0; pc < local.Code.Count; pc++)
                    {
                        var ins = local.Code[pc];
                        var expected = ins.Operation == PortableTypedOperation.Call
                            ? ins with { Argument = Resolve(m, ins.Argument) } : ins;
                        if (expected != projected.Code[pc])
                            throw new InvalidDataException("Typed temporal resident instruction differs from projection.");
                    }
                    var topology = new PortableTypedLexicalTopology(local);
                    Sites[index] = new(new(m, f), local, topology,
                        specializeRegions ? new PortableTypedRegionPlan(local, topology, recurrentRegions, shapes, publicBooleanMemo,
                            publicSmallIntegerMemo) : null);
                }
            }
            if (Sites.Any(s => s is null)) throw new InvalidDataException("Incomplete typed temporal partition.");
            var residences = new List<PortableTypedResidence>();
            foreach (var module in Modules)
            {
                if (persistent is not null)
                {
                    if (!persistent.TryGetValue(module.Map.Module, out var residence) ||
                        residence.SourceDigest != module.Map.SourceDigest ||
                        residence.Instance.Session != coordinator.Session)
                        throw new InvalidDataException("Typed temporal residence mismatch.");
                    coordinator.Identity.RequireManagedTyped(residence.Instance, residence.SourceDigest);
                    residences.Add(residence);
                }
                else
                {
                    var id = coordinator.Identity.RegisterManagedTyped(module.Functions, module.Map.SourceDigest);
                    residences.Add(new(module.Map.Module, module.Map.SourceDigest, id));
                }
            }
            Residences = Array.AsReadOnly(residences.ToArray());
        }

        internal int Resolve(int module, int operand)
        {
            var local = Modules[module];
            if ((uint)operand >= (uint)local.Functions.Count)
                throw new InvalidDataException("Invalid typed temporal call operand.");
            var target = local.Imports.TryGetValue(operand, out var imported) ? imported : new(module, operand);
            if ((uint)target.Module >= (uint)Modules.Count ||
                (uint)target.Function >= (uint)Modules[target.Module].Functions.Count ||
                Modules[target.Module].Imports.ContainsKey(target.Function))
                throw new InvalidDataException("Invalid typed temporal call target.");
            return Modules[target.Module].Map.Functions[target.Function];
        }
    }

    private static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> RunAdmitted(
        PortableTemporalCoordinator coordinator, IReadOnlyList<PortableTypedFunction> admitted, int[] roots,
        int fuel, int maxDepth, int maxStack, bool parallel, PortableTypedLinkResult? linked = null,
        IReadOnlyDictionary<string, PortableTypedResidence>? persistent = null, string? closedDigest = null,
        IReadOnlyList<PortableTypedPipeGrant>? pipes = null, PortableTypedCommonMedium? medium = null,
        IReadOnlyList<PortableTypedCommonMedium>? media = null, PortableTypedAggregateMedium? aggregateMedium = null, IReadOnlyList<PortableTypedAggregateMedium>? aggregateMedia = null,
        IReadOnlyList<PortableTypedAggregateValueEdge>? aggregateValuePipes = null, bool ownedAdmission = false,
        PortableNominalRuntimeAuthority? runtimeAuthority = null,
        int maxIndividuals = int.MaxValue, int maxLoans = int.MaxValue,
        PortableTypedBinary.DecodedPayload? decodedPayload = null, bool specializeRegions = true,
        bool recurrentRegions = true, bool causalShapeMemo = false, bool jointRegionPlanning = false,
        bool ordinaryTurnReceipts = false, bool ordinaryLocalWorkspaces = false, bool singleBindingReceipts = false,
        bool designationMemo = false, bool primitiveTypeMemo = false, bool fastLocalCommit = false,
        bool publicBooleanMemo = false, bool swapLocalScratch = false, bool unchangedLocalStack = false, bool localStackSuffix = false,
        bool bindingStackSuffix = false, bool extendedStackSuffix = false, bool localStackRotation = false,
        bool indexedStackEdits = false, bool publicSmallIntegerMemo = false, bool inlineOperandStack = false,
        bool inlineMaterializationElision = true, bool directLocalCommit = false, bool directOrdinaryCommit = false, bool structuralCommitQueries = false, bool certifiedRegionAdmission = false, bool certifiedRegionContinuation = false, bool directRegionEventIdentity = false, bool prevalidatedLocalCommit = false, bool regionalNopExecution = false, bool regionalNopPublication = false, bool regionalScalarPublication = false, bool regionalCertificates = false, bool regionalAffine = false, bool regionalAffineCycles = false, bool regionalAffinePairs = false)
    {
        if (!ownedAdmission) PortableNominalExecutionGate.RequireUnowned(admitted);
        coordinator.RequireTypedBatchCapacity(roots.Length, EventBound(roots.Length, fuel, maxDepth, admitted));
        foreach (int root in roots)
            if ((uint)root >= (uint)admitted.Count || admitted[root].ArgumentCount != 0 ||
                admitted[root].Result.IsDesignation || admitted[root].Result.IsAggregate)
                throw new InvalidDataException("Invalid typed temporal root.");
        var grants = (pipes ?? []).Take(1025).ToArray();
        if (grants.Length > 1024 || grants.Select(g => (g.Source, g.Destination)).Distinct().Count() != grants.Length ||
            grants.Any(g => (uint)g.Source >= (uint)roots.Length || (uint)g.Destination >= (uint)roots.Length ||
                g.SourceBinder.HasValue != g.DestinationBinder.HasValue ||
                g.SourceBinder == Guid.Empty || g.DestinationBinder == Guid.Empty ||
                !PortableCallableTable.IsScalarSignatureType(g.PayloadType, 0, 1, false)))
            throw new InvalidDataException("Invalid typed pipe grants.");
        if (medium is not null && media is not null)
            throw new InvalidDataException("Ambiguous common-medium admission.");
        var admittedMedia = (media ?? (medium is null ? [] : new[] { medium })).Take(129)
            .Select(m => new PortableTypedCommonMedium(m.InitialValues.Take(1025).ToArray(),
                m.Grants.Take(131073).ToArray(), m.Creations?.Take(16385).ToArray(), m.DynamicResolution?.Take(16385).ToArray(), m.InitialTypes?.Take(1025).ToArray())).ToArray();
        PortableTypedMediumAdmission.Verify(admittedMedia, roots.Length, grants);
        var slots = Enumerable.Range(0, roots.Length)
            .Select(_ => new Dictionary<int, PortableTypedMediumSlot>()).ToArray();
        // Witnesses are independent even when the coordinator and nominal
        // declarations are shared. They are never guest values or trace IDs.
        var witnesses = admittedMedia.Select(_ => Guid.NewGuid()).ToArray();
        var bindings = new Dictionary<(int Context, Guid Binder), Guid>();
        for (int i = 0; i < admittedMedia.Length; i++)
        {
            foreach (var grant in admittedMedia[i].Grants)
                if (grant.DomainBinder is Guid binder)
                    bindings[(grant.Context, binder)] = witnesses[i];
            foreach (var creation in admittedMedia[i].Creations ?? [])
                bindings[(creation.Context, creation.Binder)] = witnesses[i];
            foreach (var resolution in admittedMedia[i].DynamicResolution ?? [])
                bindings[(resolution.Context, resolution.Binder)] = witnesses[i];
        }
        if (aggregateMedium is not null && aggregateMedia is not null)
            throw new InvalidDataException("Ambiguous aggregate medium admission.");
        var aggregates = (aggregateMedia ?? (aggregateMedium is null ? [] : new[] { aggregateMedium })).Take(129)
            .Select(m => m with { Creators = m.Creators.Take(16385).Select(c => c with { Leaves = c.Leaves?.Take(4097).ToArray() }).ToArray(), Receivers = m.Receivers.Take(16385).Select(c => c with { Leaves = c.Leaves?.Take(4097).ToArray() }).ToArray(),
                Edges = m.Edges.Take(1025).ToArray(), Resources = m.Resources?.Take(1025).ToArray(),
                Slots = m.Slots?.Take(131073).Select(s => s with { Leaves = s.Leaves?.Take(4097).ToArray() }).ToArray() }).ToArray();
        PortableAggregateTopologyAdmission.Verify(admitted, admittedMedia, roots.Length, grants, aggregates);
        var valuePipes = (aggregateValuePipes ?? []).Take(1025).ToArray();
        PortableTypedProcessTopology.VerifyValuePipes(admitted, roots, grants, aggregates, valuePipes);
        var aggregateSlots = Enumerable.Range(0, roots.Length)
            .Select(_ => new Dictionary<int, PortableAggregateDesignation>()).ToArray();
        var peers = new PortableRuntimeContextId[roots.Length];
        int admittedContexts = 0;
        // Only the direct unowned binary roundtrip supplies this evidence.
        // Session-local resources, identities and authority are still admitted
        // independently above and by the runtime below.
        var summaries = (!ownedAdmission && linked is null
            ? decodedPayload?.ClosedSummariesFor(admitted, maxStack) : null)
            ?? PortableDesignationProvenance.InferModule(admitted, maxStack);
        var dispatch = new Dispatch(coordinator, admitted, linked, persistent, closedDigest,
            specializeRegions && !ownedAdmission && linked is null && persistent is null, recurrentRegions, causalShapeMemo, jointRegionPlanning, ordinaryTurnReceipts, ordinaryLocalWorkspaces, singleBindingReceipts,
            designationMemo, primitiveTypeMemo, fastLocalCommit, publicBooleanMemo, swapLocalScratch, unchangedLocalStack, localStackSuffix, bindingStackSuffix, extendedStackSuffix, localStackRotation, indexedStackEdits, publicSmallIntegerMemo, inlineOperandStack, inlineMaterializationElision, directLocalCommit, directOrdinaryCommit, structuralCommitQueries, certifiedRegionAdmission, certifiedRegionContinuation, directRegionEventIdentity, prevalidatedLocalCommit);
        return RuntimeExecutionSession.Run<int, Context, Prepared, PortableTypedTemporalResult>(
            coordinator, dispatch.Residences[0].Instance, roots,
            (id, root) =>
            {
                int index = admittedContexts++;
                peers[index] = id;
                return new Context(coordinator, dispatch, summaries, id, root, fuel, maxDepth, maxStack, peers, slots[index], aggregateSlots[index], runtimeAuthority, maxIndividuals, maxLoans);
            },
            state => state.Prepare(), (key, state, proposal) => state.Commit(key, proposal),
            state => state.Result(), parallel,
            retireResidences: () =>
            {
                if (persistent is null)
                    foreach (var residence in dispatch.Residences.Reverse())
                        coordinator.Identity.Unload(residence.Instance);
            },
            admitContext: coordinator.CreateTypedBatchContext,
            admitResources: _ =>
            {
                for (int i = 0; i < admittedMedia.Length; i++)
                {
                    var admittedMedium = admittedMedia[i];
                    var locations = admittedMedium.InitialValues.Select((value, index) => coordinator.CreateTypedSharedLocation(value, admittedMedium.TypeAt(index))).ToArray();
                    foreach (var grant in admittedMedium.Grants)
                    {
                        var location = locations[grant.Location];
                        if (grant.DomainBinder is Guid binder)
                            coordinator.BindTypedMedium(peers[grant.Context], binder, witnesses[i]);
                        if (grant.Rights != 0) coordinator.GrantShared(peers[grant.Context], location, grant.Rights);
                        slots[grant.Context].Add(grant.Slot, new(location, grant.DomainBinder, witnesses[i], admittedMedium.TypeAt(grant.Location)));
                    }
                    foreach (var creation in admittedMedium.Creations ?? [])
                        coordinator.GrantTypedCreation(peers[creation.Context], witnesses[i], creation);
                    foreach (var resolution in admittedMedium.DynamicResolution ?? [])
                        coordinator.GrantTypedDynamicResolution(peers[resolution.Context], witnesses[i], resolution);
                }
                foreach (var grant in grants)
                {
                    if (grant.SourceBinder is not Guid from || grant.DestinationBinder is not Guid to)
                        coordinator.GrantTypedScalarChannel(peers[grant.Source], peers[grant.Destination], grant.PayloadType);
                    else
                    {
                        var common = slots[grant.Source].Values.Where(s => s.DomainBinder == from && s.Primitive == grant.PayloadType).Select(s => s.Location)
                            .Intersect(slots[grant.Destination].Values.Where(s => s.DomainBinder == to && s.Primitive == grant.PayloadType).Select(s => s.Location));
                        coordinator.GrantDesignationChannel(peers[grant.Source], peers[grant.Destination],
                            bindings[(grant.Source, from)], from, to, common, grant.AllowCreated, grant.PayloadType);
                    }
                }
                foreach (var edge in valuePipes)
                    coordinator.GrantAggregateValueChannel(peers[edge.Source], peers[edge.Destination], edge.Contract);
                foreach (var aggregate in aggregates)
                {
                    Guid witness = aggregate.ScalarMediumIndex is int anchor ? witnesses[anchor] : Guid.NewGuid();
                    var locations = (aggregate.Resources ?? []).Select(r => coordinator.AdmitAggregate(witness, r.Contract, r.Initial.Bytes)).ToArray();
                    foreach (var slot in aggregate.Slots ?? [])
                    {
                        aggregateSlots[slot.Context].Add(slot.Slot,
                            coordinator.GrantAggregate(peers[slot.Context], locations[slot.Location], slot.Binder, slot.Rights));
                        foreach (var leaf in slot.Leaves ?? [])
                            coordinator.GrantAggregateLeaf(peers[slot.Context], locations[slot.Location], slot.Binder, leaf.Leaf, leaf.Rights);
                    }
                    foreach (var creator in aggregate.Creators)
                        coordinator.GrantAggregateCreation(peers[creator.Context], witness, creator.Binder,
                            creator.Contract, creator.Rights, creator.Limit, creator.Leaves);
                    foreach (var receiver in aggregate.Receivers)
                        coordinator.GrantAggregateDynamicResolution(peers[receiver.Context], witness, receiver.Binder,
                            receiver.Contract, receiver.Rights, receiver.Leaves);
                    foreach (var edge in aggregate.Edges)
                    {
                        var common = aggregateSlots[edge.Source].Values.Where(s => s.Medium == witness && s.Domain.Binder == edge.From && s.Contract == edge.Contract.Fingerprint)
                            .Select(s => s.Location).Intersect(aggregateSlots[edge.Destination].Values
                                .Where(s => s.Medium == witness && s.Domain.Binder == edge.To && s.Contract == edge.Contract.Fingerprint).Select(s => s.Location));
                        coordinator.GrantAggregateChannel(peers[edge.Source], peers[edge.Destination], witness,
                            edge.From, edge.To, edge.Contract, common, edge.AllowCreated, edge.Component);
                    }
                }
            }, resolveQuiescence: coordinator.ResolveTypedQuiescence,
            persistentParallel: !ownedAdmission && linked is null && persistent is null,
            tryExclusiveRegion: (regionalNopExecution || regionalNopPublication || regionalScalarPublication) && !parallel && roots.Length == 1 &&
                !ownedAdmission && linked is null && persistent is null && runtimeAuthority is null &&
                grants.Length == 0 && admittedMedia.Length == 0 && aggregates.Length == 0 &&
                valuePipes.Length == 0
                ? state => state.TryRunNopRegion(regionalNopPublication || regionalScalarPublication, regionalScalarPublication, regionalCertificates, regionalAffine, regionalAffineCycles, regionalAffinePairs) : null);
    }

    private sealed class Frame(int function, IReadOnlyList<Operand> arguments, bool memoizeDesignations, bool swapLocalScratch) : RuntimeFrame<int, Operand>(function, arguments, reuseManagedScratch: true, swapLocalScratch: swapLocalScratch)
    {
        private RuntimeDesignationMemo<Id, RuntimeCellValue>? designations;
        internal long DesignationMemoHits => designations?.Hits ?? 0;
        internal Operand.Designation Designate(int index)
        {
            var id = Owned[index];
            return memoizeDesignations
                ? (designations ??= new()).Get(index, id)
                : new Operand.Designation(id);
        }

        internal void RetireDesignation(int index, Id id) => designations?.Retire(index, id);

        internal RuntimeEntityAuthority Authority = null!;
        private Func<Id, EntityAccess>? access;
        internal Func<Id, EntityAccess> AccessBinding => access ??= Authority.Access;
        private Func<Operand.SubtreeDesignation, EntityAccess>? subtreeAccess;
        internal Func<Operand.SubtreeDesignation, EntityAccess> AccessSubtree =>
            subtreeAccess ??= AccessSelectedSubtree;

        private EntityAccess AccessSelectedSubtree(Operand.SubtreeDesignation subtree) =>
            Authority.Access(RuntimeEntityAuthority.Target.ForSelection(subtree.Parent, subtree.Selection));
        internal PortableNominalRuntimeAuthority.Activation? CapabilityFrame;
        internal int? Reentry;
        internal int LoanRows;
        private PortableTypedRegionHeat? regionHeat;
        internal bool ObserveRegion(int start) => (regionHeat ??= new()).Observe(start);
        internal bool IsHotRegion(int start) => regionHeat?.IsHot(start) == true;
        internal PortableActivationId Live => Activation!.Value;

        internal LocalWorkspaceReceipt PrepareNopInterval(int nextPc) =>
            PrepareUnchangedLocalWorkspace(nextPc);

        internal (LocalWorkspaceReceipt Receipt, (bool Accepted, int AffineOperations) Result) PrepareScalarInterval(
            PortableTypedRegionPlan regions, int count, int maxStack, bool certified, bool affine) =>
            PrepareLocalWorkspace<(PortableTypedRegionPlan Plan, int Pc, int Count, int Limit, bool Certified, bool Affine),
                (bool Accepted, int AffineOperations)>(
                (regions, Pc, count, maxStack, certified, affine), static (state, stack) =>
                {
                    if (state.Affine && state.Plan.TryApplyAffineInterval(
                        state.Pc, state.Count, stack, state.Limit, out int operations))
                        return (state.Pc + state.Count, (true, operations));
                    bool accepted = state.Plan.TryApplyPublicScalarInterval(
                        state.Pc, state.Count, stack, state.Limit, state.Certified);
                    return (accepted ? state.Pc + state.Count : state.Pc, (accepted, 0));
                });

        internal (LocalWorkspaceReceipt Receipt, (bool Accepted, long Operations) Result) PrepareAffineCycle(
            PortableTypedRegionPlan plan, int period, int iterations, int maxStack, bool pair) =>
            PrepareLocalWorkspace<(PortableTypedRegionPlan Plan, int Pc, int Period, int Iterations, int Limit, bool Pair),
                (bool Accepted, long Operations)>((plan, Pc, period, iterations, maxStack, pair), static (state, stack) =>
                {
                    long operations;
                    bool accepted = state.Pair
                        ? state.Plan.TryApplyAffinePairCycle(state.Pc, state.Iterations, stack, state.Limit, out operations)
                        : state.Plan.TryApplyAffineCycle(state.Pc, state.Period,
                            state.Iterations, stack, state.Limit, out operations);
                    return (state.Pc, (accepted, operations));
                });

        internal void CommitPublishedLocalWorkspace(LocalWorkspaceReceipt receipt) =>
            CommitPrevalidatedLocalWorkspace(receipt);

        // Only the closed managed adapter calls this. The live stack is
        // read solely to choose the exact local variant; all evaluation
        // takes place on the generation-guarded private scratch list.
        internal bool CanPrepareOrdinaryBinding(PortableTypedOperation operation) => operation switch
        {
            PortableTypedOperation.Designate => true,
            PortableTypedOperation.Initialize => LocalStack.Count >= 1,
            PortableTypedOperation.Evaluate => LocalStack.Count >= 1 && LocalStack[^1] is Operand.Designation,
            PortableTypedOperation.Store or PortableTypedOperation.StoreResult =>
                LocalStack.Count >= 2 && LocalStack[^2] is Operand.Designation,
            _ => false
        };

        internal LocalWorkspaceReceipt PrepareOrdinaryBinding(PortableTypedInstruction instruction,
            Update bindings, int maxStack) =>
            PrepareLocalWorkspace<(Frame Frame, PortableTypedInstruction Instruction, Update Bindings, int Limit), bool>(
                (this, instruction, bindings, maxStack), static (state, stack) =>
                {
                    using var phase = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.OpcodeEvaluation);
                    var frame = state.Frame;
                    var ins = state.Instruction;
                    switch (ins.Operation)
                    {
                        case PortableTypedOperation.Designate:
                            stack.Add(frame.Designate(ins.Argument));
                            break;
                        case PortableTypedOperation.Initialize:
                            state.Bindings.Initialize(frame.Owned[ins.Argument],
                                RuntimeCellOperand.CanonicalizeTyped(CoreInstruction.Pop(stack)));
                            break;
                        case PortableTypedOperation.Evaluate:
                            var target = (Operand.Designation)CoreInstruction.Pop(stack);
                            stack.Add(state.Bindings.Read(target.Identity, frame.AccessBinding));
                            break;
                        case PortableTypedOperation.Store:
                        case PortableTypedOperation.StoreResult:
                            var value = RuntimeCellOperand.CanonicalizeTyped(CoreInstruction.Pop(stack));
                            var destination = (Operand.Designation)CoreInstruction.Pop(stack);
                            var stored = state.Bindings.Write(destination.Identity, value, frame.AccessBinding);
                            if (ins.Operation == PortableTypedOperation.StoreResult) stack.Add(stored);
                            break;
                        default:
                            throw new InvalidOperationException("Unsupported ordinary binding workspace.");
                    }
                    if (stack.Count > state.Limit) throw new InvalidDataException("Typed temporal stack limit.");
                    return (frame.Pc + 1, true);
                }).Receipt;

        // The existing ordinary-binding guard excludes aggregate and
        // subtree designations. Read the bounded suffix without mutation;
        // the bank receipt still checks authority, type and version.
        internal (LocalWorkspaceReceipt Receipt, SingleUpdate Result) PrepareSingleBindingSuffix(
            PortableTypedInstruction instruction, EntityBindingStorage<Id, RuntimeCellValue> storage,
            SingleUpdate update, int maxStack)
        {
            using var phase = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.OpcodeEvaluation);
            int remove;
            Operand? append = null;
            switch (instruction.Operation)
            {
                case PortableTypedOperation.Designate:
                    remove = 0;
                    append = Designate(instruction.Argument);
                    break;
                case PortableTypedOperation.Initialize:
                    remove = 1;
                    update = storage.InitializeSingle(update, Owned[instruction.Argument],
                        RuntimeCellOperand.CanonicalizeTyped(LocalStack[^1]));
                    break;
                case PortableTypedOperation.Evaluate:
                    remove = 1;
                    append = storage.ReadSingle(update, ((Operand.Designation)LocalStack[^1]).Identity, AccessBinding);
                    break;
                case PortableTypedOperation.Store:
                case PortableTypedOperation.StoreResult:
                    remove = 2;
                    var value = RuntimeCellOperand.CanonicalizeTyped(LocalStack[^1]);
                    update = storage.WriteSingle(update, ((Operand.Designation)LocalStack[^2]).Identity, value, AccessBinding);
                    if (instruction.Operation == PortableTypedOperation.StoreResult) append = value;
                    break;
                default:
                    throw new InvalidOperationException("Unsupported ordinary binding suffix.");
            }
            if (LocalStack.Count - remove + (append is null ? 0 : 1) > maxStack)
                throw new InvalidDataException("Typed temporal stack limit.");
            return (PrepareLocalSuffix(Pc + 1, remove, append), update);
        }

        internal (LocalWorkspaceReceipt Receipt, SingleUpdate Result) PrepareSingleBinding(
            PortableTypedInstruction instruction, EntityBindingStorage<Id, RuntimeCellValue> storage,
            SingleUpdate bindings, int maxStack) =>
            PrepareLocalWorkspace<(Frame Frame, PortableTypedInstruction Instruction,
                EntityBindingStorage<Id, RuntimeCellValue> Storage, SingleUpdate Bindings, int Limit), SingleUpdate>(
                (this, instruction, storage, bindings, maxStack), static (state, stack) =>
                {
                    using var phase = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.OpcodeEvaluation);
                    var frame = state.Frame;
                    var ins = state.Instruction;
                    var update = state.Bindings;
                    switch (ins.Operation)
                    {
                        case PortableTypedOperation.Designate:
                            stack.Add(frame.Designate(ins.Argument));
                            break;
                        case PortableTypedOperation.Initialize:
                            update = state.Storage.InitializeSingle(update, frame.Owned[ins.Argument],
                                RuntimeCellOperand.CanonicalizeTyped(CoreInstruction.Pop(stack)));
                            break;
                        case PortableTypedOperation.Evaluate:
                            var target = (Operand.Designation)CoreInstruction.Pop(stack);
                            stack.Add(state.Storage.ReadSingle(update, target.Identity, frame.AccessBinding));
                            break;
                        case PortableTypedOperation.Store:
                        case PortableTypedOperation.StoreResult:
                            var value = RuntimeCellOperand.CanonicalizeTyped(CoreInstruction.Pop(stack));
                            var destination = (Operand.Designation)CoreInstruction.Pop(stack);
                            update = state.Storage.WriteSingle(update, destination.Identity, value, frame.AccessBinding);
                            if (ins.Operation == PortableTypedOperation.StoreResult) stack.Add(value);
                            break;
                        default:
                            throw new InvalidOperationException("Unsupported single binding workspace.");
                    }
                    if (stack.Count > state.Limit) throw new InvalidDataException("Typed temporal stack limit.");
                    return (frame.Pc + 1, update);
                });

        internal (LocalWorkspaceReceipt Receipt, int? Result) PrepareRegion(PortableTypedRegionPlan regions, int maxStack,
            bool unchangedLocalStack, bool localStackSuffix, bool extendedStackSuffix, bool localStackRotation,
            bool indexedStackEdits, bool inlineMaterializationElision)
        {
            if (unchangedLocalStack && regions.TryUnchangedStack(Pc, out int next, out int? reentry))
            {
                if (LocalStack.Count > maxStack) throw new InvalidDataException("Typed temporal stack limit.");
                return (PrepareUnchangedLocalWorkspace(next), reentry);
            }
            if (localStackSuffix && inlineMaterializationElision && LocalStack is ManagedInlineOperandStack direct)
            {
                if (extendedStackSuffix && regions.TryPrepareInlineMovement(Pc, direct.Count, maxStack, out int copyDepth, out int copyCount))
                    return (copyCount == 0 ? PrepareLocalIndexedEdit(Pc + 1, copyDepth, false) :
                        PrepareLocalInlineCopy(Pc + 1, copyDepth, copyCount), null);
                if (regions.TryPrepareInlineBranch(Pc, direct, maxStack, out int branchTarget, out int? branchReentry))
                    return (PrepareLocalSuffix(branchTarget, 1, null), branchReentry);
            }
            if (localStackSuffix && LocalStack is ManagedInlineOperandStack inline &&
                regions.TryPrepareInlineScalar(Pc, inline, maxStack, out int scalarRemove, out var scalar))
                return (PrepareLocalPublicScalar(Pc + 1, scalarRemove, scalar), null);
            if (localStackSuffix && regions.TryPrepareSuffix(Pc, LocalStack, maxStack,
                    out int destination, out int? lexicalReentry, out int remove, out var append,
                    extended: extendedStackSuffix))
                return (PrepareLocalSuffix(destination, remove, append), lexicalReentry);
            if (localStackRotation && regions.TryPrepareRotation(Pc, LocalStack.Count, maxStack, out int depth, out int count))
                return (PrepareLocalRotation(Pc + 1, depth, count), null);
            if (indexedStackEdits && regions.TryPrepareIndexedEdit(Pc, LocalStack.Count, maxStack, out int indexedDepth, out bool move))
                return (PrepareLocalIndexedEdit(Pc + 1, indexedDepth, move), null);
            return PrepareLocalWorkspace<(PortableTypedRegionPlan Regions, int Pc, int Limit), int?>(
                (regions, Pc, maxStack), static (state, stack) =>
                {
                    using var phase = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.OpcodeEvaluation);
                    int targetPc = state.Regions.Apply(state.Pc, stack, state.Limit, out int? targetReentry);
                    if (stack.Count > state.Limit) throw new InvalidDataException("Typed temporal stack limit.");
                    return (targetPc, targetReentry);
                });
        }
    }

    private sealed record Pipe(bool Send, int Peer, ulong Payload, bool Blocking,
        EntityDomain.CommonMedium? Domain = null, PortableMediumDesignation? Designation = null,
        PrimitiveType PayloadType = PrimitiveType.UInt64, string? AggregateContract = null, bool Component = false, int? Leaf = null,
        bool IsAggregateValue = false, PortableAggregateValue? Value = null);
    private sealed record Shared(PortableTypedOperation Operation, PortableSharedLocationId Location,
        ulong Operand, ulong Expected, PortableTypedOperation? Occurrence = null,
        Operand? StoreResult = null, EntityDomain.CommonMedium? CreationDomain = null,
        PrimitiveType Primitive = PrimitiveType.UInt64);
    private sealed record Boundary(Exception? Error = null, int? Reentry = null, Pipe? Pipe = null,
        Shared? Shared = null, AggregateBoundary? Aggregate = null, int AggregateBytes = 0);
    private sealed record AggregateBoundary(PortableTypedOperation Operation, PortableAggregateDesignation? Target = null,
        PortableAggregateCreationRequest? Creation = null, PortableAggregateValue? Value = null,
        int? Leaf = null, RuntimeCellValue? LeafValue = null,
        PortableAggregateContract? LeafContract = null);

    // A compact value receipt for stack-local turns; resource and lifecycle
    // transitions retain their full single-use proposal objects.
    private readonly record struct Prepared(RuntimePreparedTurn<int, Operand, Update, Boundary>? Generic,
        RuntimeFrame<int, Operand>.LocalWorkspaceReceipt LocalWorkspace = default, int? Reentry = null,
        RuntimeLocalTurnGate? Owner = null, ulong Generation = 0)
    {
        public static implicit operator Prepared(RuntimePreparedTurn<int, Operand, Update, Boundary> proposal) => new(proposal);
        internal RuntimeTurnDecision Decision => Generic?.Decision ?? new(RuntimeTurnKind.Execute);
    }

    private sealed class Context(PortableTemporalCoordinator coordinator, Dispatch dispatch,
        IReadOnlyList<PortableLoanSummary> summaries, PortableRuntimeContextId context,
        int root, int initialFuel, int maxDepth, int maxStack, PortableRuntimeContextId[] peers,
        IReadOnlyDictionary<int, PortableTypedMediumSlot> sharedSlots,
        IReadOnlyDictionary<int, PortableAggregateDesignation> aggregateSlots,
        PortableNominalRuntimeAuthority? runtimeAuthority, int maxIndividuals, int maxLoans)
    {
        private readonly RuntimeExecutionContext<Frame, Operand> execution = new();
        private readonly RuntimeLocalTurnGate localTurns = new();
        // One private, commit-owned slot per context. The value token has
        // no access to the workspace or binding overlay; only the current
        // generation of this context's gate can consume it.
        private readonly record struct OrdinaryTurn(Frame Frame, int StartPc, int NextPc,
            RuntimePreparedFrame<Operand>? Workspace, Update? Bindings, int? Reentry,
            RuntimeFrame<int, Operand>.LocalWorkspaceReceipt LocalWorkspace = default,
            SingleUpdate SingleBindings = default);
        private OrdinaryTurn? ordinaryTurn;
        private long ordinaryTurnReceipts, ordinaryLocalWorkspaceReceipts, singleBindingReceipts, designationMemoHits;
        private Frame? hotFrame;
        private int hotPc = -1;
        private long hotRegionContinuations;
        private long regionalNopIntervals, regionalNopInstructions;
        private long virtualNopInstructions, virtualNopIntervals;
        private long virtualScalarInstructions, virtualScalarIntervals;
        private long affineIntervals, affineArithmeticOperations;
        private long affineCycleIntervals, affineCycleIterations, affineCycleInstructions;
        private long affinePairCycleIntervals, affinePairCycleInstructions, affinePairCycleIterations;
        private bool causalContinuation;
        private long causalRegionContinuations;
        private PortableCausalRegionObservation causalVisit;
        private long stableCausalRegionVisits;
        private long causalRegionMetadataHints;
        private long sharedCausalShapeHits;
        private Frame? learnedMetadataFrame;
        private PortableTypedRegionPlan.Region learnedMetadataRegion;
        // A one-use continuation of committed evidence. It carries the
        // operational region, its activation-local heat and the journal
        // metadata decision. It does not carry a workspace or authority.
        private readonly record struct JointRegion(Frame Frame, PortableActivationId Activation,
            PortableTypedRegionPlan Plan, PortableTypedRegionPlan.Region Region, int NextPc,
            bool Hot, bool Learned);
        private JointRegion? jointRegion;
        private long jointRegionReuses;
        private PortableActivationId periodActivation;
        private PortableTypedRegionPlan.Region periodRegion;
        private int periodEntryPosition;
        private bool hasPeriodEntry;
        private static readonly Boundary EmptyBoundary = new();
        private readonly Func<Frame, RuntimeFrameIntent> turnIntent = f =>
            new(dispatch.Sites[f.Plan].Topology.Path(f.Pc), Reenter: f.Reentry);
        private RuntimeActivations<Frame> frames => execution.Frames;
        private readonly HashSet<Id> live = [];
        // A lexical declaration reserves metadata, not an initialized
        // individual row. Match the native arena's occupied-row budget.
        private readonly HashSet<Id> initializedIndividuals = [];
        private int loanRows;
        private static int CountLoanRows(IReadOnlyList<Operand> arguments) =>
            arguments.Count(a => a is Operand.Designation or Operand.ElementDesignation or Operand.SubtreeDesignation);

        private void RequireLocalCapacity(int individuals, int loans)
        {
            if (individuals > maxIndividuals - initializedIndividuals.Count)
                throw new InvalidDataException("Typed temporal individual capacity exhausted.");
            if (loans > maxLoans - loanRows)
                throw new InvalidDataException("Typed temporal loan capacity exhausted.");
        }

        private readonly HashSet<PortableMediumDesignation> dynamicDesignations = [];
        private EntityBindingStorage<Id, RuntimeCellValue>? bank;
        private Action<Update>? validateUpdate, commitUpdate;
        private Action<Update> ValidateUpdate => validateUpdate ??= update => update.Validate(Storage);
        private Action<Update> CommitUpdate => commitUpdate ??= update => update.Commit(Storage);
        private EntityBindingStorage<Id, RuntimeCellValue> Storage =>
            bank ??= new(id => live.Contains(id) && coordinator.Identity.IsScopeLive(id.Scope),
                dispatch.PrimitiveTypeMemo ? static value => EntityType.OfCached(value.Type) :
                    static value => EntityType.Of(value.Type), DescribeMedium, DescribeComponent);

        private PortableSharedLocationId ResolveMedium(PortableMediumDesignation designation)
        {
            using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.MediumResolution);
            if (designation.Location.Session != coordinator.Session ||
                !dynamicDesignations.Contains(designation) && !aggregateSlots.Values.Contains(designation) &&
                (!designation.IsScalar || !sharedSlots.Values.Any(s => s.Location == designation.Location &&
                    s.Medium == designation.Medium && s.DomainBinder == designation.Domain.Binder && s.Primitive == designation.Primitive)))
                throw new InvalidDataException("Designation does not resolve in this admitted medium.");
            return designation.Location;
        }

        private readonly HashSet<(PortableAggregateDesignation Parent, string Contract, int Leaf)> receivedComponents = [];
        private PortableSharedLocationId ResolveComponent(Operand.MediumElementDesignation component)
        {
            if (receivedComponents.Contains((component.Parent, component.Contract.Fingerprint, component.Leaf)))
                return component.Parent.Location;
            return ResolveMedium(component.Parent);
        }
        private EntityType.Designation DescribeComponent(PortableAggregateDesignation parent, PortableAggregateContract contract, int leaf)
        {
            _ = ResolveComponent(new Operand.MediumElementDesignation(parent, contract, leaf));
            if (parent.Contract != contract.Fingerprint) throw new InvalidDataException("Component contract mismatch.");
            return new(EntityType.Of(contract.LeafType(leaf)), parent.Domain);
        }

        private EntityType.Designation DescribeMedium(PortableMediumDesignation designation)
        {
            _ = ResolveMedium(designation);
            return designation.DescribeType();
        }

        private int fuel = initialFuel;
        private (PortableActivationId Activation, int Pc)? pendingReceive;
        private int aggregateAllocatedBytes;
        private Exception? fault;
        private readonly List<PortableLifecycleEvent> activations = [];

        internal PortableTypedTemporalResult Result() =>
            new((execution.TakeCompletedResult() as Operand.Value)?.Content, fault)
            {
                RemainingFuel = fuel,
                HotRegionContinuations = hotRegionContinuations,
                CausalRegionContinuations = causalRegionContinuations,
                StableCausalRegionVisits = stableCausalRegionVisits,
                CausalRegionMetadataHints = causalRegionMetadataHints,
                SharedCausalShapeHits = sharedCausalShapeHits,
                JointRegionReuses = jointRegionReuses,
                OrdinaryTurnReceipts = ordinaryTurnReceipts,
                OrdinaryLocalWorkspaceReceipts = ordinaryLocalWorkspaceReceipts,
                SingleBindingReceipts = singleBindingReceipts,
                DesignationMemoHits = designationMemoHits,
                RegionalNopIntervals = regionalNopIntervals,
                RegionalNopInstructions = regionalNopInstructions,
                VirtualNopInstructions = virtualNopInstructions,
                VirtualNopIntervals = virtualNopIntervals,
                VirtualScalarInstructions = virtualScalarInstructions,
                VirtualScalarIntervals = virtualScalarIntervals,
                AffineIntervals = affineIntervals,
                AffineArithmeticOperations = affineArithmeticOperations,
                AffineCycleIntervals = affineCycleIntervals,
                AffineCycleIterations = affineCycleIterations,
                AffineCycleInstructions = affineCycleInstructions,
                AffinePairCycleIntervals = affinePairCycleIntervals,
                AffinePairCycleInstructions = affinePairCycleInstructions,
                AffinePairCycleIterations = affinePairCycleIterations,
                RegionalCertificateHits = coordinator.Identity.RegionalCertificateHits,
                RegionalCertificateMisses = coordinator.Identity.RegionalCertificateMisses,
                Residences = dispatch.Residences,
                Activations = Array.AsReadOnly(activations.ToArray())
            };

        private static RuntimePreparedTurn<int, Operand, Update, Boundary> Proposal(
            RuntimeTurnDecision decision, int? pc = null, RuntimePreparedFrame<Operand>? workspace = null,
            Update? bindings = null, Operand? result = null, RuntimeCall<int, Operand>? invocation = null,
            Exception? error = null, int? reentry = null, Pipe? pipe = null, Shared? shared = null, AggregateBoundary? aggregate = null, int aggregateBytes = 0) =>
            new(decision, error is null && reentry is null && pipe is null && shared is null &&
                aggregate is null && aggregateBytes == 0 ? EmptyBoundary :
                new Boundary(error, reentry, pipe, shared, aggregate, aggregateBytes), pc, workspace, bindings, result, invocation);

        // Keep element-specific captures out of Prepare. Ordinary scalar
        // turns must not allocate a closure for an aggregate-only path.
        private static Operand ReadLocalElement(Frame frame, Update bindings, Operand.ElementDesignation element)
        {
            if (bindings.Read(element.Parent, _ => frame.Authority.Access(
                new RuntimeEntityAuthority.Target(element.Parent, element.Contract.Fingerprint, element.Leaf))) is not Operand.AggregateValue parent ||
                parent.Content.Fingerprint != element.Contract.Fingerprint)
                throw new InvalidDataException("Element parent content mismatch.");
            return new Operand.Value(parent.Content.Read(element.Leaf));
        }

        private static void WriteLocalElement(Frame frame, Update bindings, Operand.ElementDesignation element, Operand value)
        {
            _ = bindings.Transform(element.Parent, old => old is Operand.AggregateValue parent &&
                parent.Content.Fingerprint == element.Contract.Fingerprint
                    ? new Operand.AggregateValue(parent.Content.Replace(element.Leaf, RuntimeCellOperand.Scalar(value)))
                    : throw new InvalidDataException("Element parent content mismatch."),
                _ => frame.Authority.Access(new RuntimeEntityAuthority.Target(element.Parent, element.Contract.Fingerprint, element.Leaf)));
        }

        // A continuation is issued only by the preceding successful local
        // commit, within the same lexical path. Every other commit clears it.
        // Still check the active frame and lifecycle before bypassing planning.
        private bool TryHotContinuation() =>
            hotFrame is { } frame && execution.Phase == RuntimeExecutionPhase.Running &&
            frames.TryPeek(out var active) && ReferenceEquals(active, frame) &&
            frame.Pc == hotPc && frame.Activation is not null && frame.Arguments is null &&
            !frame.Returning && !frame.ReturnContinuation.IsSuspended && frame.Reentry is null &&
            pendingReceive is null;

        // R3c: the static plan and a fresh coordinator budget are separate
        // prerequisites. Existing hot continuation proves the live frame,
        // lexical path and execution phase; neither historical heat nor a
        // region alone authorizes skipping a logical round.
        internal bool TryRunNopRegion(bool publishVirtual, bool publishScalar, bool certified, bool affine, bool affineCycles, bool affinePairs)
        {
            if (publishScalar && affine && affineCycles && TryRunAffineCycle(affinePairs)) return true;
            if (fuel < 2 || fault is not null || !dispatch.UnchangedLocalStack ||
                !dispatch.FastLocalCommit || !TryHotContinuation() || hotFrame is not { } frame ||
                dispatch.Sites[frame.Plan].Regions is not { } regions)
                return false;
            int startPc = frame.Pc;
            var activation = frame.Live;
            int budget = coordinator.GetExclusiveTypedRegionBudget(context, 256, fuel);
            var extents = certified ? regions.GetCertifiedPrefixes(startPc, budget) : default;
            int length = certified ? extents.Nop : regions.GetCanonicalNopPrefix(startPc, budget);
            if (publishScalar)
            {
                int mixed = certified ? extents.Scalar : regions.GetPublicScalarPrefix(startPc, budget);
                if (mixed >= 2 && mixed > length)
                {
                    // Speculation never publishes or touches live operands.
                    // A trap or rejected guard takes the ordinary evaluator.
                    RuntimeFrame<int, Operand>.LocalWorkspaceReceipt receipt = default;
                    (bool Accepted, int AffineOperations) prepared = default;
                    try
                    {
                        (receipt, prepared) = frame.PrepareScalarInterval(regions, mixed, maxStack, certified, affine);
                    }
                    catch (Exception error) when (error is SyntaxException or InvalidDataException)
                    {
                        // The frame has discarded its private preparation.
                    }
                    if (prepared.Accepted)
                    {
                        frame.ValidateLocalWorkspace(receipt);
                        int admitted = coordinator.TryCommitExclusiveLocalInterval(activation, regions, startPc, mixed, fuel, certified ? regions : null);
                        if (admitted != 0)
                        {
                            if (admitted != mixed)
                                throw new InvalidOperationException("Scalar workspace extent disagrees with admission.");
                            frame.CommitPublishedLocalWorkspace(receipt);
                            fuel -= admitted;
                            ResetRegionalContinuation(frame);
                            virtualScalarIntervals++;
                            virtualScalarInstructions += admitted;
                            if (prepared.AffineOperations != 0)
                            {
                                affineIntervals++;
                                affineArithmeticOperations += prepared.AffineOperations;
                            }
                            return true;
                        }
                    }
                    // Do not retry a smaller speculative mixed extent. A
                    // scalar turn restores the exact observation/fault cut.
                    return false;
                }
            }
            if (length < 2) return false;

            if (publishVirtual)
            {
                // A single sealed, stack-invariant workspace replaces the
                // per-NOP preparations. The fresh boundary budget cannot
                // change between this preparation and synchronous admission.
                var receipt = frame.PrepareNopInterval(checked(startPc + length));
                frame.ValidateLocalWorkspace(receipt);
                int admitted = coordinator.TryCommitExclusiveNopInterval(activation, startPc, length, fuel, certified ? regions : null);
                if (admitted != 0)
                {
                    if (admitted != length)
                        throw new InvalidOperationException("Regional workspace extent disagrees with admission.");
                    frame.CommitPublishedLocalWorkspace(receipt);
                    fuel -= admitted;
                    ResetRegionalContinuation(frame);
                    virtualNopIntervals++;
                    virtualNopInstructions += admitted;
                    regionalNopIntervals++;
                    regionalNopInstructions += admitted;
                    return true;
                }
            }

            int completed = coordinator.RunExclusiveTypedRegion<Prepared>(context, length, fuel,
                offset => fuel > 0 && fault is null && TryHotContinuation() &&
                    ReferenceEquals(hotFrame, frame) && frame.Live == activation &&
                    frame.Pc == startPc + offset,
                Prepare, Commit);
            if (completed == 0) return false;
            regionalNopIntervals++;
            regionalNopInstructions += completed;
            return true;
        }

        private bool TryRunAffineCycle(bool allowPair)
        {
            if (fuel < 6 || fault is not null || !dispatch.FastLocalCommit || pendingReceive is not null ||
                execution.Phase != RuntimeExecutionPhase.Running ||
                !frames.TryPeek(out var frame) || frame.Activation is null ||
                frame.Arguments is not null || frame.Returning || frame.ReturnContinuation.IsSuspended ||
                frame.Reentry is not null)
                return false;
            var site = dispatch.Sites[frame.Plan];
            if (site.Regions is not { } plan) return false;
            int pc = frame.Pc;
            // Initially restrict to the root lexical scope, and independently
            // prove that ordinary planning would execute, not open/close it.
            int period = plan.GetAffineCyclePeriod(pc);
            bool pair = false;
            if (period == 0 && allowPair)
            {
                period = plan.GetAffinePairCyclePeriod(pc);
                pair = period != 0;
            }
            if (period == 0) return false;
            var path = site.Topology.Path(pc);
            if (path.Count != 1 || path[0] != -1 ||
                execution.PlanTurn<int>(static f => f, turnIntent).Kind != RuntimeTurnKind.Execute)
                return false;
            int budget = coordinator.GetExclusiveTypedRegionBudget(context,
                PortableTemporalCoordinator.AffineCycleQuantum, fuel, affineCycle: true);
            int iterations = budget / period;
            if (iterations < 2) return false;
            var (receipt, result) = frame.PrepareAffineCycle(plan, period, iterations, maxStack, pair);
            if (!result.Accepted) return false;
            frame.ValidateLocalWorkspace(receipt);
            int count = iterations * period;
            int admitted = coordinator.TryCommitExclusiveAffineCycle(frame.Live, plan, pc, period, count, fuel, pair);
            if (admitted == 0) return false;
            if (admitted != count)
                throw new InvalidOperationException("Affine cycle workspace extent disagrees with admission.");
            frame.CommitPublishedLocalWorkspace(receipt);
            fuel -= admitted;
            ResetRegionalContinuation(frame);
            // The final event is a control transfer, not a linear interior.
            // Revalidate ordinary scope/entry planning at the next boundary.
            hotFrame = null;
            hotPc = -1;
            causalContinuation = false;
            affineCycleIntervals++;
            affineCycleIterations += iterations;
            affineCycleInstructions += admitted;
            if (pair)
            {
                affinePairCycleIntervals++;
                affinePairCycleInstructions += admitted;
                affinePairCycleIterations += iterations;
            }
            affineArithmeticOperations += result.Operations;
            return true;
        }

        private void ResetRegionalContinuation(Frame frame)
        {
            ordinaryTurn = null;
            // Do not learn a shape from an unobserved scalar interior.
            causalVisit.Reset();
            jointRegion = null;
            learnedMetadataFrame = null;
            hasPeriodEntry = false;
            hotFrame = frame;
            hotPc = frame.Pc;
            causalContinuation = true;
        }

        internal Prepared Prepare()
        {
            ulong generation = localTurns.Begin();
            ordinaryTurn = null;
            RuntimeTurnDecision decision;
            using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.TurnPlanning))
            {
                if (TryHotContinuation())
                {
                    if (causalContinuation) causalRegionContinuations++;
                    else hotRegionContinuations++;
                    decision = new(RuntimeTurnKind.Execute);
                }
                else decision = execution.PlanTurn<int>(static f => f, turnIntent);
            }
            if (decision.Kind != RuntimeTurnKind.Execute || (fuel == 0 && pendingReceive is null))
                return Proposal(decision, result: decision.Kind == RuntimeTurnKind.Return ? frames.Peek().Returned : null);
            var frame = frames.Peek();
            try
            {
                var site = dispatch.Sites[frame.Plan];
                var function = site.Function;
                if (site.Regions is { } regions && regions.Contains(frame.Pc))
                {
                    var prepared = frame.PrepareRegion(regions, maxStack, dispatch.UnchangedLocalStack,
                        dispatch.LocalStackSuffix, dispatch.ExtendedStackSuffix, dispatch.LocalStackRotation,
                        dispatch.IndexedStackEdits, dispatch.InlineMaterializationElision);
                    return new Prepared(null, prepared.Receipt, prepared.Result, localTurns, generation);
                }
                var ins = function.Code[frame.Pc];
                if (dispatch.OrdinaryLocalWorkspaces && frame.CanPrepareOrdinaryBinding(ins.Operation))
                {
                    if (dispatch.SingleBindingReceipts)
                    {
                        var storage = Storage;
                        var single = storage.PrepareSingleUpdate();
                        if (ins.Operation == PortableTypedOperation.Initialize) RequireLocalCapacity(1, 0);
                        var preparedSingle = dispatch.BindingStackSuffix
                            ? frame.PrepareSingleBindingSuffix(ins, storage, single, maxStack)
                            : frame.PrepareSingleBinding(ins, storage, single, maxStack);
                        var localReceipt = preparedSingle.Receipt;
                        ordinaryTurn = new(frame, localReceipt.StartPc, localReceipt.NextPc, null, null,
                            site.Topology.Reentry(localReceipt.StartPc, localReceipt.NextPc), localReceipt, preparedSingle.Result);
                        return new Prepared(null, Owner: localTurns, Generation: generation);
                    }
                    var overlay = Storage.PrepareUpdate();
                    if (ins.Operation == PortableTypedOperation.Initialize) RequireLocalCapacity(1, 0);
                    var receipt = frame.PrepareOrdinaryBinding(ins, overlay, maxStack);
                    ordinaryTurn = new(frame, receipt.StartPc, receipt.NextPc, null, overlay,
                        site.Topology.Reentry(receipt.StartPc, receipt.NextPc), receipt);
                    return new Prepared(null, Owner: localTurns, Generation: generation);
                }
                var workspace = frame.OpenWorkspace();
                var stack = workspace.Stack;
                // Only an explicitly closed set of stack-local operations
                // can omit the binding-version receipt. Unknown/new opcodes,
                // authority checks, and all identity-bearing boundary turns
                // retain the original validation path.
                var bindings = ins.Operation switch
                {
                    PortableTypedOperation.Nop or PortableTypedOperation.Push or
                    PortableTypedOperation.Stack or PortableTypedOperation.Scalar or
                    PortableTypedOperation.Power or PortableTypedOperation.EnterBlock or
                    PortableTypedOperation.Pack or PortableTypedOperation.Project or
                    PortableTypedOperation.Select or PortableTypedOperation.BranchFalse or
                    PortableTypedOperation.Jump => null,
                    _ => Storage.PrepareUpdate()
                };
                using var opcodeProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.OpcodeEvaluation);
                int next = frame.Pc + 1;
                int allocation = 0;
                Operand Pop() => CoreInstruction.Pop(stack);
                Id Target(Operand operand) => operand is Operand.Designation designation
                    ? designation.Identity : throw new InvalidDataException("Expected designation.");
                    switch (ins.Operation)
                    {
                        case PortableTypedOperation.Nop: case PortableTypedOperation.Surrender: break;
                        case PortableTypedOperation.CapabilityActive:
                            // Commit produces the result, never speculative preparation.
                            if (stack.Count >= maxStack) throw new InvalidDataException("Typed temporal stack limit.");
                            break;
                        case PortableTypedOperation.SharedDesignate:
                        {
                            var domain = (EntityDomain.CommonMedium)ins.LiteralType!.Domains!.Domain;
                            if (ins.LiteralType.IsAggregate)
                            {
                                if (!aggregateSlots.TryGetValue(ins.Argument, out var aggregate) || aggregate.DescribeType() != ins.LiteralType.ToEntityType())
                                    throw new InvalidDataException("Aggregate slot type or binder not admitted.");
                                stack.Add(new Operand.MediumDesignation(aggregate));
                                break;
                            }
                            if (!sharedSlots.TryGetValue(ins.Argument, out var slot) ||
                                slot.DomainBinder != domain.Binder || slot.Primitive != ins.LiteralType!.Primitive)
                                throw new InvalidDataException("Common-medium binder is not admitted for this slot.");
                            stack.Add(new Operand.MediumDesignation(new(slot.Medium, slot.Location, domain, slot.Primitive)));
                            break;
                        }
                        case PortableTypedOperation.CreateDesignation:
                        {
                            var domain = (EntityDomain.CommonMedium)ins.LiteralType!.Domains!.Domain;
                            var content = Pop();
                            if (ins.LiteralType.IsAggregate)
                            {
                                if (content is not Operand.AggregateValue value || value.Content.Fingerprint != ins.LiteralType.AggregateFingerprint)
                                    throw new InvalidDataException("Aggregate creation content mismatch.");
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                    aggregate: new(ins.Operation, Creation: new(domain.Binder, value.Content)));
                            }
                            var initial = RuntimeCellOperand.Scalar(content);
                            if (initial.Type != ins.LiteralType!.Primitive || initial.Visibility != PortableEventVisibility.Public)
                                throw new InvalidDataException("Invalid common-medium initial content.");
                            return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                shared: new(ins.Operation, default, RuntimeCellOperand.Canonical(initial.Type, initial.UnsignedBits), 0,
                                    CreationDomain: domain, Primitive: initial.Type));
                        }
                        case PortableTypedOperation.RetireDesignation:
                        {
                            if (Pop() is not Operand.MediumDesignation target ||
                                target.Identity.DescribeType() != ins.LiteralType!.ToEntityType())
                                throw new InvalidDataException("Retirement requires a matching common-medium designation.");
                            if (target.Identity is PortableAggregateDesignation aggregate)
                            {
                                _ = ResolveMedium(aggregate);
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                    aggregate: new(ins.Operation, aggregate));
                            }
                            return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                shared: new(ins.Operation, ResolveMedium(target.Identity), 0, 0, Primitive: target.Identity.Primitive));
                        }
                        case PortableTypedOperation.SharedRead:
                        case PortableTypedOperation.SharedWrite:
                        case PortableTypedOperation.SharedAdd:
                        case PortableTypedOperation.SharedCompareExchange:
                        {
                            if (!sharedSlots.TryGetValue(ins.Argument, out var slot) || slot.Primitive != PrimitiveType.UInt64)
                                throw new InvalidDataException("Legacy shared-slot operation requires UInt64.");
                            ulong operand = ins.Operation == PortableTypedOperation.SharedRead
                                ? 0 : RuntimeCellOperand.Scalar(Pop()).UnsignedBits;
                            ulong expected = ins.Operation == PortableTypedOperation.SharedCompareExchange
                                ? RuntimeCellOperand.Scalar(Pop()).UnsignedBits : 0;
                            if (ins.Operation != PortableTypedOperation.SharedWrite && stack.Count >= maxStack)
                                throw new InvalidDataException("Typed shared result stack limit.");
                            return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                shared: new(ins.Operation, slot.Location, operand, expected));
                        }
                        case PortableTypedOperation.SendAggregateValue:
                        case PortableTypedOperation.ReceiveAggregateValue:
                        {
                            if ((uint)ins.Argument >= (uint)peers.Length)
                                throw new InvalidDataException("Unknown aggregate value pipe peer.");
                            bool send = ins.Operation == PortableTypedOperation.SendAggregateValue;
                            PortableAggregateValue? value = null;
                            if (send)
                            {
                                if (Pop() is not Operand.AggregateValue aggregate ||
                                    aggregate.Content.Fingerprint != ins.AggregateContract!.Fingerprint)
                                    throw new InvalidDataException("Expected exact ordinary aggregate content.");
                                value = aggregate.Content;
                            }
                            else if (stack.Count >= maxStack)
                                throw new InvalidDataException("Aggregate value receive stack limit.");
                            return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                pipe: new(send, ins.Argument, 0, !send, IsAggregateValue: true, Value: value));
                        }
                        case PortableTypedOperation.SendDesignation:
                        case PortableTypedOperation.ReceiveDesignation:
                        case PortableTypedOperation.SendComponent:
                        case PortableTypedOperation.ReceiveComponent:
                        {
                            if ((uint)ins.Argument >= (uint)peers.Length)
                                throw new InvalidDataException("Unknown designation pipe peer slot.");
                            var domain = (EntityDomain.CommonMedium)ins.LiteralType!.Domains!.Domain;
                            bool send = ins.Operation is PortableTypedOperation.SendDesignation or PortableTypedOperation.SendComponent;
                            bool component = ins.Operation is PortableTypedOperation.SendComponent or PortableTypedOperation.ReceiveComponent;
                            PortableMediumDesignation? designation = null;
                            int? leaf = null;
                            if (send && component)
                            {
                                if (Pop() is not Operand.MediumElementDesignation selected || selected.Parent.DescribeType() != ins.LiteralType!.ToEntityType())
                                    throw new InvalidDataException("Expected matching component identity.");
                                _ = ResolveComponent(selected); designation = selected.Parent; leaf = selected.Leaf;
                            }
                            else if (send)
                            {
                                if (Pop() is not Operand.MediumDesignation target || target.Identity.DescribeType() != ins.LiteralType!.ToEntityType())
                                    throw new InvalidDataException("Expected admitted common-medium designation.");
                                _ = ResolveMedium(target.Identity);
                                designation = target.Identity;
                            }
                            else if (stack.Count >= maxStack)
                                throw new InvalidDataException("Designation receive stack limit.");
                            return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                pipe: new(send, ins.Argument, 0, !send, domain, designation, ins.LiteralType!.Primitive, ins.LiteralType.AggregateFingerprint, component, leaf));
                        }
                        case PortableTypedOperation.Send:
                        case PortableTypedOperation.TryReceive:
                        case PortableTypedOperation.Receive:
                        {
                            if ((uint)ins.Argument >= (uint)peers.Length)
                                throw new InvalidDataException("Unknown typed pipe peer slot.");
                            bool send = ins.Operation == PortableTypedOperation.Send;
                            bool blocking = ins.Operation == PortableTypedOperation.Receive;
                            ulong payload = 0;
                            if (send)
                            {
                                var value = RuntimeCellOperand.Scalar(Pop());
                                if (value.Type != ins.PipeType || value.Visibility != PortableEventVisibility.Public)
                                    throw new InvalidDataException("Typed pipe operand type or visibility mismatch.");
                                payload = RuntimeCellOperand.Canonical(value.Type, value.UnsignedBits);
                            }
                            if (!send && stack.Count > maxStack - (blocking ? 1 : 2))
                                throw new InvalidDataException("Typed pipe receive stack limit.");
                            return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                pipe: new(send, ins.Argument, payload, blocking, PayloadType: ins.PipeType));
                        }
                        case PortableTypedOperation.EnterBlock:
                            if (!RuntimeCellOperand.TryEnterBlock(stack, ins.Block!))
                                throw new InvalidDataException("Checked BLOCK input conversion failed.");
                            break;
                        case PortableTypedOperation.Pack:
                        {
                            if (ins.AggregateContract!.ByteCount > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                            var cells = new RuntimeCellValue[ins.AggregateContract.CellCount];
                            for (int i = cells.Length - 1; i >= 0; i--) cells[i] = RuntimeCellOperand.Scalar(Pop());
                            stack.Add(new Operand.AggregateValue(new(ins.AggregateContract, cells)));
                            break;
                        }
                        case PortableTypedOperation.SelectSubtree:
                        {
                            var relative = ins.AggregateContract!.SelectSubtree(ins.Argument);
                            var target = Pop();
                            if (target is Operand.SubtreeDesignation ancestor)
                            {
                                if (ancestor.Selection.Contract!.Fingerprint != ins.AggregateContract.Fingerprint ||
                                    Storage.Describe(ancestor.Parent) != new EntityType.Aggregate(ancestor.Selection.ParentFingerprint))
                                    throw new InvalidDataException("Compound ancestor contract mismatch.");
                                stack.Add(new Operand.SubtreeDesignation(ancestor.Parent, ancestor.Selection.Descend(relative)));
                            }
                            else
                            {
                                var parent = Target(target);
                                if (Storage.Describe(parent) != ins.LiteralType!.ToEntityType())
                                    throw new InvalidDataException("Compound parent contract mismatch.");
                                stack.Add(new Operand.SubtreeDesignation(parent, relative));
                            }
                            break;
                        }
                        case PortableTypedOperation.SelectElement:
                        case PortableTypedOperation.SelectElementDynamic:
                        {
                            int leaf = ins.Operation == PortableTypedOperation.SelectElementDynamic
                                ? ins.AggregateContract!.CheckedIndex(RuntimeCellOperand.Scalar(Pop())) : ins.Argument;
                            var target = Pop();
                            if (target is Operand.SubtreeDesignation subtree)
                            {
                                if (subtree.Selection.Contract!.Fingerprint != ins.AggregateContract!.Fingerprint ||
                                    Storage.Describe(subtree.Parent) != new EntityType.Aggregate(subtree.Selection.ParentFingerprint))
                                    throw new InvalidDataException("Element ancestor contract mismatch.");
                                var selected = subtree.Selection.Descend(ins.AggregateContract.PathForLeaf(leaf));
                                stack.Add(new Operand.ElementDesignation(subtree.Parent, subtree.Selection.RootContract, selected.Offset));
                                break;
                            }
                            if (target is Operand.MediumDesignation { Identity: PortableAggregateDesignation medium })
                            {
                                _ = ResolveMedium(medium);
                                if (medium.DescribeType().Content != ins.LiteralType!.ToEntityType())
                                    throw new InvalidDataException("Element medium parent contract mismatch.");
                                stack.Add(new Operand.MediumElementDesignation(medium, ins.AggregateContract!, leaf));
                            }
                            else
                            {
                                var parent = Target(target);
                                if (Storage.Describe(parent) != ins.LiteralType!.ToEntityType())
                                    throw new InvalidDataException("Element parent contract mismatch.");
                                stack.Add(new Operand.ElementDesignation(parent, ins.AggregateContract!, leaf));
                            }
                            break;
                        }
                        case PortableTypedOperation.Project:
                        {
                            if (Pop() is not Operand.AggregateValue aggregate ||
                                aggregate.Content.Fingerprint != ins.AggregateContract!.Fingerprint)
                                throw new InvalidDataException("Aggregate projection operand mismatch.");
                            stack.Add(new Operand.Value(aggregate.Content.Read(ins.Argument)));
                            break;
                        }
                        case PortableTypedOperation.Push:
                            stack.Add(RuntimeCellOperand.Typed(ins.LiteralType!.Primitive, ins.LiteralBits)); break;
                        case PortableTypedOperation.Designate:
                            stack.Add(frame.Designate(ins.Argument)); break;
                        case PortableTypedOperation.Evaluate:
                        {
                            var target = Pop();
                            if (target is Operand.MediumElementDesignation component)
                            {
                                _ = ResolveComponent(component);
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                    aggregate: new(ins.Operation, component.Parent, Leaf: component.Leaf, LeafContract: component.Contract));
                            }
                            if (target is Operand.MediumDesignation { Identity: PortableAggregateDesignation aggregate })
                            {
                                _ = ResolveMedium(aggregate);
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next), aggregate: new(ins.Operation, aggregate));
                            }
                            if (target is Operand.MediumDesignation medium)
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                    shared: new(PortableTypedOperation.SharedRead, ResolveMedium(medium.Identity),
                                        0, 0, ins.Operation, Primitive: medium.Identity.Primitive));
                            if (target is Operand.ElementDesignation element)
                            {
                                stack.Add(ReadLocalElement(frame, bindings!, element));
                            }
                            else if (target is Operand.SubtreeDesignation subtree)
                            {
                                int bytes = subtree.Selection.Contract!.ByteCount;
                                if (bytes > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                    throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                                stack.Add(bindings!.ReadSubtree(subtree, frame.AccessSubtree));
                                allocation = bytes;
                            }
                            else stack.Add(bindings!.Read(Target(target), frame.AccessBinding));
                            break;
                        }
                        case PortableTypedOperation.Initialize:
                            RequireLocalCapacity(1, 0);
                            bindings!.Initialize(frame.Owned[ins.Argument], RuntimeCellOperand.CanonicalizeTyped(Pop())); break;
                        case PortableTypedOperation.Store:
                        case PortableTypedOperation.StoreResult:
                        {
                            var value = RuntimeCellOperand.CanonicalizeTyped(Pop());
                            var target = Pop();
                            if (target is Operand.MediumElementDesignation component)
                            {
                                _ = ResolveComponent(component);
                                int bytes = component.Contract.ByteCount;
                                if (bytes > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                    throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                    aggregate: new(ins.Operation, component.Parent, Leaf: component.Leaf,
                                        LeafValue: RuntimeCellOperand.Scalar(value), LeafContract: component.Contract), aggregateBytes: bytes);
                            }
                            if (target is Operand.MediumDesignation { Identity: PortableAggregateDesignation aggregate })
                            {
                                _ = ResolveMedium(aggregate);
                                if (value is not Operand.AggregateValue content || content.Content.Fingerprint != aggregate.Contract)
                                    throw new InvalidDataException("Aggregate store content mismatch.");
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next), aggregate: new(ins.Operation, aggregate, Value: content.Content));
                            }
                            if (target is Operand.MediumDesignation medium)
                                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                                    reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next),
                                    shared: new(PortableTypedOperation.SharedWrite, ResolveMedium(medium.Identity),
                                        RuntimeCellOperand.Scalar(value).UnsignedBits, 0, ins.Operation,
                                        ins.Operation == PortableTypedOperation.StoreResult ? value : null, Primitive: medium.Identity.Primitive));
                            Operand stored;
                            if (target is Operand.ElementDesignation element)
                            {
                                allocation = element.Contract.ByteCount;
                                if (allocation > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                    throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                                WriteLocalElement(frame, bindings!, element, value);
                                stored = value;
                            }
                            else if (target is Operand.SubtreeDesignation subtree)
                            {
                                int bytes = subtree.Selection.ParentByteCount;
                                if (bytes > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                    throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                                stored = bindings!.WriteSubtree(subtree, value, frame.AccessSubtree);
                                allocation = bytes;
                            }
                            else stored = bindings!.Write(Target(target), value, frame.AccessBinding);
                            if (ins.Operation == PortableTypedOperation.StoreResult) stack.Add(stored);
                            break;
                        }
                        case PortableTypedOperation.Stack:
                            new CoreInstruction(CoreInstructionKind.Stack, ins.Argument, ins.Opcode).Apply(stack, 0, maxStack);
                            break;
                        case PortableTypedOperation.Scalar:
                        {
                            var right = RuntimeCellOperand.Scalar(stack[^1]);
                            var left = RuntimeCellOperand.IsUnary(ins.Opcode) ? right : RuntimeCellOperand.Scalar(stack[^2]);
                            var type = RuntimeOperandTypes.ScalarResult(ins.Opcode, left.Type, right.Type);
                            if (!RuntimeCellOperand.TryApplyScalar(stack, ins.Opcode, type))
                                throw new InvalidDataException("Typed reference scalar trap.");
                            break;
                        }
                        case PortableTypedOperation.Power:
                        {
                            var right = Pop();
                            var left = Pop();
                            stack.Add(RuntimeCellOperand.Power(left, right, RuntimeCellOperand.Scalar(left).Type));
                            break;
                        }
                        case PortableTypedOperation.Select:
                            next = ins.Selection!.Resolve(RuntimeCellOperand.Bits(Pop()));
                            break;
                        case PortableTypedOperation.IdentityEqual:
                        case PortableTypedOperation.IdentityNotEqual:
                        {
                            var right = Pop();
                            var left = Pop();
                            bool equal;
                            if (left is Operand.MediumElementDesignation || right is Operand.MediumElementDesignation)
                            {
                                (PortableMediumDesignation Parent, int? Leaf) Describe(Operand operand) => operand switch
                                {
                                    Operand.MediumElementDesignation e => (e.Parent, e.Leaf),
                                    Operand.MediumDesignation d => (d.Identity, null),
                                    _ => throw new InvalidDataException("Identity comparison crosses designation domains.")
                                };
                                var aPart = Describe(left); var bPart = Describe(right);
                                if (aPart.Parent.Domain != bPart.Parent.Domain || aPart.Parent.Medium != bPart.Parent.Medium)
                                    throw new InvalidDataException("Identity comparison crosses common-medium domains.");
                                PortableSharedLocationId Resolve(Operand value, PortableMediumDesignation parent) => value is Operand.MediumElementDesignation e ? ResolveComponent(e) : ResolveMedium(parent);
                                equal = Resolve(left, aPart.Parent) == Resolve(right, bPart.Parent) && aPart.Leaf == bPart.Leaf;
                            }
                            else if (left is Operand.MediumDesignation a && right is Operand.MediumDesignation b)
                            {
                                if (a.Identity.DescribeType() != b.Identity.DescribeType())
                                    throw new InvalidDataException("Identity comparison crosses common-medium domains.");
                                equal = ResolveMedium(a.Identity) == ResolveMedium(b.Identity);
                            }
                            else if (left is Operand.SubtreeDesignation || right is Operand.SubtreeDesignation)
                            {
                                if (left is Operand.SubtreeDesignation ls) _ = Storage.Describe(ls.Parent);
                                if (right is Operand.SubtreeDesignation rs) _ = Storage.Describe(rs.Parent);
                                equal = left is Operand.SubtreeDesignation aTree && right is Operand.SubtreeDesignation bTree &&
                                    aTree.Parent == bTree.Parent && aTree.Selection.Equals(bTree.Selection);
                            }
                            else if (left is Operand.ElementDesignation || right is Operand.ElementDesignation)
                            {
                                if (left is Operand.ElementDesignation l) _ = Storage.Describe(l.Parent);
                                if (right is Operand.ElementDesignation rr) _ = Storage.Describe(rr.Parent);
                                equal = left is Operand.ElementDesignation aLeaf && right is Operand.ElementDesignation bLeaf &&
                                    aLeaf.Parent == bLeaf.Parent && aLeaf.Leaf == bLeaf.Leaf && aLeaf.Contract.Fingerprint == bLeaf.Contract.Fingerprint;
                            }
                            else equal = Target(left) == Target(right);
                            stack.Add(RuntimeCellOperand.Typed(PrimitiveType.Bool,
                                equal == (ins.Operation == PortableTypedOperation.IdentityEqual) ? 1UL : 0UL));
                            break;
                        }
                        case PortableTypedOperation.Call:
                        {
                            if (frames.Count >= maxDepth)
                                throw new InvalidDataException("Typed temporal activation depth limit.");
                            int destination = dispatch.Resolve(dispatch.Sites[frame.Plan].Address.Module, ins.Argument);
                            var call = RuntimeCall<int, Operand>.FromStack(destination, stack,
                                dispatch.Sites[destination].Function.ArgumentCount);
                            // Each contextual designation argument occupies a
                            // native loan row, even if rights merge by target.
                            RequireLocalCapacity(call.Arguments.Count, CountLoanRows(call.Arguments));
                            return Proposal(new(RuntimeTurnKind.Call), pc: next,
                                workspace: workspace.Seal(next), bindings: bindings, invocation: call,
                                reentry: dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next));
                        }
                        case PortableTypedOperation.BranchFalse:
                            if (RuntimeCellOperand.Bits(Pop()) == 0) next = ins.Argument;
                            break;
                        case PortableTypedOperation.Jump:
                            if (ins.CompleteBlock is int header &&
                                !RuntimeCellOperand.TryExitBlock(stack, function.Code[header].Block!))
                                throw new InvalidDataException("Checked BLOCK result conversion failed.");
                            next = ins.Argument; break;
                        case PortableTypedOperation.Return:
                        {
                            var result = function.Result.Primitive == PrimitiveType.Void ? null :
                                RuntimeCellOperand.CanonicalizeTyped(Pop());
                            if (result is Operand.Designation designation)
                                frame.Authority.RequireVerifiedReturn(designation.Identity);
                            else if (result is Operand.ElementDesignation element)
                                frame.Authority.RequireVerifiedReturn(new RuntimeEntityAuthority.Target(element.Parent, element.Contract.Fingerprint, element.Leaf));
                            else if (result is Operand.SubtreeDesignation subtree)
                                frame.Authority.RequireVerifiedReturn(RuntimeEntityAuthority.Target.ForSelection(subtree.Parent, subtree.Selection));
                            return Proposal(new(RuntimeTurnKind.ReturnPending), pc: frame.Pc,
                                workspace: workspace.Seal(frame.Pc), bindings: bindings, result: result);
                        }
                        case PortableTypedOperation.Trap: throw new InvalidDataException("Typed reference explicit trap.");
                        default: throw new InvalidDataException("Unsupported typed reference operation.");
                    }

                if (stack.Count > maxStack) throw new InvalidDataException("Typed temporal stack limit.");
                var reentry = dispatch.Sites[frame.Plan].Topology.Reentry(frame.Pc, next);
                // Only successful ordinary local binding instructions
                // reach this path. All resource variants return earlier,
                // all aggregate allocation/authority/lifecycle cases retain
                // their existing proposal representation.
                if (dispatch.OrdinaryTurnReceipts && bindings is not null && allocation == 0 &&
                    decision.Kind == RuntimeTurnKind.Execute &&
                    ins.Operation is PortableTypedOperation.Designate or PortableTypedOperation.Evaluate or
                        PortableTypedOperation.Initialize or PortableTypedOperation.Store or PortableTypedOperation.StoreResult)
                {
                    ordinaryTurn = new(frame, frame.Pc, next, workspace.Seal(next), bindings, reentry);
                    return new Prepared(null, Owner: localTurns, Generation: generation);
                }
                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                    reentry: reentry, aggregateBytes: allocation);
            }
            catch (Exception error) when (error is SyntaxException or InvalidDataException)
            {
                return Proposal(decision, error: error);
            }
        }

        // EventView.Count delegates to EventCount. The identity query uses
        // the exact committed prefix, without opening the historical row.
        private int CommitEventCount => dispatch.StructuralCommitQueries
            ? coordinator.Publication.EventCount : coordinator.Events.Count;
        private PortableRuntimeEventId CommitLastEventId => dispatch.StructuralCommitQueries
            ? coordinator.Publication.LastEventId : coordinator.Events[^1].Id;

        internal void Commit(PortableTurnKey key, Prepared prepared)
        {
            if (key.Context != context) throw new InvalidOperationException("Foreign typed context.");
            // No stale cursor survives any intervening commit or fault.
            hotFrame = null;
            hotPc = -1;
            causalContinuation = false;
            bool local = prepared.LocalWorkspace.IsPresent;
            // Keep the recurrent local path out of the general boundary
            // dispatcher. A receive charge, exhausted fuel, or non-running
            // lifecycle always takes the original path.
            if (local && dispatch.FastLocalCommit && fuel > 0 &&
                pendingReceive is null && execution.Phase == RuntimeExecutionPhase.Running)
            {
                CommitRunningLocal(key, prepared);
                return;
            }
            bool ordinary = !local && prepared.Generic is null && prepared.Owner is not null;
            OrdinaryTurn? ordinaryReceipt = null;
            if (!local)
            {
                causalVisit.Reset();
                learnedMetadataFrame = null;
                jointRegion = null;
            }
            if (local || ordinary)
            {
                if (!ReferenceEquals(prepared.Owner, localTurns) || prepared.Generic is not null)
                    throw new InvalidOperationException("Foreign local turn.");
                localTurns.Consume(prepared.Generation);
                if (ordinary)
                    ordinaryReceipt = ordinaryTurn ?? throw new InvalidOperationException("Missing ordinary turn receipt.");
            }
            else if (prepared.Generic is null)
                throw new InvalidOperationException("Missing prepared turn.");
            // Detach before fuel checks and publication, including faults.
            ordinaryTurn = null;
            var decision = prepared.Decision;
            var proposal = prepared.Generic;
            bool cleanup = decision.Kind is RuntimeTurnKind.Fault or RuntimeTurnKind.Terminate ||
                execution.Phase == RuntimeExecutionPhase.Aborting;
            int before = CommitEventCount;
            try
            {
                // The portable fuel unit is an attempted guest instruction,
                // not its separately journaled lifecycle bookkeeping.
                // CALL and RETURN_PENDING already represent their instruction;
                // root admission, scope transitions and final retirement do not.
                bool charge = !cleanup && decision.Kind is RuntimeTurnKind.Execute or
                    RuntimeTurnKind.Call or RuntimeTurnKind.ReturnPending or RuntimeTurnKind.ScopeTransfer or RuntimeTurnKind.Trap;
                if (charge)
                {
                    if (pendingReceive is { } retained)
                    {
                        var current = frames.Peek();
                        if (decision.Kind != RuntimeTurnKind.Execute ||
                            retained.Activation != current.Live || retained.Pc != current.Pc)
                            throw new InvalidOperationException("Retained receive charge differs from the current instruction.");
                        pendingReceive = null;
                    }
                    else
                    {
                        if (fuel == 0) throw new InvalidDataException("Typed temporal fuel exhausted.");
                        fuel--;
                    }
                }
                else if (cleanup)
                    pendingReceive = null;
                // The authorization point is the committed call or return
                // boundary, not a speculative preparation. A revocation
                // before this check denies the pending operation.
                if (!cleanup && decision.Kind is RuntimeTurnKind.Call or RuntimeTurnKind.ReturnPending)
                {
                    var current = frames.Peek();
                    if (current.CapabilityFrame is { } authorityFrame)
                        runtimeAuthority!.Require(authorityFrame, current.Pc);
                }
                if (local)
                    execution.CommitExecuteTurn(decision, (Context: this, Key: key, Prepared: prepared),
                        static (state, frame) => state.Context.ApplyLocal(state.Key, frame, state.Prepared));
                else if (ordinaryReceipt is { } receipt)
                {
                    // Same ordered commit and execution guard, without transporting
                    // the large binding receipt inside a generic callback tuple.
                    if (dispatch.DirectOrdinaryCommit)
                        ApplyOrdinary(key, execution.RequireExecuteFrame(decision), in receipt);
                    else
                        execution.CommitExecuteTurn(decision, (Context: this, Key: key, Receipt: receipt),
                            static (state, frame) => state.Context.ApplyOrdinary(state.Key, frame, state.Receipt));
                }
                else if (decision.Kind == RuntimeTurnKind.Execute)
                    execution.CommitExecuteTurn(proposal!, (Context: this, Key: key, Proposal: proposal!),
                        static (state, frame) => state.Context.ApplyPrepared(state.Key, frame, state.Proposal));
                else if (decision.Kind == RuntimeTurnKind.Scope && dispatch.Sites[frames.Peek().Plan].Regions is not null)
                    execution.CommitScopeTurn(proposal!, (Context: this, Key: key),
                        static (state, frame, step) => state.Context.Scope(state.Key, frame, step));
                else
                    CommitBoundary(key, proposal!);
            }
            catch (Exception error) when (!cleanup && (error is SyntaxException or InvalidDataException))
            {
                fault = error;
                execution.RequestFault();
                if (CommitEventCount == before)
                {
                    coordinator.RecordTypedFault(key);
                    execution.CommitFault();
                }
            }
        }

        private void CommitRunningLocal(PortableTurnKey key, Prepared prepared)
        {
            if (!ReferenceEquals(prepared.Owner, localTurns) || prepared.Generic is not null)
                throw new InvalidOperationException("Foreign local turn.");
            localTurns.Consume(prepared.Generation);
            ordinaryTurn = null;
            int before = CommitEventCount;
            try
            {
                fuel--;
                if (dispatch.DirectLocalCommit)
                    ApplyLocal(key, execution.RequireExecuteFrame(new(RuntimeTurnKind.Execute)), prepared);
                else
                    execution.CommitExecuteTurn(new RuntimeTurnDecision(RuntimeTurnKind.Execute),
                        (Context: this, Key: key, Prepared: prepared),
                        static (state, frame) => state.Context.ApplyLocal(state.Key, frame, state.Prepared));
            }
            catch (Exception error) when (error is SyntaxException or InvalidDataException)
            {
                fault = error;
                execution.RequestFault();
                if (CommitEventCount == before)
                {
                    coordinator.RecordTypedFault(key);
                    execution.CommitFault();
                }
            }
        }

        private void ApplyOrdinary(PortableTurnKey key, Frame frame, in OrdinaryTurn receipt)
        {
            bool localWorkspace = receipt.LocalWorkspace.IsPresent;
            if (!ReferenceEquals(frame, receipt.Frame) || frame.Pc != receipt.StartPc ||
                (localWorkspace ? receipt.LocalWorkspace.NextPc : receipt.Workspace?.NextPc) != receipt.NextPc)
                throw new InvalidOperationException("Stale ordinary turn workspace.");
            if (localWorkspace) frame.ValidateLocalWorkspace(receipt.LocalWorkspace);
            var instruction = dispatch.Sites[frame.Plan].Function.Code[frame.Pc];
            coordinator.AdmitTypedInstruction(key, frame.Live, frame.Pc);
            using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.ApplyState))
            {
                // Same validation and ownership transfer order as ApplyState.
                if (receipt.SingleBindings.IsPresent)
                {
                    if (!localWorkspace || receipt.Bindings is not null)
                        throw new InvalidOperationException("Invalid single binding receipt.");
                    Storage.ValidateSingle(receipt.SingleBindings);
                    frame.CommitLocalWorkspace(receipt.LocalWorkspace);
                    Storage.CommitSingle(receipt.SingleBindings);
                    singleBindingReceipts++;
                }
                else
                {
                    var bindings = receipt.Bindings ?? throw new InvalidOperationException("Missing binding overlay.");
                    bindings.Validate(Storage);
                    if (localWorkspace) frame.CommitLocalWorkspace(receipt.LocalWorkspace);
                    else frame.CommitWorkspace(receipt.Workspace!);
                    bindings.Commit(Storage);
                }
            }
            if (instruction.Operation == PortableTypedOperation.Initialize)
                initializedIndividuals.Add(frame.Owned[instruction.Argument]);
            frame.Reentry = receipt.Reentry;
            ordinaryTurnReceipts++;
            if (localWorkspace) ordinaryLocalWorkspaceReceipts++;
        }

        private void ApplyLocal(PortableTurnKey key, Frame frame, Prepared prepared)
        {
            // The one-use receipt is consumed before publication. The
            // workspace still enforces frame, PC, generation and ownership.
            var regions = dispatch.Sites[frame.Plan].Regions
                ?? throw new InvalidOperationException("Local turn left its admitted region.");
            // A joint continuation is constructed only from a region of
            // this immutable plan. Its exact activation, frame, PC and
            // interval guard can also prove membership in the local ISA.
            // Every singleton, stale or absent certificate takes the
            // original independent admission check.
            int startPc = frame.Pc;
            var candidate = jointRegion;
            bool reuse = candidate is { } cached && ReferenceEquals(cached.Frame, frame) &&
                cached.Activation == frame.Live && ReferenceEquals(cached.Plan, regions) &&
                cached.NextPc == startPc && cached.Region.Contains(startPc);
            if ((!dispatch.CertifiedRegionAdmission || !reuse) && !regions.Contains(startPc))
                throw new InvalidOperationException("Local turn left its admitted region.");
            frame.ValidateLocalWorkspace(prepared.LocalWorkspace);
            // ValidateLocalWorkspace requires receipt.StartPc == frame.Pc.
            jointRegion = null;
            PortableTypedRegionPlan.Region region;
            bool hasRegion, wasHot;
            if (reuse)
            {
                var certified = candidate!.Value;
                region = certified.Region;
                hasRegion = true;
                wasHot = certified.Hot;
            }
            else
            {
                hasRegion = regions.TryGetRegion(startPc, out region);
                wasHot = hasRegion && frame.IsHotRegion(region.Start);
            }
            // Historical causal visits may warm a new activation's site
            // metadata early, but never authorize a planning continuation.
            // Probe the potentially longer normalized shape only at the
            // region entry. Reuse the metadata hint for this visit, with
            // an exact frame/region guard on every interior instruction.
            if (hasRegion && startPc == region.Start)
            {
                learnedMetadataFrame = null;
                if (!wasHot && region.End - region.Start is > 64 and <= 256)
                {
                    bool localHistory = regions.HasStableCausalVisit(region);
                    bool sharedHistory = !localHistory && regions.HasStableCausalShape(region);
                    if (localHistory || sharedHistory)
                    {
                        learnedMetadataFrame = frame;
                        learnedMetadataRegion = region;
                        if (sharedHistory) sharedCausalShapeHits++;
                    }
                }
            }
            bool learned = reuse ? candidate!.Value.Learned :
                hasRegion && !wasHot && ReferenceEquals(learnedMetadataFrame, frame) &&
                learnedMetadataRegion == region;
            // The coordinator owns allocation and admission of the primary
            // instruction identity. Transport it directly only on success;
            // workspace state and causal observation still follow publication.
            PortableRuntimeEventId occurrence = default;
            var evidence = dispatch.DirectRegionEventIdentity
                ? coordinator.AdmitTypedInstruction(key, frame.Live, frame.Pc, out occurrence,
                    wasHot || learned ? region : null)
                : coordinator.AdmitTypedInstruction(key, frame.Live, frame.Pc,
                    wasHot || learned ? region : null);
            using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.ApplyState))
            {
                if (dispatch.PrevalidatedLocalCommit)
                    frame.CommitPublishedLocalWorkspace(prepared.LocalWorkspace);
                else
                    frame.CommitLocalWorkspace(prepared.LocalWorkspace);
            }
            frame.Reentry = prepared.Reentry;
            if (reuse) jointRegionReuses++;
            if (learned) causalRegionMetadataHints++;
            // Both the immutable region index and the exact joint guard
            // prove startPc is a member. For a unit successor, the
            // exclusive upper bound is therefore sufficient. Keep the
            // full independent interval check as a diagnostic baseline.
            bool continues = hasRegion && (dispatch.CertifiedRegionContinuation
                ? frame.Pc == startPc + 1 && frame.Pc < region.End
                : region.Continues(startPc, frame.Pc));
            if (!continues) learnedMetadataFrame = null;
            if (hasRegion && evidence != PortableCausalContinuation.Unavailable)
            {
                if (causalVisit.Observe(frame.Live, region, startPc,
                    dispatch.DirectRegionEventIdentity ? occurrence : coordinator.Publication.LastEventId, evidence))
                {
                    regions.RecordStableCausalVisit(region);
                    stableCausalRegionVisits++;
                }
                // A branch or other non-linear exit cannot contribute a
                // partial visit to the next region or activation.
                if (!continues) causalVisit.Reset();
            }
            else causalVisit.Reset();
            if (hasRegion)
            {
                bool hot = startPc == region.Start ? frame.ObserveRegion(region.Start) : wasHot;
                // The evidence describes the committed local base only.
                // Static region admission and the existing next-turn guards
                // still prove the specialized planning decision. No work
                // is moved across turns, resources, or causal boundaries.
                bool stable = evidence == PortableCausalContinuation.StableLocalBase;
                bool boundary = evidence == PortableCausalContinuation.Boundary;
                if (stable && startPc == region.Start)
                {
                    int position = coordinator.Publication.EventCount;
                    if (hasPeriodEntry && periodActivation == frame.Live && periodRegion == region)
                        coordinator.Publication.SuggestOperationalPeriod(position - periodEntryPosition);
                    periodActivation = frame.Live;
                    periodRegion = region;
                    periodEntryPosition = position;
                    hasPeriodEntry = true;
                }
                if (!boundary && (hot || stable) && frame.Reentry is null && continues)
                {
                    hotFrame = frame;
                    hotPc = frame.Pc;
                    causalContinuation = stable && !hot;
                    if (stable && dispatch.JointRegionPlanning)
                        jointRegion = new(frame, frame.Live, regions, region, frame.Pc, hot, learned && !hot);
                }
            }
        }

        private void CommitBoundary(PortableTurnKey key, RuntimePreparedTurn<int, Operand, Update, Boundary> proposal)
        {
            // Capture the caller PC before committing the advanced continuation.
            var caller = proposal.Decision.Kind == RuntimeTurnKind.Call ? frames.Peek() : null;
            int? callerPc = caller?.Pc;
            execution.CommitTurn(proposal, f => f, maxDepth,
                () => Enter(key, new(root, [])),
                _ => throw new InvalidOperationException("Typed activation must enter at call admission."),
                (frame, step) => Scope(key, frame, step),
                frame => ApplyPrepared(key, frame, proposal),
                call => Enter(key, call, caller?.Live, callerPc, caller?.CapabilityFrame),
                (caller, result) => { if (result is not null) caller.AppendStack(result); },
                (caller, result) => { if (result is not null) caller.ReserveStack(1, maxStack); },
                (frame, aborted) =>
                {
                    coordinator.LeaveTyped(key, frame.Live, aborted);
                    var address = dispatch.Sites[frame.Plan].Address;
                    activations.Add(new(CommitLastEventId, frame.Live,
                        dispatch.Residences[address.Module].Instance, (uint)address.Function,
                        aborted ? PortableLifecycleKind.Abort : PortableLifecycleKind.Leave));
                    frame.Authority.Close();
                    designationMemoHits += frame.DesignationMemoHits;
                    loanRows -= frame.LoanRows;
                    if (frame.CapabilityFrame is { } authorityFrame)
                        runtimeAuthority!.Close(authorityFrame);
                },
                () => coordinator.RecordTypedFault(key),
                () => coordinator.TerminateSource(key, fault is not null));
        }

        private void ApplyPrepared(PortableTurnKey key, Frame frame, RuntimePreparedTurn<int, Operand, Update, Boundary> proposal)
        {
            var decision = proposal.Decision;
        // CALL publishes the callee entry as its primary event.
        if (proposal.Metadata.Aggregate is { } aggregate)
        {
            proposal.Bindings?.Validate(Storage);
            var typed = coordinator.AggregateInstruction(key, frame.Live, frame.Pc, aggregate.Operation);
            Operand? result = null;
            if (aggregate.Creation is { } creation)
            {
                var created = coordinator.CommitAggregateCreation(key, creation, typed);
                dynamicDesignations.Add(created);
                result = new Operand.MediumDesignation(created);
            }
            else if (aggregate.Operation == PortableTypedOperation.RetireDesignation)
                _ = coordinator.CommitAggregate(key, new(PortableAggregateOperation.Retire, aggregate.Target!), typed);
            else if (aggregate.Leaf is int leaf)
            {
                bool read = aggregate.Operation == PortableTypedOperation.Evaluate;
                var value = coordinator.CommitAggregate(key, new(read ? PortableAggregateOperation.Read : PortableAggregateOperation.Write,
                    aggregate.Target!, aggregate.LeafContract!.PathForLeaf(leaf), aggregate.LeafValue), typed);
                if (read) result = new Operand.Value(value!.Value);
                else if (aggregate.Operation == PortableTypedOperation.StoreResult)
                    result = new Operand.Value(aggregate.LeafValue!.Value);
            }
            else
            {
                var value = coordinator.CommitWholeAggregate(key, aggregate.Target!, aggregate.Value, typed);
                if (aggregate.Operation is PortableTypedOperation.Evaluate or PortableTypedOperation.StoreResult)
                    result = new Operand.AggregateValue(value);
            }
            proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
            if (result is not null) frame.AppendStack(result);
            aggregateAllocatedBytes += proposal.Metadata.AggregateBytes;
        }
        else if (proposal.Metadata.Pipe is { IsAggregateValue: true } valuePipe)
        {
            proposal.Bindings?.Validate(Storage);
            var instruction = dispatch.Sites[frame.Plan].Function.Code[frame.Pc];
            var typed = coordinator.AggregateInstruction(key, frame.Live, frame.Pc, instruction.Operation);
            var received = coordinator.CommitAggregateValuePipe(key, peers[valuePipe.Peer], valuePipe.Send,
                instruction.AggregateContract!, valuePipe.Value, typed);
            if (received.Waiting)
            {
                // Retain the already-charged instruction across suspension.
                pendingReceive = (frame.Live, frame.Pc);
                frame.DiscardWorkspace();
                return;
            }
            proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
            if (received.Value is { } content) frame.AppendStack(new Operand.AggregateValue(content));
        }
        else if (proposal.Metadata.Pipe is { AggregateContract: { } contract } aggregatePipe)
        {
            proposal.Bindings?.Validate(Storage);
            var typed = coordinator.AggregateInstruction(key, frame.Live, frame.Pc,
                aggregatePipe.Component ? (aggregatePipe.Send ? PortableTypedOperation.SendComponent : PortableTypedOperation.ReceiveComponent) :
                (aggregatePipe.Send ? PortableTypedOperation.SendDesignation : PortableTypedOperation.ReceiveDesignation));
            var received = coordinator.CommitAggregatePipe(key, peers[aggregatePipe.Peer], aggregatePipe.Send,
                aggregatePipe.Domain!.Binder, contract, aggregatePipe.Designation as PortableAggregateDesignation, typed, aggregatePipe.Component, aggregatePipe.Leaf);
            if (received.Status == PortableAggregateDeliveryStatus.Waiting)
            {
                // Retain the already-charged instruction across suspension.
                pendingReceive = (frame.Live, frame.Pc);
                frame.DiscardWorkspace();
                return;
            }
            if (received.Status == PortableAggregateDeliveryStatus.Invalidated)
                throw new InvalidDataException("Retired aggregate identity cannot be delivered.");
            var receivedContract = dispatch.Sites[frame.Plan].Function.Code[frame.Pc].AggregateContract!;
            proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
            if (received.Designation is { } designation)
            {
                if (received.Leaf is int leaf)
                {
                    var component = new Operand.MediumElementDesignation(designation, receivedContract, leaf);
                    receivedComponents.Add((component.Parent, component.Contract.Fingerprint, component.Leaf)); frame.AppendStack(component);
                }
                else
                {
                    dynamicDesignations.Add(designation);
                    frame.AppendStack(new Operand.MediumDesignation(designation));
                }
            }
        }
        else if (proposal.Metadata.Shared is { } shared)
        {
            proposal.Bindings?.Validate(Storage);
            if (shared.Operation == PortableTypedOperation.CreateDesignation)
            {
                var created = coordinator.CommitTypedCreation(key, frame.Live, frame.Pc,
                    shared.CreationDomain!, shared.Operand, shared.Primitive);
                dynamicDesignations.Add(created);
                proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
                frame.AppendStack(new Operand.MediumDesignation(created));
            }
            else if (shared.Operation == PortableTypedOperation.RetireDesignation)
            {
                coordinator.CommitTypedRetirement(key, frame.Live, frame.Pc, shared.Location, shared.Primitive);
                proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
            }
            else
            {
                var effect = coordinator.CommitTypedShared(key, frame.Live, frame.Pc,
                    shared.Operation, shared.Location, shared.Operand, shared.Expected, shared.Occurrence, shared.Primitive);
                proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
                if (shared.Operation == PortableTypedOperation.SharedCompareExchange)
                    frame.AppendStack(RuntimeCellOperand.Typed(PrimitiveType.Bool, effect.Written ? 1UL : 0UL));
                else if (shared.Operation != PortableTypedOperation.SharedWrite)
                    frame.AppendStack(RuntimeCellOperand.Typed(shared.Primitive, effect.After));
                else if (shared.StoreResult is { } stored) frame.AppendStack(stored);
            }
        }
        else if (proposal.Metadata.Pipe is { Domain: { } domain } designationPipe)
        {
            proposal.Bindings?.Validate(Storage);
            var received = coordinator.CommitTypedDesignationPipe(key, frame.Live, frame.Pc,
                peers[designationPipe.Peer], designationPipe.Send, domain, designationPipe.Designation, designationPipe.PayloadType);
            if (received.Waiting)
            {
                // Retain the already-charged instruction across suspension.
                pendingReceive = (frame.Live, frame.Pc);
                frame.DiscardWorkspace();
                return;
            }
            proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
            if (received.Designation is { } designation)
            {
                dynamicDesignations.Add(designation);
                frame.AppendStack(new Operand.MediumDesignation(designation));
            }
        }
        else if (proposal.Metadata.Pipe is { } pipe)
        {
            // Resource effects are ordered exclusively at commit.
            // A receive appends its result only after publication.
            proposal.Bindings?.Validate(Storage);
            var received = coordinator.CommitTypedPipe(key, frame.Live, frame.Pc,
                peers[pipe.Peer], pipe.Send, pipe.Payload, pipe.Blocking, pipe.PayloadType);
            if (received.Waiting)
            {
                // Leave PC, stack and binding bank unchanged.
                // A later eligible turn prepares this same occurrence anew.
                // Retain the already-charged instruction across suspension.
                pendingReceive = (frame.Live, frame.Pc);
                frame.DiscardWorkspace();
                return;
            }
            proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
            if (!pipe.Send)
            {
                frame.AppendStack(RuntimeCellOperand.Typed(pipe.PayloadType, received.Payload));
                if (!pipe.Blocking)
                    frame.AppendStack(RuntimeCellOperand.Typed(PrimitiveType.Bool, received.Received ? 1UL : 0UL));
            }
        }
        else
        {
            var instruction = dispatch.Sites[frame.Plan].Function.Code[frame.Pc];
            bool? capabilityActive = null;
            if (instruction.Operation == PortableTypedOperation.CapabilityActive && proposal.Metadata.Error is null)
            {
                if (frame.CapabilityFrame is not { } queryFrame || runtimeAuthority is null)
                    throw new InvalidDataException("CAPABILITY_ACTIVE requires owned authority.");
                proposal.Bindings?.Validate(Storage);
                capabilityActive = coordinator.CommitCapabilityQuery(key, frame.Live, frame.Pc, instruction.Argument,
                    () => runtimeAuthority.IsActive(queryFrame, instruction.Argument));
            }
            else if (instruction.Operation == PortableTypedOperation.Surrender && proposal.Metadata.Error is null)
            {
                if (frame.CapabilityFrame is not { } authorityFrame || runtimeAuthority is null)
                    throw new InvalidDataException("SURRENDER requires owned authority.");
                proposal.Bindings?.Validate(Storage);
                coordinator.CommitCapabilitySurrender(key, frame.Live, frame.Pc, instruction.Argument,
                    () => runtimeAuthority.Surrender(authorityFrame, instruction.Argument));
            }
            else if (decision.Kind != RuntimeTurnKind.Call)
                coordinator.AdmitTypedInstruction(key, frame.Live, frame.Pc);
            if (proposal.Metadata.Error is { } error) throw error;
            proposal.ApplyState(frame, ValidateUpdate, CommitUpdate);
            if (instruction.Operation == PortableTypedOperation.Initialize)
                initializedIndividuals.Add(frame.Owned[instruction.Argument]);
            if (capabilityActive is bool active)
                frame.AppendStack(RuntimeCellOperand.Typed(PrimitiveType.Bool, active ? 1UL : 0UL));
            if (instruction.Operation == PortableTypedOperation.Pack)
                aggregateAllocatedBytes += instruction.AggregateContract!.ByteCount;
            aggregateAllocatedBytes += proposal.Metadata.AggregateBytes;
        }
        frame.Reentry = proposal.Metadata.Reentry;
        }

        private Frame Enter(PortableTurnKey key, RuntimeCall<int, Operand> call,
            PortableActivationId? caller = null, int? callerPc = null,
            PortableNominalRuntimeAuthority.Activation? callerCapability = null)
        {
            using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.ActivationEnter);
            int requiredLoans = CountLoanRows(call.Arguments);
            RequireLocalCapacity(call.Arguments.Count, requiredLoans);
            var authorityFrame = runtimeAuthority?.Enter(call.Target, callerCapability, callerPc ?? -1);
            var address = dispatch.Sites[call.Target].Address;
            var instance = dispatch.Residences[address.Module].Instance;
            var frame = new Frame(call.Target, call.Arguments, dispatch.DesignationMemo, dispatch.SwapLocalScratch)
            {
                Activation = coordinator.EnterTyped(key, instance, checked((uint)address.Function), caller, callerPc),
                CapabilityFrame = authorityFrame,
                LoanRows = requiredLoans
            };
            if (dispatch.InlineOperandStack)
                frame.AttachStackBacking(
                    new ManagedInlineOperandStack(preservePublicReference: dispatch.InlineMaterializationElision),
                    new ManagedInlineOperandStack(preservePublicReference: dispatch.InlineMaterializationElision));
            loanRows += requiredLoans;
            activations.Add(new(CommitLastEventId, frame.Live, instance, (uint)address.Function,
                PortableLifecycleKind.Enter));
            frame.Authority = new RuntimeEntityAuthority(coordinator.Identity, frame.Live, live.Contains);
            return frame;
        }

        private void RetireBinding(Frame frame, int index, Id id)
        {
            frame.RetireDesignation(index, id);
            frame.Owned.Remove(index);
            frame.Authority.RetireOwned(id);
            live.Remove(id);
            initializedIndividuals.Remove(id);
            Storage.Retire(id);
        }

        private void RetireScope(PortableTurnKey key, Frame frame, int region, PortableScopeInstanceId instance)
        {
            coordinator.LeaveScope(key, instance);
            if (dispatch.Sites[frame.Plan].Regions is { } regions)
            {
                foreach (int index in regions.Bindings(region))
                    // An aborted declaration may have admitted only a prefix.
                    // Never retire a different dynamic scope's binding.
                    if (frame.Owned.TryGetValue(index, out var id) && id.Scope == instance)
                        RetireBinding(frame, index, id);
            }
            else
                foreach (int index in frame.Owned.Where(p => p.Value.Scope == instance).Select(p => p.Key).ToArray())
                    RetireBinding(frame, index, frame.Owned[index]);
            // Reentry consumes the old dynamic iteration, not the next one.
            if (frame.Reentry == region) frame.Reentry = null;
        }

        private void DeclareBinding(Frame frame, PortableTypedFunction function, int index, PortableScopeInstanceId instance)
        {
            var type = function.Bindings[index];
            bool readOnly = (type.Modifiers & (TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0;
            Id id = coordinator.Identity.ResolveScopedBindingIdentity(instance, (uint)index);
            frame.Owned.Add(index, id);
            live.Add(id);
            Storage.Declare(id, type.ToEntityType(), readOnly);
            frame.Authority.AdmitOwned(id, readOnly);
        }

        private void DeclareScope(Frame frame, int region, PortableScopeInstanceId instance)
        {
            var site = dispatch.Sites[frame.Plan];
            if (site.Regions is { } regions)
            {
                foreach (int index in regions.Bindings(region))
                    DeclareBinding(frame, site.Function, index, instance);
            }
            else
                for (int i = 0; i < site.Function.Bindings.Count; i++)
                    if (site.Topology.Owner(i) == region)
                        DeclareBinding(frame, site.Function, i, instance);
        }

        private PortableScopeInstanceId AdmitScope(PortableTurnKey key, Frame frame) =>
            coordinator.EnterScope(key, frame.Live);

        private void Scope(PortableTurnKey key, Frame frame, RuntimeScopeStep step)
        {
            using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.LexicalScope);
            frame.ScopeStack.Commit(step, (Context: this, Key: key, Frame: frame),
                static (state, _) => state.Context.AdmitScope(state.Key, state.Frame),
                static (state, region, instance) => state.Context.RetireScope(state.Key, state.Frame, region, instance),
                static (state, region, instance) => state.Context.DeclareScope(state.Frame, region, instance));
            if (execution.Phase != RuntimeExecutionPhase.Aborting && frame.Arguments is { } args)
            {
                var loans = args.Select(a => a switch
                {
                    Operand.Designation d => (RuntimeEntityAuthority.Target?)new RuntimeEntityAuthority.Target(d.Identity),
                    Operand.ElementDesignation e => new RuntimeEntityAuthority.Target(e.Parent, e.Contract.Fingerprint, e.Leaf),
                    Operand.SubtreeDesignation s => RuntimeEntityAuthority.Target.ForSelection(s.Parent, s.Selection),
                    _ => null
                }).ToArray();
                if (frames.Count == 1) frame.Authority.AdmitSourceLoans(null, []);
                else frame.Authority.AdmitVerifiedPathLoans(frames.Caller.Authority, loans, summaries[frame.Plan]);
                for (int i = 0; i < args.Count; i++)
                {
                    Storage.Initialize(frame.Owned[i], RuntimeCellOperand.CanonicalizeTyped(args[i]));
                    initializedIndividuals.Add(frame.Owned[i]);
                }
                frame.CompleteEntry();
            }
        }
    }
}
