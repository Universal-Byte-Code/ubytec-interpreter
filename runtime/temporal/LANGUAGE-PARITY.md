# UBC language and instruction conformance inventory — P1/P2

Reviewed code: [`bc3f0c263acbdaecce3ff1a76ef182f653695075`](https://github.com/Universal-Byte-Code/ubytec-interpreter/commit/bc3f0c263acbdaecce3ff1a76ef182f653695075) (documentation-only head; executable code unchanged from `7f2724ac6fd9e7e92895208d54246f9bb469a9d7`). Test evidence: [Linux CI job](https://github.com/Universal-Byte-Code/ubytec-interpreter/actions/runs/47787377096/job/146520833338), 3,359 passing tests and 179 additional passing tests. Test names are exact, and counts are observed log occurrences, not independent semantic guarantees. This is a working specification inventory, not the normative specification itself. No implementation or syntax is removed by a missing coverage entry.

## Conformance model

Keep independent axes: **L** tokenization/lexical recognition, **G** parser/AST, **S** semantic/type/authority checks, **B** canonical lowering/UBCM encode/decode, **V.NET** and **V.UBC** independent admission, **E.NET** and **E.UBC** execution, **D** paired observable results, faults, fuel, committed effects and causal history where applicable. A highlighted token is not a language guarantee. A registered ISA identity is not evidence of executable admission. A host assembler emitting x64 is not the autonomous UBC temporal runtime. A shared frontend need not be duplicated in the self-hosted runtime: both must independently accept and execute the same canonical artifacts.

Statuses: **known** = directly supported by inspected source or a named executed test at the indicated layer; **reserved** = explicitly reserved in current source coverage or registry, not executable and not automatically an in-scope implementation commitment; **audit** = unknown or unproven; **gap** = demonstrated missing counterpart in a specified profile; **complete** = precise scoped contract with paired positive and applicable negative evidence. Never convert audit to reserved or out-of-scope without a normative disposition. Future extensions must keep qualified identities and explicit version/profile admission. Existing P1/P2 capability in either runtime remains in scope.

Sources of truth to reconcile: [TextMate lexical grammar](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Grammar/ubytec.tmLanguage.json), [ISA registry](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Operations/Registry/opcodes.json), [typed opcode catalogue](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Portable/PortableTypedOpcodeCatalog.cs), [primitive types](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Syntax/TypeSystem/Types.PrimitiveType.cs), [modifiers](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Syntax/TypeSystem/Types.TypeModifiers.cs), [lexical coverage tests](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec.Tests/SourceLexicalCoverageTests.cs), [HighLevelParser](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/AST/HighLevelParser.cs), [ScalarExpressions](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Operations/ScalarExpressions.cs), [ScalarLiterals](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Operations/ScalarLiterals.cs), [ManagedReferenceProgram.TypedLowering](https://github.com/Universal-Byte-Code/ubytec-interpreter/blob/bc3f0c263acbdaecce3ff1a76ef182f653695075/Ubytec/Language/Operations/ManagedReferenceProgram.TypedLowering.cs), [PARITY.md](PARITY.md). Grammar is descriptive tooling; parser and semantic source decide admission pending specification reconciliation.

## A. Lexical inventory (one entry per word or operator)

### A1. Keyword vocabulary

All words extracted from current grammar keyword patterns, plus parser-specific supplemental forms below. For instruction groups, the passing `SourceLexicalCoverageTests.InstructionReservationsMatchTheActualSourceFactory` proves source factory resolution or explicit reservation, **not** per-form lowering/execution. Declaration/var groups are exempted from that test.

| Lexical ID | Word | Group | Current lexical/source disposition | Execution |
|---|---|---|---|---|
| LEX-KW-001 | `namespace` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-002 | `using` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-003 | `new` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-004 | `construct` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-005 | `lend` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-006 | `capability` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-007 | `expose` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-008 | `loan` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-009 | `is` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-010 | `as` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-011 | `this` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-012 | `base` | control.declaration | highlighted; parser audit | per-form audit |
| LEX-KW-013 | `module` | control | highlighted; parser audit | per-form audit |
| LEX-KW-014 | `type` | control | highlighted; parser audit | per-form audit |
| LEX-KW-015 | `class` | control | highlighted; parser audit | per-form audit |
| LEX-KW-016 | `struct` | control | highlighted; parser audit | per-form audit |
| LEX-KW-017 | `record` | control | highlighted; parser audit | per-form audit |
| LEX-KW-018 | `interface` | control | highlighted; parser audit | per-form audit |
| LEX-KW-019 | `enum` | control | highlighted; parser audit | per-form audit |
| LEX-KW-020 | `func` | control | highlighted; parser audit | per-form audit |
| LEX-KW-021 | `action` | control | highlighted; parser audit | per-form audit |
| LEX-KW-022 | `field` | control | highlighted; parser audit | per-form audit |
| LEX-KW-023 | `trap` | control.flow | source factory resolved | per-form audit |
| LEX-KW-024 | `nop` | control.flow | source factory resolved | per-form audit |
| LEX-KW-025 | `block` | control.flow | source factory resolved | per-form audit |
| LEX-KW-026 | `loop` | control.flow | source factory resolved | per-form audit |
| LEX-KW-027 | `if` | control.flow | source factory resolved | per-form audit |
| LEX-KW-028 | `else` | control.flow | source factory resolved | per-form audit |
| LEX-KW-029 | `end` | control.flow | source factory resolved | per-form audit |
| LEX-KW-030 | `break` | control.flow | source factory resolved | per-form audit |
| LEX-KW-031 | `continue` | control.flow | source factory resolved | per-form audit |
| LEX-KW-032 | `return` | control.flow | source factory resolved | per-form audit |
| LEX-KW-033 | `branch` | control.flow | source factory resolved | per-form audit |
| LEX-KW-034 | `switch` | control.flow | source factory resolved | per-form audit |
| LEX-KW-035 | `while` | control.flow | source factory resolved | per-form audit |
| LEX-KW-036 | `clear` | control.flow | source factory resolved | per-form audit |
| LEX-KW-037 | `default` | control.flow | source factory resolved | per-form audit |
| LEX-KW-038 | `null` | control.flow | source factory resolved | per-form audit |
| LEX-KW-039 | `var` | storage.var | highlighted; parser audit | per-form audit |
| LEX-KW-040 | `push` | stack | source factory resolved | per-form audit |
| LEX-KW-041 | `pop` | stack | source factory resolved | per-form audit |
| LEX-KW-042 | `dup` | stack | source factory resolved | per-form audit |
| LEX-KW-043 | `swap` | stack | source factory resolved | per-form audit |
| LEX-KW-044 | `rot` | stack | source factory resolved | per-form audit |
| LEX-KW-045 | `over` | stack | source factory resolved | per-form audit |
| LEX-KW-046 | `nip` | stack | source factory resolved | per-form audit |
| LEX-KW-047 | `drop` | stack | source factory resolved | per-form audit |
| LEX-KW-048 | `2dup` | stack | source factory resolved | per-form audit |
| LEX-KW-049 | `2swap` | stack | source factory resolved | per-form audit |
| LEX-KW-050 | `2rot` | stack | source factory resolved | per-form audit |
| LEX-KW-051 | `2over` | stack | source factory resolved | per-form audit |
| LEX-KW-052 | `pick` | stack | source factory resolved | per-form audit |
| LEX-KW-053 | `roll` | stack | source factory resolved | per-form audit |
| LEX-KW-054 | `push16` | stack | source factory resolved | per-form audit |
| LEX-KW-055 | `drop16` | stack | source factory resolved | per-form audit |
| LEX-KW-056 | `pick16` | stack | source factory resolved | per-form audit |
| LEX-KW-057 | `roll16` | stack | source factory resolved | per-form audit |
| LEX-KW-058 | `add` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-059 | `sub` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-060 | `mul` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-061 | `div` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-062 | `mod` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-063 | `inc` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-064 | `dec` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-065 | `neg` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-066 | `abs` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-067 | `udiv` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-068 | `umod` | operator.arithmetic | source factory resolved | per-form audit |
| LEX-KW-069 | `and` | operator.bitwise | source factory resolved | per-form audit |
| LEX-KW-070 | `or` | operator.bitwise | source factory resolved | per-form audit |
| LEX-KW-071 | `xor` | operator.bitwise | source factory resolved | per-form audit |
| LEX-KW-072 | `not` | operator.bitwise | source factory resolved | per-form audit |
| LEX-KW-073 | `shl` | operator.bitwise | source factory resolved | per-form audit |
| LEX-KW-074 | `shr` | operator.bitwise | source factory resolved | per-form audit |
| LEX-KW-075 | `lshr` | operator.bitwise | source factory resolved | per-form audit |
| LEX-KW-076 | `eq` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-077 | `neq` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-078 | `lt` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-079 | `le` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-080 | `gt` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-081 | `ge` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-082 | `ult` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-083 | `ule` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-084 | `ugt` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-085 | `uge` | operator.comparison | source factory resolved | per-form audit |
| LEX-KW-086 | `load` | memory | source factory resolved | per-form audit |
| LEX-KW-087 | `store` | memory | source factory resolved | per-form audit |
| LEX-KW-088 | `alloc` | memory | reserved — no source factory | not admitted by source factory |
| LEX-KW-089 | `free` | memory | reserved — no source factory | not admitted by source factory |
| LEX-KW-090 | `memcpy` | memory | reserved — no source factory | not admitted by source factory |
| LEX-KW-091 | `memset` | memory | reserved — no source factory | not admitted by source factory |
| LEX-KW-092 | `jmp` | control.jump | reserved — no source factory | not admitted by source factory |
| LEX-KW-093 | `jz` | control.jump | reserved — no source factory | not admitted by source factory |
| LEX-KW-094 | `jnz` | control.jump | reserved — no source factory | not admitted by source factory |
| LEX-KW-095 | `call` | control.jump | source factory resolved | per-form audit |
| LEX-KW-096 | `calli` | control.jump | source factory resolved | per-form audit |
| LEX-KW-097 | `fnaddr` | control.jump | source factory resolved | per-form audit |
| LEX-KW-098 | `ret` | control.jump | reserved — no source factory | not admitted by source factory |
| LEX-KW-099 | `enter` | function.call | reserved — no source factory | not admitted by source factory |
| LEX-KW-100 | `leave` | function.call | reserved — no source factory | not admitted by source factory |
| LEX-KW-101 | `arg` | function.call | reserved — no source factory | not admitted by source factory |
| LEX-KW-102 | `retval` | function.call | reserved — no source factory | not admitted by source factory |
| LEX-KW-103 | `syscall` | syscall | reserved — no source factory | not admitted by source factory |
| LEX-KW-104 | `print` | syscall | reserved — no source factory | not admitted by source factory |
| LEX-KW-105 | `input` | syscall | reserved — no source factory | not admitted by source factory |
| LEX-KW-106 | `file_open` | syscall | reserved — no source factory | not admitted by source factory |
| LEX-KW-107 | `file_write` | syscall | reserved — no source factory | not admitted by source factory |
| LEX-KW-108 | `file_read` | syscall | reserved — no source factory | not admitted by source factory |
| LEX-KW-109 | `thread_create` | threading | reserved — no source factory | not admitted by source factory |
| LEX-KW-110 | `thread_join` | threading | reserved — no source factory | not admitted by source factory |
| LEX-KW-111 | `thread_exit` | threading | reserved — no source factory | not admitted by source factory |
| LEX-KW-112 | `lock` | threading | reserved — no source factory | not admitted by source factory |
| LEX-KW-113 | `unlock` | threading | reserved — no source factory | not admitted by source factory |
| LEX-KW-114 | `atomic_inc` | threading | reserved — no source factory | not admitted by source factory |
| LEX-KW-115 | `hash` | security | reserved — no source factory | not admitted by source factory |
| LEX-KW-116 | `encrypt` | security | reserved — no source factory | not admitted by source factory |
| LEX-KW-117 | `decrypt` | security | reserved — no source factory | not admitted by source factory |
| LEX-KW-118 | `sign` | security | reserved — no source factory | not admitted by source factory |
| LEX-KW-119 | `gen_random_bytes` | security | reserved — no source factory | not admitted by source factory |
| LEX-KW-120 | `hmac` | security | reserved — no source factory | not admitted by source factory |
| LEX-KW-121 | `verify_signature` | security | reserved — no source factory | not admitted by source factory |
| LEX-KW-122 | `try` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-123 | `catch` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-124 | `throw` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-125 | `finally` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-126 | `halt` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-127 | `assert` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-128 | `try_finally` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-129 | `log_error` | exception | reserved — no source factory | not admitted by source factory |
| LEX-KW-130 | `vadd` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-131 | `vsub` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-132 | `vmul` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-133 | `vdot` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-134 | `vcross` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-135 | `vneg` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-136 | `vnorm` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-137 | `vlerp` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-138 | `vmatrix_mul` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-139 | `vmatrix_inv` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-140 | `vmatrix_transpose` | vector | reserved — no source factory | not admitted by source factory |
| LEX-KW-141 | `play_sound` | audio | reserved — no source factory | not admitted by source factory |
| LEX-KW-142 | `stop_sound` | audio | reserved — no source factory | not admitted by source factory |
| LEX-KW-143 | `set_volume` | audio | reserved — no source factory | not admitted by source factory |
| LEX-KW-144 | `fft` | audio | reserved — no source factory | not admitted by source factory |
| LEX-KW-145 | `mix_audio` | audio | reserved — no source factory | not admitted by source factory |
| LEX-KW-146 | `get_system_time` | system | reserved — no source factory | not admitted by source factory |
| LEX-KW-147 | `get_cpu_usage` | system | reserved — no source factory | not admitted by source factory |
| LEX-KW-148 | `get_ram_usage` | system | reserved — no source factory | not admitted by source factory |
| LEX-KW-149 | `log_event` | system | reserved — no source factory | not admitted by source factory |
| LEX-KW-150 | `tensor_add` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-151 | `tensor_mul` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-152 | `activation_func` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-153 | `matrix_inv` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-154 | `neural_predict` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-155 | `ml_forward_pass` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-156 | `ml_backward_pass` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-157 | `ml_optimize` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-158 | `ml_load_model` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-159 | `ml_gradient_descent` | ml | reserved — no source factory | not admitted by source factory |
| LEX-KW-160 | `sleep` | power | reserved — no source factory | not admitted by source factory |
| LEX-KW-161 | `wake` | power | reserved — no source factory | not admitted by source factory |
| LEX-KW-162 | `low_power_mode` | power | reserved — no source factory | not admitted by source factory |
| LEX-KW-163 | `battery_status` | power | reserved — no source factory | not admitted by source factory |
| LEX-KW-164 | `cpu_throttle` | power | reserved — no source factory | not admitted by source factory |
| LEX-KW-165 | `qinit` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-166 | `qhadamard` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-167 | `qmeasure` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-168 | `qfourier` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-169 | `qgrover` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-170 | `qentangle` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-171 | `qswap` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-172 | `qphase` | quantum | reserved — no source factory | not admitted by source factory |
| LEX-KW-173 | `qmeasure_all` | quantum | reserved — no source factory | not admitted by source factory |

### A2. Operators

The executed `SourceLexicalCoverageTests.OperatorsAreEitherExecutableSourceOrExplicitlyReserved` checks the entire highlighted operator-name set. Nonreserved operators have semantic frontend samples; pipe samples compile a process contract. Inline return uses a function declaration sample. Runtime equivalence remains a separate requirement.

| ID | Spelling | Grammar production | Frontend status | Semantic obligation |
|---|---|---|---|---|
| LEX-OP-01 | `>>>` | unsigned-right-shift | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-02 | `<<<` | unsigned-left-shift | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-03 | `<<` | left-shift | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-04 | `>>` | right-shift | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-05 | `<->` | pipe | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-06 | `<-<` | pipe-in | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-07 | `>->` | pipe-out | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-08 | `=>` | inline-return | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-09 | `==` | equality | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-10 | `!=` | inequality | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-11 | `<=` | less-than-equals | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-12 | `>=` | greater-than-equals | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-13 | `<` | less-than | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-14 | `>` | greater-than | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-15 | `!` | negation | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-16 | `++` | increment | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-17 | `--` | decrement | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-18 | `&&` | logical-and | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-19 | `\|\|` | logical-or | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-20 | `?.` | optional-chaining | explicitly reserved | normative disposition before admission |
| LEX-OP-21 | `??` | nullable-coalescence | explicitly reserved | normative disposition before admission |
| LEX-OP-22 | `..` | spread | explicitly reserved | normative disposition before admission |
| LEX-OP-23 | `~~` | schematize | explicitly reserved | normative disposition before admission |
| LEX-OP-24 | `+` | addition | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-25 | `-` | subtraction | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-26 | `/` | division | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-27 | `*` | multiplication | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-28 | `^` | exponentiation | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-29 | `%` | modulo | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-30 | `\|` | bitwise-or | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-31 | `&` | bitwise-and | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |
| LEX-OP-32 | `#` | hash | explicitly reserved | normative disposition before admission |
| LEX-OP-33 | `=` | assign | known — semantic compilation sample | precedence, typing, lowering, paired execution/fault coverage |

### A3. Tokens and lexical forms outside keyword/operator lists

| ID | Token/form | Current evidence or source | Remaining check |
|---|---|---|---|
| LEX-FORM-01 | `decimal digits` | ScalarLiterals; ControlFlowTests.ScalarLiteralSyntaxIsSharedAcrossConsumers | range and type context per operand consumer |
| LEX-FORM-02 | `hexadecimal 0x/0X` | ScalarLiterals; ControlFlowTests.ScalarLiteralSyntaxIsSharedAcrossConsumers | canonical value, overflow and prefix boundaries |
| LEX-FORM-03 | `binary 0b/0B` | ScalarLiterals; ControlFlowTests.ScalarLiteralSyntaxIsSharedAcrossConsumers | invalid digits; range |
| LEX-FORM-04 | `digit separators _` | ControlFlowTests.InvalidIntegerLiteralsAreRejected | leading/trailing/repeated separators per radix |
| LEX-FORM-05 | `integer suffix U/u` | ScalarLiterals.ExplicitIntegerType | unsigned type and rejection of negative U |
| LEX-FORM-06 | `integer suffix L/l` | ScalarLiterals.ExplicitIntegerType | signed range |
| LEX-FORM-07 | `integer suffix UL/LU, mixed case` | ScalarLiterals.ExplicitIntegerType | max value and all case variants |
| LEX-FORM-08 | `leading + and -` | ScalarLiterals; scalar unary grammar | literal vs unary operator, min signed, unsigned denial |
| LEX-FORM-09 | `boolean true/false` | ScalarLiterals.IsBoolean | literal case, typed value canonicalization |
| LEX-FORM-10 | `single character and escape` | ScalarLiterals; ControlFlowTests.ScalarLiteralSyntaxIsSharedAcrossConsumers | escape repertoire, char8/16 bounds, invalid surrogate |
| LEX-FORM-11 | `double quoted string` | TextMate strings; module header parser | metadata string vs executable value; no runtime string claim |
| LEX-FORM-12 | `floating suffix F/D/M, decimal point, exponent` | TextMate constants | lexical recognition does not establish literal semantics; audit all float paths |
| LEX-FORM-13 | `identifier and case` | TextMate identifiers; OpcodeFactory | keyword collisions and case-sensitive symbol rules |
| LEX-FORM-14 | `qualified opcode ns::name` | TextMate qualifiedOpcode; OpcodeSymbolRegistry | source binding, extension depth and collision tests |
| LEX-FORM-15 | `comma and colon` | TextMate punctuation; HighLevelParser | argument, metadata, array count and pipe annotation ambiguity |
| LEX-FORM-16 | `:: and .` | TextMate punctuation | namespace qualification vs member selection |
| LEX-FORM-17 | `;` | LexicalParserContractTests.StrictStatementsIgnorePhysicalNewlines | strict statements and declaration-vs-statement distinction |
| LEX-FORM-18 | `->` | TextMate arrow; HighLevelParser.ParseFunc | return type grammar and domain suffixes |
| LEX-FORM-19 | `() [] {} <>` | TextMate codeStructures | grouping, array, block, authority vs comparison |
| LEX-FORM-20 | `// and nested /* */` | TextMate comments | comment adjacency, multiline, nesting, unterminated denial |
| LEX-FORM-21 | `@ and repeated @` | TypedSourceLoweringTests.SourceAndTypedOracleAgree | value evaluation vs designation depth |
| LEX-FORM-22 | `? type suffix` | ContextGrammarTests.TypeShapeIsSharedBetweenHighLevelAndInlineDeclarations | nullable ordinary execution semantics |
| LEX-FORM-23 | `& and &[domain] suffix` | LexicalParserContractTests.DomainIndexedTypesRecognizeNamesInFieldsAndFunctionSignatures | type vs bitwise vs domain binder |
| LEX-FORM-24 | `declassify and using` | AuthorityExpressionSyntaxTests.AuthorityApplicationAndExplicitReleaseAreDistinctNodes | keyword grammar and guest admission |
| LEX-FORM-25 | `process declaration` | PortableTypedProcessSource; lexical pipe compilation | root binding and source-to-both runtimes |
| LEX-FORM-26 | `pack/project builtins` | TypedSourceLoweringTests.FixedArraySourceLowersToTypedValuesAndContextualLoans | arity/type/path and runtime admission |
| LEX-FORM-27 | `capability/delegation/attenuation forms` | AuthorityExpressionSyntaxTests.NamedDelegationIsDistinctFromAuthorityApplicationAndAssignment | binding, runtime policy |
| LEX-FORM-28 | `property declaration` | HighLevelParser.ParseProperty | highlighting/parser/spec alignment; execution audit |

### A4. Primitive and modifier vocabulary

Each enum member is inventoried independently. Enum declaration means representable metadata only; scalar execution rule in RuntimeOperandTypes requires compatible unmodified integer operands, except Bool EQ/NEQ. Audit noninteger/nullable/aggregate/128-bit and floating semantics explicitly instead of assuming they are executable because a type name exists.

| ID | Enum member | Encoded value | Required audit |
|---|---|---|---|
| TYPE-PRIM-01 | Void | `0x00` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-02 | Bool | `0x01` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-03 | Char8 | `0x02` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-04 | Char16 | `0x03` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-05 | Byte | `0x04` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-06 | SByte | `0x05` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-07 | UInt16 | `0x06` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-08 | Int16 | `0x07` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-09 | UInt32 | `0x08` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-10 | Int32 | `0x09` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-11 | UInt64 | `0x0A` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-12 | Int64 | `0x0B` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-13 | UInt128 | `0x0C` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-14 | Int128 | `0x0D` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-15 | Half | `0x0E` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-16 | Float32 | `0x0F` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-17 | Float64 | `0x10` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-18 | Float128 | `0x11` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-19 | Default | `0xF0` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-20 | CustomType | `0xFE` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-PRIM-21 | Unknown | `0xFF` | Source spelling, literal, storage, signature, conversion, operations, denial and both runtimes |
| TYPE-MOD-01 | None | `0` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-02 | Nullable | `1 << 0` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-03 | IsArray | `1 << 1` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-04 | NullableArray | `1 << 2` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-05 | NullableItems | `1 << 3` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-06 | Public | `1 << 4` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-07 | Private | `1 << 5` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-08 | Protected | `1 << 6` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-09 | Internal | `1 << 7` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-10 | Secret | `1 << 8` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-11 | Const | `1 << 9` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-12 | ReadOnly | `1 << 10` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-13 | Abstract | `1 << 11` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-14 | Virtual | `1 << 12` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-15 | Override | `1 << 13` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-16 | Sealed | `1 << 14` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-17 | Local | `1 << 15` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-18 | Global | `1 << 16` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |
| TYPE-MOD-19 | Reserved | `1 << 17` | Parser placement, compatibility, semantic enforcement, runtime effect or normative metadata-only disposition |

## B. Grammar and semantic productions

Each row tracks one production or behavior, not every combination. Evidence here is deliberately layer-scoped; **no source-to-both-runtime completion is inferred from a frontend test**. Every row still needs exact G/S/B/V/E/D disposition unless the stated evidence actually covers that axis. Use stable IDs when mapping to future specification sections.

| ID | Production/contract | Named evidence (Linux occurrences when available) | Follow-up |
|---|---|---|---|
| GRAM-001 | module header and metadata | `LexicalParserContractTests.MalformedDeclarationFailsAtFirstRequiredToken` (1) | required fields, malformed, canonical metadata |
| GRAM-002 | local/global contexts | `ContextGrammarTests.ModuleContextsHaveIdenticalMemberKinds` (2) | context vs modifier; ownership |
| GRAM-003 | global modifier order | `ContextGrammarTests.GlobalModifiersAreOrderIndependentAndDistinctFromContextMembership` (1) | semantic placement |
| GRAM-004 | duplicate members | `ContextGrammarTests.DuplicateContextMemberIsRejected` (1) | duplicate symbol denial |
| GRAM-005 | class declaration | `ContextGrammarTests.AggregateOwnersAdmitBothContextsInEitherOrder` (3) | nominal construction, visibility |
| GRAM-006 | struct declaration | `ContextGrammarTests.AggregateOwnersAdmitBothContextsInEitherOrder` (3) | value layout and construction |
| GRAM-007 | record declaration | `ContextGrammarTests.AggregateOwnersAdmitBothContextsInEitherOrder` (3) | value layout and construction |
| GRAM-008 | interface declaration | — | parser existence not executable semantics |
| GRAM-009 | enum declaration | — | underlying value, conversion, admission |
| GRAM-010 | type declarations and aliases | — | normative grammar/alias resolution |
| GRAM-011 | namespace and using declarations | — | resolution and independent artifact binding |
| GRAM-012 | field and property | — | member ownership, initialization, access |
| GRAM-013 | function parameter/return signature | `LexicalParserContractTests.DomainIndexedTypesRecognizeNamesInFieldsAndFunctionSignatures` (1) | exact types and binders |
| GRAM-014 | action declaration | — | return/void effect and call semantics |
| GRAM-015 | block body and inline return => | `LexicalParserContractTests.StrictStatementsRejectMissingSemicolon` (2) | positive/negative bodies and runtime lowering |
| GRAM-016 | multiline statement | `LexicalParserContractTests.MultilineExpressionsCompileWithPhysicalSourceCoordinates` (1) | source coordinates and canonical lowering |
| GRAM-017 | semicolon requirement | `LexicalParserContractTests.DefaultSemanticCompilationRequiresSemicolons` (1) | default parser, legacy mode and missing terminator |
| GRAM-018 | typed declaration with literal initializer | `ControlFlowTests.ScalarLiteralSyntaxIsSharedAcrossConsumers` (13) | per-type initial value canonicalization |
| GRAM-019 | typed declaration with assignment expression | `TypedSourceLoweringTests.SourceAndTypedOracleAgree` (12) | evaluation and conversion |
| GRAM-020 | typed declaration with parenthesized expression | `ControlFlowTests.ScalarValueAndMutationExpressions` (14) | equivalent initializer |
| GRAM-021 | var inferred declaration | — | type inference and unsupported cases |
| GRAM-022 | nullable scalar and array shapes | `ContextGrammarTests.TypeShapeIsSharedBetweenHighLevelAndInlineDeclarations` (5) | runtime null and array representation distinct |
| GRAM-023 | contextual nested designations | `TypedSourceLoweringTests.SourceAndTypedOracleAgree` (12) | recursive evaluate and exact lifetime |
| GRAM-024 | domain-indexed designation | `LexicalParserContractTests.DomainIndexedTypesRecognizeNamesInFieldsAndFunctionSignatures` (1) | binder scope and common transfer |
| GRAM-025 | bare symbol identity vs @ value | `ControlFlowTests.ScalarValueAndMutationExpressions` (14) | identity equality vs value equality |
| GRAM-026 | assignment expression returns stored value | `TypedSourceLoweringTests.AssignmentExpressionReturnsCanonicalStoredNarrowValue` (1) | conversion, atomic effects |
| GRAM-027 | prefix increment/decrement | `ControlFlowTests.ScalarValueAndMutationExpressions` (14) | result before/after, overflow, effects |
| GRAM-028 | postfix increment/decrement | `ControlFlowTests.ScalarValueAndMutationExpressions` (14) | old value, single evaluation |
| GRAM-029 | logical `&&` and `\|\|` short circuit | `TypedSourceLoweringTests.SourceAndTypedOracleAgree` | avoid side effects and faults of skipped branch |
| GRAM-030 | operator precedence and grouping | `TypedSourceLoweringTests.SourceAndTypedOracleAgree` (12) | operator pairwise precedence and associativity |
| GRAM-031 | exponentiation ^ | `TypedSourceLoweringTests.PowerUsesSharedScalarSemantics` (1) | right associativity, overflow, negative exponent |
| GRAM-032 | function calls as subexpressions | `ControlFlowTests.CallArgumentsEvaluateLeftToRightAndUseExistingAbi` (1) | left-to-right evaluation and call/return fuel |
| GRAM-033 | assignment target as indirect designation | `TypedSourceLoweringTests.SourceAndTypedOracleAgree` (12) | no authority amplification |
| GRAM-034 | if/else stack or expression conditions | `ControlFlowTests.ScalarConditionExpressions` (13) | prefix, predicate and branch effects |
| GRAM-035 | while re-evaluation | `ControlFlowTests.WhileReadsUpdatedNamedValuesAndContinueRechecksCondition` (1) | condition side effects and iteration lifetime |
| GRAM-036 | loop, nested break and continue | `ControlFlowTests.NestedLoopBreakOnlyExitsInnermostLoop` (1) | nonlocal target depth, scope retirement |
| GRAM-037 | switch/branch/default | `TypedSourceLoweringTests.SwitchPreservesFirstMatchAndDefault` (3) | selector evaluated once and prefix protected |
| GRAM-038 | BLOCK mode 0/1/2 and conversion | `TypedSourceLoweringTests.BlockContractConvertsAndProtectsPrefix` (1) | all modes, exit paths and type shapes |
| GRAM-039 | checked conversion trap | `TypedSourceLoweringTests.CheckedBlockConversionTrapsRatherThanTruncates` (1) | signed/unsigned width and no mutation |
| GRAM-040 | nonlocal block exit | `TypedSourceLoweringTests.NonlocalBlockExitConvertsOnlyDestination` (1) | target conversion and cleanup |
| GRAM-041 | pack fixed array | `TypedSourceLoweringTests.FixedArraySourceLowersToTypedValuesAndContextualLoans` (1) | count/type and data value |
| GRAM-042 | project static index | `TypedSourceLoweringTests.InvalidAggregateSourceIsRejected` (4) | projection bounds and type |
| GRAM-043 | index place static/dynamic | `TypedSourceLoweringTests.IndexedPlacesPreserveParentIdentityAndSupportWrites` (1) | identity captured once and authority |
| GRAM-044 | dynamic index outside array | `TypedSourceLoweringTests.DynamicIndexTrapsOutsideArray` (3) | negative/high values and trap classification |
| GRAM-045 | nominal member and subtree place | — | root/path identity and visibility |
| GRAM-046 | nominal new/construct/invoke | — | constructor/method receiver authority and return |
| GRAM-047 | authority apply postfix <> | `AuthorityExpressionSyntaxTests.AuthorityApplicationAndExplicitReleaseAreDistinctNodes` (3) | not implicit declassification |
| GRAM-048 | declassify expr using capability | `AuthorityExpressionSyntaxTests.AuthorityApplicationAndExplicitReleaseAreDistinctNodes` (3) | authorized guest release and public effects |
| GRAM-049 | delegation named arguments | `AuthorityExpressionSyntaxTests.NamedDelegationIsDistinctFromAuthorityApplicationAndAssignment` (1) | call-site exact permission |
| GRAM-050 | delegation attenuation | `AuthorityExpressionSyntaxTests.AttenuationIsAuthorityMetadataNotMemberSelection` (1) | no widening |
| GRAM-051 | authority syntax ambiguity | `AuthorityExpressionSyntaxTests.ComparisonsAndShiftsRetainTheirGrammar` (5) | angle brackets vs comparison/shift |
| GRAM-052 | malformed authority operand | `AuthorityExpressionSyntaxTests.MalformedAuthorityOperandsFailClosed` (5) | semantic denial no effect |
| GRAM-053 | capability request, surrender, active query | — | version-specific typed admission and runtime policy |
| GRAM-054 | process relation A >-> B | `SourceLexicalCoverageTests.OperatorsAreEitherExecutableSourceOrExplicitlyReserved` (1) | direction, payload, independent admission |
| GRAM-055 | process relation A <-< B | `SourceLexicalCoverageTests.OperatorsAreEitherExecutableSourceOrExplicitlyReserved` (1) | direction normalization |
| GRAM-056 | process relation A <-> B | `SourceLexicalCoverageTests.OperatorsAreEitherExecutableSourceOrExplicitlyReserved` (1) | two exact directed relations |
| GRAM-057 | extension-qualified mnemonic | — | package selection, collision and profile support |

| GRAM-058 | Contextual mnemonic resolution independent of entity identifiers | — | Normative design decision; audit declarations, references, assignment, call, qualified mnemonic, core/extension conflicts and extension-import stability |

### Normative lexical design: contextual mnemonics (implementation pending)

Extending the ISA must not reduce the identifier vocabulary available to a programmer. Structural grammar words remain reserved where required; opcode mnemonics are contextual, not globally reserved. Declarations and entity references use lexical entity scope; assignment and invocation syntax must resolve entities even if the spelling coincides with a visible mnemonic. Instruction-head positions resolve ISA identities; ambiguity between visible extension mnemonics requires explicit namespace qualification. Importing an extension must not invalidate previously legal entity names. Keep opcode operands unparenthesized (parentheses group individual expressions), function calls parenthesized and infix expressions consumed by an explicit expression context. No alias for standalone infix symbols is implied. Example target: `t_int64 add = 20; add @add, 22; add = 50; return @add;`. The current parser checks the mnemonic registry before some expression forms; both lexer token categories and source resolution require collision tests. This is a normative requirement, not an implementation claim. Test every registered core/extension mnemonic in relevant entity positions, including mixed-case and qualified spellings, and reject true ambiguous ISA references deterministically.

## C. ISA identity inventory (not an execution claim)

### C1. Every assigned core opcode

The core table is generated from opcodes.json; 0xFF remains reserved. Typed profile classification is extracted from PortableTypedOpcodeCatalog, CoreInstruction.IsStack and RuntimeCellOperand.IsScalar. **Lowered** means the source structural form may be lowered into another typed identity; it is not raw wire admission. **Audit** means no direct catalogue identity is established by this inspection, not proof of no implementation. Each row still needs source operand forms, per-version wire shape, independent verifier admission, execution and error matrix in both runtimes.

| ISA ID | Mnemonic | Registry | Typed catalogue route | Source operand audit |
|---|---|---|---|---|
| CORE-00 | TRAP | assigned | Trap | explicit operand/structural grammar audit |
| CORE-01 | NOP | assigned | Nop | explicit operand/structural grammar audit |
| CORE-02 | BLOCK | assigned | EnterBlock | explicit operand/structural grammar audit |
| CORE-03 | LOOP | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-04 | IF | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-05 | ELSE | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-06 | END | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-07 | BREAK | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-08 | CONTINUE | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-09 | RETURN | assigned | Return | explicit operand/structural grammar audit |
| CORE-0A | BRANCH | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-0B | SWITCH | assigned | Select | explicit operand/structural grammar audit |
| CORE-0C | WHILE | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-0D | CLEAR | assigned | Stack | stack only; extra operands denial audit |
| CORE-0E | DEFAULT | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-0F | NULL | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-10 | VAR | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-11 | PUSH | assigned | Push | explicit operand/structural grammar audit |
| CORE-12 | POP | assigned | Stack | stack only; extra operands denial audit |
| CORE-13 | DUP | assigned | Stack | stack only; extra operands denial audit |
| CORE-14 | SWAP | assigned | Stack | stack only; extra operands denial audit |
| CORE-15 | ROT | assigned | Stack | stack only; extra operands denial audit |
| CORE-16 | OVER | assigned | Stack | stack only; extra operands denial audit |
| CORE-17 | NIP | assigned | Stack | stack only; extra operands denial audit |
| CORE-18 | DROP | assigned | Stack | index immediate and bounds |
| CORE-19 | 2DUP | assigned | Stack | stack only; extra operands denial audit |
| CORE-1A | 2SWAP | assigned | Stack | stack only; extra operands denial audit |
| CORE-1B | 2ROT | assigned | Stack | stack only; extra operands denial audit |
| CORE-1C | 2OVER | assigned | Stack | stack only; extra operands denial audit |
| CORE-1D | PICK | assigned | Stack | index immediate and bounds |
| CORE-1E | ROLL | assigned | Stack | index immediate and bounds |
| CORE-20 | ADD | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-21 | SUB | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-22 | MUL | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-23 | DIV | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-24 | MOD | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-25 | INC | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-26 | DEC | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-27 | NEG | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-28 | ABS | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-29 | UDIV | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-2A | UMOD | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-30 | AND | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-31 | OR | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-32 | XOR | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-33 | NOT | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-34 | SHL | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-35 | SHR | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-36 | LSHR | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-40 | EQ | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-41 | NEQ | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-42 | LT | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-43 | LE | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-44 | GT | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-45 | GE | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-46 | ULT | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-47 | ULE | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-48 | UGT | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-49 | UGE | assigned | Scalar | stack arity; inline source form contract undecided |
| CORE-50 | LOAD | assigned | Evaluate | explicit operand/structural grammar audit |
| CORE-51 | STORE | assigned | Store | explicit operand/structural grammar audit |
| CORE-60 | CALL | assigned | Call | explicit operand/structural grammar audit |
| CORE-61 | FNADDR | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |
| CORE-62 | CALLI | assigned | audit — not direct in inspected typed catalogue | explicit operand/structural grammar audit |

### C2. Registry extension groups and defined extension opcodes

| ID | Group/name | Registry state | Required disposition |
|---|---|---|---|
| EXT-1:0x00 | meta | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x10 | extended-stack | assigned | package/version, recursive escape depth and collision policy |
| EXT-1:0x10:0x11 | PUSH16 | assigned | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x10:0x18 | DROP16 | assigned | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x10:0x1D | PICK16 | assigned | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x10:0x1E | ROLL16 | assigned | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x11 | extended-memory | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x12 | extended-numeric | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x13 | callable-capability | draft | package/version, recursive escape depth and collision policy |
| EXT-1:0x13:0x00 | CAP_BIND | draft | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x13:0x01 | CAP_COPY | draft | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x13:0x02 | CAP_CLEAR | draft | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x13:0x03 | CAP_CALL | draft | source/wire/admission/execution per profile; draft is not executable promise |
| EXT-1:0x20 | vector-simd | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x21 | atomics | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x22 | concurrency | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x23 | exceptions | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x30 | tensor | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x31 | linear-algebra | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x32 | accelerator | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x40 | cryptography | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x41 | dsp | reserved | package/version, recursive escape depth and collision policy |
| EXT-1:0x50 | quantum | reserved | package/version, recursive escape depth and collision policy |

### C3. Typed linked-package operation identities

Distinct from central registry assignments. Effective identity depends on host-selected extension binding/version. These entries are exact catalogue references, not proof of a matching executor case.

| ID | Typed operation | Qualified mnemonic | Link selection | Runtime status to verify |
|---|---|---|---|---|
| TYPED-01 | Designate | `typed-designation::DESIGNATE` | Link | independent admission and execution per version/profile |
| TYPED-02 | StoreResult | `typed-designation::STORE_RESULT` | Link | independent admission and execution per version/profile |
| TYPED-03 | Initialize | `typed-designation::INITIALIZE` | Link | independent admission and execution per version/profile |
| TYPED-04 | IdentityEqual | `typed-designation::IDENTITY_EQ` | Link | independent admission and execution per version/profile |
| TYPED-05 | IdentityNotEqual | `typed-designation::IDENTITY_NEQ` | Link | independent admission and execution per version/profile |
| TYPED-06 | BranchFalse | `typed-designation::BRANCH_FALSE` | Link | independent admission and execution per version/profile |
| TYPED-07 | Jump | `typed-designation::JUMP` | Link | independent admission and execution per version/profile |
| TYPED-08 | Power | `typed-designation::POWER` | Link | independent admission and execution per version/profile |
| TYPED-09 | Pack | `typed-designation::PACK` | Link | independent admission and execution per version/profile |
| TYPED-10 | Project | `typed-designation::PROJECT` | Link | independent admission and execution per version/profile |
| TYPED-11 | SelectElement | `typed-designation::SELECT_ELEMENT` | Link | independent admission and execution per version/profile |
| TYPED-12 | SelectElementDynamic | `typed-designation::SELECT_ELEMENT_DYNAMIC` | Link | independent admission and execution per version/profile |
| TYPED-13 | SelectSubtree | `typed-designation::SELECT_SUBTREE` | Link | independent admission and execution per version/profile |
| TYPED-14 | Surrender | `typed-designation::SURRENDER` | AuthorityLink | independent admission and execution per version/profile |
| TYPED-15 | CapabilityActive | `typed-designation::CAPABILITY_ACTIVE` | QueryLink | independent admission and execution per version/profile |
| TYPED-16 | Send | `typed-temporal::SEND` | Link | independent admission and execution per version/profile |
| TYPED-17 | TryReceive | `typed-temporal::TRY_RECEIVE` | Link | independent admission and execution per version/profile |
| TYPED-18 | Receive | `typed-temporal::RECEIVE` | Link | independent admission and execution per version/profile |
| TYPED-19 | SharedRead | `typed-temporal::SHARED_READ` | Link | independent admission and execution per version/profile |
| TYPED-20 | SharedWrite | `typed-temporal::SHARED_WRITE` | Link | independent admission and execution per version/profile |
| TYPED-21 | SharedAdd | `typed-temporal::SHARED_ADD` | Link | independent admission and execution per version/profile |
| TYPED-22 | SharedCompareExchange | `typed-temporal::SHARED_CAS` | Link | independent admission and execution per version/profile |
| TYPED-23 | SharedDesignate | `typed-temporal::SHARED_DESIGNATE` | Link | independent admission and execution per version/profile |
| TYPED-24 | SendDesignation | `typed-temporal::SEND_DESIGNATION` | Link | independent admission and execution per version/profile |
| TYPED-25 | ReceiveDesignation | `typed-temporal::RECEIVE_DESIGNATION` | Link | independent admission and execution per version/profile |
| TYPED-26 | RetireDesignation | `typed-temporal::RETIRE_DESIGNATION` | Link | independent admission and execution per version/profile |
| TYPED-27 | CreateDesignation | `typed-temporal::CREATE_DESIGNATION` | Link | independent admission and execution per version/profile |
| TYPED-28 | SendComponent | `typed-temporal::SEND_COMPONENT` | Link | independent admission and execution per version/profile |
| TYPED-29 | ReceiveComponent | `typed-temporal::RECEIVE_COMPONENT` | Link | independent admission and execution per version/profile |
| TYPED-30 | SendAggregateValue | `typed-temporal::SEND_AGGREGATE_VALUE` | Link | independent admission and execution per version/profile |
| TYPED-31 | ReceiveAggregateValue | `typed-temporal::RECEIVE_AGGREGATE_VALUE` | Link | independent admission and execution per version/profile |

## D. Operand-form conformance — priority audit

**Do not conflate source inline operands with the managed hybrid inline operand stack.** `ManagedInlineOperandStack` is an experimental backing optimization, not a language syntax. The current arithmetic/bitwise/comparison factories validate zero raw operands (e.g. ADD). The passing `OpcodeTests.OperandlessInstructionsRejectExtraOperands` proves some raw factory rejection; it does not decide which inline source forms should be accepted and lowered into pushes/evaluation plus the same operation. The language contract must explicitly settle each form, preserving existing admitted features and user intent. A raw instruction may correctly reject surplus encoded operands while its source sugar is supported. Never invent a new wire opcode just to implement source sugar.

For every operation/operand signature generate cases for stack-only, literal inline, contextual designation, evaluated value, nested expressions/calls, mixed stack/inline, destination place, and typed immediate as applicable. Legal forms must have equivalent lowering and paired execution, illegal forms explicit normative reason and both admission/semantic denial. "Not applicable" requires a documented signature, not convenience. In particular do not mark direct mnemonic-inline syntax supported simply because infix expressions lower to the same arithmetic operation.

| ID | Form / capability | Existing evidence | Required follow-up |
|---|---|---|---|
| OPFORM-01 | Stack-only unary and binary | `OpcodeTests.ArithmeticExecutes` (19) | Per-op/type stack prefix, result and faults |
| OPFORM-02 | Raw operandless opcode with unexpected encoded operands | `OpcodeTests.OperandlessInstructionsRejectExtraOperands` (33) | Each opcode and independent wire verifier; separate source sugar |
| OPFORM-03 | Source mnemonic with one inline literal operand | — | Audit frontend support and signature; paired source-to-runtime fixture |
| OPFORM-04 | Source mnemonic with two inline literals | — | Audit accepted syntax and lowering; paired fixture |
| OPFORM-05 | Source mnemonic with mixed stack/inline operands | — | Determine arity/order, consume only intended stack values |
| OPFORM-06 | Source mnemonic with bare designation operand | — | Identity vs explicit evaluation; no implicit pointer reinterpretation |
| OPFORM-07 | Source mnemonic with evaluated @operand | — | Typed value, lifetime and access |
| OPFORM-08 | Source mnemonic with nested inline expression | — | Evaluation order, single evaluation and stack prefix |
| OPFORM-09 | Source mnemonic with inline function call | — | Call effects, fuel, faults and return |
| OPFORM-10 | Source mnemonic with destination/write target | — | Exact target, assignment and authority; signature-dependent |
| OPFORM-11 | Infix expression of literals/values | `ControlFlowTests.ScalarValueAndMutationExpressions` (14) | Per-operator source/typed/runtime matrix |
| OPFORM-12 | Prefix and postfix mutation | `TypedSourceLoweringTests.SourceAndTypedOracleAgree` (12) | Old/new value, one write, denied mutation |
| OPFORM-13 | PUSH literal full-width immediate | `OpcodeTests.PushPreservesFullWidthAndWireByteOrder` (1) | Every admitted scalar type and encoding |
| OPFORM-14 | PUSH parenthesized expression | `ControlFlowTests.ScalarValueAndMutationExpressions` (14) | Source-to-both runtime |
| OPFORM-15 | PUSH call expression | `ControlFlowTests.CallArgumentsEvaluateLeftToRightAndUseExistingAbi` (1) | Source-to-both runtime |
| OPFORM-16 | POP, DROP, PICK, ROLL immediate index | `OpcodeTests.IndexedOperationsExecute` (5) | All indices, bounds and protected floor |
| OPFORM-17 | Extended 16-bit stack operands | `OpcodeTests.ExtendedWireEncodingAndMaximumIndexAreAccepted` (1) | Both typed profiles, exact extension identity |
| OPFORM-18 | LOAD/STORE stack vs named source operands | `OpcodeTests.MemoryRoundTripUsesAddressThenValueAndConsumesStoreOperands` (1) | Separate legacy address form from typed designation semantics |
| OPFORM-19 | CALL typed args and explicit RETURN expression | `ControlFlowTests.CallArgumentsEvaluateLeftToRightAndUseExistingAbi` (1) | Direct/indirect and cross-residence ABI |
| OPFORM-20 | FNADDR/CALLI identity and invocation | — | Audit core assignment vs each typed runtime admission |
| OPFORM-21 | IF/WHILE stack predicate vs inline expression | `ControlFlowTests.ScalarConditionExpressions` (13) | Both forms; skipped effects |
| OPFORM-22 | SWITCH stack vs inline selector | `ControlFlowTests.SwitchSelectorExpressionDoesNotConsumeExistingStackPrefix` (1) | Selector once, prefix and branch |
| OPFORM-23 | BLOCK type-list/mode operands | `TypedSourceLoweringTests.BlockContractConvertsAndProtectsPrefix` (1) | Mode 0/1/2 and exact shape |
| OPFORM-24 | BREAK/CONTINUE optional depth target | `ControlFlowTests.RejectsInvalidControlTargetsAndStackPaths` (7) | Default and explicit depth, cleanup |
| OPFORM-25 | Aggregate PACK/PROJECT/SELECT index operands | `TypedSourceLoweringTests.InvalidAggregateSourceIsRejected` (4) | Static/dynamic and type/path distinctions |
| OPFORM-26 | Common media transport/creation/retirement operands | — | Exact domain, identity, quota, pipe and effect |
| OPFORM-27 | Authority named operands and capability metadata | `AuthorityExpressionSyntaxTests.MalformedAuthorityOperandsFailClosed` (5) | Typed release, attenuation, no confused grammar |
| OPFORM-28 | Managed inline stack backing (separate optimization) | `PortableTypedReferenceTests.InlineOperandStackPreservesMixedBindingCallAndScalarReplay` (3) | Do not use as proof of mnemonic inline syntax |

### D1. Per-scalar-opcode semantic/operand matrix

Rows below deliberately enumerate each of the 28 scalar core opcodes rather than treating arithmetic as one feature. The raw operand arity and typed rule are taken from the inspected scalar factory/RuntimeOperandTypes; explicit inline mnemonic syntax is **audit** for every row, irrespective of operator-expression support. Test the stack/inline matrix per operation, all admitted types, and positive and negative outcomes. Column D remains open until actual paired entry evidence is recorded, not just legacy x64 tests.

| ID | Opcode | Stack arity | Inline mnemonic | Main semantic checks |
|---|---|---:|---|---|
| SEM-CORE-20 | ADD | 2 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-21 | SUB | 2 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-22 | MUL | 2 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-23 | DIV | 2 | audit | zero divisor, signed overflow where applicable, remainder sign and width; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-24 | MOD | 2 | audit | zero divisor, signed overflow where applicable, remainder sign and width; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-25 | INC | 1 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-26 | DEC | 1 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-27 | NEG | 1 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-28 | ABS | 1 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-29 | UDIV | 2 | audit | zero divisor, signed overflow where applicable, remainder sign and width; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-2A | UMOD | 2 | audit | zero divisor, signed overflow where applicable, remainder sign and width; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-30 | AND | 2 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-31 | OR | 2 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-32 | XOR | 2 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-33 | NOT | 1 | audit | exact-width result, wrapping/checked context, no implicit conversion; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-34 | SHL | 2 | audit | shift count bounds/masking policy, sign vs zero extension, width; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-35 | SHR | 2 | audit | shift count bounds/masking policy, sign vs zero extension, width; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-36 | LSHR | 2 | audit | shift count bounds/masking policy, sign vs zero extension, width; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-40 | EQ | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-41 | NEQ | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-42 | LT | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-43 | LE | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-44 | GT | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-45 | GE | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-46 | ULT | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-47 | ULE | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-48 | UGT | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |
| SEM-CORE-49 | UGE | 2 | audit | canonical bool, signed/unsigned ordering; identity equality distinct; type mismatch, underflow, protected prefix, fuel and effects |

### D2. Scalar mnemonic inline source contract — implementation increment

For scalar core opcodes, the explicit source syntax is now:

- Zero explicit operands: unchanged stack instruction.
- Unary: one inline expression.
- Binary: one inline expression is the right operand, with the left already on the stack; two inline expressions are separated by a comma.
- Explicit expressions are evaluated once, left to right, using the existing scalar expression grammar, followed by the original stack opcode. No new immediate wire encoding or implicit destination mutation.
- Bare designations are not implicitly converted to scalar values; typed operand admission requires explicit evaluation. Operand lists with excess arity, missing operands, missing commas or malformed expressions reject.

Examples: `add 20, 22;`, `push 50; sub 8;`, `neg -42;`, `add @x, (@y * 2);`. Raw opcode constructors continue to reject surplus wire operands. AST source rows expand consistently with operations to avoid shifting later statement attribution.

The manifest generates 51 individually named literal and mixed cases for the indexed DirectOnly int64 profile, plus explicit nested-expression, mutation-order, malformed operand, fault and typed designation fixtures. This increment is pending exact-head CI; OPFORM-03–10 remain audit candidates until each scoped contract is verified. Nested calls, nominal authority, other typed widths and actual typed-resident/temporal differential paths remain separate work. See [CONFORMANCE.md](CONFORMANCE.md).

### D3. Typed width matrix and disposition audit

The ordinary .NET and autonomous UBC workflows at b6912546 all passed the prior inline increment. There are 224 candidate IDs; ten combinations are arity-inapplicable (unary instructions with two explicit operands or a consumed stack+inline pair), and 214 remain open. One inline literal for a binary operation is the mixed form, not a unary operation. The 282 typed cases (ten admitted integer/character types × 28, plus Bool EQ/NEQ) are mandatory CI evidence, not automatically closed candidate contracts. Test result types and canonical return boundaries under the current 64-bit intermediate cell model. Int128/UInt128/Half/Float32/Float64/Float128 remain unresolved, not reserved or excluded from the ultimate language. The additional authority-list syntax case separates named delegation commas from actual operand delimiters; successful parsing is not proof of authority admission or execution. No new permission or implicit declassification is allowed.

## E. Required cross-product and anti-regression gate

1. Build a machine-readable manifest from grammar, source factory, parser productions, registry, typed catalogue, raw verifier and both runtime dispatch tables. Fail CI on an unclassified token, opcode, operand signature, type/profile combination or changed semantic form. Keep explicit reserved and out-of-scope dispositions separate; require spec ownership for each.
2. Generate fixtures from **operation × source form × type × profile**, not an unbounded Cartesian explosion: define legal combinations with signature rules, then use boundary and pairwise coverage plus explicit high-risk cases. Cover each unary/binary operation, each literal radix/suffix, signed/unsigned widths, designation vs evaluated value, stack and inline mixtures, nested calls, assignment/side effects, invalid arity, malformed wire, resource bounds, checked traps and protected BLOCK prefix.
3. For each admitted source form assert exact AST and lowering, deterministic canonical UBCM bytes/roundtrip, independent admission of identical bytes, .NET and autonomous UBC result/fault, fuel and committed trace equivalence. Exercise serial, parallel, materialized and optimized/paged paths where admitted. Test rejected forms at the correct layer and ensure no committed effects. For a syntax-only contract record that explicitly; do not require a separate native parser unless the architecture specifies one.
4. Feed the manifest into documentation/specification generation: token/production, formal operand signature, precedence, typing, exact stack effect, authority and lifetime, fault behavior, causal effect, canonical encoding/version, valid/invalid examples, and implementation evidence. Freeze nothing until discrepancies are resolved; do not equate the current parser with the final specification.
5. Link every language-level gap to the runtime PAR atom and schema contract. Ensure the final gate fails on a required missing or skipped test; test names in this Markdown are audit evidence only, not an enforceable test gate yet.

### Current findings requiring decisions or additional implementation evidence

- Highlighted-but-reserved words and operators are now enumerated individually; decide future normative disposition rather than silently implementing them or treating them as supported.
- The grammar highlights floating-point literal forms and the type enum defines 128-bit and floating types; the inspected typed scalar arithmetic contract is integer-focused. Audit exactly which profiles admit each type/literal; do not call these missing by default until the shared required scope is established.
- The lexical coverage tests currently establish source factory resolution and semantic compilation for highlighted operators, not source-to-both-runtime conformance for every operand form.
- Raw arithmetic factories remain operandless; the source-only inline lowering increment above implements a shared scalar operand-list grammar. Exact-head test evidence and the remaining per-type/profile/signature matrix are still required; do not mark OPFORM-03–10 generally complete.
- Explicit source syntax for authority, recursive designations and aggregate nominal types can exist without executable admission in a profile. Maintain independent axes.
- Native runtime-only and managed-only mechanisms must be inventoried in both directions. No feature is removed or deemed optional by this document.

