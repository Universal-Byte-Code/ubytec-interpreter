# Structured control flow: verified scalar core

Ubytec is a common intermediate representation and execution format. These
checks establish the behavior of its existing structured opcodes in the current
integer-cell backend; they do not establish completeness of every declared type,
extension family, architecture or module-linking feature.

## Loop and condition behavior

- LOOP repeats its body. BREAK leaves the nearest enclosing loop or switch;
  CONTINUE restarts the nearest loop.
- WHILE with an explicit condition reevaluates that condition at its start on
  every iteration, including after CONTINUE. Named operands such as @counter
  load their current frame value, rather than their declaration initializer.
- WHILE without an explicit condition consumes a stack condition at each entry.
  Its body must produce the next condition before END or CONTINUE. BREAK exits
  with the evaluation depth after consuming the condition.
- IF without an explicit condition consumes one cell: zero is false.
  Explicit IF/WHILE conditions accept integer/boolean literals and named frame
  symbols with ==, !=, <, <=, > or >=. Relational comparisons use unsigned ordering for an explicit unsigned type
  or uniformly unsigned named numeric operands; otherwise they use signed
  ordering. Mixed signed/unsigned symbols require an explicit comparison type.
  Comparisons joined by `&&` form one ordered list of comparison fragments;
  both native and indexed portable execution short-circuit on the first false
  comparison. A leading explicit comparison type applies to all fragments.
  `||` introduces a disjunction fragment whose alternatives are conjunctions;
  `&&` binds more tightly than `||`, parentheses override precedence, and
  disjunction skips remaining alternatives after the first true alternative.
  Scalar operands support integer arithmetic (+, -, *, /, %), unary signs,
  logical negation (!), bitwise AND (&), and shifts (<<, <<<, >>, >>>).
  Conditions accept a scalar directly (zero is false). Multiplication/division
  bind before addition/subtraction, then shifts, ordered comparisons, equality,
  bitwise AND, logical AND and logical OR. Arithmetic uses existing 64-bit cell
  semantics; division/remainder and ordered comparisons infer unsignedness
  from named operands or a leading explicit type. The right shift >> is
  arithmetic, >>> logical; both left shifts use SHL.
  PUSH accepts named or grouped expressions and RETURN accepts a result expression.
  Assignment (=) writes a named binding and yields its canonical stored value;
  prefix and postfix ++/-- yield the new and old value respectively.
  Standalone mutation statements discard the result. Inline declarations
  accept an expression initializer (e.g. t_int64 result = @a * @b);
  expression-bodied functions may use => followed by a result expression.
  CALL accepts either its original stack-based callable name or a named
  callable with parenthesized arguments, evaluated left to right.
  SWITCH accepts a named or parenthesized selector expression; a bare
  numeric operand retains its existing control-label meaning.
  A local/global context introducer takes a braced group; a bare local typed
  declaration is the compact variable form. Repeated context declarations in one owner
  accumulate into the same context; duplicate member names remain invalid.
  Modules, classes, structs and records use the same grammar, and callable
  frames accept leading local contexts only. A context keyword at the start
  of a braced group denotes context membership. Explicit declaration kinds
  (global func, global field, local action, etc.) retain their modifier meaning,
  independently of modifier order. Bare local typed declarations denote frame
  variables; a global typed property is a declaration with the global modifier.
  Type spelling and declaration modifier recognition are shared by high-level
  declarations, inline VAR and legacy typed operands. Array and item
  nullability remain distinct; executable support still depends on the backend.
  ^ is right-associative
  exponentiation by squaring in the 64-bit modular cell domain (unsigned
  exponent, including 0^0 = 1). Object expression semantics remain reserved.
- BLOCK without a declared type preserves its body stack effects. A typed BLOCK
  must produce one additional result cell, or no additional cell for t_void.
  Supported scalar results are canonicalized to their declared width.

Loop back edges, CONTINUE targets, BREAK targets and branch merges are checked
for compatible evaluation depths. Invalid targets, missing conditions and
growing stacks are rejected before native execution. RETURN uses the function
epilogue, restoring the complete frame even from nested control structures.

## Switch behavior

