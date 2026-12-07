using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Diagnostics.Tracing;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;
using Outcome = Ubytec.Language.Operations.RuntimeExecutionSession.Outcome<Ubytec.Language.Portable.PortableTypedTemporalResult>;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

if (args is ["regional-affine-pairs"])
{
    var pairBaseline = RegionalPairLoop(new ProfileOptions("regional-affine-cycles"));
    var pairCandidate = RegionalPairLoop(new ProfileOptions("regional-affine-pairs"));
    var pairOrdinary = RegionalPairLoop(new ProfileOptions("adaptive"));
    var pairRun = pairCandidate();
    using (var snapshot = pairRun.Snapshot)
    {
        Check(pairRun, null, 1);
        var result = pairRun.Results[0];
        if (result.AffinePairCycleInstructions < 32000 ||
            result.AffinePairCycleInstructions != 8 * result.AffinePairCycleIterations ||
            result.AffinePairCycleIntervals is < 1 or > 9)
            throw new InvalidDataException("Coupled affine cycle composition coverage mismatch.");
        Console.WriteLine($"affine_pair_coverage,{pairRun.Events.Count},{result.AffinePairCycleInstructions},{result.AffinePairCycleIterations},{result.AffinePairCycleIntervals}");
    }
    RunPairedWorkloads("affine-pair-loop", null, 1, "paired_affine_pairs", 24, [pairBaseline, pairCandidate]);
    RunPairedWorkloads("affine-pair-loop", null, 1, "paired_pairs_vs_scalar", 24, [pairOrdinary, pairCandidate]);
    return;
}

if (args is ["regional-affine-cycles"])
{
    foreach (bool mixed in new[] { false, true })
    {
        string cycleWorkload = mixed ? "affine-mix-loop" : "affine-add-loop";
        Func<Outcome> baseline = mixed ? RegionalAffineLoop(new ProfileOptions("regional-scalar-affine")) :
            RegionalScalarLoop(new ProfileOptions("regional-scalar-affine"));
        Func<Outcome> candidate = mixed ? RegionalAffineLoop(new ProfileOptions("regional-affine-cycles")) :
            RegionalScalarLoop(new ProfileOptions("regional-affine-cycles"));
        var run = candidate();
        using (var snapshot = run.Snapshot)
        {
            Check(run, null, 1);
            var result = run.Results[0];
            if (result.AffineCycleInstructions < 32000 ||
                result.AffineCycleIterations < 320 || result.AffineCycleIntervals is < 1 or > 10)
                throw new InvalidDataException("Affine cycle composition coverage mismatch.");
            Console.WriteLine($"affine_cycle_coverage,{cycleWorkload},{run.Events.Count},{result.AffineCycleInstructions},{result.AffineCycleIterations},{result.AffineCycleIntervals},{result.AffineArithmeticOperations}");
        }
        RunPairedWorkloads(cycleWorkload, null, 1, "paired_affine_cycles", 24, [baseline, candidate]);
        Func<Outcome> ordinary = mixed ? RegionalAffineLoop(new ProfileOptions("adaptive")) :
            RegionalScalarLoop(new ProfileOptions("adaptive"));
        RunPairedWorkloads(cycleWorkload, null, 1, "paired_cycles_vs_scalar", 24, [ordinary, candidate]);
    }
    return;
}

if (args is ["regional-affine"])
{
    foreach (bool mixed in new[] { false, true })
    {
        string affineWorkload = mixed ? "affine-mix-loop" : "affine-add-loop";
        Func<Outcome> baseline = mixed ? RegionalAffineLoop(new ProfileOptions("regional-scalar-certified")) :
            RegionalScalarLoop(new ProfileOptions("regional-scalar-certified"));
        Func<Outcome> candidate = mixed ? RegionalAffineLoop(new ProfileOptions("regional-scalar-affine")) :
            RegionalScalarLoop(new ProfileOptions("regional-scalar-affine"));
        var run = candidate();
        using (var snapshot = run.Snapshot)
        {
            Check(run, null, 1);
            var result = run.Results[0];
            if (result.AffineIntervals < 300 || result.AffineArithmeticOperations < 15000)
                throw new InvalidDataException("Affine compiler coverage mismatch.");
            Console.WriteLine($"regional_affine_coverage,{affineWorkload},{run.Events.Count},{result.VirtualScalarInstructions},{result.AffineIntervals},{result.AffineArithmeticOperations}");
        }
        RunPairedWorkloads(affineWorkload, null, 1, "paired_regional_affine", 24, [baseline, candidate]);
        Func<Outcome> ordinary = mixed ? RegionalAffineLoop(new ProfileOptions("adaptive")) :
            RegionalScalarLoop(new ProfileOptions("adaptive"));
        RunPairedWorkloads(affineWorkload, null, 1, "paired_affine_vs_scalar", 24, [ordinary, candidate]);
    }
    return;
}

if (args is ["regional-certificates"])
{
    foreach (bool scalar in new[] { false, true })
    {
        string certificateWorkload = scalar ? "scalar-region-loop" : "long-loop";
        string variant = scalar ? "regional-scalar" : "regional-nop";
        Func<Outcome> baseline = scalar ? RegionalScalarLoop(new ProfileOptions(variant + "-virtual")) :
            LongLoop(new ProfileOptions(variant + "-virtual"));
        Func<Outcome> candidate = scalar ? RegionalScalarLoop(new ProfileOptions(variant + "-certified")) :
            LongLoop(new ProfileOptions(variant + "-certified"));
        var run = candidate();
        using (var snapshot = run.Snapshot)
        {
            Check(run, null, 1);
            var result = run.Results[0];
            long intervals = scalar ? result.VirtualScalarIntervals : result.VirtualNopIntervals;
            long instructions = scalar ? result.VirtualScalarInstructions : result.VirtualNopInstructions;
            if (instructions < 30000 || result.RegionalCertificateHits < 300 ||
                result.RegionalCertificateMisses == 0 ||
                result.RegionalCertificateHits + result.RegionalCertificateMisses != intervals)
                throw new InvalidDataException("Resident regional certificate coverage mismatch.");
            Console.WriteLine($"regional_certificate_coverage,{certificateWorkload},{instructions},{intervals},{result.RegionalCertificateHits},{result.RegionalCertificateMisses}");
        }
        RunPairedWorkloads(certificateWorkload, null, 1, "paired_regional_certificates", 24, [baseline, candidate]);
    }
    return;
}

if (args is ["regional-scalar"])
{
    var scalar = RegionalScalarLoop(new ProfileOptions("adaptive"));
    var virtualized = RegionalScalarLoop(new ProfileOptions("regional-scalar-virtual"));
    var run = virtualized();
    using (var snapshot = run.Snapshot)
    {
        Check(run, null, 1);
        var result = run.Results[0];
        if (result.VirtualScalarIntervals == 0 || result.VirtualScalarInstructions < 30000)
            throw new InvalidDataException("Virtual scalar path was not exercised.");
        Console.WriteLine($"virtual_scalar_coverage,{run.Events.Count},{result.VirtualScalarIntervals},{result.VirtualScalarInstructions}");
    }
    RunPairedWorkloads("scalar-region-loop", null, 1, "paired_regional_scalar", 24, [scalar, virtualized]);

    var baselineFinite = RegionalScalarFinite(new ProfileOptions("adaptive"));
    var candidateFinite = RegionalScalarFinite(new ProfileOptions("regional-scalar-virtual"));
    var finite = candidateFinite();
    using (var snapshot = finite.Snapshot)
    {
        Check(finite, 257, 1);
        if (finite.Results[0].VirtualScalarInstructions < 200)
            throw new InvalidDataException("Finite scalar workload did not use virtual regions.");
    }
    RunPairedWorkloads("scalar-region-finite", 257, 1, "paired_regional_scalar", 24, [baselineFinite, candidateFinite]);
    return;
}

