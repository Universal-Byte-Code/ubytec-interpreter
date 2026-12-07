# Integration backlog — 2026-11-29

This is a closure inventory, not a new feature proposal or a claim of full
conformance. Status is based on the integration branch and its tests. A lexical
reservation is not an implemented operator or an allocated wire opcode.

## Architecture and closure rules

UBC is source; UBCM is the portable binary representation. Ubytec has one
abstract semantic, temporal and dynamic identity contract. The autonomous
runtime is written in UBC; a managed C# implementation may remain as an optional
self-contained distribution and executable oracle. Self-contained packaging
removes the requirement for an installed .NET runtime, not the need to verify
native prerequisites or semantic parity. Native code generation is a backend,
not an independent normative temporal runtime.

No compatibility mode without an actual compatibility obligation. Do not add
wire encodings before defining semantic operands, verification and lifecycle.
Close work with exact-head CI, positive/negative tests, and differential
evidence where multiple implementations exist.

### Target-independent evaluation stack

- [x] Architecture decision: fixed 64-bit virtual evaluation cells; see the [companion specification](https://github.com/Universal-Byte-Code/schema/blob/03adafb73bb6a6e912f3dba9aa4c1d9f3615826c/docs/indexed-executable-v0.md#virtual-evaluation-cells-and-target-lowering) and [runtime architecture](../../runtime/temporal/README.md#architecture-decision-64-bit-virtual-evaluation-cells-2026-12-07).
- [ ] Future target-aware physical word lowering (8/16/32-bit targets, or wider
  register lanes), exact carry/borrow and fault semantics, virtual offsets,
  explicit host ABI obligations and required atomicity. Establish portable
  cross-target differential fixtures before claiming support.
- [ ] TJIT specialization using verified bit-width/range and value-flow analysis;
  retain full-width fallback and exact fuel, authority, confidentiality and
  temporal/publication semantics. Benchmark physical strategies on actual
  hardware or separately identified emulation.
- [ ] Define multi-cell indivisible semantic operands for 128-bit and wider
  types where appropriate; no change to existing scalar cells or silent
  admission of currently unsupported types.

## P0: consolidation and language

- [ ] Review interpreter PR #54 and schema PR #14 together; review interpreter
  PR #55 and schema PR #15 as the stacked temporal baseline. Do not merge or
  close based only on stale historical CI. Review CLI/build/ABI from clean checkout.
- [ ] Finish lexical reservation dispositions. SourceLexicalCoverageTests
  explicitly classifies eight operators and 83 instruction words; it is not a
  promise that every reserved mnemonic belongs in the ISA.
  - Process relations: `<->`, `<-<`, `>->`. Define endpoint identities,
    direction, creation/retirement, causality, delivery and authority.
    Reuse the temporal identity model; no independent process namespace.
  - `#`: hash; specify input domain, output type, identity versus content
    hashing and algorithm selection before lowering.
  - `~~`: candidate structural serialization in a Ubytec-defined format.
    Define type/schema, canonical encoding, graph identity, cycles, decoding
    and trust boundaries; not a committed operator contract yet.
  - `?.`, `??`, `..`: optional access, coalescence and spread; define
    nullable/aggregate semantics first.
  - Declaration words `namespace`, `using`, `new`, `is`, `as`, `this`,
    `base`, `var`: audit actual parser and type/runtime support individually.
  - Recover the already agreed ISA rationalization (schema #2, interpreter #6;
    current schema docs/opcode-encoding.md and registry/{opcodes,capabilities}.json).
    VECTOR -> vector-simd; threading -> atomics + concurrency; exception ->
    exceptions; ML -> tensor + linear-algebra + accelerator; security ->
    cryptography; audio -> DSP; quantum -> quantum. These are extension families,
    not additions to the core by default. Host syscall/system/power concepts
    belong to host capabilities/imports (including console, files, device
    access, physical clock, entropy and audio devices), not portable
    computational instructions. Separate pure computation from mediated effects.
    Reconcile each of the 83 legacy words with this classification, retaining
    reservations until their disposition is documented. Audit memory, control
    aliases and other generalizations against existing contracts before assigning
    new opcodes; a library implementation need not remove an ISA abstraction.
  - [ ] Extension package identity and source name resolution: permit the same
    mnemonic in distinct extension namespaces. Resolve by package/group and
    mnemonic to the complete OpcodeId (registry/version, escape depth, group,
    operation); no global mnemonic uniqueness requirement. Imports/aliases may
    provide unqualified lookup only when unambiguous; reject collisions rather
    than silently choosing an extension. Define source qualification syntax
    alongside module imports, not as an ad hoc escape rule. The existing
    flat mnemonic table and parser-specific extended stack prefix switch are
    replaced by namespace-aware symbolic resolution to complete OpcodeId.
    Built-in namespaces are core and extended-stack. Explicit source heads
    `core::ADD` and `extended-stack::PUSH16` resolve through that registry;
    qualified unknowns never fall back to an unqualified instruction.
    Core-specific syntax dispatch is gated by the resolved identity.
    Declarative package manifests and a deterministic symbolic linker now
    distinguish local and effective group addresses; canonical built-ins
    consume the pinned registry/manifest resources. Relocatable source
    imports, package content authentication, critical UBCM binding persistence (0x001A, opt-in fixed canonical profile) is implemented;
    relocatable executable admission, package implementation authentication,
    structured prefix re-encoding and function/site layout mapping are implemented;
    UBCO v0 non-executable code object framing and context-bound relinking are implemented;
    fixed-ISA indexed module table merging and typed operand rebasing are implemented;
    mediated dependency resolution against exact linked exports is implemented as a non-authorizing plan;
    nominal declaration catalog and pinned definition checks are implemented separately from execution;
    contextual module/class predeclaration, normalized local references and removal of the global name LUT are implemented;
    shared exact/nearest/unique-peer symbol lookup now serves nominal types, callable lookup,
    fixed and linked opcode namespaces and frame binding lookup; domain-specific visibility stays separate.
    Owner-preserving lexical resolution and separate static context access decisions are implemented;
    public/internal/private/protected visibility decision rules and independent secret confidentiality axis are defined;
    clear source/native/managed/UBCM paths reject secret content pending protected packaging and admission.
    UBCE v0 non-executable symmetric envelope, dual KEM contribution combiner and exact artifact pinning implemented;
    provider facade with pinned key identities, explicit dual policy digest and trusted-host pre-decapsulation authorization implemented;
    optional real ML-KEM-768 software adapter (separate project, Bouncy Castle) and real-key round-trip tests implemented;
    optional TPM device adapter and trusted transport contract, capability checks and independent key/policy enrollment implemented;
    strict SHA-256 PCR quote verification with pinned P-256 AK and session-bound fresh challenge, attested device adapter implemented;
    concrete platform TPM command transport, authenticated AK/key enrollment and live policy enforcement, physical hardware tests,
    protected UBCO identity/interface/table digest pins, context validation and encrypted opcode rebinding implemented;
    restricted source producer for independent public secret scalar callables, canonical public signature and private UBCS (UBCO + indexed tables), raw DirectOnly verification implemented;
    flat mixed source composition with private/internal/protected secret top-level callables, opaque slots, authenticated clear-code manifest and single protected UBCG group implemented;
    one-shot host invocation capabilities scoped to exact mixed artifact, public zero-argument entry and clear-to-secret sites, pure temporal call gate and result-only managed reference invocation implemented;
    encrypted per-slot declaration catalog with private identities/signatures/visibility, verified protected-to-protected site grants by semantic identity implemented;
    offline partitioning into independently protected entity UBCO envelopes and encrypted common directory, selective verification with TRAP placeholders implemented;
    invocation-scoped selective temporal admission using a one-shot semantic grant, opening only explicitly selected bodies, immutable call-site gate implemented;
    direct partitioned source output with shared verified source projection and randomized origin commitment implemented; UBCD v1/UBCI v0 isolated scalar local binding layouts with fixed scalar type universe, empty shared string/constant tables and legacy UBCD v0 read support implemented; non-scalar private table contexts remain pending; multi-context activation-lazy code residence with parallel preparation, serial commit, separate root call gates and commit-time residence revocation revalidation with per-slot verified loaded-instance identity and last-activation release implemented; monotonic invocation-scoped logical-round revocation of new activation/new residence/active-context authority implemented; trusted host boundary polling and ordered confidential revocation journal admission implemented; version-local single-root and ordered multi-root trusted-host replay receipts with exact configuration/journal/normalized outcome commitment and fresh invocation/key authorization implemented; serial/parallel full-snapshot parity and same-round last-residence revocation regression coverage added; durable authenticated replay wire format, artifact-bound canonical monotonic authority checkpoint and trusted current-store read contract enforced for eager/lazy/replay sessions implemented; file-backed immutable authority checkpoint store with explicit genesis and CAS anchor, cooperative local filesystem anchor implemented; process-crash/power-loss validation, optional pinned TPM NV EXTEND anchor adapter with immutable staged mappings and simulated lost-response/rollback tests implemented; physical TPM transport, enrollment/reset protection and secure storage deployment, optional Windows/Linux guarded native plaintext staging with direct AEAD destination, optional mandatory page locking and Linux dump exclusion, explicit zeroization and legacy managed mode implemented; guarded lazy resident canonical instruction bytes with direct literal/initializer/branch access, read-only non-executable payload pages after initialization, no retained decoded instruction payloads, and last-activation disposal (restore write access for explicit erase before unmapping; erase cannot be guaranteed if OS protection restoration fails) implemented; per-activation guarded native committed scalar binding banks with transactional managed overlays, scope-exit erase and session-failure cleanup implemented; per-activation guarded committed evaluation stack with typed scalar cells, zeroized removed tail, private managed turn snapshots and mediated return delivery implemented; guarded per-activation reusable native binding overlay with metadata-only changed slots, read-your-writes, commit/discard erasure and stale/reprepare handling implemented; shared IList-based execution kernel with guarded per-activation reusable speculative stack, native-to-native copy, removed-cell/commit/reprepare erasure and stale workspace generation checks implemented; guarded per-activation pending argument/return storage from committed call admission through entry or return retirement, with erase on entry and abort/session cleanup implemented; ordered Public/Secret event classification independent of residency/memory mode, inherited secret call-chain scope, secret call/revocation boundaries, structural-only public projection preserving event identity/commit order/logical time/dependencies, full trusted-host replay with visibility bound into normalized trace and replay configuration version bump implemented; trusted-host immutable committed-prefix event observation authority with exact revocable read-only bearer grants, no transitive/delegated/future permissions and order-preserving observer projections implemented; principal authentication, guest capability transport, encrypted trusted ledger, scalar information-flow/declassification policy, guarded caller-owned speculative call-argument suffix and deferred return buffers, native-to-native admitted transfer, erase on commit/reprepare/session failure implemented; ordinary-to-guarded call arguments still originate in managed storage, authorized scalar projections remain managed; scalar payload converted to readonly value type, common value-based arithmetic and conversion kernel with allocation-free operand access for guarded stack arithmetic/block conversions and source expression arithmetic implemented; native cell copy/move/drop without operand wrappers via representation-only stack movement contract and differential stack-depth/index/limit tests implemented; portable scalar binding bank now stores typed value cells directly (including guarded overlays), metadata-only initialization checks and writes without reading overwritten payloads, native scalar stack view shares generic core PUSH/LOAD/STORE/INIT/predicate/selection transitions without operand wrappers implemented; guarded return extraction and normalization via shared generic return primitive, value-only prepared return storage, direct indexed word extraction and raw constant pushes, two-argument protected-to-protected batch/replay regression added; single commit-local return resolution shared by ledger and continuation delivery, explicit revocation discard of native speculative stack/overlay/transfer without touching committed unwind state and stale proposal rejection implemented; common continuation commit still materializes one operand wrapper per value boundary, raw PMF verifier borrows validated section ranges and hashes original spans (no whole-section/code/constant payload copies), callable table span reader shared with existing memory API; verifier-owned immutable admission evidence with binding counts and static occurrence identities, reuse for dynamic registration without re-verification or decoding in public identity Load and temporal resident admission, fresh identities on reload and evidence-only registration regression implemented; lazy partition admission rebuilds canonical verifier image by raw directory/function-table/code splice from validated fixed UBCO frames, direct PUSH framing without decoded literals and byte-for-byte parity test; guarded/guarded-locked reconstruction into owned native module-sized staging with read-only sealing and disposal, selected-function-only lowering against directory context with redacted PUSH/initializer/branch literals, guarded image parity and redaction regression added; managed mode retains managed images by policy; resident instruction boundary index now uses separately sealed native storage with joint residence disposal and invalid-boundary regression; sealed native lexical region paths, declaration sites, control targets and reentry indices with read-only list views shared by the existing lexical algorithms, bounded packed allocation and joint residence retirement implemented; protected binding type list and packed native block contract tables with absence/result-only/explicit empty distinctions, common read-only metadata views and on-demand contract materialization, explicit erasure of temporary binding/input arrays and lifetime regression implemented; sealed native lowered instruction descriptors, per-site occurrence offsets and ordered redacted selection targets with common read-only instruction-plan interface, transient site materialization and source-array clearing implemented; sealed native verified identity index with binary search over exact function/offset pairs, protected binding counts and retirement/failed-session erasure implemented for guarded lazy residences; verification evidence is still temporarily managed, published occurrences and executable digest remain managed, transient site/contract objects and verifier temporaries and physical process isolation remain pending; bounded canonical UBCP partition transport with independent digest and public manifest/private directory consistency verification implemented; file-backed UBCP source with bounded streaming initial digest scan and verified on-demand frame reads implemented; remote range I/O without full scan, streaming encoder, general visibility/nominal contracts, guest-facing capability transport, protected memory and hardware execution remain pending.
    Qualified/imported type references, end-to-end modifier enforcement,
    module/activation authority and nominal wire type identity/layout and aggregate ABI remain pending;
    merged semantic AST, UBCO module metadata, provider admission and mediated dispatch,
    extension operand contracts and final UBCM integration,
    AST serialization, executable providers,
    codec, verifier and admission remain to be integrated; exact-head CI pending.
    Preserve the existing recursive opcode encoding.
    Define package-to-registry binding, version/authority and unsupported
    extension behavior before admitting third-party execution. Package identity
    and opcode identity are distinct from a runtime instance or access authority.
- [ ] Complete general literal and expression coverage: floating point,
  128-bit values, string/aggregate values, mixed-type rules, explicit
  conversions, unsigned/signed shifts and overflow policy. Inline return,
  scalar literals, scalar precedence and expression calls have tests; do not
  reopen them without a concrete defect.
- [ ] Generalize declaration and context semantics: local/global contexts,
  modifiers, nested functions/actions, modules, fields/properties, types and
  member resolution. Parser support for context/member/type shapes is not
  executable lowering. Define shadowing and lexical symbol identity.
- [ ] Finish aggregate and addressable place contract: member/index paths,
  arrays/nullable shapes, layout, bounds, mutability, lifetime, single
  evaluation of selectors, whole aggregate values. Static place lowering and
  managed designation typing/evaluation are partial foundations.
- [ ] Finish designations across portable/native/self-hosted: typed reference
  values, arbitrary evaluation depth, computed LOAD/STORE, equality of
  designations vs ordinary values, stale references, argument authority,
  return/escape rules, aggregate component identities. Managed source tests
  exist; executable UBCM has no general reference representation yet.
- [ ] Audit all implemented opcode/operand forms independently at lexer,
  parser, semantic checking, encoder, verifier, managed and self-hosted
  execution, native lowering. PortableIsaCoverageTests covers assigned
  legacy identities in codec/verifier/x64, not all temporal runtime profiles.
- [ ] Typed block inputs/results, checked conversions, SWITCH/BRANCH/DEFAULT,
  targeted BREAK/CONTINUE and implicit/void returns: native and restricted
  wire/self-hosted tests exist. Managed source reference still lacks several
  forms (general scalar conversions beyond the integer-cell domain).
  Void functions and direct CALL (stack and explicit arguments) now use the
  common activation lifecycle and result arity. All existing scalar cell types
  now use shared canonicalization at source storage/return boundaries; single
  immediate literals preserve source provenance. Mixed-type expression policy,
  float/128-bit semantics and full differential validation remain open.
  Source labels and portable target ordinals now share lexical resolution;
  nonlocal transfers complete only the destination block contract. Full
  differential validation remains pending.
  Stack WHILE, explicit TRAP, SWITCH dispatch and scalar BLOCK boundary conversions now share the common core;
  validate the new tests before marking these dispositions closed.
- [ ] Capability source syntax/lowering, separate compilation/linking, imports/
  exports, module ABI and delegated authority. CallableLocal wire, verifier,
  x64 and bounded self-hosted callable banks exist; source/general capability
  semantics and protected authority are not complete.

## P1: temporal and identity contracts

- [ ] Complete stable template/occurrence/instance identity through source,
  normalized plan, UBCM, native code and ledger. Scope and activation identity
  are implemented and tested in several profiles; instruction/trap observation
  is not identical to normative temporal execution. Prove mapping and
  distinguish observed from committed events.
- [ ] Audit source/wire prepared-turn fault semantics (rollback policy, partial
  effects before trap, fuel/event granularity) and scope transfer contracts.
  Shared managed plans and dispatcher are foundations, not full trace equivalence.
- [ ] Extend mediated shared memory, messages/FIFO, process creation, timer/
  clock, cancellation, journal/replay and protected effects from existing
  coordinator/contracts into actual guest instructions and self-hosted
  execution. Per-turn publication and deterministic commit ordering exist;
  cross-context guest effects and isolation must be integrated.
- [ ] Formalize logical precedence versus physical time; clock source,
  deterministic fixed steps, external observations and scheduling policies.
  Periodic/topological domains, cyclic order and reversible-time research
  remain research, not normative runtime features. Do not infer temporal
  order solely from linear instruction indices.
- [ ] Full native authority and fault/activation/scope observability;
  audit optimizations (including frame reuse) against identity contracts.
  Protected Linux modules and isolation fixtures exist; they do not prove
  complete temporal-runtime isolation.

## P2: autonomous UBC runtime and optional managed distribution

- [ ] Keep a bounded, independently verified executable subset as the
  differential baseline. Current self-hosted runtime has scalar operations,
  typed blocks, structured control, private binding arenas, direct scalar
  calls/recursion, callable slots and dynamic scope ledger tests.
- [ ] Unify raw/module/bundle internal admission and ledger projection;
  currently 9-cell and 11-cell rows coexist. Document one identity-aware
  projection and justify any distinct entry contracts; no gratuitous
  compatibility modes.
- [ ] Broaden PMF admission beyond bounded scalar top-level profiles (void,
  arbitrary modules, imports/exports, aggregates, reference types, capability
  manifests, nested contexts). Distinguish trusted host buffer contract
  from actual guest authority.
- [ ] Port semantic type, binding/authority and continuation capabilities
  from managed source to portable encoding and UBC runtime, not C# callbacks.
  Decide the common normalized plan contract and guest resource limits.
- [ ] Integrate effects, replay, clocks, parallel preparation/commit and
  process relationships in UBC, using a minimal native capability interface.
- [ ] Separate runtime, compiler, native primitives, packaging and development
  tools; verify clean standalone self-hosted execution and optional managed
  self-contained packaging per target RID. No installed .NET dependency for
  the managed package; test actual runtime dependencies and size.
- [ ] Revisit Python reference/tooling migration (interpreter #53 and paired
  schema callable model) after equivalent coverage, without removing useful
  test or benchmark evidence prematurely.
- [ ] Refresh stale wiki/runtime documentation and PR descriptions as
  contracts stabilize. Run complete differential tests and CI on both OSes.

## Immediate baseline work

Shared managed function-plan structure and typed scalar opcode transitions
are implemented on the integration branch; verify exact-head CI. Remaining
source-versus-wire semantic gaps listed above are real profile differences,
not solved by moving records into the same file. Stabilize Windows tests:
latest logs show tokenization OutOfMemoryException and NASM paging-file
failures. Limit test concurrency without dropping tests, then inspect any
remaining failures and profile memory if needed.

CI 46282724223: both operating systems built successfully and reached the
test suite. Both reported the same source reference PUSH-immediate admission
failure; the serialized Windows test run reported no paging-file/OOM failure.
The immediate decoder now serves native lowering, managed wire preparation
and source admission. The typed source profile treats a raw PUSH byte payload
as Int64; explicitly typed expressions retain their inferred type. Audit
typed literal provenance when extending conversions and portable type encoding.
Revalidate the corrected head before closing the managed baseline.

## Four-path differential baseline

CI for 8dad579 (runs 46288774882 and 46288774913) succeeded on Linux,
Windows and isolation. The shared scalar profile now has explicit four-path
result fixtures (managed UBC, managed UBCM, x64 and autonomous UBC compiled
to x64). Each fixture also compares serial and parallel managed preparation,
and the portable/self-hosted ledger at identical quantum and context count.
Separate fault fixtures compare abort and result absence, with checked-block
and explicit trap attribution observed in an isolated Linux native process.
Arithmetic faults are compared across the temporal executors. Explicit loop
scope tests check balanced retirement and distinct instance ordinals.

These are intersection tests, not a claim of full language conformance.
Source and portable traces need not have identical event/fuel counts.
Raw stack cells, typed source operands and general designations have distinct
admission obligations; wider scalar and aggregate types, source-to-wire
designation encoding, guest effects and autonomous void admission remain
open. Keep the broader per-profile tests, including malformed-wire rejection.
The differential baseline at 4dd921e passed .NET on both OSes (46291603133)
and isolation (46291603101). Broader profile gaps above remain open.

### Compiler resource ownership

- Windows CI intermittent native allocation exhaustion: corrected metadata allocation count/size, shared finalizable owner and grammar reuse; added regression tests. Full Windows CI verification and allocation profiling remain required.

- Confidential observation snapshots now retain public order and AES-256-GCM ciphertext rather than full secret event objects. A fresh per-snapshot key and ordinal nonces authenticate the public order (session/event identity, sequence, logical time, visibility and dependencies); exact grants decrypt on demand, retirement invalidates all reads. The live publication ledger now also encrypts secret payloads before structural commit, with a fresh lazy per-ledger key and monotonic nonce consumption even on encryption failure. Causal indices and primary-turn checks use only ordered headers; trusted reads decrypt on demand. Frozen dependency collections, key retirement and independent observation-snapshot lifetime covered. This is process-local only: scalar boundary history and normalized replay trace now use independent sealed encrypted per-record sequences, no full event-array copy in portable execution, trusted observation/replay ownership transfer and supervisor disposal implemented; serialization and authorized reads still materialize transient managed payloads, explicit host-admitted secret shared locations and directional channels now store encrypted scalar values with authenticated resource/version coordinates, classify shared and message effects as secret, and protect their replay resource rows; public resource encodings remain unchanged. portable scalar execution now raises the same monotonic context label at secret call/entry/denial/revocation and preserves it after returning to public frames, protecting subsequent events including final return and termination. Final scalar outcome storage encrypts secret nullable results and exposes an explicit redacted public result projection in root order; trusted supervisor results and transient session-result arrays remain plaintext. Replay configuration domains bumped for changed semantics; resource topology and transient authorized scalar values remain trusted plaintext; monotonic context-level confidentiality for host-admitted shared/message effects now joins resource labels on successful interaction and even empty secret receives, rejects public resource interactions and shared clock/timer/spawn effects before allocation, classifies subsequent context effects and protects context replay rows. Conservative context-level policy, no downgrade/declassification; not per-value guest IFC or termination/timing noninterference; confidential revocation inputs are encrypted at queue time in a single ordered admission sequence with a committed-prefix cursor and independent protected journal/pending snapshots and receipt copies, explicit key retirement and prefix/snapshot lifetime regression, replay digests now stream the original version-local JSON framing into a zeroizing incremental SHA-256 buffer with per-element flush and byte-for-byte legacy digest parity coverage for null, encrypted and expanded histories. Serializer-internal temporaries and authorized strings are still managed. Persistent key management and guest authority transport remain pending.

- Scalar cells now carry a Public/Secret value label, with shared unary/binary/power/conversion propagation, native stack and binding layouts retaining labels through copies, speculative overlays and transfers, portable input/read/write/return classification using the monotonic context floor, and label storage regression coverage. This does not yet independently classify arbitrary source-language expressions, implement fine-grained control scopes, or migrate preexisting managed frames into native storage when tainted. Context-level confidentiality remains the conservative enforcement boundary.

- Speculative scalar program-counter labels now observe branch and selection predicates, checked block conversions and (conservatively) all scalar arithmetic operands before potential faults. The local label is carried on the exact prepared boundary and joined only on serial commit, including returned value labels; later literals, reads/writes and returns in the same quantum inherit it. Both predicate outcomes and selection tested against the shared core. This remains monotonic, not scoped postdominator-based IFC or declassification, and does not conceal timing/termination or cross-context host observations.

- Guarded residence now establishes a persistent activation-storage floor for its scalar context. At the consumed-turn boundary, managed callers and suspended ancestors migrate live operand stacks, pending transfers and initialized binding cells to guarded storage without changing activation/scope/binding identity, PC or continuations; new clear helpers inherit the mode and use native speculative transfers. Managed-only sessions remain explicitly supported. Previously allocated managed copies cannot be guaranteed erased from the GC heap; first transition consumes a managed proposal, existing guarded pages are not retroactively upgraded to locked mode, and code metadata of public helpers remains managed. Regression tests cover backing migration and invalidation of stale proposals.

- DECLASSIFY semantic core: explicit opaque one-use capability operand, issued/revoked by host at a round boundary, bound to one live secret context and exact previously committed scalar observation with expiry. The coordinator publishes a new public value-only event causally dependent on the secret source, without lowering context or mutating the source. No caller-provided scalar bits accepted. Normalized grant state is protected in replay resources; replay requires the host to reproduce grant/revoke decisions at matching boundaries. Wire opcode assignment, verifier/source syntax, scalar guest adapter and journaled host authority inputs remain pending; this is the coordinator semantic primitive, not a guest-accessible instruction yet.

- Authority syntax contract: `declassify expression using capability` is an explicit release node; `expression<capability>` is a separate generic authority-application node (evaluated designator, grouped expression or call). The contiguous angle suffix accepts exactly one named authority, not a scalar operand. Ordinary spaced relational chains and shifts retain their grammar. Authority names are separate AST leaves, not ordinary binding references. Existing scalar lowering and reference typing reject both constructs until an admitted capability environment exists; standalone statement dispatch, grammar highlighting, authority declaration/binding, portable opcode encoding and executable lowering remain pending.

- Authority typing: immutable operation-specific signatures with separate slot index, exact subject/result types and invariant matching (no implicit scalar conversions); generic application resolves the admitted operation, explicit DECLASSIFY requires Release. Read mediates an explicit evaluation's designation before loading, Decrypt has an ordinary input/output contract, Release preserves the admitted scalar type. Separate authority-reference discovery; type checks do not create/consume grants. Forkable reference evaluator rejects all authority effects before evaluating subjects until a serial proposal/commit bridge exists. Read/Decrypt are typing contracts only; no runtime authority implementation or source/wire binding yet. Runtime release provenance must be authenticated independently of scalar type/bits.

- Typed release-slot semantic adapter: the host can bind a declared invariant UInt64 Release signature to one exact existing shared-read/message-receive grant in a context-local slot. The coordinator resolves the slot only on the committed turn, rejects missing/revoked/wrong-type/rebound slots, and retains normalized protected replay evidence. The direct opaque-token route remains available to the trusted host. This is not the guest activation bank or an opcode; typed scalar event provenance, activation-scoped slot lifecycle and portable executable admission/lowering are explicitly outstanding.

- Confidential retirement audit: disposed encrypted sequences (including empty histories and replay receipts) and committed admission prefixes now reject Count/enumeration/copy instead of masquerading as empty data. Managed speculative stacks are explicitly owned and cleared on supersession/discard/promotion; commit transfers ownership rather than erasing admitted operands. Managed binding overlays are tracked and discarded as well. Scalar session cleanup tracks every frame, including managed and partly admitted frames, drops managed argument/return/stack/binding references and retires native owners on exit. This releases reachable references, not a guarantee of GC heap zeroization; transient boxed values, managed argument arrays outside this ownership boundary and OS page-release failure reporting remain audit items.

- Transfer ownership audit: managed prepared call operands use one caller-owned array loan, cleared on admission, reprepare or abort; frames explicitly own copied argument arrays and clear them on entry, migration or retirement without mutating borrowed input. Scalar batch results now stream directly from terminated contexts into the protected result owner in admission order, consuming each boxed result and eliminating the intermediate plaintext result array. Session capture disposes partial owners on failed result collection. Root result operands still exist until batch collection and managed scalar boxes/JSON plaintext can leave historical GC copies; no claim of heap-wide erasure.

- Native retirement audit: explicit guarded buffer disposal now checks the nonthrowing SafeHandle release outcome and reports OS restore/unlock/unmap failures rather than silently succeeding. Never explicitly unlock unerased pages; on failed unmap attempt no-access quarantine. Scalar session and activation cleanup attempt all independent owners and aggregate failures with the primary execution error; guarded identity cleanup does likewise. Normal sealed/writable retirement tests plus injected independent cleanup failures cover the contract. OS-level restore/unmap failure injection and physical-memory erasure beyond the owned pages remain outside current test coverage; a failed unmap may leave an inaccessible mapping until process exit. Finalizer cleanup remains best effort.

- Native retirement failure-injection: the same retirement policy now drives the Windows/Linux adapter and deterministic simulated syscall outcomes. Tests cover restoration, unlock, release and quarantine failure combinations, partially admitted/unsealed mappings, forbidden erase/unlock after failed restoration, and unconditional release. Last-residence retirement independently retires verified identity and plan owners, aggregates failures, and removes the residence before retry-free cleanup. Real OS error codes are captured immediately, including quarantine failure. Tests inject return values at the policy boundary; they do not deliberately fail real syscalls or prove physical erasure outside owned pages.

- Managed runtime consolidation checkpoint: source execution now disposes its coordinator deterministically, transfers the independent snapshot to an explicit disposable observation/session, and retires it on result-only calls or failed observation. Cross-representation regression fixtures compare the shared scalar subset (arithmetic, named storage, narrow canonicalization, nested calls) in two contexts under serial/parallel preparation; normalize activation and lexical scope lifecycle per context and compare result bits. Source statement PCs, wire PCs, fuel and global round schedules are intentionally not asserted equivalent. Portable designations and aggregates remain separate admission/ABI work; existing wire scalar profiles do not encode references as integer cells.

- Portable designations: candidate 25-byte scalar entity type-entry codec (not yet admitted by PMF). The first four currently reserved bytes encode outer designation depth 0..128; remaining four stay zero. Depth-zero scalar encoding is unchanged, while designation types are distinct semantic operands and explicitly not scalar cells. Canonical scalar primitive/qualifier validation, exact invariant target types, void-only result restriction, depth limits and malformed-entry regression tests. Existing raw and structural executable verifiers still require reserved bytes zero and reject reference declarations. Before activating this encoding, add an explicit reference-capable profile, typed stack/dataflow and exact lifetime/loan/escape verification, reference-aware binding and opcode lowering, backend rejection gates, and separate nominal/aggregate layouts. No runtime address or authority is serialized in this type entry.

- Shared operand type kernel: RuntimeOperandTypes provides recursive designation/evaluation, invariant assignment, scalar and predicate admission, generic stack moves with protected prefixes and exact control-flow joins. Source expression typing and managed source stack admission delegate to the same rules; tests exercise the kernel with decoded candidate portable entity types and prove that scalar operations cannot consume designations. This is a pure type contract, not lifetime/authority evidence. PMF still rejects designation entries; complete typed wire CFG admission, lifetime and loan analysis, and execution remain outstanding.

- Typed portable flow candidate: bounded worklist over normalized instruction indices and exact semantic operand stacks, canonical operation shapes even on unreachable sites, invariant call/return/store signatures, typed ordinary literals only, separate designation/evaluation and identity comparison, fixed-point loops and exact joins. Tests cover joins at equal depth with mismatched types, recursive evaluation, loops and invalid scalar use. This is not PMF wire admission: no opcode assignments, raw PUSH typing, structured BLOCK floors, lexical ownership, initialization, provenance, loan/escape or runtime authorization evidence yet. Existing executable profiles remain unchanged and reference execution remains disabled.

- Root-activation normalized designation provenance verifier: tracks definite initialization and exact local/explicit argument-loan origins independently of type; no implicit transitive authority on references loaded through a loan, no returning local/unproven designations, no reference stores through borrowed destinations, no readonly local writes, and all functions verified including unused callees. Direct reference-return calls conservatively require a unique same-typed argument origin. Joins require identical provenance/initialization for now (safe but rejects some valid branches); nested lexical lifetimes, may-origin sets, interprocedural effect summaries and dynamic permission/liveness checks remain pending. Not PMF admission or guest execution. Fix netstandard-compatible Enum.IsDefined overload in prior typed flow.

- Root provenance convergence: bounded may-origin unions (64 origins per operand), monotone worklist reprocessing and cumulative evidence budget. Reads and writes check all possible origins; ambiguous local stores use weak updates, exact local stores use strong updates. Reference-return calls conservatively union same-typed argument origins; every return alternative must be an explicit loan. Readonly locals cannot be lent to unrestricted callees until read/write effect contracts exist. Initialization joins still require exact agreement. Nested lexical lifetimes, per-loan access effects, exact return summaries, PMF admission and dynamic execution remain outstanding. No wire encoding or authority grant introduced.

- Typed normalized lexical lifetime admission: canonical per-site paths rooted at -1, contiguous nested regions indexed by entry instruction, binding ownership, and explicit iteration-region classification. Shares RuntimeScopePath.RetainedDepth; entry bypasses and inactive binding references rejected even in unreachable instructions. Retirement clears retiring binding state before checking surviving stack and outer cells for references to any retired local origin; iteration reentry cannot rebind an old designation to a fresh individual. Nested local initialization may repeat only after retirement. Tests cover iteration, escape, retained outer origins, stale reentry and malformed entry edges. The metadata is a candidate normalized lowering contract, not a trusted wire representation; structured lowering, exact declaration sites, conditional initialization joins, dynamic scope/loan permissions, PMF encoding and autonomous execution remain pending. Conservative restriction: no stale local designation may remain in live operands even for identity-only comparison.

- Interprocedural loan summaries: infer separate per-argument Read/Write requirements and possible returned argument indices from normalized typed CFGs. Bounded monotone reverse-call worklist (including recursive and mutually recursive calls), starting with empty effects/return sets; reference calls with no discovered returning path have no provenance continuation until a return origin is found. Scalar/void calls conservatively retain a continuation. Callers substitute actual designation origin sets, including aliases, and reject writes to any readonly alternative; forwarding alone does not imply referent read. No exclusive borrowing semantics, dynamic rights or authority amplification. Borrowed reference stores remain prohibited, so scalar borrowed writes do not invalidate reference provenance in caller cells. Summaries are derived evidence, not externally trusted declarations or wire grants. Tests cover read-only forwarding, transitive writes, exact return origin, recursive convergence and aliases. Global analysis budget is provisional; dynamic authorization, nonlocal effects and reference-valued borrowed stores remain pending.

- Dynamic entity authority bank: shares PortableScopedBindingInstanceId, PortableRuntimeIdentity liveness and actual immediate caller relation. Managed source replaces its per-frame rights dictionary with commit-owned authority admission/retirement; source still inherits only existing rights because it has no normalized summaries. Verified-loan adapter validates all arguments before publication, attenuates to inferred read/write requirements, combines aliases without escalation, checks exact live returned argument identities and grants nothing on return. No cross-context loans; scope/activation retirement invalidates rights; readonly ownership exposes read only. Tests exercise real identity lifecycle, atomic rejection, aliasing, recursive/nested attenuation, foreign contexts and stale scope replacement. Typed adapter is not wired to portable bytecode execution yet, and source lowering to normalized verified summaries, dynamic revocation/event projection, type checking of actual operands and PMF admission remain pending. Existing source identity-only forwarding of an unauthorized designation is preserved without granting access.

- Normalized typed serial executable oracle: explicit literal bits on typed PUSH (non-PUSH payload rejected), owned normalized plan snapshot, whole-module type/provenance/effect admission before invocation, shared scoped identity, binding storage, attenuated verified loans, exact return validation, scope reentry and retirement, scalar and stack kernels. Zero-argument scalar/void root, bounded fuel/depth/stack, diagnostic scope transitions (not normative temporal ledger). Tests cover caller mutation and return, readonly forwarding, repeated dynamic iteration identity, identity versus value, traps and invalid unused functions. This executes the candidate normalized plan directly, not raw UBCM; no wire opcode or PMF changes, no protected/parallel/temporal execution claim. Source-to-plan lowering and wire profile admission remain next steps.

- Source-to-normalized typed lowering candidate: reuses admitted managed source plans, exact declaration indices/visibility, existing expression typing and structured branch targets; remaps source lexical region identities to normalized entry PCs, preserving scope exit/reentry. Supports literals, recursive evaluation, identity/value equality, basic scalar operators, calls, assignment result (canonical stored operand), pre/post mutation, short-circuit boolean control, stack/LOAD/STORE, initialization, return/trap and basic structured branches/loops. Adds normalized StoreResult (not a wire opcode) to preserve assignment expression result without an implicit read or duplicate target evaluation. Unsupported exponentiation, typed BLOCK and SWITCH reject explicitly; conservative provenance may reject source programs previously admitted dynamically. Differential result tests added; exact temporal trace equivalence, general expressions, wire and temporal integration remain outstanding.

- Normalized Power and Select: exponentiation uses the existing scalar power kernel, never an invented wire opcode; selection uses the shared ordered first-match table and a single consumed selector, verifies every target and propagates provenance through every successor. Source SWITCH inserts a canonical dispatch inside the selection region so no branch can bypass lexical admission. Diagnostic scope events may therefore include a selection scope even for an unmatched selector or a default path; value semantics, not exact source trace equivalence, are claimed. Selection tables are copied on execution admission. Differential cases cover duplicate matches, fallback, selector mutation and power. BLOCK contracts remain explicitly rejected pending protected-prefix verification and nonlocal exit conversion.

- Normalized BLOCK contracts: EnterBlock consumes no identity representation and uses the shared scalar input conversion kernel; Jump may complete a specific enclosing block header, converting only its result. Canonical lexical body admission is mandatory, direct entry bypass and normal result bypass are rejected even in unreachable code. Type flow derives protected stack floors from the dominating header, rejects all stack/scalar/call/pop operations that access the protected prefix, checks result arity and ordinary scalar conversions, and allows nonlocal abandonment of intermediate contracts. Runtime snapshots contract inputs and applies checked/unchecked conversions; provenance is unchanged for scalar-only conversions. Source lowering preserves destination contract identity on nonlocal exit. Added differential and adversarial tests. Wire encoding, exact temporal trace equivalence, and full independent execution still pending.

- Candidate UBCM typed executable critical section 0x001B v1: bounded deterministic binary encoding of normalized plans including literal bits, 25-byte entity types, function and instruction indices, lexical topology, ordered selections and BLOCK contracts. Closed module with AST only, explicitly rejects coexistence with indexed executable profiles/manifests and scalar admission/occurrence APIs. Typed binary admission re-verifies complete type/provenance/loan effects and runs serial oracle. Shared payload decoder used by both container verifiers; independent raw typed verification, indexed table reuse/deduplication, registry mapping, linker and temporal execution still pending. Tests for round trip, truncation, critical flag, profile isolation and source-derived plans.

- Typed v1 raw preflight independent of normalized decoder: bounded cursor scans raw framing, entity entry fields, operation tags, targets, lexical paths and iteration order without plan allocations. Existing raw container verifier invokes preflight then shared semantic admission; independent semantic verifier remains pending. Aggregate plan type/path/contract and selection fanout budgets plus per-edge provenance comparison charges close resource-limit gaps. Tests distinguish structural acceptance from semantic admission and corrupt raw fields directly. No format version change.

- Candidate typed executable v2: replace repeated inline entity entries with canonical deduplicated indexed type table, reusing indexed PMF table writer and encoded-byte ordering. All function signatures, binding declarations and PUSH reference type indices. Raw preflight verifies sorted/unique/used entries and bounds reference indices, charging depth per reference; bounded stack bitset records used entries. No compatibility path for experimental v1. Added binary corruption and canonical-table regressions. Registry identity mapping still pending.

- Typed UBCM v3 migrates section-local tags to core OpcodeId and trusted relocatable typed-designation extension package identities; shared ExtensionOpcodeLinker allocates effective group, PortableExtensionBindings pins registry/package digests and local/effective mapping. Exact host-selected binding verified before execution, unknown effective identities rejected. Stack/scalar opcodes no longer carry redundant tags, stack index only where required. Legacy scalar built-ins unchanged, no source factory registration and no canonical group reservation. Independent framing cursor retained, semantic identity catalog shared. Tests cover core identity reuse, relocation, forged binding and foreign group. General external package and module linking remain pending.

- Typed static closed-world module linker candidate: host-selected images and explicit import/export descriptors; imports occupy canonical signature-only TRAP stubs. Exact designation-depth/modifier signatures and symbolic module/export resolution; verify consumer against declared max read/write effects and possible returned argument origins, then relocate calls deterministically and re-infer actual closed graph (including cycles), rejecting providers exceeding contracts. No UInt64 loan carriers, no assumed authority at runtime, no private export bypass. Retains source image digest/function maps; descriptors are not yet serialized or generated by source compiler. Linked plan is a single loaded executable, not distinct dynamically loaded module instances. Added positive and adversarial tests.

- Typed section v4 embeds canonical import/export contracts before the trusted ISA binding. Signature types are referenced through existing function declarations; explicit per-argument access flags and return origins, strict UTF-8 symbols. Raw and semantic admission validate contracts; consumers verified against assumptions at decode, unresolved module execution rejected. Linker now consumes only host-selected named UBCM images, no externally supplied replacement contracts. Closed output reserializable/executable. Source syntax integration, true independently loaded module identities and temporal execution remain pending. No v3 compatibility path.

- Typed source contract frontend candidate: pre-module import/export declarations preserve exact language type syntax via ordinary parser-generated signature stubs, explicit read/write/readwrite/identity annotation and returned argument origins. Managed reference compiler accepts parsed module internally; typed lowering canonicalizes import stubs and verifies conservative assumptions; emits v4 UBCM with embedded contracts. End-to-end source compile/link/run and invalid contract tests. Native/legacy ABI unchanged, CLI and library-only entry support pending. No new wire revision.

- Typed UBCM v5: explicit absent entry (-1), library compilation without dummy Main, reject direct library execution and library selection as executable link root. Dedicated compile/link/run CLI paths and end-to-end tests; no native fallback, no input overwrite, linked container uses explicitly transitional empty AST. CLI prints scalar bits and uses process status for tool success. Dynamic module loading, persisted link provenance and temporal runtime pending.

- Multi-image typed serial execution: RunModules and --run-typed-modules use trusted linker maps, distinct loaded instance IDs and module-local activation function indices; activation/scope events and source digest residence metadata retained. Cross-module loans use existing context-local dynamic authority; contracts still verified on closed graph. Deterministic partition/load order and fresh session identities tested. Global code projection still used for dispatch; true persistent/dynamic independent loader and temporal scheduler integration remain pending. No wire changes.

- Resident-local serial dispatch: typed linker retains decoded original module bodies and immutable import-slot destination maps. Multi-image execution resolves CALL via module/local function pair, preserves local operands and uses closed graph solely for provenance/summary analysis. Correspondence checks cover every instruction and declaration. Regression with imported function calling its own local helper whose global index differs. Persistent loader/dynamic module residency and temporal scheduler remain pending.

- Persistent typed serial Session: snapshot/verify images on load, retain loaded instance IDs across fresh contexts, link only reachable dependency closure for each run, explicit token-checked unload and monotonic reload identity. Replacements are reverified before execution; no stale bindings or grants. Bounded resident bytes/count and serialized host operations. Added regressions for repeat runs, dependency removal/reload, stale handles, changed input arrays, unrelated residency and authority-incompatible replacement. In-program loading, temporal integration and autonomous runtime still pending. Correct nested lifecycle local name shadowing.

- Typed temporal adapter phase 1: canonical closed plan admission, multi-root contexts using common RuntimeExecutionSession/RuntimeExecutionContext/RuntimeFrame kernel and PortableTemporalCoordinator; private stack/overlay preparation, ordered commit, explicit suspended call continuations and lexical reentry consumption, fuel fault cleanup. Tests extend serial oracle cases to temporal execution (parallel contexts, borrowed identity, iteration, fuel). Source ledger categories reused provisionally; resident-local/persistent session integration, typed event attribution and temporal resource opcodes pending. No wire change.

- Typed temporal multimodule execution and persistent host session mode: resident-local dispatch, global analysis summaries only, distinct loaded instance/local function activation diagnostics; shared runtime session orchestration supports explicit residence retirement and batch context admission. One persistent coordinator/ledger maintains rounds and event sequence across batches; fresh contexts, exact dependency re-linking and replacement admission. Bounded cumulative events/contexts, owner-thread restriction. Parallel/serial trace equality and reload lifecycle tests. Semantic ledger still uses source categories; explicit typed opcode occurrence attribution and temporal resources pending.

- Typed semantic event attribution: registered immutable resident-local opcode occurrence tables, artifact digests, typed activation/instruction/call/fault categories and caller+callee identity on one CALL boundary. Capture includes typed data with replay-local ordinals. Typed instruction admission explicitly not completion evidence; shared scope ledger retained. Tests check cross-module call ordinal/opcode/digests, provider STORE attribution and replacement residence IDs. No wire change; byte offsets and typed temporal resource operations pending.

- Typed temporal pipe extension candidate (v6): separately relocatable SEND/TRY_RECEIVE, static batch peer slots, explicit directional public channel grants, exact scalar UInt64 payload and Boolean availability. Flow/provenance and independent raw preflight updated; coordinator commits existing message effects with typed occurrence metadata, empty polls explicit, receive causal dependency preserved. Parallel/serial trace and missing grant/designation rejection tests. No blocking receive, persistent pipe grant admission, source lowering or native backend yet.

- Typed v7 blocking RECEIVE: explicit wait event, suspended frontier eligibility, no PC/stack/binding commit until message delivery, dependency on send and wait, retired source fault and deterministic closed-batch deadlock unwind. Separate design contract: communication alone is not a common individuation domain; designation transfer requires a shared resolution medium or explicitly mediated interface plus independently admitted authority. Current public scalar pipes are intentionally value-only. Medium-indexed types, persistent resource grants, open-world blocking and source lowering pending.

- Typed v8 scalar common-medium prototype: SHARED_READ/WRITE/ADD/CAS, per-context local slot resolution to one admitted versioned location, independent context rights, existing ordered shared effect engine with typed attribution and last-writer dependencies. Host one-shot public scalar medium specification, bounds, duplicate grant rejection, no numeric designation encoding. Parallel/serial and CAS/rights rejection tests. Not first-class intercontextual designations; domain-indexed types, medium lifetime, authority delegation, persistent admissions, and source lowering pending.

- Domain-indexed semantic type kernel: EntityDomain.Contextual and nominal CommonMedium binders on each recursive designation layer; invariant assignment/join, same-domain identity comparison in source and typed flow, explicit endpoint medium instantiation for transfer compatibility (including nested layers). Current scalar SEND checks empty domain environments. Added tests for distinct binders, same binder/different medium, contextual escape and mixed nesting. No wire or runtime operand expansion yet; medium witnesses are trusted typing-environment evidence, not guest values. Recursive portable encoding, actual domain binding/lifetime admission and first-class resolution operations pending.

- Typed section v9 recursive domain-aware type descriptors: bounded outer-to-inner layer tags, RFC byte order nominal binders, canonical length-delimited sorted/deduplicated table, independent raw scan and aggregate depth budget. Structural roundtrip/equality and mixed-layer tests; malformed/truncated/empty binder and forged executable tests. Contextual execution maintained, common-medium executable types explicitly rejected pending dynamic operand/storage and medium authority support. Legacy indexed format unchanged; no v8 compatibility path.

- Typed section v10: executable shared UInt64 designations via SHARED_DESIGNATE and explicit host slot/binder binding. Opaque distinct operand, local storage type resolver, contextual nesting, LOAD/STORE/STORE_RESULT coordinator resource dispatch and same-domain identity comparison. Independent permission checks and original opcode event attribution. Tests cover storage, equality, wrong binder, read/write authority, transport/signature rejection. One public host medium per batch; no guest medium creation/retirement, shared designation arguments/results or pipe transport yet. No source lowering or native execution.

- Typed section v11 common-medium designation pipes: distinct SEND_DESIGNATION/RECEIVE_DESIGNATION with endpoint-specific type descriptors and host binder mapping to one medium; intersection of explicit endpoint resolution grants, opaque queue payload, destination binder translation, public causal ledger metadata and deterministic blocking. Identity-only resolution grants (zero access rights) separate resolubility from authority. Tests for roundtrip, rebinding, replay, identity-only comparison, independent read/write refusal, incompatible scalar pipe, distinct individuals and local escape. No automatic delegation, optional/nonblocking designation receive, persistent/open-world resources, source lowering or native execution.

- Typed process-source frontend for original process relation operators: pre-module process aliases and typed relation AST, <-> bidirectional, <-< right-to-left, >-> left-to-right. Compile peer-named send/receive signatures through existing source checking and lower to temporal opcodes, validate every root call graph against its declared direction, explicit host closed-batch admission. Source lexical coverage distinguishes relation grammar from scalar expression operators. End-to-end source tests. Initial public UInt64 one-module profile, topology host plan separate from UBCM, no CLI or designation syntax yet. No wire revision.

- Typed v12 closed process topology persists named ordered roots and canonical directional public UInt64 relations inside executable bytes; independent raw preflight and semantic transitive authority check, explicit binary-only temporal batch admission using complete artifact digest. Added --compile-processes/--run-processes CLI and fail-closed ordinary module/link/session handling. Tests for roundtrip, tampering, reversed edges, duplicate aliases and source-free execution. General payloads, designation/medium declarations, dynamic endpoints, multimodule batch linking pending.

- CI regression repair after v12: generated void signature-only import stubs legitimately end in an unreachable RETURN rather than TRAP; require the exact generated two-instruction shape and canonicalize to one TRAP. Covers ordinary void imports as well as process send intrinsics. Binary structural-vs-semantic test now locates its RETURN from the known function stream rather than assuming a fixed trailer length. General scalar payload expansion remains pending until this repair is validated.

- Typed v13 scalar pipe contract generalization: same admitted scalar primitive types as ordinary signatures, exact type carried on SEND/RECEIVE/TRY_RECEIVE and topology edges, raw/flow/topology/runtime checks, canonical value boundary and typed ledger metadata. Source parser and intrinsic signatures generalized; heterogeneous named peers use type suffixes. Tests for signed source roundtrip, scalar canonicalization and mismatched contract rejection. Existing common-medium designation profile unchanged; general medium syntax, aggregate payloads and endpoint generalization remain pending.

- Typed v14 common-medium topology: persist named public UInt64 resources, explicit per-process resolution/rights grants and optional designation channel binder pairs. Independent raw scan, canonical grant order, per-root direct resource and designation relation admission. Source medium/shared/grant declarations and read/write/add/cas resource intrinsics; binary-only designation pipe topology. Fix v13 System.Enum qualification collision. General domain-indexed source declarations/expressions, designation pipe syntax, multiple and dynamic media pending. No new opcodes.

- Domain-indexed source declaration kernel: & [name] without intervening whitespace (spelled &[M]), recursive outer-to-inner declaration layers, preserved through lexer, SourceTypeSyntax, frame binding layout, semantic identity and portable type codec. Shared designation source intrinsic lowered to existing SHARED_DESIGNATE; local bindings use ordinary @/assignment. No wire bump. Source designation pipe relations, general common-domain signatures, direct qualified resource expressions and dynamic media still pending. Tests added for source storage/evaluation and domain mismatch.

- Source common-medium designation pipe relations: & [M] (without space) payload on all three original operators; explicit same nominal binder in source, per-root endpoint grant verification and existing runtime intersection admission, typed send/receive signature lowering to designation pipe opcodes. Identity-only sender and independent receiver access tests; negative local escape and unknown medium tests. Fix parser variable shadowing compile regression. No new ISA or wire version. General source callable loans, direct qualified designators, multiple media and dynamic endpoints remain pending.

- Direct qualified medium individual expressions: M.X / @M.X / M.X = value use the original member AST, semantic resolver and general designation operations; no generated designation acquisition function. Explicit namespace environment, lexical shadowing, unknown member and missing grant rejection. Source tests for direct evaluation, assignment, identity-only comparison and designation pipe send. No binary/ISA change. Atomic resource operations retain their intrinsics; multiple media, dynamic creation and general callable designation boundaries pending.

- Typed v15 multiple common media in one batch: independent per-medium runtime witnesses, shared semantic/runtime admission of binder uniqueness and cross-endpoint medium equality, disjoint context slots, aggregate limits. Named medium table on wire; source namespaces, resources, grants and designation relation payloads generalized, suffixes distinguish heterogeneous domain payloads. Tests for multiple media, deterministic replay, cross-medium rejection and binder ambiguity. No new ISA. Multiple relations per pair, dynamic creation/retirement and common-domain callable boundaries remain pending.

- CI repair after domain-indexed source integration: align return-arrow, field-name and explicit-variable/parameter-name grammar lookarounds with the same recursive &[name] suffix accepted by storage type tokens. Regression fixture exercises domain-qualified field names, parameters and result types. Dynamic lifecycle remains deferred until the source and multi-medium CI baseline is stable.

- Typed v16 explicit retirement of common-medium individuals: separate Retire right, typed opaque RETIRE_DESIGNATION operand (typed-temporal v0.6.0), commit-owned tombstone and monotonic lifetime ordinal, no value disclosure, stale evaluation/send rejection and causally recorded invalidated queued receive. Source retire_M(designation) with retire or combined grants. Tests for identity persistence, independent authority, duplicate retirement, queued invalidation and deterministic execution. Dynamic creation and dynamic per-medium authority/resolution admission remain pending.

- Typed v17 managed host-batch creation: separate medium/binder allocation grant with bounded lifetime quota and explicit initial per-individual rights. CREATE_DESIGNATION consumes UInt64 and returns a fresh opaque designation at ordered commit. Creator-only resolution; static pipe membership is not widened. Creation event is the initial writer dependency. Portable topology/source authority encoding and dynamic admission of other endpoints remain pending; closed portable topology rejects the new operation until these contracts exist.

- Managed dynamic resolution: explicitly admitted dynamic channel plus separate destination medium/binder policy, actual creator/recipient resolution proof at send, destination rebinding at committed receive. Access rights come only from preadmitted destination policy (zero is valid), never from the sender. Static channels remain unchanged. Closed portable topology rejects the host-only channel flag until wire authority encoding exists. No dynamic endpoint creation.

- Typed v18 portable creation/resolution contracts: canonical bounded tables per medium and explicit dynamic designation edge kind. Raw preflight scans independent structural bounds/order/flags; semantic admission validates actual shared medium, binder uniqueness and transitive creation authority. Source declarations `grant A M create 2 identity`, `grant B M resolve read`, `A >-> B : t_uint64&[M] dynamic`; `create_M(initial)` lowers to CREATE_DESIGNATION. Binary-only managed batch execution uses the admitted wire contracts. Autonomous/native support remains open.

- Managed heterogeneous static individuals: the admitted scalar type is attached to each individual and its opaque designation, not to the whole medium. Canonical initial bits, exact designation type, typed evaluation/store/retirement and legacy UInt64 slot/pipe rejection are checked independently. Added mixed Int32/Bool and forged-type regressions. Dynamic creation and designation transport remain UInt64 until their typed admission contracts are generalized; the closed v18 source/wire profile still rejects non-UInt64 medium referents.

- Managed heterogeneous dynamic individuals: creation quotas and resolution rights are now keyed by (context, binder, exact primitive). Local bindings preserve the designation type, typed static/dynamic pipes match both endpoint domains and exact referent type, and coordinator effects carry scalar type metadata. Negative tests reject wrong-type creation/receive grants and mismatched channels. Portable v18 process topology still explicitly rejects non-UInt64 grants/operations so wire encoding cannot silently erase typed authority; v19 wire/source generalization remains pending. Legacy direct slot and atomic effects retain UInt64 contracts.

- Typed v19 portable heterogeneous scalar topology and source: `shared M.X : t_int32 = -73`, `grant A M create 2 identity : t_int32`, `grant B M resolve read : t_int32`, `A >-> B : t_int32&[M] dynamic`; non-UInt64 lifecycle intrinsics use `create_M_int32` / `retire_M_int32`. UInt64 retains previous source spelling. Ordinary source designation evaluation/store supports all admitted scalar referents; legacy direct slot helpers and atomic operations remain UInt64-only. Composite referents and autonomous/native parity remain open.

- Aggregate content foundation (pre-wire): bind trusted `StaticStorageLayout` and `NominalTypeCatalog` claims; canonical logical scalar leaves in declaration/index order, no native padding/offsets, bounded recursive layout, digest pinned to nominal origin and shape, immutable typed projection/replacement. A projection is not an independently individuated object, and the contract digest is not a dynamic identity or authority. The selected host layout must be independently resolved against the nominal definition before binding. No aggregate medium admission, instructions, confidential aggregate content, designation-bearing fields, dynamic arrays, or UBCM aggregate wire format yet. Next: generalize medium cell storage and ordered commit effects to this contract, then encode executable contract references.

- Aggregate coordinator foundation (public managed host adapter only): static fixed aggregate admission owns validated canonical bytes, shares the scalar lifetime identity budget, enforces an additional 4 MiB cumulative initial-content bound and separate contextual binder/rights grants. Immutable projection proposals commit against the current individual in the ordered frontier, with whole-individual versions, previous-writer causal dependencies, typed leaf events, deterministic resource snapshots and content-free retirement tombstones. Write-only effects do not return old content. Still no executable aggregate instructions, dynamic creation, aggregate designation pipes, joint scalar/aggregate topology admission or UBCM aggregate encoding; the trusted host adapter is not a guest execution profile.

- Aggregate dynamic creation (managed trusted adapter): creation grants key `(context,binder,contract fingerprint)`, enforce exact content and independent read/write/retire rights, lifetime identity and 4 MiB content budget, ordered birth event with public canonical initial content and initial causal writer. Retirement does not refund quotas. Scalar and aggregate grant paths use one coordinator nominal binder-to-medium registry (including identity-only static scalar slots), and snapshots identify media by replay-local admission ordinal. The executable scalar topology is unchanged; mixed aggregate topology, dynamic aggregate resolution/delivery, and guest instructions remain pending.

- Aggregate designation pipes (trusted managed adapter): static membership requires explicit resolution at both endpoints; dynamic membership requires a live created individual, matching contract, common medium and independent destination resolution policy. Grants are keyed by context and binder (not merely context), so an alias cannot acquire another binder's rights. FIFO identity-only delivery shares scalar channel/message limits and blocked-receive frontier, emits causal invalidation on retirement, and snapshots channel contracts and pending identities. No aggregate opcodes or portable topology encoding yet.

- Aggregate semantic operand foundation: exact `EntityType.Aggregate` fingerprint, recursively wrapped by the existing designation type. Aggregate identity is a subtype of the shared `PortableMediumDesignation` operand, not a separate stack category; scalar resolution explicitly rejects this variant. Domain transfer accepts invariant aggregate terminals only through compatible domain instantiations. Binding storage can describe an aggregate medium operand through its existing trusted resolver. No executable aggregate type descriptor or opcode admission yet.

- Aggregate binary descriptor foundation: recursive type terminal tag 3 + SHA-256 contract fingerprint; complete canonical shape descriptor export and exact trusted admission resolution. Scalar bytes unchanged; normalized v19 flow and independent raw verifier reject aggregates until the complete executable profile is wired. Next: contract table and type-aware projection/creation/delivery instructions with matching independent raw checks.

- Canonical aggregate contract table codec: sorted unique SHA-256 references plus length-prefixed descriptor bodies; bounded independent framing/digest preflight, trusted semantic resolution, exact-reference closure and rejection of unused contracts. Table is not yet attached to the v19 typed executable payload; executable integration must pass admitted layouts to flow, provenance, topology and runtime together, not silently enable tag 3.

- Typed executable v20 first aggregate slice: structural fixed scalar arrays; type terminal 3 and conditional canonical contract table following type entries; `PACK` constructs an immutable ordinary value from typed leaves; `PROJECT` extracts a typed canonical leaf by ordinal. Both managed executors and flow/provenance admission implement the operations. Nominal contracts, aggregate bindings/calls, common-medium aggregate instructions, and source lowering are still closed. Scalar-only layout unchanged except version and extension binding.

- v20 local aggregate storage and calls: immutable values use the existing typed binding bank, contextual designations, initialization, store, evaluation, and activation loan verification. Internal function arguments and results can carry exact aggregate contracts (including contextual designations); top-level root results remain scalar/void. Direct in-memory plans must also provide exact aggregate contract evidence via PACK/PROJECT within the closed module. A cumulative 16 MiB PACK allocation budget per executing context is charged on successful serial construction or temporal commit, not refunded by dropping a value. Common-medium aggregate instructions, nominal declaration admission and source lowering remain pending.

- v20 dynamic aggregate lifecycle and pipe opcodes (managed temporal host-admitted batch): existing CREATE_DESIGNATION, RETIRE_DESIGNATION, SEND_DESIGNATION, RECEIVE_DESIGNATION, EVALUATE and STORE/STORE_RESULT dispatch by exact type contract. Whole-content observations and replacements are commit-mediated, versioned and hash-attested; immutable backing arrays are shared across observations and replacement without duplicating payloads. Typed instruction occurrence is attached to every aggregate effect and retained receive wait. A bounded host aggregate medium currently admits creators, receivers and dynamic edges only. Static aggregate slots, mixed serialized topology, nominal types and source lowering remain closed.

- Serialized dynamic aggregate topology: conditional authority block in v20 closed process batches references the canonical aggregate contract table, admits creator/receiver quotas and dynamic directed edges, and optionally anchors the aggregate medium to one existing scalar medium witness. Raw preflight verifies ordered authority rows, quotas, rights and edges; semantic admission checks exact contracts, binder compatibility, destination resolution and transitive instruction authority. Process-module execution uses only decoded grants. One aggregate topology block is currently supported; static aggregate resources/slots, multiple independent aggregate media and source lowering remain pending.

- v20 draft topology generalization: bounded table of aggregate media, independent witnesses or unique scalar anchors; initial static typed content, contextual slots, and static or dynamic identity edges. Shared slot namespace, medium binder mapping and aggregate resource budgets are checked across the entire batch. SHARED_DESIGNATE resolves exact aggregate contracts without a new opcode. Static and dynamic identities use the same coordinator lifetime ledger. UBC source lowering and nominal contracts remain pending.

- Initial UBC fixed-array typed lowering: explicit `[t_int64:2]` extent and existing recursive designation syntax; homogeneous `pack(...)` and constant-ordinal `project(value, n)` expression intrinsics lower to PACK/PROJECT. Array declarations use exact structural fingerprints; arguments, returns and local designation loans reuse the typed pipeline. Source-only scalar executor intentionally rejects aggregate plans; the managed typed executor is the supported execution profile. Indexed place designations, process source aggregate grants, and nominal user types remain separate follow-up work.

- Aggregate process source: existing shared/grant/relation declarations accept fixed scalar array types, constant pack resource initialization, mixed scalar anchors, independent media, static qualified designations, and generated lifecycle/pipe signatures. Lowering attaches exact contract evidence. Added end-to-end source tests; indexed-place designation and nominal user-defined types remain open.

- Initial contextual indexed-place designations: SELECT_ELEMENT produces a typed component designation of the parent binding identity and constant leaf ordinal. EVALUATE and STORE/STORE_RESULT use parent authority; write-only transforms do not expose prior values and charge the aggregate allocation budget. Identity compares parent+contract+leaf, not content. Provenance retains the parent lifetime and loan origin, rejecting storage, argument transfer and return of component designations until path-scoped authority is implemented. Shared-medium components and dynamic indices remain pending. UBC x[i] and @x[i] lower to selection and evaluation, distinct from PROJECT.

- Contextual path-scoped loans: runtime authority keys are parent binding identity plus optional contract fingerprint and leaf ordinal. Whole authority subsumes component access, never the reverse; exact-path loan summaries admit only requested permissions. Component identities may be stored locally, passed through calls and returned unchanged from an admitted argument. Existing provenance checks still prevent lexical lifetime escape and newly derived component returns from whole-parent arguments (return-path summaries pending). Shared-medium component designations and dynamic index selection remain pending.

- Dynamic contextual component selection: SELECT_ELEMENT_DYNAMIC consumes an ordinary integer index and an exact array designation. The checked runtime ordinal is fixed in the resulting identity; negative/out-of-range/secret indices trap before selection. No conversion to a physical address. Constant SELECT_ELEMENT and dynamic selection use the same path authority. Tests cover binary round-trip, both managed execution profiles, bounds and index mutation. Dynamic value PROJECT, shared-medium component paths and derived-path returns remain pending.

- Common-medium component selection: SELECT_ELEMENT/SELECT_ELEMENT_DYNAMIC preserve the parent's medium domain and produce a distinct component operand; EVALUATE and STORE use commit-mediated exact leaf effects, full parent lifetime, and binder-specific rights. Write-only access does not disclose prior content. The per-context aggregate allocation budget covers leaf replacement. Component identities may be stored locally but are not independently transferable or retireable; cross-invocation medium signatures remain closed. Tests cover binary round-trip, temporal replay, sender write-only authority, receiver read authority, and retirement misuse.

- Static common-medium path grants: `grant A M.Pair[1] write` resolves the parent with identity-only authority and grants write on precisely leaf 1. Parent grants can coexist with leaf grants; effective leaf rights are their union, while whole-value access and retirement consult only parent rights. Canonical topology serializes sorted per-slot leaf rights, independently bounded and checked by raw and semantic verification. Dynamic creation/resolution policies and independently transmitted component identities remain pending.

- Dynamic aggregate path authority: creation and resolution policies admit independent immutable leaf rights using `leaves 1:write` / `leaves 1:read` after the payload type. The creator policy applies only to its own created identity; a receiver policy applies only following successful dynamic delivery. Parent rights remain separate; leaf rights do not grant full-value access or retirement. Policies are shared, not copied per individual; replay records policy membership. Component-specific pipe identities remain pending.

- Explicit component designation relations: append `component` (after optional `dynamic`) to an aggregate common-medium pipe. SEND_COMPONENT/RECEIVE_COMPONENT carry the parent contract, identity and selected ordinal, but return only a scalar component designation. Dynamic delivery activates exact component membership, never whole-parent resolution; the receiving policy is independent. Retired parents invalidate queued component identities. Static endpoints retain their separately admitted parent rights. Component resolution membership is lifetime-bounded. Ordinary aggregate-by-value transport remains pending.

- Ordinary aggregate value relations: typed-temporal 0.9.0 SEND_AGGREGATE_VALUE/RECEIVE_AGGREGATE_VALUE, canonical closed v20 value-edge table, independent raw framing and semantic direction/contract admission, managed coordinator FIFO with exact immutable content, causal delivery and public content digest. Source `A >-> B : [t_int64:2]` lowers through compiler-owned intrinsics without medium declarations. Value copies do not transmit designation authority. Source and binary regression tests added; nominal contracts and native/autonomous parity remain pending.

- Host-pinned nominal executable foundation: exact independently bound Struct/Record aggregate contracts can be admitted to the managed typed payload decoder via an explicit trusted map; default decoding remains fail-closed. PACK/PROJECT and constant component operations reuse canonical flattened leaves and reconstruct nested logical paths for mutation. Both managed execution profiles have a heterogeneous nominal fixture. Source catalog binding, authenticated portable declarations, class instance semantics and default CLI admission remain pending.
