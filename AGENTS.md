# Agent instructions — Ubytec

These instructions apply to the entire interpreter repository unless a more
specific AGENTS.md applies. The repository is the durable technical memory,
not any particular assistant's conversation history.

## Read before working

Read [STATE.md](STATE.md), [ROADMAP.md](ROADMAP.md), [ARCHITECTURE.md](ARCHITECTURE.md)
and [RESEARCH.md](RESEARCH.md). Reconcile their dated snapshots with the current
branch, actual code, companion schema and exact-revision CI. Read
[CI policy](.github/CI.md), [parity inventory](runtime/temporal/PARITY.md),
[language inventory](runtime/temporal/LANGUAGE-PARITY.md) and
[conformance gate](runtime/temporal/CONFORMANCE.md) when changing execution or
language behavior.

## Non-negotiable engineering rules

- One normative computational architecture, two interoperable runtimes:
  managed .NET reference and autonomous UBC. Implement the reconciled union
  of in-scope features; never equate the overlapping subset with parity.
- Preserve exact semantics, type and designation identity, authority,
  confidentiality, fuel, effects, causal history and recovery. No optimization
  may silently weaken them or remove a required feature. Unknown or unsupported
  profiles fail closed and remain open until their contracts are satisfied.
- Keep 64-bit virtual evaluation cells independent of physical target words.
  Do not narrow intermediate arithmetic just because a declared type is narrow.
- Preserve contextual mnemonic resolution as a design goal: ISA extensions
  should not unnecessarily consume source identifiers. Keep unresolved grammar
  ambiguities explicit; do not silently invent new syntax or wire encodings.
- Changes to normative contracts require reconciliation with the companion
  schema repository. Update evidence and inventories together; do not mark
  a contract complete on source inspection or a skipped benchmark.
- Prefer small coherent changes and focused tests, with complete Linux
  regression and conformance for each draft iteration. Use full integration
  and applicable research runs before closure. Respect .github/CI.md.
- Use measured results or explicit mathematical models to justify complexity.
  Separate reserved bytes, live/retained memory, allocations, RSS and event
  counts. Compare equivalent workloads and guarantees; identify opt-in probes.
- Do not silently introduce hard limits as optimizations. Make finite resource
  contracts, bounds and failure behavior explicit and preserve supported
  semantic capacity.
- Do not expose credentials, commit secrets, grant production or root access,
  or execute untrusted repository code with privileged credentials. Use
  isolated development environments and least privilege.

## Working protocol

1. Confirm exact branch/head, base and applicable instructions; inspect
   existing implementation and tests.
2. Select the next open work item in ROADMAP/STATE and define its scope,
   correctness oracle, acceptance criteria and measurements.
3. Implement and verify, reporting exact commands, revision, passed/failed
   tests and unresolved work. A focused pass is not full conformance.
4. Update STATE when a meaningful checkpoint changes; update architecture,
   roadmap, research or inventories only when their actual content changes.
5. Preserve unrelated work. Do not merge, rewrite branch history, publish
   releases, or alter unrelated repositories without appropriate authorization.
   If a user authorizes work on an existing PR, preserve its branch and
   scope. Report blockers instead of claiming unexecuted work.

Use plain, compact summaries suitable for mobile; avoid unnecessary diagrams.