SWITCH consumes one selector and saves it in a private function-frame slot.
BRANCH compares a case literal against that snapshot. Only the first matching
branch executes; reaching its END skips remaining cases. An optional DEFAULT
marker introduces the unmatched path, ending at the SWITCH's END.

Each BRANCH has its own END. BRANCH must be directly nested in SWITCH, before
DEFAULT. BREAK inside a branch exits the switch without modifying compiler
scope nesting. CONTINUE inside a switch within a loop targets that loop.
Nested switches have independent selector slots; calls cannot overwrite them.
Numeric switch/branch label identifiers can be targeted by BREAK.

DEFAULT outside a direct SWITCH retains its existing value opcode behavior
(pushes 1). Source jump syntax and arbitrary addresses are not added.

## Complete example and verification

[control-flow.ubc](../../examples/control-flow.ubc) increments a counter, skips
its first iteration with CONTINUE, terminates with BREAK, selects a SWITCH branch,
calls Twice, and returns 42. The result is checked by executing generated x64
instructions, rather than comparing assembly text.

The CI configuration runs the same native source tests on Windows and Linux
x64. Linux additionally assembles, links and runs both answer.ubc and
control-flow.ubc as ELF executables. A configured workflow is not evidence of a
successful remote run; these changes must be published before GitHub runs them.

Native executable startup still targets Linux x64. The Windows test harness
executes function machine code in an allocated memory region; it does not prove
that the compiler emits standalone Windows executables. ARM/RISC-V execution,
the portable binary container, cross-module linking, typed float/128-bit
arithmetic and schema interoperability remain separate milestones.

### Binding ownership and lexical lookup

Frame declarations have a shared semantic layout in argument, context-variable and body-VAR order. Native frame offsets and indexed binding indices are backend projections of that layout. `readonly local` and `local readonly` normalize identically. Lexical callable lookup searches enclosing owners nearest first; local storage belongs only to the current activation and enclosing-frame captures are rejected. These rules do not introduce new cross-module or object-member access permissions.

### Callable expressions

`Name(arg1, arg2, ...)` is a scalar expression node with a callable name and ordered argument subtrees. It evaluates arguments left-to-right and lowers to the existing direct CALL instruction, including when nested inside another call, an initializer, assignment, return, arithmetic expression or condition. A value expression requires a nonvoid scalar result and exact argument count. Short-circuit conditions skip unreachable calls. `call Name` remains the stack ABI form; `call Name(...)` shares the expression argument parser and may call void functions. No wire instruction is added.

### Scalar literals

Integer spellings are decoded by one source-literal contract: decimal, hexadecimal (`0x`/`0X`), binary (`0b`/`0B`), and underscores between digit groups. `U` and `UL`/`LU` explicitly select unsigned 64-bit intent; `L` selects signed 64-bit intent. Unsuffixed magnitudes retain the existing cell and operand conventions. Expressions use explicit suffixes for signedness inference; declarations still canonicalize to their declared type. Character literals support one UTF-16 code unit and common single-character escapes. Floating-point arithmetic and nullable/aggregate literal semantics remain separate work. No new wire encoding is introduced.

### Lexical coverage contract

`SourceLexicalCoverageTests` checks the embedded TextMate grammar against the actual source opcode registry and requires each operator to have either a compiling scalar sample or an explicit reservation. Source highlighting is not a claim of executable support. The three process relation operators (`<->`, `<-<`, `>->`) are executable in the closed typed process-source profile; they are not scalar expressions. The five reserved operators are optional access (`?.`), coalescing (`??`), spread (`..`), structural serialization (`~~`, proposed) and hashing (`#`). The 83 reserved instruction words are not allocated opcodes merely because the lexer recognizes them. Backend admission remains profile-specific.

### Typed process relationships (initial source profile)

```ubytec
process A = Producer
process B = Consumer
A >-> B : t_uint64
module (name:"processes",version:"0.1",author:"Ubytec")
{
    func Producer() -> t_uint64
    {
        call send_B(73UL)
        return 0UL
    }
    func Consumer() -> t_uint64
    {
        return receive_A()
    }
}
```