if (args is ["regional-nop"])
{
    var scalar = Workload("long-loop", new ProfileOptions("adaptive"));
    var grouped = Workload("long-loop", new ProfileOptions("regional-nop-rounds"));
    var virtualized = Workload("long-loop", new ProfileOptions("regional-nop-virtual"));
    var run = virtualized();
    using (var snapshot = run.Snapshot)
    {
        Check(run, null, 1);
        var result = run.Results[0];
        if (result.VirtualNopIntervals == 0 || result.VirtualNopInstructions < 30000)
            throw new InvalidDataException("Virtual regional path was not exercised.");
        Console.WriteLine($"virtual_nop_coverage,{run.Events.Count},{result.VirtualNopIntervals},{result.VirtualNopInstructions}");
    }
    RunPairedWorkloads("long-loop", null, 1, "paired_regional_rounds", 24, [scalar, grouped]);
    RunPairedWorkloads("long-loop", null, 1, "paired_regional_virtual", 24, [scalar, virtualized]);
    RunPairedWorkloads("long-loop", null, 1, "paired_virtual_vs_grouped", 24, [grouped, virtualized]);
    return;
}

if (args is ["region-prefix"])
{
    RegionPrefixProbe.Run();
    return;
}

if (args.Length == 1 && args[0] == "inline-stack-kernel")
{
    RunInlineStackKernel();
    RunInlineRotationKernel();
    return;
}
if (args.Length == 2 && args[0] == "allocations")
{
    ReportAllocations(args[1]);
    return;
}
if (args.Length is < 2 or > 3 || args[0] is not ("scalar" or "two-serial" or "two-parallel" or "pipes" or "long-loop" or "stack-shallow" or "stack-deep") ||
    args[1] is not ("measure" or "trace" or "ablation" or "binary-ablation"))
    throw new ArgumentException("Expected <scalar|two-serial|two-parallel|pipes|long-loop|stack-shallow|stack-deep> <measure|trace|ablation> [disabled|adaptive|inline-operand-stack|inline-operand-stack-legacy], <scalar|two-serial|two-parallel|pipes> binary-ablation or allocations <nettrace>.");

string workload = args[0];
string mode = args.Length == 3 ? args[2] : "disabled";
if (mode is not ("disabled" or "adaptive" or "inline-operand-stack" or "inline-operand-stack-legacy") ||
    (args[1] == "ablation" && mode is not ("disabled" or "adaptive")))
    throw new ArgumentException("Unknown profile mode or unsupported ablation mode.");
long? expected = workload switch
{
    "long-loop" => null,
    "pipes" => 256,
    "stack-shallow" => ExpectedStack(8),
    "stack-deep" => ExpectedStack(128),
    _ => ExpectedScalar()
};
int expectedContexts = workload is "scalar" or "long-loop" or "stack-shallow" or "stack-deep" ? 1 : 2;
if (args[1] == "binary-ablation")
{
    if (args.Length != 2 || workload is not ("scalar" or "two-serial" or "two-parallel" or "pipes"))
        throw new ArgumentException("Binary ablation requires a supported source workload and no extra mode.");
    RunBinaryAblation(workload, expected, expectedContexts);
    return;
}
if (args[1] == "ablation")
{
    // Run the consolidation comparisons before the long diagnostic suite.
    // These are independent paired measurements, not sums of prior deltas.
    RunPairedFastCommit(workload, expected, expectedContexts, "adaptive-callback",
        "paired_direct_ordinary_commit", "adaptive", pairs: 24);
    RunPairedFastCommit(workload, expected, expectedContexts, "adaptive-callback",
        "paired_region_bundle", "region-bundle", pairs: 24);
    RunPairedFastCommit(workload, expected, expectedContexts, "adaptive-callback",
        "paired_region_binding_bundle", "region-binding-bundle", pairs: 24);
    RunPairedFastCommit(workload, expected, expectedContexts, "adaptive",
        "paired_region_increment", "region-binding-bundle", pairs: 24);
    if (workload is "stack-shallow" or "stack-deep")
    {
        // Keep these probes focused: isolate the two recent movement
        // specializations, and compare the combined differential route.
        RunPairedFastCommit(workload, expected, expectedContexts, "no-extended-stack-suffix", "paired_extended_suffix");
        RunPairedFastCommit(workload, expected, expectedContexts, "no-local-stack-rotation", "paired_rotation");
        RunPairedFastCommit(workload, expected, expectedContexts, "no-indexed-stack-edits", "paired_indexed_edits");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_small_integer_memo", "public-small-integer-memo");
        RunPairedFastCommit(workload, expected, expectedContexts, "no-local-stack-suffix", "paired_all_suffix");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_direct_local_commit", "direct-local-commit");
        RunPairedFastCommit(workload, expected, expectedContexts, "no-fused-predecessor-read", "paired_fused_predecessor_read");
        RunPairedFastCommit(workload, expected, expectedContexts, "no-last-event-identity", "paired_last_event_identity");
        RunPairedFastCommit(workload, expected, expectedContexts, "no-context-head-coordinates", "paired_context_head_coordinates");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_general_context_head", "general-context-head");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_structural_commit_queries", "structural-commit-queries");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_certified_region_admission", "certified-region-admission");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_certified_region_continuation", "certified-region-continuation");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_direct_region_event_identity", "direct-region-event-identity");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_prevalidated_local_commit", "prevalidated-local-commit");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_inline_operand_stack", "inline-operand-stack");
        RunPairedFastCommit(workload, expected, expectedContexts, "inline-operand-stack-legacy", "paired_inline_elision", "inline-operand-stack");
        return;
    }
    RunAblation(workload, expected, expectedContexts);
    RunPairedFastCommit(workload, expected, expectedContexts);
    RunPairedFastCommit(workload, expected, expectedContexts, "no-fused-predecessor-read", "paired_fused_predecessor_read");
    RunPairedFastCommit(workload, expected, expectedContexts, "no-last-event-identity", "paired_last_event_identity");
    RunPairedFastCommit(workload, expected, expectedContexts, "no-context-head-coordinates", "paired_context_head_coordinates");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_general_context_head", "general-context-head");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_structural_commit_queries", "structural-commit-queries");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_certified_region_admission", "certified-region-admission");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_certified_region_continuation", "certified-region-continuation");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_direct_region_event_identity", "direct-region-event-identity");
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_prevalidated_local_commit", "prevalidated-local-commit");
    if (workload is "scalar" or "two-serial" or "two-parallel" or "pipes")
        RunPairedFastCommit(workload, expected, expectedContexts, "no-general-predecessor-reuse", "paired_general_predecessor_reuse");
    if (workload is "scalar" or "long-loop" or "two-parallel")
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_direct_local_commit", "direct-local-commit");
    if (workload == "two-parallel")
    {
        RunPairedFastCommit(workload, expected, expectedContexts, "no-adaptive-backoff", "paired_backoff");
        RunPairedFastCommit(workload, expected, expectedContexts, "no-adaptive-gap-serial", "paired_gap_serial");
    }
    if (workload is "two-parallel" or "two-serial")
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_stable_dispatch", "stable-round-dispatch");
    if (workload is "scalar" or "two-serial" or "two-parallel")
        RunPairedFastCommit(workload, expected, expectedContexts, "no-public-boolean-memo", "paired_boolean_memo");
    RunPairedFastCommit(workload, expected, expectedContexts, "no-local-scratch-swap", "paired_scratch_swap");
    if (workload is "long-loop" or "scalar" or "two-parallel")
        RunPairedFastCommit(workload, expected, expectedContexts, "no-unchanged-local-stack", "paired_unchanged_stack");
    if (workload is "scalar" or "two-parallel" or "two-serial" or "pipes")
        RunPairedFastCommit(workload, expected, expectedContexts, "no-local-stack-suffix", "paired_stack_suffix");
    if (workload is "scalar" or "two-parallel" or "two-serial")
        RunPairedFastCommit(workload, expected, expectedContexts, "no-binding-stack-suffix", "paired_binding_suffix");
    if (workload is "scalar" or "two-parallel" or "two-serial")
        RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_small_integer_memo", "public-small-integer-memo");
    RunPairedFastCommit(workload, expected, expectedContexts, "adaptive", "paired_inline_operand_stack", "inline-operand-stack");
    if (workload is "scalar" or "two-serial" or "two-parallel" or "pipes")
        RunPairedFastCommit(workload, expected, expectedContexts, "inline-operand-stack-legacy", "paired_inline_elision", "inline-operand-stack");
    return;
}
Func<Outcome> execute = Workload(workload, new ProfileOptions(mode));
int expectedEvents;
{
    var warm = execute();
    using var baseline = warm.Snapshot;
    Check(warm, expected, expectedContexts);
    expectedEvents = warm.Events.Count;
    var check = execute();
    using var captured = check.Snapshot;
    Check(check, expected, expectedContexts);
    CheckReplay(warm, check);
}
for (int i = 0; i < 3; i++)
    ExecuteAndDispose(execute, expected, expectedContexts, expectedEvents);

