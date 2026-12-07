# Architecture decision index

This index points to the detailed specifications rather than duplicating them.
Status: accepted decisions and explicit open questions, 2026-12-07.

## Accepted

| Decision | Authoritative reference |
| --- | --- |
| One portable contract; .NET reference and autonomous UBC; bidirectional union parity | [Integration backlog](Wiki/docs/integration-backlog.md), [parity ledger](runtime/temporal/PARITY.md) |
| Fixed 64-bit virtual evaluation cell; target-specific physical words; verified TJIT specialization; storage independent of evaluation | [Schema indexed executable](https://github.com/Universal-Byte-Code/schema/blob/03adafb73bb6a6e912f3dba9aa4c1d9f3615826c/docs/indexed-executable-v0.md#virtual-evaluation-cells-and-target-lowering), [runtime decision](runtime/temporal/README.md#architecture-decision-64-bit-virtual-evaluation-cells-2026-12-07) |
| Preserve instruction identity, qualified extension identities, canonical portable encodings | [Opcode namespaces](Wiki/docs/opcode-namespaces.md), [PMF](Wiki/docs/portable-module-format.md) |
| Represented temporal topology is distinct from admitted occurrences and published history | [Runtime temporal architecture](runtime/temporal/README.md#temporal-topology-versus-committed-occurrence-admission) |
| Exact authority, lifetime and confidentiality; protected and observable ABI semantics constrain optimization | [Observable contract](Wiki/docs/observable-contract.md), [parity ledger](runtime/temporal/PARITY.md) |
| Distinguish specification from lexical/parser coverage, wire admission and paired execution | [Language inventory](runtime/temporal/LANGUAGE-PARITY.md), [conformance](runtime/temporal/CONFORMANCE.md) |
| Contextual mnemonic resolution is a design goal, not completed implementation | GRAM-058 in [language inventory](runtime/temporal/LANGUAGE-PARITY.md) |
| Fast draft CI; separate complete integration and explicit experimental campaigns | [CI policy](.github/CI.md) |

## Open design questions

- Certified per-function activation geometry: stack depth, lexical scopes,
  bindings, exact conservative dynamic resource bounds. Distinguish per-frame
  bounds from unbounded recursion and cross-context lifetime.
- Numeric semantics: current 64-bit intermediates and boundary
  canonicalization; explicit contracts for wider integers, floats, rounding,
  NaN, overflow, conversions and cross-target reproducibility.
- Multi-cell indivisible operands; exact type/ABI/verification and movement
  semantics before admission.
- Compact physical aggregate and individual layouts, capability representation,
  arenas and bounded paged storage; preserve identity and isolation.
- Shared execution/causal TJIT knowledge, certificate ownership, invalidation
  and replay; physical fusion is not presumed.
- Deterministic grammar resolution of opcode/identifier/function collisions,
  including parenthesized unary operands versus calls.
- Multihardware native backends and physical ABI adaptation; no new target
  support is claimed merely by the virtual cell decision.

See the companion [schema PR #15](https://github.com/Universal-Byte-Code/schema/pull/15)
and [interpreter PR #55](https://github.com/Universal-Byte-Code/ubytec-interpreter/pull/55).
