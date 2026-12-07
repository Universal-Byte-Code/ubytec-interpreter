# Development roadmap

Agreed priority order, 2026-12-07. This is sequencing, not a feature-completion
claim or an alternative to the detailed integration and conformance ledgers.
New work must preserve the shared architecture and existing capabilities.

## Immediate sequence

1. **Fast development cycle:** measure draft CI; improve time to useful
   failure, test selection and exact-input native build reuse. Investigate
   persistent isolated development execution via a private tool service.
2. **Certified activation geometry:** inventory actual storage and maximum
   per-function live resources; verifier-derived requirements and immutable
   certificates; right-size activations, reusable arena, then TJIT integration.
   Do not assume all dynamic allocations are statically bounded. Preserve
   supported depth and exact failure semantics. Measure each change.
3. **Numeric and language contract:** narrow integer intermediates and
   canonicalization, overflow/conversions, wider operands, floating-point
   semantics, contextual identifiers, inline forms and typed authority.
   Resolve rather than hide missing grammar/semantic coverage.
4. **Full bidirectional runtime parity:** nominal/recursive aggregate
   ownership and loans, linking and temporal multimodule execution,
   authorities/confidentiality, causal/TJIT, archive/checkpoint/recovery and
   storage. Use the actual open contracts in PARITY.md and the machine-readable
   conformance manifest; no arbitrary closure of inventoried combinations.
5. **Integral optimization campaign:** comparable programs and equivalent
   guarantees, resource budgets, profiling and mathematical bounds. Measure
   admission, memory, execution, causal publication, journal and recovery.
6. **First stable version:** complete semantic and functional conformance,
   production readiness, versioned schema/ABI and documentation, explicit
   resource and security contracts, full integration on exact revision.

## Cross-cutting work

Record bytes per activation, individual, context and persisted event;
admission/verification cost per instruction, throughput/latency and TJIT
amortization. Budgets are diagnostic targets, not undocumented guest limits.

Multihardware, CHERI, Zubytec, UGLY and a possible OS are future ecosystem
work. Their eventual integration should be possible without making them
prerequisites of the current runtime.

Primary implementation checklist: [integration backlog](Wiki/docs/integration-backlog.md).
Exact closure: [parity](runtime/temporal/PARITY.md),
[language/ISA](runtime/temporal/LANGUAGE-PARITY.md),
[conformance](runtime/temporal/CONFORMANCE.md).