Console.WriteLine($"profile,workload={workload},runtime={Environment.Version},processors={Environment.ProcessorCount},events_per_session={expectedEvents},causal_mode={mode}");
if (args[1] == "trace")
{
    var timer = Stopwatch.StartNew();
    long sessions = 0;
    do
    {
        ExecuteAndDispose(execute, expected, expectedContexts, expectedEvents);
        sessions++;
    } while (timer.Elapsed < TimeSpan.FromSeconds(8));
    Console.WriteLine($"trace_completed,{workload},{sessions},{sessions * expectedEvents}");
}
else
{
    using var process = Process.GetCurrentProcess();
    Console.WriteLine("workload,sample,events,elapsed_ns,cpu_ms,allocated_bytes,gen0,gen1,gen2,working_set_bytes,peak_working_set_bytes");
    for (int i = 0; i < 7; i++)
    {
        long allocated = GC.GetTotalAllocatedBytes(true);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        TimeSpan cpu = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        ExecuteAndDispose(execute, expected, expectedContexts, expectedEvents);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        TimeSpan cpuUsed = process.TotalProcessorTime - cpu;
        process.Refresh();
        Console.WriteLine(FormattableString.Invariant(
            $"{workload},{i},{expectedEvents},{elapsed:F0},{cpuUsed.TotalMilliseconds:F3},{bytes},{GC.CollectionCount(0)-g0},{GC.CollectionCount(1)-g1},{GC.CollectionCount(2)-g2},{process.WorkingSet64},{process.PeakWorkingSet64}"));
    }
    // Full collections are deliberately outside the throughput measurements.
    // Approximate managed heap retained by a completed result and snapshot.
    Console.WriteLine("retained_heap,workload,sample,before_bytes,while_result_live_bytes,delta_bytes");
    for (int i = 0; i < 3; i++)
    {
        long before = GC.GetTotalMemory(true);
        long after = MeasureRetained(execute, expected, expectedContexts, expectedEvents);
        Console.WriteLine($"retained_heap,{workload},{i},{before},{after},{after-before}");
    }
}

static Func<Outcome> Workload(string workload, ProfileOptions options) =>
    workload switch
    {
        "pipes" => Pipes(options),
        "long-loop" => LongLoop(options),
        "stack-shallow" => StackMovement(8, options),
        "stack-deep" => StackMovement(128, options),
        _ => Scalar(workload, options)
    };

static Outcome Execute(IReadOnlyList<PortableTypedFunction> functions, int[] roots, int fuel,
    bool parallel, ProfileOptions options, IReadOnlyList<PortableTypedPipeGrant>? pipes = null) =>
    PortableTypedTemporal.Run(functions, roots, fuel: fuel, parallel: parallel, pipes: pipes,
        causalMode: options.Name == "disabled" ? PortableLiveCausalMode.Disabled :
            options.Name == "sparse" ? PortableLiveCausalMode.Sparse : PortableLiveCausalMode.Adaptive,
        causalPlanningFeedback: options.Name != "no-feedback",
        causalShapeMemo: options.Name != "no-shapes",
        causalFrontierReuse: options.Name != "no-frontier",
        causalAdaptivePreparation: options.Name != "fixed-parallel",
        jointRegionPlanning: options.Name != "no-joint",
        operationalPeriodHints: options.Name != "no-period-hints",
        longInstructionPeriods: options.Name != "no-long-periods",
        instructionGeometrySharing: options.Name != "no-geometry-sharing",
        localCausalAdvance: options.Name != "no-local-advance",
        fusedPredecessorRead: options.Name != "no-fused-predecessor-read",
        generalPredecessorReuse: options.Name != "no-general-predecessor-reuse",
        lastEventIdentity: options.Name != "no-last-event-identity",
        contextHeadCoordinates: options.Name != "no-context-head-coordinates",
        generalContextHead: options.Name == "general-context-head",
        structuralCommitQueries: options.Name == "structural-commit-queries",
        certifiedRegionAdmission: options.Name is "certified-region-admission" or "region-bundle" or "region-binding-bundle",
        certifiedRegionContinuation: options.Name is "certified-region-continuation" or "region-bundle" or "region-binding-bundle",
        directRegionEventIdentity: options.Name is "direct-region-event-identity" or "region-bundle" or "region-binding-bundle",
        prevalidatedLocalCommit: options.Name is "prevalidated-local-commit" or "region-bundle" or "region-binding-bundle",
        adaptivePreparationHistory: options.Name != "reset-adaptive-history",
        ordinaryTurnReceipts: options.Name != "no-ordinary-receipts",
        ordinaryLocalWorkspaces: options.Name != "no-ordinary-local-workspaces",
        singleBindingReceipts: options.Name != "no-single-binding-receipts",
        designationMemo: options.Name != "no-designation-memo",
        primitiveTypeMemo: options.Name != "no-primitive-type-memo",
        fastLocalCommit: options.Name != "no-fast-local-commit",
        directLocalCommit: options.Name == "direct-local-commit",
        directOrdinaryCommit: options.Name is not ("adaptive-callback" or "region-bundle"),
        adaptiveRecheckBackoff: options.Name != "no-adaptive-backoff",
        adaptiveGapSerial: options.Name != "no-adaptive-gap-serial",
        stableRoundDispatch: options.Name == "stable-round-dispatch",
        publicBooleanMemo: options.Name != "no-public-boolean-memo",
        swapLocalScratch: options.Name != "no-local-scratch-swap",
        unchangedLocalStack: options.Name != "no-unchanged-local-stack",
        localStackSuffix: options.Name != "no-local-stack-suffix",
        bindingStackSuffix: options.Name != "no-binding-stack-suffix",
        extendedStackSuffix: options.Name != "no-extended-stack-suffix",
        localStackRotation: options.Name != "no-local-stack-rotation",
        indexedStackEdits: options.Name != "no-indexed-stack-edits",
        publicSmallIntegerMemo: options.Name == "public-small-integer-memo",
        inlineOperandStack: options.Name is "inline-operand-stack" or "inline-operand-stack-legacy",
        inlineMaterializationElision: options.Name != "inline-operand-stack-legacy",
        regionalNopExecution: options.Name == "regional-nop-rounds",
        regionalNopPublication: options.Name is "regional-nop-virtual" or "regional-nop-certified",
        regionalScalarPublication: options.Name is "regional-scalar-virtual" or "regional-scalar-certified" or "regional-scalar-affine" or "regional-affine-cycles" or "regional-affine-pairs",
        regionalCertificates: options.Name is "regional-nop-certified" or "regional-scalar-certified" or "regional-scalar-affine" or "regional-affine-cycles" or "regional-affine-pairs",
        regionalAffine: options.Name is "regional-scalar-affine" or "regional-affine-cycles" or "regional-affine-pairs",
        regionalAffineCycles: options.Name is "regional-affine-cycles" or "regional-affine-pairs",
        regionalAffinePairs: options.Name == "regional-affine-pairs");

