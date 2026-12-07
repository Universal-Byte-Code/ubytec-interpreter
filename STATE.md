# Current engineering state

Snapshot: 2026-12-07, parent revision
[cc1d729](https://github.com/Universal-Byte-Code/ubytec-interpreter/commit/cc1d72915ff2cb1c3d631704c9d0bc524472a208).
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

## Next checkpoint

Implement and validate capacity-parameterized physical frame/scope
addressing with checked extents and exact legacy-layout equivalence.
Then bind immutable geometry to successful full admission and use it in
a variable-sized activation arena, preserving call/return, dynamic
scope identity, retirement, quotas and resource failure semantics.
No runtime layout or virtual cell size has changed yet.
