# Performance campaign (PR #55)

Purpose: measure the implementation, then decide which costs are inherent to the admitted semantic contract and which are avoidable. Exact revision, environment, commands, raw samples and correctness are required. No fixed latency thresholds on shared CI runners.

## First automated baseline

- Native same-process scalar recurrence and byte reduction: UBC legacy source x64 reference and existing optimization switches vs GCC/Clang -O3 -march=native and rustc opt-level=3 target-cpu=native. Full uint64 checksums on every invocation; independent oracle outside measured interval. Rotate backend order, warmups, raw samples, median/p95, working-set sizes. These are trusted host exports, not the protected or portable executor. Compile-to-assembly, assemble, object compile and link measured separately; compare end-to-end sums only with matching stages. Process RSS includes the harness and input; it is not per-function memory. perf stat/record is best-effort on shared CI and measures whole harness including oracle; use symbol attribution, never call aggregate counters pure kernel counters. Preserve assembly for inspection.
- Existing reduction, application text, arena, bridge phase and causal codec benchmarks run with selected cases. The separate journal Bloom workflow verifies the complete 9,999,999-reference population in both modes.
- All speed comparisons are task-equivalent unless explicitly stated otherwise. The native scalar baseline uses no protection, causal recording or journal guarantees.

## Required follow-up matrix

| Layer | Workloads | Comparable baseline / additional guarantee |
| --- | --- | --- |
| Compiler | generated modules by instruction count, nested calls, types and verifier adversarial cases; cold and warm | GCC/Clang/rustc, .NET build; separate parse/lower/verify/emit/assemble/link |
| Portable runtime | arithmetic, branching, calls, aggregate fields, byte buffers; source-to-binary, admission, repeated execution | C# JIT, Wasmtime, Rust/C native; do not compare unsupported profiles |
| Individuals | birth/evaluation/retire, stale identities, common-medium resolve, lifetime churn | C/Rust generational handles and C# object handles with equivalent stale detection |
| Memory | allocation size/distribution, lifetime and fragmentation, RSS vs occupied extent | malloc/free, Rust allocator, .NET GC; report pause and failed operation behavior |
| Scheduling | single context, independent contexts, ping-pong, fan-in, contention, queue recycling | bounded Channels/Tokio/Go channels; second baseline with deterministic order and causal edges |
| Causality | local/ring/fan/churn, component count, vector merge, codecs, replay | dense/sparse vector implementation, DAG edge encoding with equivalent queries; no scalar-clock equivalence claim |
| Journal | append, batching, checkpoint, durable fsync, crash recovery, retirement and history-only vs audit | WAL with identical durability, verification and recovery contract; report write amplification and bytes/event |
| Security | capability checks, declassify, confidential envelopes, process isolation | equivalent permissions, crypto algorithms and authenticated storage; separate software from hardware boundaries |

Report CPU time, wall time, throughput, latency distributions, allocations, RSS, on-disk bytes, faults, context switches, I/O and profiler hotspots as available. For managed paths capture EventPipe CPU samples and allocation/GC counters; for native paths capture perf samples, annotated assembly and counters on a permitted dedicated Linux host. Run correctness and timing separately when instrumentation changes the workload.

## Triage policy

1. Easy: redundant parsing/hashing, allocation churn, cache misses, unnecessary copies, avoidable stack traffic; verify before optimizing.
2. Implementation-sensitive: allocator index, typed dispatch specialization, vector representation, bounded batched I/O, compiler optimizations; preserve exact contracts and regression parity.
3. Design-sensitive: mandatory causal information, identity uniqueness, durable barriers, confidentiality and isolation, replay order. Quantify cost and compare only against equivalent guarantees. Never drop them merely to win a benchmark.

Record baseline and optimized exact SHAs, effect/authority equivalence, measured delta and unresolved limitations. Do not treat historical WSL numbers or single shared-runner samples as production performance.

Managed execution comparison: PortableExecutionBenchmarkTests uses the same bounded uint64 recurrence as the native suite, with a C# JIT lower bound, source compilation, binary decode/verification, typed reference, in-memory temporal admission/execution (one or two contexts, serial/parallel) and binary temporal execution. All runtime results are checked against C#; emitted event counts, whole-process allocation deltas and GC counts accompany raw samples. Compile/decode phase work is one invocation, not loop iterations. Temporal timings include trace construction and disposal, not just opcode dispatch. Process CPU time resolution and RSS high-water limitations apply. This is not a guarantee-equivalent baseline; deterministic trace and lifetimes are extra work. EventPipe call-stack profiling remains a separate follow-up.

Phase profiling baseline: commit 4b3d8d3 instruments the serial execution thread with inclusive phase timers and allocated-byte counters. No payloads are exported. The profile test compares exact semantic traces with an uninstrumented run. The indexed frontier optimization replaces the internal concurrent queue and reordering/hash-table pass with coordinator-owned slots, preserving complete preparation and external-key validation before commit; a single serial context needs no proposal array. The public PortableTurnFrontier validation utility is unchanged. Compare the uninstrumented timings and phase counters before/after; do not sum overlapping phases or interpret calling-thread allocations as parallel total allocations.

Publication optimization: committed events with no separate predecessor and at most one dependency share the frozen dependency list with their public order projection. Empty dependencies use a shared empty array. Longer lists retain the stable distinct projection, and effect dependencies preserve original multiplicity. Public ProjectPublic() still defensively projects independently constructed events. The stored ledger pair is a value type, avoiding a separate allocation per event; the trusted event view is cached, with unchanged live-count/decryption/disposal behavior. Tests compare against the original canonical projection for public and encrypted events, including duplicates and mutated caller-owned lists.

Snapshot trace: public semantic events are retained as a fixed typed prefix, without eager JSON serialization or UTF-16 copies. The legacy IReadOnlyList<string> trace is an on-demand projection with exactly the former property order and replay-local normalization. Secret rows still use the existing independent encrypted normalized string store; this incremental change does not replace the secret codec, receipt hash, context/resource encoding, or structural replay comparison. Disposing the snapshot retires its own secret history and typed references; disposing or extending the source ledger does not affect the captured prefix. The phase profiler's CaptureTrace and uninstrumented end-to-end benchmark measure the avoided work; diagnostic enumeration and legacy receipt hashing still incur serialization.

Replay comparison now compares normalized typed public events directly, including every field of the historical projection and dependency order/multiplicity. Session IDs are normalized to ordinals as before. Secret rows and externally supplied legacy string snapshots retain exact string comparison; the existing receipt hash remains unchanged. The profile correctness check uses structural replay instead of forcing the legacy JSON export. Regression tests compare the structural path to the historical string projection across independent sessions, changed values, reordered dependencies and mixed visibility.