static Func<Outcome> RegionalPairLoop(ProfileOptions options)
{
    var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
    PortableTypedInstruction[] code = [
        new(Op.Push, LiteralType: type, LiteralBits: 1),
        new(Op.Push, LiteralType: type, LiteralBits: 0),
        new(Op.Stack, Opcode: 0x14),
        new(Op.Push, LiteralType: type, LiteralBits: 33),
        new(Op.Scalar, Opcode: 0x22),
        new(Op.Stack, Opcode: 0x16),
        new(Op.Scalar, Opcode: 0x20),
        new(Op.Stack, Opcode: 0x14),
        new(Op.Scalar, Opcode: 0x25),
        new(Op.Jump, 2)];
    PortableTypedFunction[] functions = [new([], 0, type, code)];
    return () => Execute(functions, [0], 32768, false, options);
}

static Func<Outcome> RegionalAffineLoop(ProfileOptions options)
{
    var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
    var code = new List<PortableTypedInstruction> { new(Op.Push, LiteralType: type, LiteralBits: 1) };
    for (int i = 0; i < 48; ++i)
    {
        code.Add(new(Op.Push, LiteralType: type, LiteralBits: (ulong)(i + 2)));
        code.Add(new(Op.Scalar, Opcode: (byte)(0x20 + i % 3)));
    }
    code.Add(new(Op.Jump, 1));
    PortableTypedFunction[] functions = [new([], 0, type, code)];
    return () => Execute(functions, [0], 32768, false, options);
}

static Func<Outcome> RegionalScalarLoop(ProfileOptions options)
{
    var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
    var code = new List<PortableTypedInstruction> { new(Op.Push, LiteralType: type, LiteralBits: 1) };
    for (int i = 0; i < 48; ++i)
    {
        code.Add(new(Op.Push, LiteralType: type, LiteralBits: 2));
        code.Add(new(Op.Scalar, Opcode: 0x20));
    }
    code.Add(new(Op.Jump, 1));
    PortableTypedFunction[] functions = [new([], 0, type, code)];
    return () => Execute(functions, [0], 32768, false, options);
}

static Func<Outcome> RegionalScalarFinite(ProfileOptions options)
{
    var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
    var code = new List<PortableTypedInstruction> { new(Op.Push, LiteralType: type, LiteralBits: 1) };
    for (int i = 0; i < 128; ++i)
    {
        code.Add(new(Op.Push, LiteralType: type, LiteralBits: 2));
        code.Add(new(Op.Scalar, Opcode: 0x20));
    }
    code.Add(new(Op.Nop));
    code.Add(new(Op.Return));
    PortableTypedFunction[] functions = [new([], 0, type, code)];
    return () => Execute(functions, [0], 512, false, options);
}

static Func<Outcome> LongLoop(ProfileOptions options)
{
    var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
    // Fuel exhaustion is intentional and checked. Repeated actual
    // occurrences expose the 97-site journal pattern.
    var code = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), 96)
        .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray();
    PortableTypedFunction[] functions = [new([], 0, type, code)];
    int[] roots = [0];
    return () => Execute(functions, roots, 32768, false, options);
}

// Keep the admitted loop identical except for the invariant stack prefix.
// Use distinct values so an incorrect rotation cannot hide behind equal
// operand contents. The return is an independent expected permutation.
static Func<Outcome> StackMovement(int depth, ProfileOptions options)
{
    const int iterations = 2047;
    var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
    PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: type, LiteralBits: value);
    var code = new List<PortableTypedInstruction> { Push(iterations), new(Op.Initialize, 0) };
    for (int i = 1; i <= depth; ++i) code.Add(Push((ulong)i));
    int loop = code.Count;
    code.AddRange([
        new(Op.Stack, Opcode: 0x14), new(Op.Stack, Opcode: 0x15),
        new(Op.Stack, Opcode: 0x1A), new(Op.Stack, Opcode: 0x1B),
        new(Op.Stack, 5, 0x1E),
        new(Op.Stack, Opcode: 0x13), new(Op.Stack, Opcode: 0x12),
        new(Op.Stack, Opcode: 0x16), new(Op.Stack, Opcode: 0x12),
        new(Op.Stack, depth - 1, 0x1D), new(Op.Stack, Opcode: 0x12),
        new(Op.Stack, depth - 1, 0x1E),
        new(Op.Stack, depth - 1, 0x1D), new(Op.Stack, depth, 0x18),
        new(Op.Stack, Opcode: 0x13), new(Op.Stack, Opcode: 0x17),
        Push(2), Push(3), new(Op.Power), new(Op.Stack, Opcode: 0x12),
        new(Op.Designate, 0), new(Op.Designate, 0), new(Op.Evaluate),
        new(Op.Scalar, Opcode: 0x26), new(Op.StoreResult)]);
    int branch = code.Count;
    code.Add(new(Op.BranchFalse, branch + 2));
    code.Add(new(Op.Jump, loop));
    code.AddRange([new(Op.Initialize, 1), new(Op.Stack, Opcode: 0x0D),
        new(Op.Designate, 1), new(Op.Evaluate), new(Op.Return)]);
    PortableTypedFunction[] functions = [new([type, type], 0, type, code.ToArray())];
    int[] roots = [0];
    return () => Execute(functions, roots, 100_000, false, options);
}

