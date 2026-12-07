# Current engineering state

Snapshot: 2026-12-07, parent revision
[679ab288](https://github.com/Universal-Byte-Code/ubytec-interpreter/commit/679ab288e6b2992c07328dee4d5e8412ae9cf6cd).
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

## Next checkpoint

Consolidate the fast development loop: measure phase timing and runner
variability, identify native bootstrap/test bottlenecks, then evaluate
safe exact-input build reuse and selective testing. No alternate cell size
or activation-layout implementation has been introduced yet.

In parallel, investigate a private Sites-hosted MCP plugin connecting to
an isolated persistent development service. This is a feasibility study,
not an installed or verified integration; no VPS purchase is needed until
a minimal end-to-end probe succeeds. See RESEARCH.md.

Then begin certified activation geometry (ROADMAP item 2).
