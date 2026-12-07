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

### Sites-hosted development plugin — feasibility, not implemented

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
authorization and quotas before deployment; no connection or VPS is assumed.

## Further research

Numeric semantics and wide operands; exact physical aggregate layout;
identity and capability resource cost; causal complexity and journal entropy;
TJIT certificate amortization and topological scheduling; multihardware
lowering. Each study needs a defined contract, independent oracle,
reproducible baseline, measured or proven result, limitations and decision.