The pre-module typed topology grammar separates process instances from callable functions. Declaration order establishes batch peer slots; different process names can instantiate the same function. A >-> B declares A-to-B, A <-< B declares B-to-A, and A <-> B declares two directional edges. These operators declare relations, never move a value. Compiler-owned send_NAME and receive_NAME signatures use normal call/type admission, then lower to SEND and blocking RECEIVE (not runtime function calls). The compiler checks all reachable call graphs against each process instance's declared edges. Runtime grants are still independently checked. The host explicitly runs the compiled batch using PortableTypedProcessSource.Run. Current profile: one closed module, public scalar relations, no external imports/exports or common-medium source type syntax. Topology is embedded in the v13 typed executable, independently verified from its code. Compile with `ubytec --compile-processes source.ubc -o batch.ubcm`; execute with `ubytec --run-processes batch.ubcm [--parallel]`. Ordinary module linking and serial execution reject the closed batch profile. Fully general pipe operands and designation relation source syntax remain pending.

Scalar pipe contracts admit the same ordinary primitive set as the scalar executable signature profile (Bool, Char8/16, Byte/SByte, signed and unsigned 16/32/64-bit integers). Each directed edge and SEND/RECEIVE/TRY_RECEIVE instruction carries the exact primitive; no implicit conversion or contextual designation transport. A peer with heterogeneous incoming or outgoing payloads uses type-suffixed operations (e.g. send_B_int64, receive_A_bool); homogeneous peers retain the short spelling. This naming is a provisional source frontend convention, not a new ISA. Values are canonicalized at the communication boundary. One contract per directed pair. Common-medium declaration syntax and general payloads are pending.

#### Common medium declarations (initial closed batch profile)

```ubytec
process A = First
process B = Second
medium M
shared M.Counter : t_uint64 = 10UL
grant A M.Counter atomic
grant B M.Counter atomic
module (name:"medium",version:"0.1",author:"Ubytec")
{
    func First() -> t_uint64 => add_M_Counter(2UL);
    func Second() -> t_uint64 => add_M_Counter(3UL);
}
```

A medium declares fresh public UInt64 individuals and grants per process; identity, read, write, readwrite and atomic are distinct access choices (atomic grants read/write/atomic). Compiler-owned read_M_Counter, write_M_Counter, add_M_Counter and cas_M_Counter lower to existing ordered shared operations. The binary checks each reachable direct shared access against the corresponding process grant. The initial source profile uses one named batch medium and resource-name-derived local slots; arbitrary endpoint-local slots and domain binder mappings are representable in the executable. Designation channels and medium designations can be represented in v14 binary topology; the general source type syntax for domain-indexed designation operands and pipes is still pending. No new runtime identity is derived from a numeric guest value.

#### Domain-indexed source designations

The provisional type spelling `t_uint64&[M]` denotes a designation in the nominal common-medium domain M; unqualified `&` retains contextual meaning. Constructors follow the base type from inner to outer (e.g. `t_uint64&[M]&` is a local designation of a common-medium designator). The declaration AST, frame binding layout, semantic identity and recursive portable descriptor retain every layer. In the closed process frontend, `M.Counter` obtains the actual admitted shared designation, which can be stored in an ordinary local binding and used with existing evaluation and assignment operators: `t_uint64&[M] d M.Counter`, `@d = 73UL`, `return @@d`. Qualified medium selection is resolved by the source semantic environment and lowered directly to SHARED_DESIGNATE, not a runtime call. A matching type does not imply resolution or read/write rights. Ordinary source execution is not admitted for common-medium declarations. Shared designations across callable signatures and source designation-pipe relations remain pending; the UBCM v14 binary profile already supports the latter.

#### Designation pipe source contracts

The three process relation operators also accept an explicit single common-medium payload, for example `A >-> B : t_uint64&[M]`. Both endpoints must have admitted resolution grants for the named medium; the runtime limits delivery to their intersection of resoluble individuals. The source frontend currently binds the same named domain at each endpoint (v14 binary permits distinct nominal binders). Use `call send_B(@d)` for a local binding containing a medium designator and `t_uint64&[M] d receive_A()` at the receiver. These are compiler-owned typed signatures lowered directly to SEND_DESIGNATION and RECEIVE_DESIGNATION; no authority loan or ordinary invocation crosses the pipe. A bare contextual `&`, another medium, or a scalar relation cannot carry the designation. In the closed one-medium profile mixed endpoint types use the existing typed suffix convention, with `_uint64_designation` for this payload. No wire bump.

