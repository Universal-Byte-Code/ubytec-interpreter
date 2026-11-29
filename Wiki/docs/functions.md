# Functions, variables and remaining work

The executable subset now supports complete module source files with integer
functions, fixed local frames, direct calls and integer/void returns. The
[answer example](../../examples/answer.ubc) initializes a counter, increments it,
passes it to Twice, and returns 42.

## Commands

    dotnet run --project Ubytec/Ubytec.csproj -- examples/answer.ubc -o answer.nasm
    nasm -f elf64 answer.nasm -o answer.o
    ld -o answer answer.o

The generated executable targets Linux x86-64. Main has no arguments; its integer
return becomes the process exit status (Linux exposes its low eight bits).
A void Main exits with zero. The compiler itself also runs on Windows.

The CLI defaults to the bundled TextMate grammar, copied from the organization's
[vscode-ubytec grammar](https://github.com/Universal-Byte-Code/vscode-ubytec/blob/master/syntaxes/ubytec.tmLanguage.json).
Pass --grammar to supply another local JSON grammar, --json to export the parsed
module, or --help for usage. Invalid source produces a nonzero compiler exit
status before a NASM file is written.

## Instruction forms

    push 20
    load counter
    push 1
    add
    store counter
    load counter
    call Twice
    return

CALL is assigned primary opcode 0x60 in this interpreter. It resolves its target
by name in the enclosing function/local context/module. Arguments are pushed in
declaration order; the caller removes them after the call. A non-void result is
pushed back onto the evaluation stack.

LOAD/STORE retain their 0x50/0x51 raw-address forms. With a symbol name they address
the current function's argument or local binding instead. The @ prefix is not permitted. This symbolic form is carried by the instruction's JSON VariableName;
CALL carries FunctionName. These forms do not define a new binary symbol-table
wire format.

RETURN retains opcode 0x09. Without a type operand it uses the function's declared
result type; an explicit return t_int64 must match it. Non-void functions require
a RETURN on all paths supported by the structural return checker. Void functions
may fall through.

## Designations and evaluation

A symbol names an entity, not its storage address. Member and index selectors
compose a designation: `buffer.items[2]` designates a component of a binding.
The unary `@` operator requests evaluation of the complete selected path:
`@buffer.items[2]` reads that component's value. Evaluation does not imply
conversion to an address or to an eight-byte integer. The parser represents
evaluation as its own node, including grouped and repeated evaluation
(`@(x.items[2])`, `@@ref`). Selectors bind before evaluation, so
`@x.items[2]` means `@(x.items[2])`. Repeated evaluation requires a
designation-valued intermediate; the scalar backend rejects it rather than
silently treating an integer as a reference. The currently executable
expression subset produces integer cells; a bare designation is not implicitly
read as an integer and aggregate values are not yet executable as a whole.

Assignment and increment/decrement consume a writable designation:
`x = 42`, `x++`, `++x`. A scalar-valued target such as `@x = 42` is invalid when x contains an integer.
A designation-valued target, such as `@ref = 42` when ref contains a writable
reference, is valid in the reference semantics, not yet in the scalar backend.
An assignment produces the stored value; postfix mutation produces the preceding
value. Named LOAD/STORE currently lower direct designations only. The reference
semantics consume a designation-valued expression, including `load @ref` if
ref evaluates to a designation. Equality dispatches by result category, not
syntax; `x == @ref` compares identities when ref contains a designation.

Equality distinguishes two contracts: `a == b` compares entity identity,
while `@a == @b` compares evaluated values. Inequality is their respective
negation. Mixing designation-valued and ordinary-valued operands in one comparison is invalid.
Identity comparison is executable for owned scalar bindings and, internally
in the native backend, their fixed inline aggregate counterparts and components.
The identity key is an owned root in the current activation plus its logical
component path. Lowering can use a preorder ordinal in the composition tree;
this is not a byte offset, address, or globally persistent identity. Both
designations' index expressions execute left to right with the same bounds
checks used by storage access, even when the roots differ. The portable runtime identity coordinator can resolve an owned scalar binding
identity as (session, context, activation, binding index), using verified
function metadata and live invocation membership. Recursion, return, abort,
context retirement and fresh sessions cannot cause identity reuse. This is
observation metadata, not memory authority or an executable reference value.
First-class aliases, reference transfer and aggregate identity in the portable
execution format still require a separate contract.

## Frame and value model

Every argument and local slot occupies eight bytes. The last argument is at
RBP + 16; earlier arguments occupy subsequent cells. Locals have stable negative
RBP offsets, separate from evaluation values. CLEAR restores the evaluation stack
to the end of the local frame, preserving locals.

Named loads extend the declared integer width with its signedness. Integer return
values are narrowed and extended to their declared width; boolean returns become
0 or 1. Arithmetic still uses untyped 64-bit integer cells.

The callee preserves RBP and restores RSP in one shared epilogue. RETURN inside
a nested IF jumps there, rather than returning with live locals or temporaries.
The caller cleans argument cells. This is Ubytec's internal stack ABI. Experimental
Linux System V host adapters and protected typed module imports are available;
unrestricted external C calls and a Windows native backend remain pending.

Local-context variables initialize on function entry. Inline t_int64 variable
declarations initialize when reached. Their slots are preallocated for the whole
function; shadowing/duplicate frame names are rejected. Constants and readonly
locals reject STORE.

## Validation coverage and limits

Tests cover source tokenization and parsing, argument order, nested calls,
mutable locals and arguments, signed/unsigned narrow loads and returns, void
returns, both IF branches, early returns, frame restoration, JSON instruction
round trips, and the complete answer program.

The compiler checks evaluation stack depth across straight-line code, BLOCK,
IF/ELSE, LOOP/WHILE and SWITCH/BRANCH paths, including CALL arguments,
RETURN results, back edges and BREAK/CONTINUE targets. See
[Structured control flow](control-flow.md) for precise behavior and limitations.
Raw memory addresses still require caller-managed validity.

## More opcodes to design and implement

The original map's data instructions are implemented. More instructions are
needed to expand the language, but grammar keywords alone are not a binary
opcode specification.

- Conversions and typed arithmetic: explicit casts, floating-point operations and
  128-bit values. Unsigned division/remainder, logical right shifts and unsigned
  ordered comparisons are implemented explicitly; see [opcodes](opcodes.md).
- Memory and host services: OS-backed allocation and further indexed-address abstractions.
  Bounded ArenaAlloc/ArenaResize/ArenaFree and memcpy/memmove/memset are implemented
  as Ubytec library functions. The arena uses caller-owned backing, not OS allocation.
  Raw typed loads/stores are available; memory validity remains caller-managed.
- Calls: unrestricted external calls remain pending. Local FNADDR/CALLI callbacks
  are implemented; see [lists and callback contracts](../../corpus/libft/LISTS.md). Protected typed imports
  and supervisor-controlled host services already exist as Linux prototypes.
- Runtime services: exceptions and direct system calls remain pending. Experimental
  HostRead/HostWrite use explicit supervisor resource grants on Linux; see the
  [complete text application](../../corpus/libft/TEXT.md).

Threading, SIMD/vector instruction families, audio and other specialized keywords in the grammar are
future families. Their operands, semantics and byte assignments must be defined
and aligned with the separate AST schema and editor before treating them as
supported instructions.

Compatible terminal CALL/RETURN pairs can opt in to frame reuse with --tail-calls. See [recursion](recursion.md) for the unsafe frame-lifetime contract, limitations and explicit pending-state stack example.

## Experimental isolated module calls

The Linux library compiler option --module-calls exposes the six-cell ModuleInvoke host import through CALL. Its supervisor selects callable permissions and validates requests; the source import alone grants nothing. See [source contract and executed checks](../../prototypes/isolation/PROGRAM.md).

Source declarations now resolve public exports across multiple isolated modules, with individual host grants. See [contracts and examples](../../prototypes/isolation/CONTRACTS.md).

Source-declared typed imports can pass Int64/UInt64 values and two independent region loans through CALL. A loan consumes an address/length pair in the caller and becomes a protected pointer in the receiver. See [typed contracts, permissions and measurements](../../prototypes/isolation/LOANS.md).

## Experimental frame registers

`--frame-registers` keeps write-through copies of eligible 64-bit frame values across loops in leaf functions. Calls, raw writes and unknown effects retain the original backend. Stack layout and memory writes are preserved. See [conditions, validation and measurements](../../corpus/libft/FRAME-REGISTERS.md).

### Reference expression typing

The managed reference semantics use a recursive semantic type: an ordinary
resolved UType, or a designation of another semantic type. Evaluation removes
one designation layer; assignment requires a designation target and compatible
content. Designation target types are invariant, even where ordinary values
admit conversions. Identity equality can compare different target types.
Type resolution may run before evaluation to reject malformed expressions
without executing calls or mutating bindings. The type describes content,
not lifetime or authority. No source type spelling, ABI or binary reference
encoding has been assigned yet.

Managed reference storage admits explicitly declared typed entities in an
identity domain supplied by the runtime. It enforces one-time initialization,
readonly storage, exact stored operand types, liveness and the current
execution environment's read/write authorization. Copying a designation
never confers access; a stored stale designation cannot be dereferenced.
This managed storage is not a UBCM admission profile and does not yet
participate in portable or native instruction execution.

### Declaration spelling (reference frontend)

The provisional type constructor is the suffix `&`: `t_int64&` denotes a
stored designation of an Int64 entity and `t_int64&&` a stored designation
of an entity containing such a designation. `[t_int64]&` designates an array,
not an array of designations. The declaration descriptor preserves all outer
layers and maps them to recursive `EntityType` constructors. Declaration
parsing does not make these types executable: the current source compiler,
cell backend and indexed wire type encoder reject unsupported designation
types explicitly. No primitive code or wire flag has been assigned.

### Managed source reference profile

The internal `ManagedReferenceProgram` compiles complete UBC source through
the shared declaration parser, frame binding layout and recursive expression
type checker. It admits straight-line functions, Int64/Bool and their outer
designation layers, explicit initializers, assignments, expression calls and
returns. It validates every function before running, uses fresh invocation
identities, and bounds call depth and instruction fuel. Passing a designation
as an argument lends the caller's existing rights to that exact target for the
call; no transitive or returned authority is granted. Returning a designation
of the current activation is rejected. This is a conservative managed profile,
not the final cross-process authority model or an executable UBCM extension.

The managed profile also admits named and computed `LOAD`/`STORE` designation
operands, expression `PUSH` and stack-return. The typed evaluation stack can
contain either ordinary values or designations. `load @ref` evaluates `ref`
then loads the designated entity; `load @x` is ill-typed when x contains an
ordinary integer. Raw address operands remain excluded. The older executable
backends reject computed memory operands before lowering or encoding.

Managed integer expressions share the temporal scalar interpreter's binary
cell arithmetic and the native source emitter's operator-to-opcode mapping.
The managed profile supports Int64/UInt64 arithmetic, comparisons, shifts,
power, short-circuit logic and pre/post mutation of computed designations.
Mixed integer types remain explicitly rejected in this profile. The remaining
scalar widths, conversions, raw memory and structured flow are not yet admitted.

The managed profile resolves IF/ELSE/END, expression WHILE, LOOP and unlabeled
BREAK/CONTINUE into local control edges from the existing source AST. Admission
propagates exact semantic stack types over reachable edges, rejecting mismatched
joins, loop transfers, nonordinary predicates and reachable fallthrough. Control
and back edges consume execution fuel. Declarations within control scopes remain
excluded until their repeated-initialization and identity lifetime contract is
specified. Explicit typed blocks, labeled transfers and stack WHILE remain
outside this profile.

### Dynamic scope instances

Every entry into a managed lexical control region creates a fresh scope ordinal.
Its bindings are declared in that instance and initialized at their declaration
statements; ordinary exits, loop back edges, BREAK, CONTINUE, RETURN and faults
retire the exited instances. An identity contains activation, scope instance and
binding index. A surviving designation does not keep the referent alive and
cannot access retired storage. Visibility requires the owning lexical region and
an earlier declaration. The managed frontend still requires unique binding names
within a function; shadowing and portable/native scope lifetime lowering are not
yet admitted. Existing cell backends retain their previous activation model.

### Temporal integration of the managed source profile

The managed source runner now registers its admitted plans with the temporal
coordinator's identity domain (distinct from verified binary admission). All
activation and scope transitions and source statement admissions use the same
coordinator rounds, semantic ledger, logical clocks and event namespace as
portable scalar execution. Source statement events identify source plan positions,
not verified UBCM instruction boundaries or successful completion. Scope identities
are allocated by the shared coordinator and retired in LIFO order. The source
bridge currently admits exactly one context; expression evaluation remains
synchronous between boundaries. A resumable typed execution core, binary encoding,
parallel preparation and cross-context effects remain to be unified.

Expression evaluation now has an explicit continuation with an operand stack,
pending operations and a call request/result boundary. The synchronous adapter
uses the same continuation; no expression evaluation semantics are duplicated.

Managed source invocation now uses an explicit stack of activation frames.
Each frame holds its statement position, evaluation stack, pending expression
continuation and result consumer. A call suspends that frame; a callee return
resumes the pending expression without replaying earlier operands or preparing
a mutation destination again. All exits unwind scope and activation lifetimes.
The driver is still synchronous and single-context; continuations do not yet
constitute portable instructions or independently scheduled quantum steps.

Source execution is now a serial commit participant in the temporal frontier.
Each live context contributes exactly one boundary per round: activation,
scope transition, statement admission, bounded expression continuation,
fault or termination. The source driver does not invoke nested coordinator
rounds. Each context has independent private storage and a fuel budget charged
per normal turn; fault cleanup uses reserved capacity and proceeds in LIFO
order without stopping another context. Parallel preparation currently prepares
only turn keys, not speculative source expression effects. Source and verified
scalar instruction execution still have distinct instruction representations.

The internal `CoreInstruction` vocabulary and generic transition kernel are
shared by source and verified portable plans for ordinary push, binding
load/store/initialization, local control edges and stack manipulation. Source
expressions supply operands after their continuation completes; binary plans
supply decoded immediates and binding indices. Stack permutations operate on
whole operands, and the source verifier applies them to semantic types using
the same kernel. Portable checked conversions, switch dispatch, callable slots,
raw word extraction, and activation boundaries retain their specialized
admitted contracts. No wire representation of designations is assigned here.

Both managed execution profiles now use `RuntimeFrame<TPlan, TOperand>` for
the program counter, evaluation stack and activation identity, and
`RuntimeActivations<TFrame>` for ordered invocation entry, caller suspension,
return-result delivery and abort unwinding. Source continuations and portable
speculative snapshots retain their specialized state. The shared activation
stack is mutated only in commit; portable preparation does not publish or
allocate dynamic identities. This is not yet shared binding storage.

`RuntimeBindingSlot<T>` supplies shared initialized/empty operand storage.
The portable scalar adapter clones its slot array during preparation; the
source adapter wraps slots with semantic types, liveness and rights checks.
Existing portable scalar assignment and reinitialization rules are preserved;
identity-aware storage policy and operand representation are not yet unified.

Both managed profiles now carry the same `EntityOperand<PortableScopedBindingInstanceId,
RuntimeCellValue>` in evaluation stacks and binding slots. Legacy verified cell
immediates and arithmetic results use an explicit Default (untyped wire cell)
marker; binding and conversion boundaries retain their declared scalar types.
The portable scalar adapter extracts bits only from ordinary operands and
rejects designations rather than treating identities as integers. The verified
wire format and public numeric result/trace contracts remain unchanged. This
migration does not admit reference instructions or types into UBCM.

Portable calls, returns and completed context results retain the common operand
representation until the public scalar trace/result projection. Checked and
unchecked scalar canonicalization are explicit ordinary-operand operations;
failed checked conversions preserve the input operand, and designation-to-cell
conversion remains inadmissible.