static long ExpectedStack(int depth)
{
    // One iteration rotates the last six entries in this exact order.
    // Copy/drop, duplicate/nip and power/drop have no net effect.
    int[] values = Enumerable.Range(1, depth).ToArray();
    (int Depth, int Count)[] rotations = [(2, 1), (3, 1), (4, 2), (6, 2), (6, 1)];
    for (int iteration = 0; iteration < 2047; ++iteration)
    {
        foreach (var (size, count) in rotations)
        {
            int start = depth - size;
            var original = values.AsSpan(start, size).ToArray();
            for (int i = 0; i < size; ++i)
                values[start + i] = original[(i + count) % size];
        }
        // Both ROLL and copy-bottom/drop-original rotate the whole stack.
        int first = values[0], second = values[1];
        Array.Copy(values, 2, values, 0, depth - 2);
        values[^2] = first;
        values[^1] = second;
    }
    return values[^1];
}

static string ScalarSource() => """
        process A = Main
        module (name:"profile",version:"0.1",author:"Ubytec")
        {
            func Main() -> t_uint64
            {
                t_uint64 i 0;
                t_uint64 x 123;
                while @i < 2048UL;
                    x = (@x * 33UL + @i) & 1048575UL;
                    ++i;
                end;
                return @x;
            }
        }
        """;

static Func<Outcome> Scalar(string mode, ProfileOptions options)
{
    var batch = PortableTypedProcessSource.Compile(ScalarSource());
    var plan = PortableTypedBinary.DecodeModule(batch.Image);
    int[] roots = Enumerable.Repeat(batch.Entries[0], mode == "scalar" ? 1 : 2).ToArray();
    return () => Execute(plan.Functions, roots, 2048 * 48 + 256,
        mode == "two-parallel", options);
}

static Func<Outcome> Pipes(ProfileOptions options)
{
    const int messages = 256;
    var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
    PortableTypedInstruction Push(ulong value) => new(Op.Push, LiteralType: type, LiteralBits: value);
    var sends = new List<PortableTypedInstruction>();
    var receives = new List<PortableTypedInstruction>();
    for (int i = 1; i <= messages; i++)
    {
        sends.Add(Push((ulong)i));
        sends.Add(new(Op.Send, 1));
        receives.Add(new(Op.Receive, 0));
        if (i != messages) receives.Add(new(Op.Stack, Opcode: 0x12));
    }
    sends.Add(Push(0));
    sends.Add(new(Op.Return));
    receives.Add(new(Op.Return));
    PortableTypedFunction[] functions = [new([], 0, type, sends.ToArray()), new([], 0, type, receives.ToArray())];
    int[] roots = [0, 1];
    PortableTypedPipeGrant[] pipes = [new(0, 1)];
    return () => Execute(functions, roots, 4096, false, options, pipes);
}

// Both timed routes consume the same compiler-produced UBCM bytes. Source
// compilation and fixture construction are outside the measured interval;
// binary decoding, verification, loan inference and execution are inside.
static void RunBinaryAblation(string workload, long? expected, int contexts)
{
    const string pipeSource = """
        process A = Producer
        process B = Consumer
        A >-> B : t_uint64
        module (name:"profile_pipes",version:"0.1",author:"Ubytec")
        {
            func Producer() -> t_uint64
            {
                t_uint64 i 1;
                while @i < 257UL;
                    call send_B(@i);
                    ++i;
                end;
                return 0UL;
            }
            func Consumer() -> t_uint64
            {
                t_uint64 i 0;
                t_uint64 value 0;
                while @i < 256UL;
                    value = receive_A();
                    ++i;
                end;
                return @value;
            }
        }
        """;
    string source = workload == "pipes" ? pipeSource : contexts == 2
        ? ScalarSource().Replace("process A = Main", "process A = Main\nprocess B = Main", StringComparison.Ordinal)
        : ScalarSource();
    byte[] image = PortableTypedProcessSource.Compile(source).Image;
    string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image));
    Console.WriteLine($"binary_image,{workload},{image.Length},{digest}");
    bool parallel = workload == "two-parallel";
    int fuel = 100_000;
    string[] names = ["disabled-conservative", "disabled-optimized", "adaptive-conservative", "adaptive-optimized"];
    Func<Outcome>[] variants = Enumerable.Range(0, 4).Select(index => (Func<Outcome>)(() =>
        PortableTypedTemporal.RunProcessModule(image, fuel: fuel, parallel: parallel,
            causalMode: index < 2 ? PortableLiveCausalMode.Disabled : PortableLiveCausalMode.Adaptive,
            closedReferenceOptimizations: (index & 1) != 0))).ToArray();
    RunBinaryFactorial(workload, expected, contexts, names, variants);
    if (digest != Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image)))
        throw new InvalidDataException("Profile binary image changed.");
}