#### Qualified individual selection

A declared medium is a source namespace: `M.Counter` designates the individual without reading its content; `@M.Counter` evaluates it; `M.Counter = 73UL` assigns its content. A qualified expression can be passed directly to a designation pipe (`call send_B(M.Counter)`), compared for identity or stored in a local designation binding. Lexically visible bindings shadow medium names, so ordinary member selection cannot accidentally become shared resolution. The compiler does not generate designate_M_Counter functions; it resolves the original member AST using a static declaration environment and lowers to SHARED_DESIGNATE. Resolution grants and actual read/write authority remain separate, enforced by topology and runtime respectively. Existing scalar resource intrinsics remain for atomic operations and explicit direct access. This profile retains one medium per closed batch.

#### Multiple common media (v15)

A closed batch may declare several media, each with its own namespace, resources and grants. Names such as M.X and N.X remain distinct even if their contents coincide. The source compiler assigns disjoint resource slots in medium declaration order; source relation payloads select the nominal binder of the corresponding medium. Heterogeneous endpoints use a domain-qualified suffix (e.g. send_B_uint64_designation_M). A context can resolve many media but each nominal binder resolves to exactly one admitted medium. The runtime creates a fresh independent medium witness per declaration; designation channels must connect two binders of that same witness. No access authority is implied. Aggregate limits: 128 media, 1024 individuals, 131072 grants. The old one-medium source restriction is superseded; creation/retirement remains batch-scoped.

#### Individual retirement (v16)

`grant A M.X retire` authorizes retirement but neither reading nor writing; `readwrite+retire` or `atomic+retire` combine independently declared rights. `call retire_M(M.X)` takes an ordinary domain-indexed designation operand, not a raw address. The compiler lowers it to RETIRE_DESIGNATION in the typed-temporal extension. The coordinator commits one public SharedRetire event after checking the actual live individual, instruction and authority; it never exposes the last content merely because retirement is granted. The declaration still selects the historical identity, so preexisting designations can be stored and compared; content access, repeated retirement and new sends fail. A queued designation is not silently discarded: attempted receipt consumes it and publishes MessageReceiveInvalidated with the send, retirement and optional wait dependencies, then faults. Tombstones retain identity and causal provenance without retaining the retired cell contents. Resource allocation ordinals are monotonic, with retired individuals still counting against the lifetime allocation budget. Dynamic creation and rebinding are not yet exposed.

#### Dynamic creation and resolution (v18)

A medium may start without individuals when at least one context has an explicit, bounded creation grant. For example:

```text
process A = Producer
process B = Consumer
medium M
grant A M create 2 identity
grant B M resolve read
A >-> B : t_uint64&[M] dynamic
```

`create_M(73UL)` returns a new opaque `t_uint64&[M]` at committed execution. The creator's lifetime quota is not refunded by retirement. The creator in this example has resolution but no content access; the destination may read because its independently admitted policy says so. A dynamic relation is still directional: receipt rebinds the existing identity to the receiver's domain and does not copy the content or inherit sender authority. Omit `dynamic` for the previous fixed-membership relation. Both grant tables and the relation kind are encoded in the closed v18 UBCM topology; no host-supplied replacement policy is needed. The current portable batch profile is managed, public and UInt64-only for common-medium contents. Autonomous/native support, dynamic policy changes and arbitrary aggregate referents remain outside this profile.

### Fixed aggregate process source (typed managed v20 draft)

Use `[t_int64:2]` as a fixed array payload and `shared M.Pair : [t_int64:2] = pack(12, 42)` for a static individual. `grant A M.Pair read` admits identity and read authority; `grant A M create 1 write : [t_int64:2]` admits bounded dynamic creation; `grant B M resolve read+retire : [t_int64:2]` admits independent dynamic destination authority. A relation `A >-> B : [t_int64:2]&[M] dynamic` uses the ordinary generated send/receive names; lifecycle helpers use the explicit type suffix, e.g. `create_M_int64_2` and `retire_M_int64_2`. `M.Pair` designates the static individual; `@M.Pair` evaluates its content. `project(value, 1)` selects an ordinary leaf value, not a subindividual designation. Ordinary aggregate message transport and indexed-place designations remain closed.
