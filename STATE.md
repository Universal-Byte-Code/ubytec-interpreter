# Current engineering state

Snapshot: 2026-12-07, parent revision
[2716534](https://github.com/Universal-Byte-Code/ubytec-interpreter/commit/27165346bb01dcc9a773ac3c79850a7a7406b980).
This file records checkpoints, not current live CI or a completion percentage.
Re-read exact branch, PR and test evidence before continuing.

- Interpreter [PR #55](https://github.com/Universal-Byte-Code/ubytec-interpreter/pull/55),
  draft, branch integration/p1-p2-temporal-v0; stacked on P0 PR #54.
  Companion [schema PR #15](https://github.com/Universal-Byte-Code/schema/pull/15).
- Typed inline operand matrix commit 4cfd2971: all nine workflows succeeded;
  manifest lists 282 typed scalar cases, 506 language entries, 224 candidate
  operand combinations and 10 explicit dispositions. The remaining 214
  candidates are not closed by that matrix. Do not claim wider integers,
  floats, full authority execution or contextual mnemonics on this basis.
- Runtime ledger: 183 scoped contracts: 35 complete (scoped), 101 evidence
  not closed, 25 partial, 5 managed/native gap, 9 both/audit and 8 audit.
- Native nominal catalogue staging and exact 64-origin inference have
  advanced. Executable nominal aggregate verification, subtrees, granular
  loans and temporal multimodule linking are still open. Consult PAR-AGG-02
  and PAR-LINK-05 in PARITY.md for exact outstanding obligations.
- 64-bit virtual cell decision documented at interpreter 0d02d165 and schema
  03adafb7; documentation-only, no new hardware backend or wide-type admission.
- Fast CI committed at 679ab288. First Linux iteration
  [47842802614](https://github.com/Universal-Byte-Code/ubytec-interpreter/actions/runs/47842802614)
  passed all 3,735 unit tests and conformance in 336 seconds of job time
  (262 tests, 56 build, 10 tool install). Prior equivalent executable code
  took 130 seconds for tests on a different runner. Do not conclude a
  regression from this uncontrolled comparison. Full Windows/corpus and
  research were intentionally not executed in this iteration.

- Extend0 Worker is operational for isolated Linux x64 development on a
  dedicated 2-vCPU VPS. The compiler theme and scope-accumulation fix at
  165b989 passed 3,739 tests locally and draft GitHub .NET iteration.
- Native runtime test cache: explicit trusted-local opt-in, disabled in CI.
  Same focused test: 33.480 s cold, 4.779 s warm. Uncached full regression
  passed 3,740 tests and exact conformance on the worker. See RESEARCH.md
  for job IDs, measured memory, scope and caveats. Full integration remains open.
  Worker fetch authorization still excludes the integration branch.

- Native type-flow geometry now projects reachable operand height,
  reachable and structural non-root lexical depth, binding count and
  reachable instruction count from a successful existing proof.
  Six managed/native differential cases passed (including unreachable code,
  protected blocks, branching, loops and the 64-cell limit). Uncached worker
  job 1b08e571fb504dd299d27dd418cedc08 passed 3,746 tests and exact TRX
  conformance in 199.496 s (peak 1,090,789,376 B). This is type/lexical
  evidence, not admission, provenance or a certificate of dynamic resources.

- Capacity-parameterized frame and scope primitives now support exact
  payload cells 2*h+5+3*d for verified h<=64 and d<=127. Seven new
  tests cover exact extents, canaries, BLOCK marks, scope retirement and
  iteration identity, including the original maximum layout. Together
  with geometry, 13 focused tests passed. Fresh Linux worker job
  46d72a816b0c4833ad890d2c01b2c461 passed 3,753 tests and TRX conformance
  (193.132 s, 1,140,592,640 B peak, no OOM). Execution still uses fixed
  capacity wrappers; no checkpoint wire change or measured runtime savings.

- Private variable-frame LIFO arena implemented and verified independently.
  Checked payload extents, exact layout, monotonic activation ordinals,
  top-only retirement and zeroization, and distinct logical quota versus
  host storage shortage. Both geometry extremes support all 128 existing
  logical frames. Focused geometry/frame/scope/arena suite: 16 passed.
  Uncached worker job f815b77d61a94f97ac6bb35444ad807c passed 3,756 tests
  and TRX conformance (190.858 s, 1,083,527,168 B peak, no OOM).
  This is not yet a switched execution path or a runtime memory benchmark.

- Medium v20 geometry sidecar bound to full immutable admission, digest
  and exact directories. Proof recomputation uses a private interner clone
  and cannot extend the admitted type set. Conservative payload budget is
  maximum per-function frame cells times the existing logical depth quota.
  Nested and recursive source cases match managed proof; reject overlap,
  insufficient scratch and mismatched digest. 11 focused tests passed.
  Uncached standard worker job 631a114b470549b397daae0ecc1babdf passed
  3,758 tests and TRX conformance (194.587 s, 1,124,134,912 B peak, no OOM).
  This trusted sidecar is not guest authority or a new wire certificate.

- Experimental medium v20 compact local dispatcher shares the existing
  instruction semantics and uses certified operand/scope capacities.
  Four source cases (stack, BLOCK, bindings, pending CALL) run against
  exact-sized arena storage with canaries and poisoned fixed payload.
  CALL/RETURN remain explicit nonmutating boundaries; effects remain
  pending. Focused 19 tests passed. Fresh worker job
  414fc50066a547ee8ecbed1be79fa51f passed 3,762 tests and exact TRX
  conformance (215.720 s, 1,059,008,512 B peak, no OOM).
  Experimental entry only; fixed production layout remains allocated.

- Experimental compact CALL/RETURN shares the existing exact loan and
  individual semantics. Four source-level fixtures cover nested calls,
  recursive calls, void borrowing and returned designations. Retired
  payload is zeroed, no identities reused, fixed buffer remains poisoned.
  13 focused tests passed. Fresh worker job
  44b2b4fa51384f2ebf825e806ee0653d passed 3,766 tests and TRX conformance
  (189.337 s, 1,137,893,376 B peak, no OOM).
  GitHub run 47900088874 on 2716534 reports startup_failure with no jobs;
  this is not test failure evidence and independent CI is not green.

## Next checkpoint

Prepare a distinct compact medium run without allocating fixed operands.
Bind arena slices and geometry to that prepared run, rejecting legacy
scheduler/checkpoint paths until adapted. Integrate effects and scheduler,
then checkpoint projection/reconstruction; compare exact journals and
resource outcomes. Preserve resident and legacy paths. No wire format
or virtual cell size has changed.
