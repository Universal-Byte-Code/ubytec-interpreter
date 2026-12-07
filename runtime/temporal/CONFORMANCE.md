# Machine-readable conformance gate

- [conformance-manifest.json](conformance-manifest.json): deterministic projection of the two reviewed Markdown ledgers, plus scalar test fixtures and explicit normative decisions.
- [conformance.py](conformance.py): standard-library-only **development/CI** generator; not a runtime dependency.
- [Generated C# fixtures](../../Ubytec.Tests/PortableSelfHostedTemporalTests.Conformance.g.cs): one independent test method per scalar core opcode, indexed DirectOnly int64 profile; managed serial/parallel and autonomous UBC ledger comparison at two quanta. These are positive stack cases, not yet exhaustive typed-width/inline/negative coverage.

Update a reviewed ledger, add any new scalar stack fixture to the JSON `scalar_cases` list, and run from repository root:

```sh
python3 runtime/temporal/conformance.py --refresh
python3 runtime/temporal/conformance.py --self-test
dotnet test Ubytec.Tests/Ubytec.Tests.csproj -c Release --logger trx --results-directory artifacts/tests
python3 runtime/temporal/conformance.py --trx-dir artifacts/tests --report-dir artifacts/conformance
```

The ordinary Linux CI gate fails on inventory drift against grammar keyword/operator groups, core/extension registry, linked typed opcode identities, primitive/modifier enums, scalar fixture coverage, duplicate IDs, generated test drift, missing required exact test names, fewer than the historical minimum passing cases, or any non-passing outcome for a required method. It does not confuse an opt-in benchmark method returning early with executed benchmark evidence. Test names are mapped via TRX test definitions, not log substrings. The generated fixtures run in the existing Linux and Windows test jobs; the TRX gate currently runs on Linux, where the historical evidence counts were recorded.

The separate strict final gate is intentionally not enabled as a required PR check while known gaps remain:

```sh
python3 runtime/temporal/conformance.py --trx-dir artifacts/tests --require-complete
```

It rejects unresolved runtime rows and undecided language/operand forms. Populate the `decisions` object only after a normative review: each entry has an exact ledger or candidate ID, `disposition` (complete, reserved, out_of_scope, not_applicable), a nonempty `reason`, and for complete entries nonempty `tests` (exact fully qualified method names and positive minimum cases). This first gate verifies evidence presence, not the adequacy of the contract or absence of all conditional early returns. Review source and explicit opt-in workflows separately; eventually require generated positive and adversarial cases per profile and exact schema evidence.

The inline candidate inventory covers 28 scalar opcodes × OPFORM-03–10. All candidates start **audit**, including combinations which may be inapplicable; decide signature, arity, syntax, type, lowering and paired execution before accepting or rejecting them. No source form has been removed. The current generator covers only the known stack form; future increments must generate the legal inline/typed/fault variants and explicitly justified negatives. No change to runtime implementation, source grammar or ISA in this increment.

## Scalar mnemonic inline operand increment

Source-only contract for all 28 scalar core opcodes: zero explicit operands retains the stack form; a unary instruction accepts one inline expression; a binary instruction accepts one right-hand inline expression (left operand already on stack) or two comma-separated inline expressions. Evaluate explicit expressions once from left to right, then apply the original stack opcode. Existing stack cells below the consumed suffix are preserved. The raw instruction factory and wire format remain operandless; no new ISA identity is introduced. Designation values require explicit evaluation under typed scalar rules; a destination is not an implicit write target. Syntax and arity errors fail at the frontend. Nested argument commas and named authority suffixes are handled by the shared scalar expression parser, not by naive token splitting.

The manifest now derives 51 literal/mixed inline tests (28 fully explicit, 23 mixed binary) from the reviewed scalar stack fixtures; all are mandatory in ordinary CI. Four additional test methods cover evaluated bindings/nested expressions/mutation order/multiline and protected prefixes, malformed lists, arithmetic fault ledger, and managed typed designation behavior. The generated cases cover the indexed DirectOnly int64 profile; exact typed module, other width/profile, function-call/authority and destination forms remain open. No candidate is promoted to COMPLETE until exact-head CI and scoped evidence review.

## Typed scalar and lexical decision increment

The contextual mnemonic requirement is tracked as GRAM-058; it is a design obligation, not implemented name-resolution parity. The 224 existing operand-form candidates are retained. Exactly ten arity-inapplicable combinations (five unary instructions × two explicit operands or mixed consumed stack+inline pair) receive a justified not_applicable decision; none is declared complete. Binary one-inline-literal remains overlap with mixed form, not a prohibition. The prior 51 generated inline cases and additional 12 cases passed all nine workflows at b6912546. This is evidence for the indexed DirectOnly profile, not universal closure.

A separate typed width matrix contains 282 cases: 28 scalar operations × ten admitted integer/character primitives, plus boolean EQ/NEQ. The case oracle uses small values 6 and 3 (true/false for bool), verifies signed/unsigned canonical return bits and exact managed result type. Each case tests full explicit evaluated designations, equivalent stack spelling, and (where binary) mixed managed typed execution. The fully explicit case also independently admits the same typed payload to the native medium scheduler and managed temporal serial/parallel, comparing result/fuel and native final journal ordinal. Nested call and authority-list syntax fixtures are mandatory; the authority case verifies legacy rejection, not actual release/delegation parity. Designation and mixed-type denial checks span scalar mnemonics. The native harness includes an unused medium with no guest grant. The 128-bit and floating families remain outside the current common scalar cell contract and must be designed/implemented separately; no blanket type completion is claimed. Native mixed and stack typed variants, wider boundary/fault/causal matrices, exact authority/capability execution, and nominal/resident profiles remain open. New results require exact-head CI.