// Four-treatment Williams design: every treatment appears once at each
// position and every ordered adjacent treatment pair occurs once per cycle.
// Do not compare sequential Disabled/Adaptive blocks or sum median deltas.
static void RunBinaryFactorial(string workload, long? expected, int contexts,
    string[] names, Func<Outcome>[] variants)
{
    const int blocks = 24;
    int[][] orders = [[0, 1, 3, 2], [1, 2, 0, 3], [2, 3, 1, 0], [3, 0, 2, 1]];
    int events;
    {
        var baseline = variants[0]();
        using var a = baseline.Snapshot;
        Check(baseline, expected, contexts);
        events = baseline.Events.Count;
        if (baseline.IndexedCausalEvents != 0 || baseline.Results.Any(r => r.OrdinaryTurnReceipts != 0))
            throw new InvalidDataException("Unexpected conservative Disabled profile.");
        for (int index = 1; index < variants.Length; ++index)
        {
            var candidate = variants[index]();
            using var b = candidate.Snapshot;
            Check(candidate, expected, contexts);
            CheckReplay(baseline, candidate);
            if (!PortableSnapshotResources.ReplayEquals(a.Resources, b.Resources) ||
                !a.Journal.SequenceEqual(b.Journal) || !a.Pending.SequenceEqual(b.Pending) ||
                !a.Observations.SequenceEqual(b.Observations) || a.Round != b.Round ||
                candidate.IndexedCausalEvents != (index < 2 ? 0 : events) ||
                candidate.Results.Any(r => r.OrdinaryTurnReceipts > 0) != ((index & 1) != 0))
                throw new InvalidDataException("Binary factorial parity or policy activation mismatch.");
            Console.WriteLine($"binary_factorial_receipts,{workload},{names[index]},{candidate.IndexedCausalEvents},{candidate.Results.Sum(r => r.OrdinaryTurnReceipts)},{candidate.Results.Sum(r => r.JointRegionReuses)},{candidate.CausalFrontierReuses},{candidate.CausalSerialPreparationRounds},{candidate.CausalParallelPreparationRounds}");
        }
    }
    int sessions = Math.Clamp((32768 + events - 1) / events, 1, 16);
    var ns = new double[blocks, 4];
    var bytes = new long[blocks, 4];
    Console.WriteLine("binary_factorial,workload,block,position,variant,sessions,events_per_session,elapsed_ns,allocated_bytes,gen0,gen1,gen2");
    for (int block = -4; block < blocks; ++block)
    {
        int[] order = orders[(block + 4) % orders.Length];
        for (int position = 0; position < order.Length; ++position)
        {
            int index = order[position];
            long allocated = GC.GetTotalAllocatedBytes(true);
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long start = Stopwatch.GetTimestamp();
            for (int session = 0; session < sessions; ++session)
                ExecuteAndDispose(variants[index], expected, contexts, events);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
            long used = GC.GetTotalAllocatedBytes(true) - allocated;
            if (block < 0) continue;
            ns[block, index] = elapsed;
            bytes[block, index] = used;
            Console.WriteLine(FormattableString.Invariant(
                $"binary_factorial,{workload},{block},{position},{names[index]},{sessions},{events},{elapsed:F0},{used},{GC.CollectionCount(0)-g0},{GC.CollectionCount(1)-g1},{GC.CollectionCount(2)-g2}"));
        }
    }
    static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }
    Console.WriteLine("binary_factorial_absolute,workload,variant,blocks,median_ns_per_session,median_bytes_per_session");
    for (int index = 0; index < variants.Length; ++index)
    {
        double latency = Median(Enumerable.Range(0, blocks).Select(b => ns[b, index] / sessions));
        double allocation = Median(Enumerable.Range(0, blocks).Select(b => (double)bytes[b, index] / sessions));
        Console.WriteLine(FormattableString.Invariant(
            $"binary_factorial_absolute,{workload},{names[index]},{blocks},{latency:F0},{allocation:F0}"));
    }
    (string Metric, int Baseline, int Candidate)[] contrasts =
    [
        ("policy_disabled", 0, 1), ("policy_adaptive", 2, 3),
        ("index_conservative", 0, 2), ("index_optimized", 1, 3),
        ("joint_vs_conservative_disabled", 0, 3)
    ];
    Console.WriteLine("binary_factorial_contrast,workload,metric,blocks,median_ratio,median_delta_pct,candidate_wins,median_bytes_delta_per_event");
    foreach (var (metric, baseline, candidate) in contrasts)
    {
        double[] ratios = Enumerable.Range(0, blocks).Select(b => ns[b, candidate] / ns[b, baseline]).ToArray();
        double ratio = Median(ratios);
        double allocation = Median(Enumerable.Range(0, blocks).Select(b =>
            (double)(bytes[b, candidate] - bytes[b, baseline]) / (sessions * (long)events)));
        Console.WriteLine(FormattableString.Invariant(
            $"binary_factorial_contrast,{workload},{metric},{blocks},{ratio:F6},{(ratio-1)*100:F3},{ratios.Count(r => r < 1)},{allocation:F6}"));
    }
    double interaction = Median(Enumerable.Range(0, blocks).Select(b =>
        (ns[b, 3] / ns[b, 2]) / (ns[b, 1] / ns[b, 0])));
    Console.WriteLine(FormattableString.Invariant(
        $"binary_factorial_interaction,{workload},{blocks},{interaction:F6},{(interaction-1)*100:F3}"));

    // Approximate retained managed heap; collections outside all timings.
    for (int block = 0; block < orders.Length; ++block)
        foreach (int index in orders[block])
        {
            long before = GC.GetTotalMemory(true);
            long retained = MeasureRetained(variants[index], expected, contexts, events) - before;
            Console.WriteLine($"binary_factorial_retained,{workload},{block},{names[index]},{retained}");
        }
}

static long ExpectedScalar()
{
    ulong x = 123;
    for (ulong i = 0; i < 2048; i++) x = (x * 33 + i) & 1048575;
    return (long)x;
}

