# Research and measurement index

Keep evidence, models and hypotheses distinct. Detailed experiments live in
[performance documentation](benchmarks/performance/README.md), runtime
documentation and versioned CI artifacts. Do not overwrite historical raw
results or infer production performance from a shared CI runner.

## Closed design study: virtual cell width

See [benchmark rationale](benchmarks/performance/README.md#virtual-cell-width-decision).
For an exact 64-bit computational value, 8/16/32/64-bit physical words all
require eight payload bytes in a whole-word representation, with respectively
8/4/2/1 words. Narrow type declarations do not by themselves prove narrower
intermediates. The architecture fixes virtual cells at 64 bits, not physical
storage. This is a representation result, not a measured latency optimum.

## Next study: certified activation geometry

Current autonomous typed per-frame reservation: 65 value words, 65 type-key
words and 384 lexical-scope words = 4,112 bytes. Current scope layout has three
header words, 127 pairs and 127 BLOCK marks. A hypothetical right-sized
layout of depth d would cost 8*(3+3*d) bytes for scope storage alone; this
requires verified layout/addressing changes and does not prove a bound on
all dynamic lifetimes or recursion. Measure reservation, resident and live
extent, invocation latency, arena reuse and exact resource failures.

## Development infrastructure

Baseline and evidence: [.github/CI.md](.github/CI.md). Historical 19-job
iteration consumed 70.37 runner-minutes; first reduced Linux iteration passed
in 5.60 runner-minutes. Measure repeated runs before assigning cause to
variability. Explore persistent tool execution to eliminate repeated CI
bootstrap; keep GitHub as durable version control and independent validation.

### Sites-hosted development plugin — operational local validation

Goal: ChatGPT subscription provides reasoning; private development service
provides compilation, test execution and profiling, without a second model
inference service. Official documentation supports Sites-hosted MCP plugins
and external API connections on eligible accounts. Site hosting is currently
included in Plus, while creation/editing counts against Codex usage. Access
and actual connectivity must be confirmed on the intended account.

References:
- https://help.openai.com/en/articles/20001547-hosting-a-plugin-with-chatgpt-sites
- https://help.openai.com/en/articles/20001339-creating-and-using-chatgpt-sites
- https://help.openai.com/en/articles/20001256-plugins-in-chatgpt

Stage 0: create an owner-only Site with an MCP health/echo tool calling a
controlled external HTTPS endpoint. Verify publishing, plugin installation
and invocation in a normal conversation on the intended account.
Stage 1: a dedicated development account on an isolated host; read-only
repository revision/status, bounded logs, whitelisted build/test operations,
timeouts and execution IDs. No arbitrary shell or credentials in tool
responses; no production/root access. Pin repository/branch and isolate jobs
from untrusted changes and secrets. Stage 2: scoped file edits/diffs in
disposable worktrees, explicit commit authorization, authenticated job
cancellation and artifact retrieval. Stage 3: safe build/runtime caching
keyed by exact inputs, target/toolchain and profile; audit and benchmark.
Use server-side secrets and authenticated service requests, never browser
credentials or public unauthenticated execution endpoints. Review networking,
authorization and quotas before deployment.

Observed 2026-12-07: Extend0 Worker on a dedicated Linux x64 VPS (2 vCPU,
approximately 4 GB RAM, 2,200 MiB job limit) successfully built and tested the
repository with network-isolated ordinary commands. The lexical repair at
[165b989](https://github.com/Universal-Byte-Code/ubytec-interpreter/commit/165b989124cd900f2b6b955f4c5d34f950df7b6a)
eliminated accumulating TextMate scopes and the compiler theme fetch.
Worker job c5cafa11e4064018882008e70398bac5 passed 3,739 tests and the exact
TRX evidence gate in 225.912 s, with 1,484,087,296 bytes peak job memory
and no OOM. The corresponding draft GitHub .NET run 47886880631 passed.
This is Linux iteration evidence, not full cross-platform integration.
Branch fetch authorization for the integration branch remains open.

### Local native runtime test cache

Experimental test-only cache, explicitly enabled with
`UBYTEC_NATIVE_TEST_CACHE=/absolute/private/local/directory` on Linux x64.
Do not place it in a shared or untrusted directory, restore it from an
external artifact, or use it for fresh-build conformance. The owner can
write native code; SHA-256 detects accidental corruption, not hostile writers.
CI ignores the opt-in. Use an ordinary uncached test run after changing the
compiler, runtime, lexicon, toolchain or environment.

The key conservatively covers composed runtime source, compiler/test and
dependency binaries (including the embedded grammar), .NET/runtime identity,
NASM executable bytes/path, architecture and build profile. Reuse is scoped
to a stable trusted local host, not a hermetic cross-host build attestation.
A single checksummed entry contains function names and native image bytes.
Validate the entry table and publish via atomic rename; never return stale
bytes when a fresh build fails. The 64 MiB per-entry storage threshold is
only a cache policy, not a guest resource limit. No production execution
contract or security authority is altered.

Initial paired measurement on the same worker, same executable test build,
same test `ScalarInlineNestedCallsMatchTypedTemporalRuntime`:

| Cache | Worker wall time | Peak job memory | Outcome |
| --- | ---: | ---: | --- |
| Miss (17686a36b1b84ca0b0cd400088a401c1) | 33.480 s | 929,325,056 B | 1 passed |
| Hit (9f2bfb2a3c534a0bb85c423f904fc5c9) | 4.779 s | 152,150,016 B | 1 passed |

Native image 1,160,356 B; NASM phase on miss 3,325.3 ms. About 7.0x
lower elapsed time and 83.6% lower peak job memory for this focused
test. These are development-loop measurements, not runtime throughput or
full-suite speedups. The cache regression verifies exact reuse, corruption,
mismatched keys, build failure propagation, invalid entry offsets and
actual execution of the cached image. Fresh-build suite job
c18786855e3b4e5ba0807d755893a628 passed all 3,740 tests, zero failed/skipped,
and the exact TRX evidence gate (195.277 s, peak 1,105,518,592 B, no OOM).
Full Windows/integration validation remains open.

## Further research

Numeric semantics and wide operands; exact physical aggregate layout;
identity and capability resource cost; causal complexity and journal entropy;
TJIT certificate amortization and topological scheduling; multihardware
lowering. Each study needs a defined contract, independent oracle,
reproducible baseline, measured or proven result, limitations and decision.
