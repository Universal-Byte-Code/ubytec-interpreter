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
