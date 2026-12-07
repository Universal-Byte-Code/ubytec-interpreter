# CI policy: fast iteration and exact integration evidence

Accepted 2026-12-07. GitHub Actions is the development execution infrastructure,
not an unconditional experimental benchmark service.

## Automatic draft iteration

Every draft PR update runs the Linux iteration job in .NET: inventory self-test,
one Release build with analyzers, all unit tests (managed and autonomous native
tests), and exact TRX conformance evidence. No corpus campaigns, Windows matrix,
profiling, historical comparisons, or DocFX on draft updates. An ordinary
iteration is not a full integration pass. Existing concurrency groups cancel
superseded runs; ready-to-draft transitions cancel obsolete integration runs.

For developer diagnostics, the .NET workflow also offers manual dispatch modes
iteration, focused (requires an explicit VSTest filter and at least one passing
test; does not satisfy full conformance) and full. A focused result must never
be used to mark an unexecuted contract complete. Dispatch availability depends
on GitHub registering the workflow on the default branch.

## Full integration

Mark the PR ready for review to run the original complete Linux/Windows .NET
matrix, corpus, isolation, and DocFX. Pushes to main retain the existing full
checks. The review transition explicitly triggers validation even with unchanged
source. Subsequent updates of ready PRs re-run full integration. Keep the
original full build job names. Full .NET can also be explicitly dispatched.
No tests, conformance evidence obligations or full integration steps have been
removed. A skipped full job is not success evidence, even if GitHub treats
skipped checks as satisfying branch protection. Never merge from draft or rely
on an iteration run alone: require completed successful full checks for the
actual integration candidate (record the tested SHA/merge revision and base).
Repository branch protection was not readable by the integration (HTTP 403);
verify required checks/rules separately before merging.

## Research and performance campaigns

Performance baseline, managed runtime sampling, journal Bloom scale, .NET
migration, regional receipts and regional journal comparison are now explicit
workflow_dispatch campaigns. Their existing steps and correctness assertions
are retained. Trigger the relevant campaign when changing its semantic or
performance domain, and record exact revision, workload and raw evidence.
Do not require all historical experiments on every commit. Before a release,
review and execute all applicable performance and adversarial campaigns;
ordinary unit tests do not establish opt-in benchmark coverage. Security
workflows retain their previous triggers.

## Baseline and metrics

Measured on interpreter revision 4cfd2971295a3255b5485767c5b32f64dfa02449
(PR #55), GitHub job start/end timestamps, excluding queue and billing rounding:

| Workflow | Runner minutes |
| --- | ---: |
| .NET | 17.37 |
| Performance | 16.02 |
| Managed profiling | 15.40 |
| Isolation | 2.75 |
| Journal Bloom | 2.98 |
| Migration baseline | 3.12 |
| Receipt ablation | 3.12 |
| DocFX | 3.33 |
| Journal comparison | 6.28 |
| Total (19 jobs) | 70.37 |

.NET Linux full unit tests: 130 seconds (3,735 tests); Windows: 507 seconds;
Linux full job 447 seconds; Windows full job 595 seconds. Linux build 24 seconds,
restore 6 seconds, native install 5 seconds. Source:
https://github.com/Universal-Byte-Code/ubytec-interpreter/actions/runs/47824378270

The first target is approximately three minutes for a complete Linux iteration
and one runner rather than 19. These are targets, not post-change measurements.
Track time to first useful failure, queue delay, wall duration, runner-minutes,
build and native bootstrap time, test duration and artifact bytes. Only after
measuring the new path, consider safe dependency-based selection, native binary
reuse keyed by exact inputs/target/toolchain, or test sharding. Never reuse
test results from another revision as proof of the current revision.