static void Check(Outcome run, long? expected, int contexts)
{
    if (run.Results.Count != contexts)
        throw new InvalidDataException("Profile result count mismatch.");
    for (int i = 0; i < contexts; i++)
    {
        if (expected is null)
        {
            if (run.Results[i].Fault is not InvalidDataException fault ||
                fault.Message != "Typed temporal fuel exhausted." || run.Results[i].RemainingFuel != 0)
                throw new InvalidDataException("Expected fuel exhaustion in recurrent profile.", run.Results[i].Fault);
            continue;
        }
        long value = expected == 256 && contexts == 2 && i == 0 ? 0 : expected.Value;
        if (run.Results[i].Fault is not null || run.Results[i].Value?.Bits != value)
            throw new InvalidDataException("Profile result mismatch.", run.Results[i].Fault);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void ExecuteAndDispose(Func<Outcome> execute, long? expected, int contexts, int events)
{
    var run = execute();
    using var snapshot = run.Snapshot;
    Check(run, expected, contexts);
    if (run.Events.Count != events) throw new InvalidDataException("Event count changed.");
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long MeasureRetained(Func<Outcome> execute, long? expected, int contexts, int events)
{
    var run = execute();
    using var snapshot = run.Snapshot;
    Check(run, expected, contexts);
    if (run.Events.Count != events) throw new InvalidDataException("Event count changed.");
    long bytes = GC.GetTotalMemory(true);
    GC.KeepAlive(run);
    return bytes;
}

static void CheckReplay(Outcome baseline, Outcome candidate)
{
    if (!PortableSnapshotTrace.ReplayEquals(baseline.Snapshot.Trace, candidate.Snapshot.Trace) ||
        !PortableSnapshotContexts.ReplayEquals(baseline.Snapshot.Contexts, candidate.Snapshot.Contexts) ||
        baseline.Events.Count != candidate.Events.Count || baseline.Results.Count != candidate.Results.Count)
        throw new InvalidDataException("Profile workload replay mismatch.");
    for (int i = 0; i < baseline.Results.Count; i++)
    {
        var a = baseline.Results[i];
        var b = candidate.Results[i];
        if (!Equals(a.Value, b.Value) || a.RemainingFuel != b.RemainingFuel ||
            a.Fault?.GetType() != b.Fault?.GetType() || a.Fault?.Message != b.Fault?.Message)
            throw new InvalidDataException("Profile workload result mismatch.");
    }
}

static void RunAblation(string workload, long? expected, int contexts)
{
    string[] names = ["adaptive", "disabled", "sparse", "no-feedback", "no-shapes",
        "no-frontier", "fixed-parallel", "no-joint", "no-period-hints",
        "no-long-periods", "no-geometry-sharing", "no-local-advance", "reset-adaptive-history", "no-ordinary-receipts", "no-ordinary-local-workspaces", "no-single-binding-receipts", "no-designation-memo", "no-primitive-type-memo", "no-fast-local-commit", "no-adaptive-backoff", "no-adaptive-gap-serial", "stable-round-dispatch", "no-public-boolean-memo", "no-local-scratch-swap", "no-unchanged-local-stack", "no-local-stack-suffix", "no-binding-stack-suffix", "no-extended-stack-suffix", "no-local-stack-rotation", "no-indexed-stack-edits", "public-small-integer-memo"];
    var variants = names.Select(name => Workload(workload, new ProfileOptions(name))).ToArray();
    int events;
    // Replay equivalence is checked outside the timed interval. All
    // variants execute the same admitted program on the same runner.
    {
        var reference = variants[0]();
        using var snapshot = reference.Snapshot;
        Check(reference, expected, contexts);
        events = reference.Events.Count;
        for (int i = 0; i < variants.Length; ++i)
        {
            var run = variants[i]();
            using var trace = run.Snapshot;
            Check(run, expected, contexts);
            CheckReplay(reference, run);
        }
    }
    const int samples = 7;
    var elapsed = new double[names.Length, samples];
    var bytes = new long[names.Length, samples];
    Console.WriteLine("ablation,workload,variant,sample,events,elapsed_ns,allocated_bytes,gen0,gen1,gen2,causal_events,frontier_reuses,serial_rounds,parallel_rounds,joint_reuses,shape_hits,period_hints,period_hint_hits,predicted_pages,prediction_fallbacks,long_periods,longest_period,geometry_hits,local_causal_advances,adaptive_training_rounds,adaptive_history_resumes,ordinary_turn_receipts,ordinary_local_workspace_receipts,single_binding_receipts,designation_memo_hits,adaptive_serial_gap_rounds,stable_round_dispatches");
    for (int sample = -2; sample < samples; ++sample)
        for (int pass = 0; pass < names.Length; ++pass)
        {
            // Rotate and reverse order to reduce systematic warmup/drift bias.
            int index = ((sample + 2) + (sample % 2 == 0 ? pass : names.Length - pass - 1)) % names.Length;
            long allocated = GC.GetTotalAllocatedBytes(true);
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long start = Stopwatch.GetTimestamp();
            var run = variants[index]();
            using var snapshot = run.Snapshot;
            Check(run, expected, contexts);
            if (run.Events.Count != events) throw new InvalidDataException("Event count changed.");
            double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
            long used = GC.GetTotalAllocatedBytes(true) - allocated;
            if (sample < 0) continue;
            elapsed[index, sample] = ns;
            bytes[index, sample] = used;
            Console.WriteLine(FormattableString.Invariant(
                $"ablation,{workload},{names[index]},{sample},{events},{ns:F0},{used},{GC.CollectionCount(0)-g0},{GC.CollectionCount(1)-g1},{GC.CollectionCount(2)-g2},{run.IndexedCausalEvents},{run.CausalFrontierReuses},{run.CausalSerialPreparationRounds},{run.CausalParallelPreparationRounds},{run.Results.Sum(r => r.JointRegionReuses)},{run.Results.Sum(r => r.SharedCausalShapeHits)},{run.OperationalPeriodHints},{run.OperationalPeriodHintHits},{run.PredictedInstructionPages},{run.InstructionPredictionFallbacks},{run.LearnedLongInstructionPeriods},{run.LongestLearnedInstructionPeriod},{run.InstructionGeometryHits},{run.LocalCausalAdvanceHits},{run.AdaptiveTrainingRounds},{run.AdaptiveHistoryResumes},{run.Results.Sum(r => r.OrdinaryTurnReceipts)},{run.Results.Sum(r => r.OrdinaryLocalWorkspaceReceipts)},{run.Results.Sum(r => r.SingleBindingReceipts)},{run.Results.Sum(r => r.DesignationMemoHits)},{run.AdaptiveSerialGapRounds},{run.StableRoundDispatches}"));
        }
    Console.WriteLine("ablation_median,workload,variant,events,median_ns,median_allocated_bytes,ns_per_event,bytes_per_event");
    for (int i = 0; i < names.Length; ++i)
    {
        int row = i;
        double ns = Enumerable.Range(0, samples).Select(j => elapsed[row, j]).Order().ElementAt(samples / 2);
        long used = Enumerable.Range(0, samples).Select(j => bytes[row, j]).Order().ElementAt(samples / 2);
        Console.WriteLine(FormattableString.Invariant(
            $"ablation_median,{workload},{names[i]},{events},{ns:F0},{used},{ns/events:F3},{(double)used/events:F3}"));
    }
}

// Short sessions are disproportionately affected by GC, JIT and host
// scheduling. Compare adjacent, order-balanced batches on the same runner,
// and report the median of within-pair ratios (not a ratio of two medians).
static void RunPairedFastCommit(string workload, long? expected, int contexts,
    string baselineVariant = "no-fast-local-commit", string metric = "paired_commit",
    string candidateVariant = "adaptive", int pairs = 12)
{
    var variants = new[] { Workload(workload, new ProfileOptions(baselineVariant)),
        Workload(workload, new ProfileOptions(candidateVariant)) };
    RunPairedWorkloads(workload, expected, contexts, metric, pairs, variants);
}

static void RunPairedWorkloads(string workload, long? expected, int contexts, string metric,
    int pairs, Func<Outcome>[] variants)
{
    if (pairs < 2 || (pairs & 1) != 0) throw new ArgumentOutOfRangeException(nameof(pairs));
    int events;
    {
        var baseline = variants[0]();
        using var a = baseline.Snapshot;
        var candidate = variants[1]();
        using var b = candidate.Snapshot;
        Check(baseline, expected, contexts);
        Check(candidate, expected, contexts);
        CheckReplay(baseline, candidate);
        events = baseline.Events.Count;
    }

    // Repeat small sessions without changing their guest program or
    // including explicit collections in the measured interval.
    int sessions = Math.Clamp((32768 + events - 1) / events, 1, 16);
    var timeRatios = new double[pairs];
    var byteDeltas = new double[pairs];
    Console.WriteLine($"{metric},workload,pair,first,sessions,events_per_session,baseline_ns,candidate_ns,baseline_bytes,candidate_bytes,baseline_gen0,candidate_gen0,baseline_gen1,candidate_gen1,baseline_gen2,candidate_gen2,ratio");
    for (int pair = -2; pair < pairs; ++pair)
    {
        var measured = new (double Ns, long Bytes, int Gen0, int Gen1, int Gen2)[2];
        int first = pair & 1;
        for (int pass = 0; pass < 2; ++pass)
        {
            int index = first ^ pass;
            long allocated = GC.GetTotalAllocatedBytes(true);
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long start = Stopwatch.GetTimestamp();
            for (int session = 0; session < sessions; ++session)
                ExecuteAndDispose(variants[index], expected, contexts, events);
            double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
            measured[index] = (ns, GC.GetTotalAllocatedBytes(true) - allocated,
                GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2);
        }
        if (pair < 0) continue;
        var a = measured[0];
        var b = measured[1];
        double ratio = b.Ns / a.Ns;
        timeRatios[pair] = ratio;
        byteDeltas[pair] = (double)(b.Bytes - a.Bytes) / (sessions * (long)events);
        Console.WriteLine(FormattableString.Invariant(
            $"{metric},{workload},{pair},{(first == 0 ? "baseline" : "candidate")},{sessions},{events},{a.Ns:F0},{b.Ns:F0},{a.Bytes},{b.Bytes},{a.Gen0},{b.Gen0},{a.Gen1},{b.Gen1},{a.Gen2},{b.Gen2},{ratio:F6}"));
    }
    static double Median(double[] values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }
    Console.WriteLine($"{metric}_summary,workload,pairs,sessions,events_per_session,median_ratio,median_delta_pct,candidate_wins,median_bytes_delta_per_event");
    double median = Median(timeRatios);
    Console.WriteLine(FormattableString.Invariant(
        $"{metric}_summary,{workload},{pairs},{sessions},{events},{median:F6},{(median - 1) * 100:F3},{timeRatios.Count(r => r < 1)},{Median(byteDeltas):F6}"));
}

// Isolate the representation from admission, journal and scheduler costs.
// This is a kernel probe, not an end-to-end runtime speedup.
static void RunInlineStackKernel()
{
    const int iterations = 100_000, pairs = 12;
    const int operations = iterations * 2;
    foreach (int depth in new[] { 8, 128 })
    {
        var type = PrimitiveType.UInt64;
        var input = Enumerable.Range(1, depth)
            .Select(i => RuntimeCellOperand.Typed(type, (ulong)i)).ToArray();
        IList<Operand> Create(bool inline)
        {
            if (!inline) return new List<Operand>(input);
            var stack = new ManagedInlineOperandStack(depth);
            stack.Replace(input);
            return stack;
        }

        (double Ns, long Bytes) Measure(int variant)
        {
            var stack = Create(variant != 0);
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            if (variant == 2)
            {
                var concrete = (ManagedInlineOperandStack)stack;
                for (int i = 0; i < iterations; ++i)
                    if (!concrete.TryApplyScalar(0x25, type) || !concrete.TryApplyScalar(0x26, type))
                        throw new InvalidDataException("Unexpected direct kernel trap.");
            }
            else
            {
                for (int i = 0; i < iterations; ++i)
                    if (!RuntimeCellOperand.TryApplyScalar(stack, 0x25, type) ||
                        !RuntimeCellOperand.TryApplyScalar(stack, 0x26, type))
                        throw new InvalidDataException("Unexpected kernel trap.");
            }
            double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            if (stack.Count != depth || !stack.SequenceEqual(input))
                throw new InvalidDataException("Inline stack kernel value mismatch.");
            return (ns, bytes);
        }

        foreach (int candidate in new[] { 1, 2 })
        {
            var metric = candidate == 1 ? "inline_stack" : "inline_direct_stack";
            var ratios = new double[pairs];
            var bytesDelta = new double[pairs];
            Console.WriteLine($"{metric}_pair,depth,pair,operations,baseline_ns,inline_ns,baseline_bytes,inline_bytes,ratio");
            for (int pair = -2; pair < pairs; ++pair)
            {
                (double Ns, long Bytes) a, b;
                if ((pair & 1) == 0) { a = Measure(0); b = Measure(candidate); }
                else { b = Measure(candidate); a = Measure(0); }
                if (pair < 0) continue;
                ratios[pair] = b.Ns / a.Ns;
                bytesDelta[pair] = (double)(b.Bytes - a.Bytes) / operations;
                Console.WriteLine(FormattableString.Invariant(
                    $"{metric}_pair,{depth},{pair},{operations},{a.Ns:F0},{b.Ns:F0},{a.Bytes},{b.Bytes},{ratios[pair]:F6}"));
            }
            static double Median(double[] values)
            {
                var sorted = values.Order().ToArray();
                return (sorted[5] + sorted[6]) / 2;
            }
            Console.WriteLine($"{metric}_summary,depth,pairs,operations,median_ratio,median_delta_pct,candidate_wins,median_bytes_delta_per_operation");
            double median = Median(ratios);
            Console.WriteLine(FormattableString.Invariant(
                $"{metric}_summary,{depth},{pairs},{operations},{median:F6},{(median - 1) * 100:F3},{ratios.Count(r => r < 1)},{Median(bytesDelta):F6}"));
        }
    }
}

static void RunInlineRotationKernel()
{
    const int iterations = 100_000, pairs = 12;
    foreach (var (depth, count) in new[] { (2, 1), (3, 1), (4, 2), (6, 2), (128, 1) })
    {
        var input = Enumerable.Range(1, depth)
            .Select(i => RuntimeCellOperand.Typed(PrimitiveType.UInt64, (ulong)i)).ToArray();
        (double Ns, long Bytes) Measure(bool optimized)
        {
            var stack = new ManagedInlineOperandStack(depth);
            stack.Replace(input);
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            if (optimized)
                for (int i = 0; i < iterations; ++i) stack.RotateSuffix(depth, count);
            else
                for (int i = 0; i < iterations; ++i)
                    for (int j = 0; j < count; ++j) stack.MoveCellToTop(0);
            double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            int shift = (iterations * count) % depth;
            if (stack.Count != depth || !stack.SequenceEqual(input.Skip(shift).Concat(input.Take(shift))))
                throw new InvalidDataException("Inline rotation kernel permutation mismatch.");
            return (ns, bytes);
        }
        var ratios = new double[pairs];
        var delta = new double[pairs];
        Console.WriteLine("inline_rotation_pair,depth,count,pair,operations,baseline_ns,candidate_ns,baseline_bytes,candidate_bytes,ratio");
        for (int pair = -2; pair < pairs; ++pair)
        {
            (double Ns, long Bytes) a, b;
            if ((pair & 1) == 0) { a = Measure(false); b = Measure(true); }
            else { b = Measure(true); a = Measure(false); }
            if (pair < 0) continue;
            ratios[pair] = b.Ns / a.Ns;
            delta[pair] = (double)(b.Bytes - a.Bytes) / iterations;
            Console.WriteLine(FormattableString.Invariant(
                $"inline_rotation_pair,{depth},{count},{pair},{iterations},{a.Ns:F0},{b.Ns:F0},{a.Bytes},{b.Bytes},{ratios[pair]:F6}"));
        }
        static double Median(double[] values)
        {
            var sorted = values.Order().ToArray();
            return (sorted[5] + sorted[6]) / 2;
        }
        double median = Median(ratios);
        Console.WriteLine("inline_rotation_summary,depth,count,pairs,operations,median_ratio,median_delta_pct,candidate_wins,median_bytes_delta_per_operation");
        Console.WriteLine(FormattableString.Invariant(
            $"inline_rotation_summary,{depth},{count},{pairs},{iterations},{median:F6},{(median - 1) * 100:F3},{ratios.Count(r => r < 1)},{Median(delta):F6}"));
    }
}

static void ReportAllocations(string path)
{
    // AllocationTick is sampled/weighted, not an exact per-type allocation census.
    var types = new Dictionary<string, (long Samples, long Bytes)>(StringComparer.Ordinal);
    using var source = new EventPipeEventSource(path);
    source.Clr.GCAllocationTick += data =>
    {
        string type = string.IsNullOrEmpty(data.TypeName) ? "<unknown>" : data.TypeName;
        var prior = types.GetValueOrDefault(type);
        types[type] = (prior.Samples + 1, prior.Bytes + data.AllocationAmount64);
    };
    source.Process();
    if (types.Count == 0) throw new InvalidDataException("No allocation ticks captured.");
    long total = types.Values.Sum(t => t.Bytes);
    Console.WriteLine($"allocation_tick_estimate_total,{total},types,{types.Count}");
    Console.WriteLine("estimated_bytes,samples,type");
    foreach (var item in types.OrderByDescending(t => t.Value.Bytes).Take(40))
        Console.WriteLine($"{item.Value.Bytes},{item.Value.Samples},{item.Key}");
}

internal readonly record struct ProfileOptions(string Name);
