# Bidirectional runtime parity — P1/P2 merge gate

Baseline reviewed: `d1c250816877e3dfb0df7b9aaf95e7e92d3807a4`. This is a working capability ledger, not a declaration of conformance. The required set is the union of existing P1/P2 capabilities of **both** runtimes under the common specification. .NET is an independent reference, not the sole source of features. Rows can be split as the audit uncovers finer contracts. A source/test path is evidence of an implementation or fixture, not evidence that the full row has passed both runtimes.

Status: **open** = known missing counterpart or unresolved coverage; **partial** = mechanisms/fixtures in both, full differential evidence outstanding; **audit** = exact feature correspondence still to establish. No row is closed merely because CI passes on its current subset.


## Machine-readable conformance gate

See [CONFORMANCE.md](CONFORMANCE.md) and [conformance-manifest.json](conformance-manifest.json). The ordinary CI gate validates inventory drift, generated scalar fixtures and exact executed TRX evidence for scoped complete rows; the separate strict closure mode rejects all open runtime and language/form dispositions. The existing counts remain a reviewed inventory, not an effort percentage. Opt-in benchmark methods returning early in ordinary CI are not evidence of actual benchmark execution.

## Atomic capability ledger — 2026-12-07

Reviewed **code** head: `7f2724ac6fd9e7e92895208d54246f9bb469a9d7`. Evidence: [Linux .NET job](https://github.com/Universal-Byte-Code/ubytec-interpreter/actions/runs/47787377096/job/146520833338) (3,359 passing tests plus 179 in an additional run; no skips reported in the latter), [Windows .NET job](https://github.com/Universal-Byte-Code/ubytec-interpreter/actions/runs/47787377096/job/146520832699), [9 successful PR workflows](https://github.com/Universal-Byte-Code/ubytec-interpreter/actions?query=head_sha%3A7f2724ac6fd9e7e92895208d54246f9bb469a9d7). This documentation-only inventory does not claim CI on a subsequent documentation commit. Every named test below was observed passing in the Linux job logs (not merely discovered by source search). Test case counts are log occurrences, not independent capabilities. Tests in `Ubytec.Tests/PortableSelfHostedTemporalTests*.cs` and `PortableSelfHostedCausalHistoryBenchmarkTests.cs` are linked by exact method name. No new test was executed here.

The atomic rows supersede broad status labels for tracking, not the normative requirements. **COMPLETE (scoped)** means the precise listed contract in the stated profile is implemented and supported by executed paired runtime or independent admission evidence; it does not close its parent family, other type/operation combinations or the final merge gate. A raw verifier contract can be complete as a raw verifier contract, never as guest execution. **EVIDENCE (not closed)** means a passing specific test exists, possibly a managed comparison at a kernel or staging entry or native-only oracle; remaining integration, paired evidence or boundary coverage is not assumed. **BOTH / audit** means both implementations are reported in the architectural inventory; exact coverage still to establish. **PARTIAL / gap** means a known incomplete integration or contract, not necessarily absent code. **MANAGED / native gap** means the managed feature exists and the reviewed native executable counterpart is missing in the identified profile. **NATIVE / managed gap** reserved for confirmed inverse gaps, not inferred from unreviewed code. **AUDIT** means exact correspondence or gap direction is unknown. A named passing test in an EVIDENCE row is not a full conformance claim. Never count staging/helper tests as completing a guest execution atom. Further split rows on discovery; counts are not effort estimates or whole-product completion percentages.

| Family | Complete | Evidence | Both/audit | Partial/gap | Managed/native gap | Native/managed gap | Audit | Total |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| PAR-LINK | 10 | 6 | 0 | 5 | 1 | 0 | 0 | 22 |
| PAR-WIRE | 1 | 2 | 1 | 1 | 0 | 0 | 0 | 5 |
| PAR-EXEC | 9 | 6 | 1 | 1 | 0 | 0 | 1 | 18 |
| PAR-MEDIA | 3 | 6 | 2 | 0 | 0 | 0 | 0 | 11 |
| PAR-AGG | 9 | 4 | 0 | 3 | 2 | 0 | 0 | 18 |
| PAR-NOM | 0 | 1 | 0 | 1 | 2 | 0 | 0 | 4 |
| PAR-AUTH | 0 | 4 | 0 | 2 | 0 | 0 | 0 | 6 |
| PAR-SECRET | 0 | 3 | 0 | 3 | 0 | 0 | 0 | 6 |
| PAR-TIME | 2 | 0 | 1 | 1 | 0 | 0 | 0 | 4 |
| PAR-CAUSAL | 0 | 21 | 2 | 0 | 0 | 0 | 2 | 25 |
| PAR-TJIT | 0 | 7 | 1 | 0 | 0 | 0 | 3 | 11 |
| PAR-JOURNAL | 0 | 8 | 1 | 1 | 0 | 0 | 0 | 10 |
| PAR-CHECKPOINT | 0 | 2 | 0 | 2 | 0 | 0 | 0 | 4 |
| PAR-STORAGE | 0 | 2 | 0 | 2 | 0 | 0 | 0 | 4 |
| PAR-VERIFY | 1 | 0 | 0 | 3 | 0 | 0 | 0 | 4 |
| **Total** | 35 | 72 | 9 | 25 | 5 | 0 | 6 | **152** |

### PAR-LINK

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-LINK-01.a | Conventional v20 scalar import/export metadata projection | COMPLETE (scoped) | `NativeConventionalModuleContractProjectionMatchesManagedWire` (1) | Encoded payload projection and invalid contract/bounds in supported profile |
| PAR-LINK-01.b | Canonical Unicode names and ordinal binding | EVIDENCE (not closed) | `NativeConventionalModuleContractProjectionMatchesManagedWire` (1) | Structural evidence; all owned/profile name combinations remain |
| PAR-LINK-01.c | Canonical conventional envelope and AST JSON | COMPLETE (scoped) | `NativeConventionalEnvelopeChecksJsonStructureAndOrdinalProperties` (1) | Independent envelope acceptance/rejection; semantic AST admission separate |
| PAR-LINK-01.d | Conventional function count bound | COMPLETE (scoped) | `NativeConventionalWireUsesManagedFunctionBound` (1) | Managed-matched count boundary |
| PAR-LINK-01.e | Independent aggregate table digest and framing | COMPLETE (scoped) | `NativeAggregateTableRawPreflightMatchesManagedDigestAndFraming` (1) | Raw table contract only; not executable nominal admission |
| PAR-LINK-01.f | Fixed scalar array type/opcode projection | EVIDENCE (not closed) | `NativeConventionalModuleProjectsAggregateTypesAndOpcodes` (1) | Projection evidence; executable operations separately tracked |
| PAR-LINK-01.g | Owned v21–23 conventional module linking | PARTIAL / gap | — | Audit complete wire and owned authority binding |
| PAR-LINK-02.a | Module-local stub to provider binding, exact types | COMPLETE (scoped) | `NativeModuleSymbolBindingsPreserveLocalIndicesAndExactTypes` (1) | Supported conventional profiles, structural and semantic proof |
| PAR-LINK-02.b | Unresolved/private/duplicate and incompatible binding denial | COMPLETE (scoped) | `NativeModuleSymbolBindingsPreserveLocalIndicesAndExactTypes` (1) | Exercised binding cases; wider nominal signatures separate |
| PAR-LINK-02.c | Transitive imported read/write and return-origin effect proof | COMPLETE (scoped) | `NativeConventionalRecursiveModulesInferActualTransitiveEffects` (1) | Actual graph and denied import ceiling in tested profile |
| PAR-LINK-02.d | Mutually recursive module execution | COMPLETE (scoped) | `NativeConventionalRecursiveModulesInferActualTransitiveEffects` (1) | Resident execution in supported profile; temporal scheduling separate |
| PAR-LINK-02.e | Full nominal/owned import effect ABI | PARTIAL / gap | — | Requires nominal executable and authority integration |
| PAR-LINK-03.a | Resident-local CALL/RETURN without rebasing | COMPLETE (scoped) | `NativeModuleSymbolBindingsPreserveLocalIndicesAndExactTypes` (1) | Separate artifacts and local indices |
| PAR-LINK-03.b | Cross-residence borrowed contextual identity | COMPLETE (scoped) | `NativeResidentNestedContextualLoansPreserveExactOuterIdentity` (1) | Tested recursive contextual signature |
| PAR-LINK-03.c | Interleaved independent resident context dispatch | EVIDENCE (not closed) | `NativeConventionalRecursiveModulesInferActualTransitiveEffects` (1) | Resident path, not committed temporal multimodule history |
| PAR-LINK-04.a | Immutable snapshot ownership and nonrecycled residence ordinals | EVIDENCE (not closed) | `NativeResidentSessionOwnsSnapshotsAndNeverReusesOrdinals` (1) | Native lifecycle tests; independent managed differential coverage not mapped |
| PAR-LINK-04.b | Dependency closure and revision-bound rebind | EVIDENCE (not closed) | `NativeModuleSymbolBindingsPreserveLocalIndicesAndExactTypes` (1) | Session fixture; exhaustive lifecycle parity remains |
| PAR-LINK-04.c | Session lock, image digest and persistent context ordinals | EVIDENCE (not closed) | `NativeModuleSymbolBindingsPreserveLocalIndicesAndExactTypes` (1) | Native session assertions; managed equivalence not separately mapped |
| PAR-LINK-04.d | Session-owned nominal catalogue lifetime | PARTIAL / gap | — | Private catalogue anchor exists; integrate ownership |
| PAR-LINK-05.a | Temporal scheduler admits independently linked module graph | MANAGED / native gap | — | Managed RunModules; native resident dispatcher not yet integrated with temporal scheduler |
| PAR-LINK-05.b | Committed cross-module CALL/callee residence and causal identity | PARTIAL / gap | — | Shared event contract and differential history |
| PAR-LINK-05.c | Serial/parallel temporal multimodule equivalence | PARTIAL / gap | — | Matched full application fixture |

### PAR-WIRE

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-WIRE-01.a | Malformed/truncated conventional envelope and unsupported code rejection | COMPLETE (scoped) | `NativeConventionalEnvelopeChecksJsonStructureAndOrdinalProperties` (1) | Envelope/JSON profile; other versions tracked separately |
| PAR-WIRE-01.b | Owned v23 typed function directory projection | EVIDENCE (not closed) | `NativeTypedFunctionReaderMatchesManagedV23FunctionDirectory` (1) | Reader contract; execution not inferred |
| PAR-WIRE-01.c | Owned v23 prefix, type table and tamper denial | EVIDENCE (not closed) | `NativeTypedOwnedPrefixReadsRealV23AndRejectsTamperedEnvelopeAndTypeTable` (1) | Raw preflight, not full execution |
| PAR-WIRE-01.d | Exact version/section/opcode/extension acceptance matrix | PARTIAL / gap | — | Enumerate registry and all profiles; no silent fallback |
| PAR-WIRE-01.e | Unreachable malformed instruction and lexical site rejection | BOTH / audit | — | Existing independent verifiers; enumerate paired adversarial cases |

### PAR-EXEC

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-EXEC-01.a | Common scalar program results | COMPLETE (scoped) | `CommonScalarProgramsAgreeAcrossFourExecutionPaths` (13) | Four paths for fixture corpus; not every opcode/type combination |
| PAR-EXEC-01.b | Arithmetic faults in temporal profiles | COMPLETE (scoped) | `ArithmeticFaultsAgreeAcrossTemporalExecutors` (3) | Exercised fault fixtures |
| PAR-EXEC-01.c | Protected BLOCK execution and prefix preservation | COMPLETE (scoped) | `TypedBlocksPreservePrefixAndMatchManagedLedger` (11) | Paired execution and denied block cases |
| PAR-EXEC-01.d | Stack transition and protected window kernel | EVIDENCE (not closed) | `NativeTypedStackTransitionsMatchManagedKernelIncludingProtectedPrefix` (1) | Kernel parity; per-opcode executable sweep remains |
| PAR-EXEC-01.e | Scalar condition and branching execution | COMPLETE (scoped) | `ScalarConditionsMatchNativeAndPortableLedger` (8) | Fixture corpus only |
| PAR-EXEC-01.f | Scalar value expression evaluation | COMPLETE (scoped) | `ScalarValueExpressionsMatchTemporalLedger` (10) | Fixture corpus only |
| PAR-EXEC-01.g | Checked/unchecked conversions, all widths, signedness and power | EVIDENCE (not closed) | `NativeTypedBlockConversionsAndPowerMatchScalarKernel` (1) | Core checks; exhaustive paired opcode/type coverage remains |
| PAR-EXEC-01.h | Full opcode and type-boundary matrix | AUDIT | — | Inventory untested operations and effects |
| PAR-EXEC-02.a | Callable-local activation and recursion ledger | COMPLETE (scoped) | `NativeCallableLocalMatchesManagedActivationLedger` (3) | Matched callable profile and activation trace |
| PAR-EXEC-02.b | Lexical binding escape denial | COMPLETE (scoped) | `LexicalBindingEscapeIsRejectedByBothIndependentAdmissions` (1) | Independent admission of tested escape |
| PAR-EXEC-02.c | Loan budget and row reclamation | COMPLETE (scoped) | `NativeTypedLoanBudgetMatchesManagedAndReclaimsRows` (3) | Matched sequential and capacity fixtures |
| PAR-EXEC-02.d | Scope re-entry, retirement and fresh ordinals | EVIDENCE (not closed) | `NativeTypedScopeReentryRetiresOnlyExitedIndividualsAndRenewsOrdinals` (1) | Native fixture; cross-runtime runtime-entry coverage audit |
| PAR-EXEC-02.e | All instruction fuel, capacity and lifecycle fault boundaries | BOTH / audit | — | Pair limits, cleanup and classification for all admitted profiles |
| PAR-EXEC-03.a | Recursive contextual type binders and suffixes | EVIDENCE (not closed) | `NativeTypedDomainTypesPreserveRecursiveBindersAndExactSuffixes` (1) | Type kernel contract |
| PAR-EXEC-03.b | Distinct binder identity in type interning | EVIDENCE (not closed) | `NativeTypedInterningConstructsMissingSuffixesAndDistinguishesCollidingDomains` (1) | Kernel evidence |
| PAR-EXEC-03.c | Direct common scalar identity across same-context call | EVIDENCE (not closed) | `NativeMediumFaultsAndWaitClosureAgreeWithManaged` (22) | Implemented per increment; locate direct-call specific fixture before closing |
| PAR-EXEC-03.d | Nested contextual loan across module call | COMPLETE (scoped) | `NativeResidentNestedContextualLoansPreserveExactOuterIdentity` (1) | Exact outer identity in tested conventional signature |
| PAR-EXEC-03.e | Nested/mixed common-domain invocation signatures | PARTIAL / gap | — | Inventory all currently denied cases against shared contract |

### PAR-MEDIA

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-MEDIA-01.a | Scalar process scheduler and committed ledger | COMPLETE (scoped) | `NativeUbytecSchedulerMatchesManagedLedger` (30) | Paired scheduler corpus |
| PAR-MEDIA-01.b | Fault isolation and wait/close scenarios | COMPLETE (scoped) | `NativeMediumFaultsAndWaitClosureAgreeWithManaged` (22) | Materialized and paged scenarios in fixture |
| PAR-MEDIA-01.c | Shared pending capacity across scalar/designation transports | COMPLETE (scoped) | `NativeMediumSharedMessageBudgetMatchesManagedAcrossTransports` (2) | Both send order variants |
| PAR-MEDIA-01.d | FIFO pipe ordering and causal edges | EVIDENCE (not closed) | `NativeTypedScalarPipeKernelPreservesFifoCausalityAndExactRelations` (1) | Kernel coverage; end-to-end all transports audit |
| PAR-MEDIA-01.e | Closed frontier cancellation/delivery | EVIDENCE (not closed) | `NativeTypedBatchClosedFrontierCancelsOrDeliversDeterministically` (8) | Native assertions; pair all scenarios |
| PAR-MEDIA-01.f | Canonical source-produced topology and full transport fault matrix | BOTH / audit | — | Map all source and wire cases |
| PAR-MEDIA-02.a | Static common identity and separate rights | EVIDENCE (not closed) | `NativeTypedStaticMediumSeparatesResolutionIdentityAndRights` (1) | Native kernel; paired full lifecycle audit |
| PAR-MEDIA-02.b | Dynamic creation and retirement without identity reuse | EVIDENCE (not closed) | `NativeTypedDynamicMediumPreservesIdentityAcrossRetirementAndNeverReusesQuota` (1) | Native kernel; paired full lifecycle audit |
| PAR-MEDIA-02.c | Shared read/write/add/CAS and writer dependencies | EVIDENCE (not closed) | `NativeTypedMediumEffectsPreserveVersionAuthorityAndWriterDependencies` (1) | Native kernel; pair all operations/faults |
| PAR-MEDIA-02.d | Designation delivery versus retired referent | EVIDENCE (not closed) | `NativeTypedDesignationQueueDistinguishesDeliveryAndRetiredReferents` (1) | Queue contract; end-to-end negative matrix |
| PAR-MEDIA-02.e | All shared grant, quota and lifetime classifications | BOTH / audit | — | Audit paired coverage |

### PAR-AGG

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-AGG-01.a | Fixed scalar-array value across resident CALL/RETURN | COMPLETE (scoped) | `NativeResidentAggregateValuesCrossModuleCallsAndReturns` (4) | Actual by-value program and result |
| PAR-AGG-01.b | Whole aggregate contextual read loan | COMPLETE (scoped) | `NativeResidentAggregateValuesCrossModuleCallsAndReturns` (4) | Read mode |
| PAR-AGG-01.c | Whole aggregate contextual write loan and immutable replacement | COMPLETE (scoped) | `NativeResidentAggregateValuesCrossModuleCallsAndReturns` (4) | Write mode and denied ceiling |
| PAR-AGG-01.d | General PACK/PROJECT/element/subtree operation matrix | PARTIAL / gap | — | Flat array subset exists; recursive nominal operations missing |
| PAR-AGG-01.e | Aggregate values and components across pipes | PARTIAL / gap | — | Port non-scalar transport and verify admission/lifetime |
| PAR-AGG-02.a | Static component selection and live parent identity | COMPLETE (scoped) | `NativeResidentComponentInstructionsPreserveParentAndPath` (4) | Actual resident execution |
| PAR-AGG-02.b | Dynamic component selection and exact path | COMPLETE (scoped) | `NativeResidentComponentInstructionsPreserveParentAndPath` (4) | Actual resident execution |
| PAR-AGG-02.c | Exact scalar leaf loans across CALL | COMPLETE (scoped) | `NativeResidentComponentInstructionsPreserveParentAndPath` (4) | Component-only mode, parent/sibling denial |
| PAR-AGG-02.d | Same leaf reborrow and returned identity | EVIDENCE (not closed) | `NativeResidentComponentInstructionsPreserveParentAndPath` (4) | Implementation and fixture; isolate multi-hop reborrow/return coverage before closing |
| PAR-AGG-02.e | Derived scalar leaf return across modules (static/dynamic) | COMPLETE (scoped) | `NativeResidentDerivedComponentReturnAcrossModules` (6) | Declared accepted; undeclared rejected |
| PAR-AGG-02.f | Mixed direct/derived return origin join | COMPLETE (scoped) | `NativeResidentDerivedComponentReturnAcrossModules` (6) | Both branches and denial exercised |
| PAR-AGG-02.g | 64-way origin inference at semantic verifier entry | COMPLETE (scoped) | `NativeTypedEffectsInferAll64ConvergentReturnOrigins` (1) | Managed inference compared at actual verifier return; runtime-wide arbitrary CFG separate |
| PAR-AGG-02.h | Wide-set canonicalization and 65th-origin rejection | EVIDENCE (not closed) | `NativeWideOriginSetsReachManagedLimitAndRemainCanonical` (1) | Private kernel, matching ceiling; workspace matrix remains |
| PAR-AGG-02.i | Exact nominal subtree geometry and containment | EVIDENCE (not closed) | `NativeTrustedAggregateSubtreeGeometryMatchesManagedPreorder` (1) | Direct managed oracle; not wired into execution |
| PAR-AGG-02.j | Exact catalogue type keys and trusted module map | EVIDENCE (not closed) | `NativeTrustedAggregateSubtreeGeometryMatchesManagedPreorder` (1) | Staging only; tamper/missing/duplicate checks |
| PAR-AGG-02.k | Executable nominal/recursive aggregate verifier | MANAGED / native gap | — | Native staging explicitly rejects execution |
| PAR-AGG-02.l | Nominal subtree selection, identity and immutable replacement | MANAGED / native gap | — | Integrate native execution |
| PAR-AGG-02.m | Subtree loans, narrowing, reborrow and returns | PARTIAL / gap | — | Leaf subset only; recursive path proof/authority required |

### PAR-NOM

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-NOM-01.a | Exact nominal descriptor identity independent of storage geometry | EVIDENCE (not closed) | `NativeTrustedAggregateSubtreeGeometryMatchesManagedPreorder` (1) | Private catalogue parity, not guest admission |
| PAR-NOM-01.b | Nominal visibility and exact owner/binder access | PARTIAL / gap | — | Native policy primitives; integrate nominal executable path |
| PAR-NOM-01.c | Struct/record/class construction and member resolution | MANAGED / native gap | — | Managed contracts; native executable counterpart missing in reviewed profile |
| PAR-NOM-01.d | Instance invocation and confined member returns | MANAGED / native gap | — | Managed nominal path; native integration outstanding |

### PAR-AUTH

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-AUTH-01.a | Authority descriptor framing and truncation denial | EVIDENCE (not closed) | `NativeAuthorityDescriptorFramingMatchesManagedCodecAndRejectsTruncation` (1) | Codec scope; no guest execution inference |
| PAR-AUTH-01.b | Exact subject, slot and use-site resolution | EVIDENCE (not closed) | `NativeAuthorityDescriptorResolvesCanonicalSlotsAndExactSubjectContracts` (1) | Native proof helpers; audit full paired execution |
| PAR-AUTH-01.c | Attenuation, wrong subject/site and no widening | EVIDENCE (not closed) | `NativeAuthorityProjectionRejectsWideningWrongSubjectAndWrongCallSite` (1) | Projection contract; full lease execution separate |
| PAR-AUTH-01.d | Lease retirement and nonrecycled identity | EVIDENCE (not closed) | `NativeAuthorityBankRetiresExactLeaseLineageWithoutReusingIdentity` (1) | Native kernel; pair lifetime transitions |
| PAR-AUTH-01.e | Guest request, delegation and runtime bank admission | PARTIAL / gap | — | Map owned v21–23 execution profile |
| PAR-AUTH-01.f | Guest revocation, surrender, expiry and availability | PARTIAL / gap | — | Map exact operation coverage; no inference from decoded descriptors |

### PAR-SECRET

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-SECRET-01.a | Public serialization rejects private execution turns | EVIDENCE (not closed) | `NativeConfidentialPublicationPolicyRejectsPublicSerializationOfExecutionTurns` (1) | Native policy fixture; full projection contract open |
| PAR-SECRET-01.b | Secret journal acknowledgement exact private row | EVIDENCE (not closed) | `NativeSecretJournalAcknowledgementRequiresIndependentExactPrivateRow` (1) | Native primitive; integrated supervision open |
| PAR-SECRET-01.c | Protected vector fixed ciphertext extent | EVIDENCE (not closed) | `ProtectedNativeVectorsHideCodecAndLaneCountInFixedCiphertextExtent` (1) | Primitive; full confidentiality contract separate |
| PAR-SECRET-01.d | Autonomous partition admission and guarded invocation | PARTIAL / gap | — | Private kernels plus managed orchestration |
| PAR-SECRET-01.e | Autonomous guest capability-controlled declassification | PARTIAL / gap | — | Audit managed contract and native executable path |
| PAR-SECRET-01.f | Confidential replay, release ordering, revocation and cleanup | PARTIAL / gap | — | Match software guarantees; physical TPM/CHERI excluded |

### PAR-TIME

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-TIME-01.a | Deterministic scalar committed scheduling | COMPLETE (scoped) | `NativeUbytecSchedulerMatchesManagedLedger` (30) | Matched tested contexts/quanta |
| PAR-TIME-01.b | Temporal fault/closure handling | COMPLETE (scoped) | `NativeMediumFaultsAndWaitClosureAgreeWithManaged` (22) | Fixture scenarios only |
| PAR-TIME-01.c | Serial/parallel preparation equivalence across all profiles | BOTH / audit | — | Full scheduler and effect matrix |
| PAR-TIME-01.d | Committed temporal multimodule integration | PARTIAL / gap | — | Depends on LINK-05 |

### PAR-CAUSAL

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-CAUSAL-01.a | Sparse vector algebra and join | EVIDENCE (not closed) | `NativeSparseVectorAlgebraMatchesManagedReference` (1) | Direct managed oracle; runtime integration audited separately |
| PAR-CAUSAL-01.b | Active frontier antichain at admitted prefixes | EVIDENCE (not closed) | `NativeCausalFrontierMatchesManagedAntichainAtEveryAdmittedPrefix` (1) | Direct managed oracle; full scheduler coverage separate |
| PAR-CAUSAL-01.c | Five causal edge historical vector projection | EVIDENCE (not closed) | `NativeHistoricalVectorProjectionPreservesAllFiveCausalEdges` (1) | Direct managed oracle and malformed evidence |
| PAR-CAUSAL-01.d | Full event-indexed cross-context dependency correspondence | BOTH / audit | — | Paired edge and history matrix |
| PAR-CAUSAL-02.a | Compact intervals beyond descriptor capacity | EVIDENCE (not closed) | `NativeMediumCompactCausalIntervalsPreserveHistoryBeyondDescriptorCapacity` (1) | Native history kernel; all matched representations audit |
| PAR-CAUSAL-02.b | Local tick coalescing and remote residuals | EVIDENCE (not closed) | `NativeMediumCompactCausalCoalescesLocalTicksAndSealsOnlyRemoteResiduals` (1) | Native fixture; compare managed cost-independent semantics |
| PAR-CAUSAL-02.c | Periodic phases reconstruct interleaved history | EVIDENCE (not closed) | `NativeMediumCompactCausalPeriodicPhasesCompressInterleavedHistoryExactly` (1) | Native exact counter fixture |
| PAR-CAUSAL-02.d | Adaptive period learning and change | EVIDENCE (not closed) | `NativeMediumCompactAdaptiveDirectoryLearnsAndChangesExactPeriods` (1) | Native exact fixture |
| PAR-CAUSAL-02.e | Unequal cycle increments across affine rows | EVIDENCE (not closed) | `NativeMediumCompactAdaptiveDirectoryLearnsUnequalCycleIncrementsAcrossAffineRows` (1) | Native exact fixture |
| PAR-CAUSAL-02.f | Eager/compact/affine/periodic/adaptive full runtime equivalence | BOTH / audit | — | Opt-in benchmark (UBYTEC_NATIVE_HISTORY_BENCH=1); ordinary suite returns before work; require enabled workflow evidence and paired representation/fallback audit |
| PAR-CAUSAL-03.a | Persistent carry roots and lattice counter equality | EVIDENCE (not closed) | `NativeCausalHierarchyPersistsCarryRootsAndMatchesManagedLattices` (1) | Managed oracle |
| PAR-CAUSAL-03.b | Divergent root union and shared leaves | EVIDENCE (not closed) | `NativeCausalHierarchyJoinsDivergentRootsWithoutCopyingSharedLeaves` (1) | Managed counter oracle |
| PAR-CAUSAL-03.c | Composite coalescing and historical roots | EVIDENCE (not closed) | `NativeCausalCompositeCoalescesEightLatticesAndSealsOneLeaf` (1) | Managed oracle |
| PAR-CAUSAL-03.d | Composite bounded rebase and expansion denial | EVIDENCE (not closed) | `NativeCausalCompositeBoundedRebasePreservesExactMaxAndRejectsExpansion` (1) | Managed oracle |
| PAR-CAUSAL-03.e | Collective periodic coverage | EVIDENCE (not closed) | `NativeCausalCompositeCollectiveProvesPeriodicCoverageBeforeSealing` (1) | Native primitive; compare complete managed collective API |
| PAR-CAUSAL-03.f | Geometric strips and exact radix queries | EVIDENCE (not closed) | `NativeGeometricStripsMatchManagedRadixWithoutExpandingDimensions` (1) | Managed radix oracle |
| PAR-CAUSAL-03.g | Topology memo geometry versus identity/value isolation | EVIDENCE (not closed) | `NativeCausalTopologyMemoSharesGeometryButNotValuesPlacementOrLeafIdentity` (1) | Native primitive; managed cache contract audit |
| PAR-CAUSAL-03.h | Adaptive/prepared/shared meet plan reuse | EVIDENCE (not closed) | `NativeCausalTopologySharedMeetCatalogReusesPlansWithoutSharingLocalProfiles` (1) | Native primitive; paired contract and lifecycle audit |
| PAR-CAUSAL-04.a | Affine surface exact U64 coordinates | EVIDENCE (not closed) | `NativeAffineSurfaceFitsEveryRowAndQueriesExactU64Coordinates` (1) | Native oracle |
| PAR-CAUSAL-04.b | Periodic strip phase query | EVIDENCE (not closed) | `NativePeriodicStripsFitAllPhasesAndMatchManagedRadix` (1) | Managed radix oracle |
| PAR-CAUSAL-04.c | Hierarchy residues and finite hull | EVIDENCE (not closed) | `NativeCausalHierarchyResiduesAndFiniteHullsAreExact` (1) | Exact native fixture |
| PAR-CAUSAL-04.d | Collective CRT intersections and large periods | EVIDENCE (not closed) | `NativeCausalCollectiveGeneralCrtMatchesFiniteIntersectionsAndLargePeriods` (1) | Finite intersection oracle |
| PAR-CAUSAL-04.e | Hierarchy meet and independent maxima | EVIDENCE (not closed) | `NativeCausalHierarchyMeetSharesAlignedDagGeometryAndPreservesIndependentMaxima` (1) | Exact fixture |
| PAR-CAUSAL-04.f | Symbolic transform/lattice/meet operation correspondence | AUDIT | — | Enumerate managed and native operations, fallback and query semantics |
| PAR-CAUSAL-04.g | Cluster roots, archive queries and retention integration | AUDIT | — | Map exact runtime and provider responsibilities |

### PAR-TJIT

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-TJIT-01.a | Affine pair certificate compilation | EVIDENCE (not closed) | `NativeAffinePairCompilerMatchesManagedCertificate` (2) | Managed certificate comparison incl nonlinear denial |
| PAR-TJIT-01.b | Affine pair algebraic powers | EVIDENCE (not closed) | `NativeAffinePairPowerMatchesManagedAndIndependentIteration` (1) | Managed and independent iteration oracle |
| PAR-TJIT-01.c | Certified affine cycle preserves scalar journal at cuts | EVIDENCE (not closed) | `NativeCertifiedAffineCycleMatchesScalarJournalAtFuelAndWindowCuts` (1) | Native scheduler equivalence; managed paired entry audit |
| PAR-TJIT-01.d | Certified affine pair cycle preserves scalar journal at cuts | EVIDENCE (not closed) | `NativeCertifiedAffinePairCycleMatchesScalarJournalAtFuelAndWindowCuts` (1) | Native scheduler equivalence; managed paired entry audit |
| PAR-TJIT-01.e | Certified NOP prefix depends on acknowledged execution | EVIDENCE (not closed) | `NativeCertifiedNopPrefixIsDerivedFromAcknowledgedExecution` (1) | Native scheduler evidence |
| PAR-TJIT-01.f | All region families, live certificate validation and fallback | BOTH / audit | — | Map negative cases and exact fuel/history coverage |
| PAR-TJIT-02.a | Run-local static certificate reuse and powered forms | AUDIT | — | Native optimized mechanisms; managed equivalence not yet inventoried |
| PAR-TJIT-02.b | Virtual descriptor scheduling and fused causal publication | AUDIT | — | Determine which semantic mechanisms need managed counterparts |
| PAR-TJIT-02.c | Virtual history reconstruction under optimization | EVIDENCE (not closed) | `NativeCertifiedAffinePairCycleMatchesScalarJournalAtFuelAndWindowCuts` (1) | Native equivalence; full managed differential audit |
| PAR-TJIT-03.a | Relative topology DAG and memo key isolation | EVIDENCE (not closed) | `NativeCausalTopologyDagInternsRelativeBranchesAcrossHistoricalPlacements` (1) | Native primitive; managed cache contract mapping |
| PAR-TJIT-03.b | Adaptive hierarchical learning and reusable certificates | AUDIT | — | Audit cache keys, lifetime, fallback and cross-run behavior |

### PAR-JOURNAL

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-JOURNAL-01.a | Paged replay invalidates first divergence | EVIDENCE (not closed) | `NativePagedReplayCannotPublishOrResumeAfterDivergence` (2) | Native public/confidential fixture; paired replay entry audit |
| PAR-JOURNAL-01.b | Canonical provider window and exact acknowledgement | EVIDENCE (not closed) | `NativeJournalProviderSealsCanonicalWindowAndRequiresExactPublishedReceipt` (1) | Native provider primitive; autonomy audit |
| PAR-JOURNAL-01.c | Sparse row codec and malformed record denial | EVIDENCE (not closed) | `NativeJournalSparseCodecPreservesEveryCellAndRejectsMalformedRecords` (4) | Native exact fixture |
| PAR-JOURNAL-01.d | Materialized/paged/virtual history reconstruction and replay | BOTH / audit | — | Map all provider and scheduler entry combinations |
| PAR-JOURNAL-02.a | Canonical sparse vector bytes | EVIDENCE (not closed) | `NativeSparseVectorCodecMatchesCanonicalManagedBytes` (1) | Direct byte equality and bounds checks |
| PAR-JOURNAL-02.b | Delta body full-range zigzag | EVIDENCE (not closed) | `NativeVectorDeltaBodyMatchesManagedFullRangeZigZag` (1) | Direct byte equality and short output |
| PAR-JOURNAL-02.c | Delta frame exact basis and ordinals | EVIDENCE (not closed) | `NativeVectorDeltaFrameBindsExactManagedBasisAndOrdinals` (1) | Direct byte equality |
| PAR-JOURNAL-02.d | Adaptive vector codec modes | EVIDENCE (not closed) | `NativeAdaptiveVectorCodecMatchesAllManagedModes` (1) | Direct byte equality |
| PAR-JOURNAL-02.e | Streaming vector segment records | EVIDENCE (not closed) | `NativeVectorSegmentStreamsExactManagedRecords` (1) | Direct byte equality and streaming bounds |
| PAR-JOURNAL-02.f | Archive projection and authenticated evidence | PARTIAL / gap | — | Audit autonomous authentication and archive query APIs |

### PAR-CHECKPOINT

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-CHECKPOINT-01.a | Checkpoint context predecessor and clock checks | EVIDENCE (not closed) | `CheckpointContextHistoryChecksExactLocalPredecessorAndLamportClock` (1) | Existing fixture; independent native restore not established |
| PAR-CHECKPOINT-01.b | Checkpoint vector lane and transport evidence validation | EVIDENCE (not closed) | `CheckpointVectorHistoryRejectsInventedOrOmittedCausalLanes` (1) | Existing fixture; independent native restore not established |
| PAR-CHECKPOINT-01.c | Autonomous capture, restore and suffix replay | PARTIAL / gap | — | Native staging; verify actual independent recovery |
| PAR-CHECKPOINT-01.d | Exact artifact/session/authority binding and promotion | PARTIAL / gap | — | Audit authentication and publication gates |

### PAR-STORAGE

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-STORAGE-01.a | Segment rotation and sparse index reads | EVIDENCE (not closed) | `NativeJournalSegmentRotatesAndReadsAcrossSparseIndexWithoutLosingRows` (1) | Native storage primitive |
| PAR-STORAGE-01.b | Relocatable catalogue pages and directory levels | EVIDENCE (not closed) | `NativeJournalCatalogPagesPreserveRangesAcrossRelocatedChunks` (1) | Native storage primitive |
| PAR-STORAGE-01.c | Independent bounded durable storage and recovery | PARTIAL / gap | — | Native codecs/providers; host-backed orchestration remains |
| PAR-STORAGE-01.d | Retention, retirement and maintenance public/protected | PARTIAL / gap | — | Map managed maintenance and native counterparts |

### PAR-VERIFY

| Atomic ID | Capability | Status | Executed evidence (Linux cases) | Scope / remaining work |
|---|---|---|---|---|
| PAR-VERIFY-01.a | Existing cross-runtime executable test suite | COMPLETE (scoped) | `CommonScalarProgramsAgreeAcrossFourExecutionPaths` (13) | Scoped existence and execution of paired suite, not exhaustive gate |
| PAR-VERIFY-01.b | Atomic coverage ledger | PARTIAL / gap | — | This inventory seeds it; split further when uncovered |
| PAR-VERIFY-01.c | Per-atom mandatory positive and adversarial CI coverage | PARTIAL / gap | — | Implement enforced coverage manifest and missing/skipped/zero-selected failure |
| PAR-VERIFY-01.d | Full P1/P2 merge conformance including companion schema | PARTIAL / gap | — | All required atoms closed and exact reviewed code/schema green |

## Second-pass runtime subcontracts and language cross-index — 2026-12-07

The [language and instruction conformance inventory](LANGUAGE-PARITY.md) is a companion ledger for lexical vocabulary, grammar, type system, core/extension identities, operand forms and semantic contracts. It is intentionally not an extra count of runtime capabilities. Link source productions to the exact runtime atom(s); language-level completeness requires explicit lexer/parser/semantic/lowering and independent verifier/executor evidence, not just a successful tokenizer or assembler. In particular **OPFORM-03–10** track inline mnemonic operand forms (including mixed stack/inline, literal, designation, evaluated value, nested expressions/calls and target forms), separately from the managed inline stack storage optimization. Preserve all supported forms and investigate unknowns rather than treating raw zero-operand factories as a normative source prohibition.

Cross-index: WIRE ↔ CORE/EXT/TYPED identities and encoding; EXEC ↔ LEX/GRAM/TYPE/OPFORM and scalar semantics; LINK ↔ qualified identities and function ABI; MEDIA ↔ process relations, common-domain binders and payloads; AGG/NOM ↔ array, member, subtree and construction forms; AUTH/SECRET ↔ capability, delegation and declassification; TIME/CAUSAL/TJIT/JOURNAL ↔ committed effects, fuel, and history for every admitted operation; VERIFY ↔ manifest and generated source-to-both-runtime tests.

The following 31 named **subcontracts** refine existing atomic parents, without inflating the 152 top-level atom count. 29 ordinary-suite tests were observed passing; two opt-in benchmark entries are retained as audit-only, not executed evidence. Linux job at code head `7f2724ac6fd9e7e92895208d54246f9bb469a9d7`. The 29 ordinary-suite entries are **EVIDENCE (not closed)**; the two opt-in entries are **AUDIT** in this pass: the precise managed/native matching contract, runtime entry scope and adversarial completeness must be established before closing a parent. An observed native-only test is not a confirmed missing managed implementation.

| Subcontract ID | Contract | Executed test (Linux cases) | Remaining evidence |
|---|---|---|---|
| PAR-EXEC-02.d.1 | Retire every possible local origin, including iteration re-entry | `NativeOriginRetirementRejectsSurvivingTemplatesOnExitAndIterationReentry` (1) | Kernel evidence; pair complete entry and negative history |
| PAR-EXEC-02.d.2 | Individuation independent of storage reuse, type and lifetime | `NativeTypedIndividualsSeparateIdentityStorageTypeAndLifetime` (1) | Kernel evidence; pair allocation and retirement across profiles |
| PAR-EXEC-03.a.1 | Reject store across distinct same-depth binders | `NativeTypedInternedFlowRejectsSameDepthDistinctBindersAtStore` (1) | Native verifier evidence; cross-profile matrix |
| PAR-EXEC-03.a.2 | Return-origin substitution through nested calls | `NativeTypedReturnOriginsSubstituteAndPropagateAcrossCalls` (1) | Native verifier evidence; whole-module contracts |
| PAR-EXEC-03.a.3 | Transitive effect fixed point independent of function order | `NativeTypedEffectsReachTransitiveFixedPointAcrossFunctionOrder` (1) | Native verifier evidence; exact imported/owned graph coverage |
| PAR-WIRE-01.e.1 | Structured batch rejects contextual pipe payload and invalid flow | `NativeTypedBatchSemanticsRejectContextualPipeContentAndInvalidOperandFlow` (2) | Independent native semantic gate; paired negative matrix |
| PAR-WIRE-01.e.2 | Medium wire exact binding projection without execution admission | `NativeTypedMediumWirePreflightProjectsExactBindingsWithoutExecutionAdmission` (1) | Structural projection only |
| PAR-WIRE-01.e.3 | Unknown or uncommitted outcome cannot enter step projection | `NativeTypedStepProjectionRejectsUnknownOrUncommittedOutcomes` (1) | Runtime/ABI gate |
| PAR-MEDIA-01.f.1 | Process relation preflight projects canonical graph without owned admission | `NativeTypedBatchPreflightProjectsCanonicalProcessRelationsWithoutOwnedAdmission` (1) | Raw topology only; integrate owned contract |
| PAR-MEDIA-01.f.2 | Root authority across calls and cycles | `NativeTypedBatchRelationsFollowRootAuthorityThroughCallsAndCycles` (1) | Native verifier; paired positive and negative roots |
| PAR-MEDIA-02.e.1 | Exact shared stack and designation signatures per opcode | `NativeTypedMediumOpcodeFlowChecksExactDesignationAndSharedStackSignatures` (1) | Independent native flow proof; all typed transport forms |
| PAR-AUTH-01.b.1 | Exact use-site type and local ordinal enforcement | `NativeTypedAuthorityChecksExactUseSitesTypesAndLocalOrdinals` (1) | Native verifier; audit owned guest runtime |
| PAR-AUTH-01.c.1 | Loan lineage and attenuation through owner chain | `NativeTypedLoansPreserveOwnerLineageAndAttenuation` (1) | Kernel evidence; authority lifecycle |
| PAR-AUTH-01.d.1 | CALL/RETURN preserves borrowed identity and rejects child escape | `NativeTypedInternedCallsPreserveLoanIdentityAndRejectChildEscape` (1) | Native typed execution fixture; paired coverage all signatures |
| PAR-TIME-01.c.1 | Causal owner rejects history and rolls back projection | `NativeMediumCausalOwnerProjectsResolvedEventsAndRollsBackRejectedHistory` (1) | Native projection fixture; full runtime semantics |
| PAR-CAUSAL-01.d.1 | Validated seed shared across each causal edge slot | `NativeMediumProjectionBorrowsValidatedSeedAcrossEveryEdgeSlot` (1) | Native projection; pair full event histories |
| PAR-CAUSAL-03.c.1 | Composite cardinality fusion exact finite/full-domain union | `NativeCausalCompositeCardinalityFusionPreservesExactFiniteAndFullDomainUnions` (1) | Native oracle; counterpart correspondence |
| PAR-CAUSAL-03.c.2 | Dominance pruning only for proved lattice coverage | `NativeCausalCompositeDominancePrunesOnlyProvenCoveredLattices` (1) | Native oracle; paired symbolic proof |
| PAR-CAUSAL-03.c.3 | Active coalescing before sealing with immutable historic roots | `NativeCausalActiveCoalescesBeforeSealingAndPreservesHistoricalRoots` (1) | Managed counter oracle; runtime integration audit |
| PAR-CAUSAL-03.a.1 | Persistent prefix proof across carries | `NativeCausalHierarchyProvesPersistentPrefixesAcrossCarries` (1) | Native exact fixture; shared contract |
| PAR-CAUSAL-03.h.1 | Prepared sparse intersection reusable across placements | `NativeCausalTopologyPreparedMeetReusesSparseIntersectionsAcrossPlacements` (1) | Native primitive; cache lifetime and managed API |
| PAR-CAUSAL-03.h.2 | Adaptive meet promotes once per normalized key | `NativeCausalTopologyAdaptiveMeetPromotesOncePerNormalizedKey` (1) | Native primitive; exact managed policy correspondence |
| PAR-CAUSAL-03.g.1 | Relative DAG branch interning across historical placements | `NativeCausalTopologyDagInternsRelativeBranchesAcrossHistoricalPlacements` (1) | Native primitive; no sharing of local values |
| PAR-TJIT-01.f.1 | Affine certificate rejects stale tail and overflow | `NativeCertifiedAffineExtentRejectsStaleTailAndOverflow` (1) | Native evidence; pair certificate validation |
| PAR-TJIT-01.f.2 | Periodic extent proves phase transitions without rows | `NativeCertifiedPeriodicExtentProvesPhaseTransitionsWithoutRows` (1) | Native evidence; pair periodic certification |
| PAR-TJIT-02.c.1 | Affine regional projection at every cut; bad suffix denial | `NativeAffineRegionalProjectionPreservesEveryCutAndRejectsBadSuffix` (1) | Native projection; paired entry audit |
| PAR-TJIT-02.c.2 | Periodic regional projection matches scalar at each cut | `NativePeriodicRegionalProjectionMatchesScalarAtEveryCut` (1) | Native projection; paired entry audit |
| PAR-SECRET-01.c.1 | Protected projection with guarded predecessors and bounded scratch | `ProtectedNativeProjectionUsesGuardedPredecessorsAndFixedWorkspaces` (1) | Native primitive; confidential end-to-end admission |
| PAR-STORAGE-01.b.1 | Directory descends levels and rotates without resident pointers | `NativeJournalDirectoryDescendsLevelsAndRotatesWithoutResidentPointers` (1) | Native storage primitive; durable recovery |
| PAR-VERIFY-01.a.1 | Finite GCD program comparison at runtime entry | — | Opt-in UBYTEC_PROGRAM_BENCH=1; ordinary suite return is not execution evidence; require enabled benchmark artifacts |
| PAR-VERIFY-01.a.2 | Finite paged program comparison | — | Opt-in UBYTEC_PROGRAM_BENCH=1; ordinary suite return is not execution evidence; require enabled benchmark artifacts |

## Historical family-level inventory

The table below is the original coarse inventory, retained for source-path context and provenance. Its old CI-pending statements and early profile descriptions are historical. The atomic ledger above is authoritative for current tracked status; all parent requirements remain open until all required descendants and final gate evidence close.

| ID | Contract / required observable behavior | .NET evidence (Portable/ unless noted) | UBC evidence (runtime/temporal/) | Status / next evidence |
|---|---|---|---|---|
| PAR-LINK-01 | Independent UBCM conventional typed module wire, imports, exports, canonical names, version, registry, scalar and designation signatures | PortableTypedBinary, PortableTypedRawVerifier, PortableTypedModuleLinker; PortableTypedModuleLinkTests | typed-admission, typed-functions, typed-module-wire | partial: conventional wire/AST, names, recursive types, independent aggregate contracts and raw limits validated at 37bf8167 (9/9 workflows); full image linker integration added, pending exact-head CI and remaining boundary audit |
| PAR-LINK-02 | Explicit module/symbol binding, exact signature and provider effect/provenance limits; reject private, duplicate, unresolved, mismatched and amplified contracts | PortableTypedModuleLinker.Link/ValidateContracts; PortableTypedModuleLinkTests | typed-module-link: bounded structural symbol resolution and cross-directory exact signatures | partial: scalar whole-graph effects and return origins, local CALL resolver validated at 37bf8167; complete image/root proof added; recursion, wider ABI and executable residence admission remain |
| PAR-LINK-03 | Separate immutable residences, module-local function indices, cross-residence calls and borrowed identities | PortableTypedReference.RunModules, PortableTypedTemporal.RunModules; PortableTypedModuleLinkTests.ResidentCallsKeepLocalOperandsAndResolveThroughExplicitSlots | typed-module-link, typed-interned-calls, typed-activations | partial: shared dispatcher, local CALL/RETURN, recursive execution and interleaved context isolation validated at 2b9fd37c (9/9 workflows); full ABI and temporal integration remain |
| PAR-LINK-04 | Persistent session load/unload/rebind, nonrecycled residence identity, dependency closure and stale handle rejection | PortableTypedReference.Session; Persistent* tests in PortableTypedModuleLinkTests | typed-module-link: bounded owned-snapshot catalogue | partial: owned load/unload validated at 2b9fd37c; root closure and revision-bound semantic rebind added, exact-head CI pending; session-run lock, SHA-256 image identity and persistent context ordinals added; exact-head CI pending |
| PAR-LINK-05 | Temporal multimodule contexts, committed CALL site/callee identity and serial/parallel semantics | PortableTypedTemporal.RunModules; TemporalResidentDispatchPreservesLocalIndicesAcrossParallelContexts | typed-medium-scheduler, typed-journal: closed topology | open: shared event contract and differential history |
| PAR-WIRE-01 | Canonical PMF/UBCM/typed payload validation; exact opcode registry and extensions; malformed and unreachable input rejection | PortableModuleFormat, PortableBinaryVerifier, PortableTypedRawVerifier, PortableTypedOpcodeCatalog | admission, decoder, typed-admission, typed-functions, typed-topology, typed-medium-wire | partial: exact supported versions/sections/opcodes matrix; envelope and payload distinction |
| PAR-EXEC-01 | Scalar types, arithmetic/traps, stack, comparisons, signed/unsigned conversions, BLOCK contracts, branches and loops | PortableTypedReference, PortableTypedFlow; PortableTypedBlockTests, PortableTypedScalarPayloadTests | scalar, stack, typed-blocks, typed-interned-dispatch | partial: every opcode and type/boundary combination, same faults |
| PAR-EXEC-02 | Lexical scope, binding initialization, activation, recursive CALL/RETURN, resource bounds, lifetime, instruction fuel | PortableTypedLexicalTopology, PortableTypedReference, PortableTypedTemporal; PortableTypedLexicalLifetimeTests | typed-lexical, typed-scopes, typed-activations, typed-individuals, typed-loans, typed-interned-calls | partial: differential exact lifecycle and quota/fault cases |
| PAR-EXEC-03 | Exact type DAG, nested contextual and common designation types and alias/provenance contracts | PortableEntityTypeEntry, PortableDesignationProvenance, PortableTypedFlow | typed-domain-types, typed-type-intern, typed-provenance, typed-interned-access | partial: invocation ABI gaps, nested and common-domain signatures, inferred effects |
| PAR-MEDIA-01 | Independent process roots and directed scalar transport, wait/close/deadlock, FIFO, pending budgets | PortableTypedProcessTopology, PortableTemporalCoordinator; PortableTypedPipeTests | typed-topology, typed-batch-scheduler, typed-pipes, typed-medium-scheduler | partial: all transport/fault cases, canonical source-produced artifacts |
| PAR-MEDIA-02 | Common medium identity, static/dynamic create/resolve/retire, read/write/add/CAS and designation pipes | PortableTypedMediumAdmission, PortableTemporalSharedEffects, PortableMediumDesignation; PortableTypedMediumDesignationTests, PortableTypedDesignationPipeTests | typed-media, typed-medium-lifetime, typed-designation-pipes, typed-medium-scheduler | partial: exact shared rights, failure classification and queue/lifetime parity |
| PAR-AGG-01 | Aggregate type contract, PACK/PROJECT, dynamic element and subtree, component and parent identity, aggregate value transport | PortableAggregateContractTable, PortableAggregateContent, PortableAggregateTopologyAdmission, PortableTemporalAggregateEffects, PortableTemporalAggregateValueChannels; PortableAggregateExecutableTests, PortableTemporalAggregateValuePipeTests | restricted scalar wire and invocation ABI; no full aggregate executor established | open: port types, verification, storage, operations and channels |
| PAR-NOM-01 | Nominal visibility, contextual owner/binder, member resolution and confined returns, instance invocation | PortableNominalVisibility, PortableNominalAccessVerifier, PortableSourceNominalContracts; PortableSourceNominalContractsTests | typed-authority, typed-policy, typed-provenance | open: distinguish helper/decoder vs executable support; native aggregate/nominal path |
| PAR-AUTH-01 | Explicit capability admission, loan effect, delegation, attenuation, revocation, surrender and availability query | PortableNominalAuthorityDescriptor, PortableNominalRuntimeAuthority, PortableNominalLoanGrant; RuntimeEntityAuthorityTests | authority, authority-descriptor, typed-authority, typed-policy, typed-loans, typed-scheduler | partial: exact owned v21–23 coverage vs common-medium profile, declassification if already supported |
| PAR-SECRET-01 | Confidential code/data/metadata partition, guard policy, invocation and public projection, explicit release | ConfidentialPartition*, ConfidentialInvocationSupervisor, PortableConfidentialEnvelope, PortableDeclassification; ConfidentialPartitionTests, ConfidentialInvocationTests | native private kernels and managed host orchestration; no full autonomous confidentiality path established | open: identify actual software guarantees and port mandatory managed mechanisms; physical TPM/hardware assurance not inferred |
| PAR-TIME-01 | Deterministic temporal scheduler, causal admission/committed order, serial/parallel preparation, identity and fault isolation | PortableTypedTemporal, PortableTemporalCoordinator, RuntimeExecutionSession; PortableTemporalParityTests, PortableTemporalCoordinatorTests | typed-batch-scheduler, typed-medium-scheduler | partial: equivalent contract, not raw identical lifecycle rows by default |
| PAR-CAUSAL-01 | Vector clocks, active frontiers, causal relation and join, event-indexed history | PortableVectorClock, PortableCausalFrontier, PortableLiveCausalIndex; PortableCausalFrontierTests | typed-vector-clock, typed-medium-vector, typed-causal-frontier, typed-medium-causal | partial: query results across contexts, exact dependency edge sets |
| PAR-CAUSAL-02 | Compact/eager/affine/periodic/adaptive histories and exact reconstruction | PortableLiveCausalIndex, PortableCausalBoundary*, PortableVectorClockAdaptive | typed-medium-causal-compact, typed-causal-affine, typed-causal-periodic, typed-vector-adaptive | audit: compare both sets of representations, cost-independent semantics and fallback |
| PAR-CAUSAL-03 | Hierarchy, composite, collective, strips and topology memoization; exact causal coverage | PortableHierarchicalCausalBoundary, PortableCompositeCausalBoundary, PortableCollectiveCausalCoverage, PortableCausalTopologyMemo | typed-causal-hierarchy, typed-causal-composite, typed-causal-collective, typed-causal-strips, typed-causal-topology-memo | audit: function-level mapping and shared adversarial tests in both directions |
| PAR-CAUSAL-04 | Symbolic transforms, lattice/meet, residues, cluster roots, archive queries and retention | PortableCausalBoundary.* and MediumJournalBoundaryArchive.*; corresponding PortableCausalBoundary*Tests | native causal kernels above; exact correspondence not established | audit: decompose individual contracts and port missing counterparts |
| PAR-TJIT-01 | Execution region admission, scalar/affine/cycle/pair certification, exact live revalidation and fallback | PortableTypedRegionPlan, PortableAffineMath, PortableAffinePair, PortableTypedTemporal | typed-medium-scheduler, typed-causal-affine | partial: match region families, limits, negative proof cases and coverage |
| PAR-TJIT-02 | Run-local static certificates, powered forms and virtual descriptor scheduling/publication | managed regional flags and history mechanisms; exact optimized native counterpart unverified | optimized paged virtual scheduler, affine memo, fused causal catch-up, virtual row reconstruction | open: audit native-only mechanisms and port to .NET where required; compare exact histories |
| PAR-TJIT-03 | Planning topology/causal memo, adaptive/hierarchical learning and reusable certificates | RuntimeExecutionSession, PortableTopologyMemoTable, PortableTopologyDagShape | typed-causal-topology-memo, regional scheduler | audit: compare specific cache contracts, keys/lifetimes and semantic fallback; native x64 lowering need not be duplicated |
| PAR-JOURNAL-01 | Exact replay, materialized and paged/virtual history, provider acknowledgement, independent reconstruction | MediumJournalReplayDriver, NativeMediumJournalSession, NativePublicJournalProvider, PublicMediumJournalReplay | typed-journal, typed-journal-provider, typed-medium-scheduler | partial: distinguish host orchestration from autonomous provider capabilities; replay first divergence |
| PAR-JOURNAL-02 | Vector codecs and archive projection, segments and authenticated evidence | PortableVectorClockDelta/Segment, NativeVectorSegmentReader/Writer, MediumJournalVectorArchive | typed-vector-codec/delta/delta-frame/segment/adaptive | audit: compare wire formats and positive/adversarial tests both directions |
| PAR-CHECKPOINT-01 | Capture, restore, replay suffix, exact artifact/session/authority binding, causal evidence | MediumCheckpoint*, MediumJournalRecovery, NativeMediumJournalSession | typed-medium-scheduler, typed-medium-lifetime, typed-journal | partial: native staging exists; autonomous storage/authentication and promotion parity to audit |
| PAR-STORAGE-01 | Bounded journal storage, maintenance, retention, retirement and recovery; protected and public paths | SegmentedCausalPageStore, MediumJournalMaintenanceCoordinator, MediumJournalRetirement*, ConfidentialPageRetirement | native journal codecs/provider, host-backed storage | open: exact responsibility split and no mandatory managed execution dependency |
| PAR-VERIFY-01 | Full executable differential conformance, required positive and negative tests per capability | existing PortableTyped*, PortableTemporal*, PortableCausal*, Confidential* tests | PortableSelfHostedTemporalTests, PortableSelfHostedCausalHistoryBenchmarkTests | open: exhaustive coverage ledger and fail-closed merge gate; green subset is insufficient |

## Delivery order

1. **PAR-LINK-01–05:** native module contract reader, independently verified binding directory, effect/return-origin fixed point across modules, resident-local dispatch, session lifecycle, temporal multimodule conformance. Do not flatten away observable residence identity. Do not issue execution receipts from structural parsing alone.
2. **PAR-WIRE/EXEC/MEDIA/AGG/NOM/AUTH/SECRET:** enumerate exact operation/profile differences and port both directions. Existing in-scope features cannot be deferred as a way to claim parity.
3. **PAR-TIME/CAUSAL/TJIT/JOURNAL/CHECKPOINT/STORAGE:** compare actual feature sets in both directions, including managed implementations of native-only semantic mechanisms. Physical x64 optimization, memory layout and host-specific implementation details need not match.
4. **PAR-VERIFY:** every row must have a normative contract, exact positive and adversarial paired evidence, and exact-head CI. Break broad rows down before closing. A regression test must exercise the runtime entry, not only an isolated helper.
5. Resume general application performance comparison only after required functional/semantic coverage is complete. Keep existing diagnostics and regressions; no performance victory from a restricted workload or incomplete implementation.

Loading between completed executions is required where already implemented. Loading during active execution, new hardware support, and unrelated P1/P2 extensions are not implicitly claimed.

## First increment

PAR-LINK-01 adds `TemporalTypedReadModuleContracts`: native structural projection of conventional unowned v20 scalar modules, including canonical import stub metadata, access masks, return origin indices, export symbols and exact registry bytes. No change to existing closed-batch admission. Names restricted to ASCII identifiers and existing invocation ABI; full Unicode names, aggregate and owned contracts remain outstanding. No execution permission, symbol resolution or residency support is conferred by this reader. The managed differential fixture checks actual encoded consumer/provider plans and rejects damaged bounds/registry/contracts. CI evidence pending at introduction.

## Second increment

PAR-LINK-02 introduces a host-selected canonical module directory and `TemporalTypedResolveModuleBindings`. Rebuild all structural projections from immutable wire bytes; reject duplicate module identities, missing or private symbols, mismatched canonical signatures and aggregate directory/code/output limits. Bind caller-local stub to provider-local function without rewriting either artifact or assigning persistent residence identity. ASCII-only names, sorted input directory, restricted scalar invocation ABI and conventional unowned v20 payload remain initial profile restrictions. The native result is a structural binding map only. Provider effects/return origins, linked-graph semantic proof, runtime receipt and residency are not yet implemented. Existing closed batch admission is unchanged. The new differential fixture compares binding rows to the managed linker and exercises negative cases; exact-head CI pending.

## Third increment

PAR-LINK-02 adds a separate bounded native semantic proof entry, `TemporalTypedProveModuleBindings`, for the existing restricted v20 module profile. It first verifies each consumer against declared import assumptions, then resets effects and computes a least fixed point across actual bound providers, preserving module-local function/type indices. It compares inferred access and returned loan origins with every import limit, including unused imports. Proof scratch remains private and no execution receipt or residence is issued. Differential tests extend the structural binding fixture with positive and excess-write cases, including a transitive local call. Exact-head CI and recursive cross-module/adversarial coverage remain pending. PAR-LINK-02 remains open; PAR-LINK-03–05 remain open.

## Fourth increment

The module binding map now distinguishes structural resolution (marker 1) from completed semantic proof (marker 2), and proof failure invalidates the marker. `TemporalTypedResolveResidentCall` reads the exact CALL site from the caller's module-local function/site table and resolves a local function or explicit import slot without rebasing executable code. The differential fixture exercises both routes, rejects structural-only/failed proof maps, non-CALL sites, inactive stubs, unknown modules and short output extents, and checks output canaries. This is a private routing primitive for PAR-LINK-03, not a runtime admission receipt or persistent residence; actual activation and RETURN integration remains open. CI pending.

## PAR-LINK-01 name increment

Native import/export names use strict UTF-8, the managed 1024 UTF-16 code-unit limit, Trim/whitespace and double-colon rules, and UTF-16 ordinal comparison (including supplementary scalars before BMP private-use characters). The same comparison is used for host module ordering and export lookup; descriptor comparison remains byte-exact. The differential fixture adds Unicode/multiple export names, maximum ASCII length and malformed UTF-8 rejection. Full wire envelope, signature/opcode and independent admission coverage still require audit. CI pending.

## PAR-LINK-01 envelope increment

`TemporalTypedReadConventionalModule` accepts the canonical two-section unowned UBCM envelope emitted by the managed encoder, locates the typed payload independently and applies the native contract/registry reader. Truncated or malformed framing, registry mismatches and invalid payloads invalidate the private view. AST remains opaque; full PMF semantic admission, signature and opcode coverage and evidence-budget parity are not claimed. The differential fixture passes actual encoded UBCM images and checks exact payload projection, malformed magic/registry/truncation and output bounds. CI pending.

## PAR-LINK-01 recursive signature and evidence increment

The conventional structural reader has a distinct function profile, permitting recursive scalar/designation signatures without importing the current medium dispatcher restrictions. It rejects process-only instructions in the conventional profile. The native semantic linker explicitly rejects non-contextual type descriptors and unsupported invocation signatures until its proof algebra is extended. A separate raw evidence pass accounts for type depths/references, bindings, lexical paths, BLOCK inputs, SWITCH edges and import/export limits, and rejects unused type entries. Type scratch now needs ceil(typeCount/64) additional cells beyond the directory. A managed-encoded nested-signature library fixture exercises the structural reader. Aggregate types/opcodes, additional envelope forms and full semantic PMF coverage remain open; CI pending.

## PAR-LINK-01 aggregate raw preflight increment

Linux CI on 20b51b5d passed the native conventional module and module-link differential fixtures; its single reported failure was canonical UBC formatting, corrected here. `TemporalTypedVerifyAggregateTable` independently checks aggregate table count, bounds, strict fingerprint ordering, domain-separated SHA-256 integrity and exact trailing extent. It uses fixed-size SHA scratch without copying descriptor bytes. Differential coverage uses managed-produced aggregate table bytes, empty table, malformed extent, tampered descriptor/fingerprint and scratch canary. This helper is not yet integrated with aggregate type prefix parsing or opcode projection; structural descriptor semantics and exact reference closure remain open. CI pending.

## PAR-LINK-01 aggregate type/table integration

Conventional v20 type-prefix projection recognizes recursive aggregate terminals, verifies their domain-separated contract table and requires an exact closed reference set using a bounded sorted offset directory. Aggregate scratch follows the existing type-use bitset (44 SHA cells plus two cells per contract); scalar paths do not acquire this extra cost. A separate conventional structural opcode reader covers PACK, PROJECT, SELECT_ELEMENT, SELECT_ELEMENT_DYNAMIC and SELECT_SUBTREE; it charges their type evidence and rejects aggregate literals/entry results. The closed execution decoder remains unchanged. The new fixture uses a real managed PACK/PROJECT payload and exercises unknown fingerprint, corrupted descriptor, truncated payload, insufficient scratch and output canary. Descriptor semantics and precise operation/contract-specific bounds still need independent validation; this is structural projection only. CI pending.

## PAR-LINK-01 independent aggregate descriptor semantics

The conventional module linker has no external trusted aggregate catalogue in .NET. Its independent decoder therefore admits only canonical 16-byte fixed scalar-array descriptors, not arbitrary nominal/nested layouts with a valid digest. Native module projection now applies the same contract (nonvoid scalar, 1..4096 leaves), resolves the exact array shape through the verified fingerprint directory, rejects PROJECT/SELECT_ELEMENT outside the actual array and rejects SELECT_SUBTREE because a flat array has no compound descendants. The raw aggregate table preflight remains a separate digest/framing operation. Differential cases include rehashed invalid descriptors and out-of-range projection/subtree instructions. Trusted nominal and nested contracts require a separate catalogue and are not enabled by this change; full flow/PMF validation and exact-head CI remain open.

## PAR-LINK-01 PMF JSON structural increment

The conventional UBCM locator now validates compact object-root JSON, balanced objects/arrays, bounded nesting, strict number and literal grammar, string escape/surrogate validity and strict decoded UTF-16 ordinal property order (including duplicates). It scans directly from immutable bytes without materializing the AST. Differential envelope tests exercise canonical objects and malformed/truncated/nonordinal JSON. Exact System.Text.Json escaping rules, volatile Metadata.guid rejection and ConfidentialityGuard-equivalent AST checks remain outstanding; the locator is still a structural view, not an admission receipt. CI pending.

## PAR-LINK-01 canonical AST and clear modifier guard

The conventional envelope now checks default Utf8JsonWriter ASCII/Unicode escaping, uppercase hexadecimal, short control escapes, decoded ordinal property ordering, direct Metadata.guid exclusion and numeric/string secret modifiers (signed Int32 and comma-separated recognized enum names). Differential tests compare all ASCII characters serialized by the managed default writer, noncanonical escapes, volatile metadata, numeric/enum confidentiality and valid unknown modifier text. Exact edge behavior of Unicode ordinal-ignore-case and numeric Enum.TryParse remains subject to differential validation. The native locator is still a structural/clear-AST gate, not a flow or execution receipt. CI pending.

## PAR-LINK-01 wire limit and lexical continuity audit

The conventional structural profile uses the managed 100,000 function/instruction and SWITCH case limits rather than the older native execution profile's 4096 restrictions. Its lexical path scan now rejects discontinuous/re-entered region metadata and inconsistent ancestry by checking every retained region against the immediately preceding path. Existing closed execution limits remain unchanged and full lexical edge, owner and provenance verification remains a separate semantic gate. Differential fixture checks a managed-encoded library with 4097 functions, exact directory capacity and canary. CI pending. No PAR-LINK-01 closure is claimed before exact-head evidence.

## PAR-LINK-01/02 complete conventional image entry

Baseline 37bf8167 passed 9/9 workflows, including 3337 Linux primary tests and all conventional wire, aggregate, JSON and symbol/proof fixtures. The new native entry projects complete UBCM images into disjoint private module rows, independently checks every envelope/AST, enforces the managed 64 MiB image-set bound, verifies the scalar graph and requires an explicit executable root. Failed root/image selection invalidates the proof marker and leaves the selected output unchanged. Module and function ordinals stay local; no executable receipt or residence lifecycle is introduced. Payload-only helpers remain internal proof building blocks. Differential tests compare the selected root, reject malformed provider AST, missing/library root and short scratch, then repeat with valid inputs. Exact-head CI pending.

## PAR-LINK-02 recursive intermodule effect fixture

A complete-image differential fixture constructs a mutually recursive pair A(true) -> B() -> A(false) with distinct local function/stub ordinals and a terminating base case. It compares all native effect masks with the managed whole-graph inference, verifies both cross-module CALL destinations and the local root call, and executes the managed finite reference to establish the expected 42/73 outcomes. A direct STORE in A propagates through B back to A's import; a read-only limit must reject that graph although B contains no STORE. Native execution is not asserted (PAR-LINK-03). Exact-head CI pending.

## PAR-LINK-03 shared resident type identities

The existing interned DAG now supports an empty wire map initializer, reused by the closed-module initializer. A proven module set can populate one shared exact scalar/designation type DAG with independent per-module wire-index projections, rather than treating local indices or different pool IDs as interchangeable. Mapping construction fails closed on insufficient extent, unsupported descriptor or intern capacity and publishes only a completed map. The complete-image differential fixture checks exact matching designation identities across independently sorted type tables, distinct types, capacity failure, invalid lookups and scratch canaries. This is a prerequisite of resident CALL/RETURN dispatch; the scheduler still uses its original single-receipt path. No new execution capability claimed; CI pending.

## PAR-LINK-03 shared dispatcher resident activation path

A separate private run marker preserves the existing closed-medium receipt/checkpoint layout. The resident run uses the same activation, individual, loan and operand storage and the same interned instruction dispatcher. Per-depth sidecar rows bind activation ordinals to selected module ordinals; CALL resolves the proved local slot, allocates the real child in the target module, and RETURN checks the parent site against the actual resident child before closing its loans and resuming its lexical path. Wire types are mapped through the shared DAG. Complete-image fixture steps the original bytecode through the native dispatcher and checks result 42, module-local entry indices and retired sidecar rows. This initial scalar conventional serial execution path does not yet publish temporal events or support persistent residence identity; existing scheduler/checkpoints remain closed-medium only. Exact-head CI pending.

## PAR-LINK-03 recursive resident execution and context isolation

The mutually recursive complete-image fixture now executes both valid loan contracts through the native shared dispatcher in two interleaved, independent contexts. It checks managed results (42 without mutation, 73 with transitive write), every entered residence/local-function pair, matching activation ordinals, complete retirement of live individuals, loans and sidecar rows, monotonic activation counters and scratch canaries. The invalid read-only graph is rejected before execution. Interleaving is explicit test-driven instruction stepping, not yet temporal scheduler/journal integration. Exact-head CI pending.

## PAR-LINK-04 owned resident catalogue

Native session storage now owns copies of symbolic names and complete UBCM images, validates their structural envelopes and contracts on load, allows unresolved dependencies until link time, and issues monotonic residence ordinals scoped to a host-issued session identity. Unload requires the exact pair; stale tokens cannot unload a replacement. A revision increments on successful mutation; failed load/unload does not change the live catalogue or counters. Fixed-size private backing slots are a first bounded storage implementation, not a final allocator. Digest identity, dependency closure selection, run locking and integration with the resident dispatcher remain outstanding. Fixture tests snapshot ownership, duplicate and malformed load, stale/wrong-session unload, slot reuse, capacity and canaries. Exact-head CI pending.

## PAR-LINK-04 root dependency closure and revision-bound rebind

Baseline 2b9fd37c passed 9/9 workflows and 3339 primary Linux tests, including recursive native execution and owned snapshot lifecycle. Session discovery walks only reachable imports from the selected root, marks visited physical slots (including cycles), then sorts selected names in managed ordinal order. It retains persistent residence ordinals in a revision-bound ticket and runs the existing complete-image semantic verifier. Discovery alone publishes no proof. Unload/load invalidates previous tickets; replacement providers must satisfy the original import contracts again. Tests cover an unrelated broken dependency, missing provider, insufficient ticket space, successful selection, stale proof after unload, rejected writing replacement and valid reload with a new residence ID. This is not yet a locked session-run API; the private host must serialize operations and check ticket validity. Exact-head CI pending.

## PAR-LINK-04 locked session execution and artifact identity

The session-owned preparation path builds the shared type map from a current link ticket, locks the catalogue until all roots retire or an explicit abort discards the run, and assigns monotonic session-scoped context ordinals. Active frame residence lookup maps local module indices back to persistent ordinals. Load/unload/relink cannot change active images or proof markers. The exact live residence pair also resolves the SHA-256 of the owned complete UBCM snapshot using the existing SHA kernel with the conventional image bound; the legacy SHA entry keeps its original 16 MiB bound. The fixture checks managed digest equality, stale digest rejection, blocked mutation/relink, actual native execution through the locked session, repeated context allocation, abort, stale link rejection and persistent frame identities. Private caller still serializes operations; this is a logical lock, not a concurrent atomic mutex. Scheduler/journal integration remains PAR-LINK-05. Exact-head CI pending.

## Conventional ABI parity: recursive contextual designations

The managed flow verifier also forbids common-medium signatures; the real conventional ABI gap is recursive contextual designations and aggregate values/loans. The native conventional verifier and resident dispatcher now admit exact recursively contextual scalar designations, while the closed-medium invocation gate remains unchanged. Loan cells with designation content allow read/identity forwarding but cannot write designation content through an incoming loan. Observation of a nested identity does not grant rights to the inner individual; provenance still rejects dereference/delegation/return of unproven identities and the dynamic access kernel requires actual authority. The new differential fixture forwards a depth-two designation across a module boundary and dereferences it twice in its original owner. Aggregate execution, wider provenance limits and temporal integration remain open. Exact-head CI pending.

## Shared invocation ABI decision (both runtimes)

Common-medium designation passing is not inherently forbidden by the architecture. A same-context CALL/RETURN must preserve exact binder, medium and individual identity, with no new grant, no local loan row, no implicit transport and no fabricated causal dependency. Actual read/write/atomic/retire operations remain checked and committed through the existing medium authority and temporal scheduler. This increment admits direct scalar common designations in closed temporal calls and returns in both runtimes, including checkpoint loan/origin reconstruction, and adds differential scheduler fixtures for identity forwarding followed by permitted/denied read. Common aggregate/component and recursively wrapped common signatures remain gated. Conventional module import/export signatures remain gated until separate medium effect contracts and resident temporal execution are available; contextual loan masks must not silently serve as medium authority grants. The full common ABI is an explicit additional parity requirement, not an accepted permanent limitation. Exact-head CI pending.

## PAR-AGG-01 immutable fixed-array types and value storage

The conventional independent aggregate profile has a canonical 16-byte descriptor (array tag, length, scalar tag, leaf primitive). After structural SHA-256 verification, the native resident DAG can intern that exact shape as a new terminal tag with the aggregate primitive sentinel. Equality is lossless for this descriptor family, not a truncated fingerprint or a module-local type index; designation layers can reuse the same terminal. Existing closed-medium type pools/checkpoint profiles are not broadened. A private per-context append-only value arena holds immutable 64-bit canonical leaf cells, with monotonic handles, exact type validation and a 16 MiB cumulative content bound matching the managed profile. PACK snapshots source cells, PROJECT copies an ordinary scalar, and component replacement allocates a new body without mutating earlier aliases. Negative bounds/quota/handle tests and scratch canaries extend the verified conventional aggregate fixture. This is the storage/type foundation only: aggregate flow/provenance, resident dispatcher integration, component authority and aggregate checkpoint support still required. Exact-head CI pending.

## PAR-AGG-01 ordinary fixed-array value execution across residences

The conventional proof path uses a lossless array shape key in a disjoint type-key range, builds conventional sites, verifies PACK/PROJECT stack and ordinary value provenance, and resolves exact aggregate signatures. The shared resident DAG imports validated aggregate terminals. An explicit aggregate-enabled preparation entry adds one private value-arena pointer per context sidecar; the original scalar preparation entry rejects aggregate maps, retaining its layout. The existing dispatcher now executes PACK/PROJECT, aggregate binding initialization and evaluation, and value CALL/RETURN without contextual loan rows or copying immutable bodies. Component designations and aggregate designation-valued signatures remain rejected. The differential complete-image fixture passes an array to a provider, builds a replacement, returns it to its caller, and projects the result; it checks cumulative value allocation, no loan rows and canaries. Session-owned aggregate preparation, temporal scheduling/checkpoints, component authority and wider bounds remain open. Exact-head CI pending.

## PAR-AGG-01 whole-individual aggregate loans and common ABI regression

Linux CI at 060bbbb9 passed the native aggregate-by-value cross-module fixture and both allowed/denied common-call scheduler fixtures. Its sole failed test was the old direct-common invocation prohibition expectation; update only the two direct common scalar types, preserving all negative nested/mixed cases. Whole independent aggregate designations now use the same exact contextual loan lineage as scalar individuals. Their immutable bodies are ordinary data: write authority replaces the original individual's value handle, never its identity or an earlier value alias. Contextual reference-valued writes through loans remain prohibited. The existing differential module fixture now covers by-value, read loan, write loan, return of the original individual, and rejection of an imported read-only ceiling when a provider writes. Component designation selection and path-specific authority remain outstanding; do not infer them from whole-individual access. Exact-head CI pending.

## PAR-AGG-02 exact component path access kernel

Native flat-array component identity is a pair of the live contextual parent individual and its leaf ordinal, rather than a new individual or an address into a value body. The kernel validates exact parent and leaf types and the current value handle; selection requires identity knowledge, read/write require their independently verified parent rights. Component writes allocate a replacement immutable body and publish only its handle on the same parent. The differential resident fixture exercises the private kernel during a real read-only/write-only callee activation: bounds, stable repeated selection, independent leaf paths, denied write/read, old immutable alias, owner observation, stale parent retirement and output canaries. This increment does not yet expose SELECT_ELEMENT instructions or component-only loans to guest programs. Private pair representation avoids truncating the full 64-bit parent identity; a guest operand representation and path-sensitive provenance/loan summaries remain necessary before those gates open. Exact-head CI pending.

### Resident component operand storage

A context-private intern table holds exact parent/type/path triples and returns stable tagged handles. Ordinary resident individual allocations reserve the high bit; the parent is not compressed. The explicit component preparation entry adds two private arena pointers to the context sidecar without modifying existing scalar and value-only layouts. Shared content validation, identity comparison and access-status routines resolve component handles through the prior exact path authority kernel. CALL/RETURN explicitly reject component handles until path-sensitive loans exist. The resident aggregate fixture exercises stable handles, bounds, inferred read authority and storage canaries. Guest SELECT instruction admission remains gated. Exact-head CI pending.

### Resident guest component selection

SELECT_ELEMENT and SELECT_ELEMENT_DYNAMIC now produce ordinary contextual leaf designation types and stable path handles with exact bounds and integer index checks. Read/write resolve the current parent body through its existing authority. Provenance marks a component's parent-origin set separately, retains lifetime checks and infers actual read/write effects on whole-parent arguments. Mixed whole/component joins and direct component CALL/RETURN remain fail-closed pending path-sensitive loans and summary propagation. The native/managed complete-image fixture reads a component in a provider, writes through static or dynamic selection, and observes the replacement from its caller, checking stable interning and canaries. Exact-head CI pending.

### Component selection CI correction

Linux CI for d1cd5e43 reports 259 failures sharing the same native source compilation error: duplicate frame symbol `shape`. UBC locals are frame-wide, even when declared in different branches. Give selection-specific locals distinct names in flow and dispatcher (including the repeated leaf key). No proof gate or assertion has been relaxed. Exact-head CI pending.

### Exact leaf loans through resident CALL/RETURN

Linux CI for 174ca23d reports the native source compiler duplicate frame symbol `row` in the component intern helper. Replace its duplicate declaration with a reusable exact lookup. A static scan of all twelve recently modified runtime sources found no other duplicate frame declarations. The existing seven-cell loan ledger now admits a tagged component target without a separate authority bank. A component chain may narrow a whole-parent grant to one exact leaf, or reborrow that same leaf; a chain cannot widen to the parent or switch siblings. Validation checks live exact parent/type/path, monotone ancestor tokens, activation lineage and each mask ceiling. Existing activation cleanup revokes the tagged rows. CALL preflight and formal argument creation use the component path gate; RETURN of the same passed leaf requires both a valid child loan and surviving caller authority. The proof propagates flagged parent origins through exact formal substitution, but still rejects newly derived returns across a whole-parent signature (the wire contract does not yet encode those origins). Complete-image differential cases now pass a leaf directly, read/write/return it and probe denied parent and sibling access during the real callee. Exact-head CI pending.

### Derived return contracts (both runtimes)

The current draft v20 conventional import origin vector retains all direct indices byte-for-byte; bit 30 marks a derived origin, sorted after direct origins, with the same combined 64-entry bound. Old readers reject the extension rather than misinterpret it. Managed raw verification, encoding/decoding and linking distinguish direct from derived origins and independently compare inferred provider requirements. Native structural verification admits the exact independent fixed-array parent and scalar leaf signature; native effect bit 8 propagates derived return origins through calls and the actual provider fixed point. Dynamic RETURN requires the current leaf identity, a child incoming whole-parent or leaf loan, and surviving caller authority. No new caller grant is created. The differential complete-image fixture checks static/dynamic derived returns, exact handle, consumer mutation, round-trip contract and rejection of an undeclared derived provider. Mixed whole/derived joins remain conservatively gated in the native compact origin set, and nominal/subtree aggregate contracts remain outside the current native profile. Exact-head CI pending.

### Mixed direct/derived may-origins (PAR-AGG-02)

The native conventional proof now packs four sorted 15-bit tokens per cell, with the derived bit attached to each individual origin. This is private proof scratch, not a wire or runtime handle change. Joins, lifetime retirement, read/write propagation and return-effect inference preserve each alternative separately; a component write never changes its parent binding's abstract provenance. Formal substitution derives all direct alternatives, and rejects nested derivation in the current leaf-only profile. The managed import-assumption gate no longer rejects the derived entries already validated by the module linker. The native bound remains four alternatives (managed 64); nominal/subtree and wider provenance capacity remain outstanding. Added canonical union/retirement assertions and full-image mixed return fixtures with a shared return site, either branch executed, and an undeclared derived provider denied. Exact-head CI pending.

### Nominal/subtree geometry foundation (PAR-AGG-02)

Added the native trusted-descriptor geometry kernel: exact canonical descriptor equality against independently admitted host bytes, bounded recursive measurement, expanded compound preorder without expanding arrays, exact embedded child descriptor span and flattened leaf interval. Compound containment is tested by preorder interval, not equal storage extent; it is not an authority check and requires the same live root identity and contract at any future call site. Differential fixtures compare managed nominal wrappers (including equal storage intervals) and nested arrays, verify all pairwise containment results, and reject mismatched bytes, short output and invalid ordinals without publishing output. This kernel is intentionally NOT wired into conventional module admission or execution. Trusted catalogue and ownership binding, resident type representation, component path identities, subtree value operations and loan/return integration remain pending. Exact-head CI pending.

### Wide provenance sets and subtree syntax repair (PAR-AGG-02)

Native provenance now retains the one-cell packed representation for up to four alternatives and interns wider exact sorted token vectors (up to the managed semantic bound of 64) in the caller's existing proof scratch tail. All reachability joins, formal substitutions, retirement, reads, writes and effect extraction use the wide-aware iterator; no overflow pointer escapes proof scratch. Canonicalization uses exact comparison and an explicit comparison budget. Insufficient workspace rejects without widening; the baseline layout adds only three metadata cells. Added a 64-alternative native fixture, derived and mixed sets, duplicate identity and 65th-origin rejection. The previous subtree commit's strict UBC syntax failure (local declarations after statements) is corrected. The nominal execution integration and end-to-end wide differential evidence remain open. Exact-head CI pending.

### Exact trusted catalogue keys and wide-flow evidence

Added exact nominal catalogue resolution and compound child-key resolution. Keys are directory-scoped ordinals; identical geometry cannot alias different descriptor bytes, repeated selections resolve to the same declared type without collapsing path ordinals, missing or duplicate matches fail closed. No guest authority is inferred from this private catalogue. The trusted directory still needs to be bound to resident type DAG admission and lifecycle before any nominal executable profile is enabled. Added a 64-way control-flow join into an actual reference return in the native effect verifier, compared against managed inference, separately from the wide-set kernel test. CI pending.

### Catalogue-bound resident type DAG staging

Linux CI at 3433e1a2 executed and passed the 64-origin kernel and real 64-way return inference, and all six direct/derived mixed cross-module cases. The only native-core test failure was an unsupported nested UType array fixture, replaced by an admitted array of nominal elements. The private zero-wire DAG now supports a one-shot immutable catalogue anchor (not an entity type) and exact nominal terminals keyed by catalogue ordinal plus verified leaf extent. Flat scalar arrays retain their old structural key. Independent descriptor resolution and subtree projection use the same interned child identity; equal geometry does not alias distinct nominal declarations. The conventional run preparation explicitly rejects catalogue-bound staging DAGs until nominal wire/ownership/provenance and execution are integrated. Catalogue lifetime must be bound to resident session-owned immutable evidence before executable admission; the staging API is not a guest grant. Exact-head CI pending.

### Trusted module table to resident type staging

The previous head passed the nominal/subtree and 64-origin tests on both Windows and Linux; the full suites failed only canonical indentation in the type DAG. The finite-program benchmarks failed effect admission because their exact scratch calculation still reserved the old one-cell queue trailer. This change corrects both issues. Added a private module-table admission map: canonical digest/framing verification, independently matched nominal descriptors, structural scalar-array fallback, and exact fingerprint-to-interned-key mapping including recursive designation layers. Failed table admission clears publication; no executable receipt or nominal member authority is granted. Differential fixtures cover exact shared nominal keys, structural fallback, missing declarations, tampering, short map extent and invalidated maps. The full nominal module verifier, session-owned catalogue lifecycle and nominal operations are still pending. CI pending.
