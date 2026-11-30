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

### Managed execution profiles

The managed source reference admits module-level functions, ordinary integer-cell scalar values (Bool, character and signed/unsigned
8-, 16-, 32- and 64-bit integers) and explicit designation layers. It checks all
functions before execution, resolves lexical visibility, preserves operand
types and grants only the caller's existing rights to explicitly passed
designations. It rejects access to retired storage and return of an
activation-owned designation. Raw guest addresses are excluded.

UBC and verified indexed UBCM share the managed execution session, canonical
function-plan structure, lexical ownership rules, core instruction vocabulary,
operand representation, activation and scope lifecycles, prepared turns,
versioned binding updates and commit dispatcher. The source payload contains
expression continuations and typed designation operands; the wire payload
contains verified occurrences and profile-specific decoded operands.
Preparation may run in parallel; only the coordinator authorizes publication
and lifetime transitions. Source statements and wire instruction occurrences
retain their distinct provenance and fuel granularity.

Each iteration admits a fresh scope instance. A binding identity includes its
activation, scope and binding index. Leaving the scope retires its storage;
designation equality is not ordinary value equality. The source frontend still
rejects duplicate names within a function. General shadowing and aggregate
lifetime rules require a contract.

The source profile supports named and computed LOAD/STORE, expression calls
and return, typed scalar arithmetic and explicit integer scalar stack
operations, IF/ELSE, both expression and stack WHILE, LOOP, explicit TRAP,
SWITCH/BRANCH/DEFAULT and resolved BREAK/CONTINUE. Selection evaluates
once and dispatches directly to the first matching case or fallback.
Managed source also admits scalar BLOCK contracts and protects their input prefix;
source labels resolve through the same lexical target resolver as UBCM encoding.
A nonlocal transfer abandons intermediate block results and completes only
the destination contract; all exited scopes still retire in LIFO order.
Void functions terminate explicitly or by reaching the end with an empty
evaluation stack. Direct calls accept stack arguments or explicit arguments
and use the same continuation and activation machinery as expression calls.
A void result is absence of an operand; it cannot satisfy an expression.
All existing scalar cell types are admitted for source bindings, arguments,
results, and designation contents. Intermediate arithmetic stays in the
64-bit cell domain; storage and return canonicalize to the declared width.
Mixed ordinary types still require explicit conversion via BLOCK contracts;
no implicit reference conversion is admitted.
The verified scalar profile additionally implements callable slots, extended word extraction and explicit
scalar canonicalization. These are not all admitted by the source reference.
Designations are not yet encoded in the executable wire profile. Mixed
integer types and unrestricted address operations remain inadmissible in the
source reference.

See [integration backlog](integration-backlog.md) for open contracts and
coverage gaps. The UBC implementation remains the autonomous runtime target;
an optional self-contained managed runtime is also acceptable, subject to
the same semantic contracts and differential validation.

### Explicit nominal construction (managed candidate)

`new Point(12, 42)` is a distinct source expression, not a call to a function named Point. The trusted declaration environment resolves the nominal type and validates each positional scalar leaf. For the current inline struct profile, construction lowers to PACK with the exact nominal contract; initializing a binding creates its ordinary context-owned individual, whereas a temporary constructed value carries no transferable designation. No heap allocation, shared-medium authority, class lifecycle or user-defined constructor body is implied. Bare `Point(12, 42)` is exclusively a function call and fails if no such callable exists. Nested constructor arguments and named member access are separate pending extensions.

Named scalar fields in admitted inline structs use ordinary designation syntax: `p.X = 73`, `@p.X`, and `p.Inner.Number`. A constant nested field/index path lowers to SELECT_ELEMENT on the original parent contract and flattened logical leaf ordinal. No intermediate aggregate authority or copy is implied. Existing root scalar-array dynamic selection is unchanged; dynamic nested paths and designations of intermediate aggregate-valued fields are not yet admitted.

Nominal construction now takes one argument per declared field, not per flattened scalar leaf. For example, `new Outer(new Inner(12, 42), 9)` requires the exact Inner nominal value, not a structurally equivalent record, designation or scalar array. Each argument is evaluated once in source order; aggregate arguments are projected from the immutable stack snapshot using existing PICK/PROJECT/DROP operations before PACK. Plain scalar arrays are supported as field values; nominal array-valued fields still require source type admission. No new opcode or implicit loan is introduced.

Local compound fields now lower to SELECT_SUBTREE: `t_Inner& inner = p.Value`, `@inner = new Inner(73)` and `(@inner).Number = 99` preserve the original root identity. Compound arguments lend only the selected branch and their verified requirements. Ordinary snapshots such as `t_Inner copy = @p.Value` do not retain identity. Constant paths can select compound or scalar descendants; dynamic nested paths and common-medium compound selections remain outside this profile.

A struct may define one programmable initializer as `func init(t_int64 n) -> t_Point`. The external expression `new Point(21)` dispatches to that initializer, with exact ordinary argument types. Inside the owning initializer, `construct Point(@n, @n * 2)` assembles the fully initialized nominal result from declared fields. CONSTRUCT is not available from another function or another type; the default positional NEW is replaced when an initializer exists. Initializer signatures are pinned in the definition digest; executable bodies are verified separately. No partial object, implicit self designation, or new opcode is introduced. This is the inline value profile, not yet a class identity constructor or an overload set.

Accessor-free records share the inline nominal content profile with structs, including positional `record Point(t_int64 X, t_int64 Y)`, explicit NEW, optional programmable initializer, named component selection and local loans. Their definition contract has a distinct record domain tag and normalized declaration identity. This profile treats accessor-free properties as ordinary mutable inline components, rather than assuming records are immutable. Explicit accessors, access modifiers and methods other than the initializer are rejected until their own semantics are admitted. Classes are not silently represented as records or heap references.

The contextual inline class profile uses the same explicit construction and individuation rules as other nominal types. `t_Counter first = new Counter(12)` creates a contextual binding; `t_Counter second = @first` copies ordinary content into a distinct individual; `t_Counter& alias = first` preserves identity. There is no implicit reference conversion or heap allocation. Clear plain fields and optional programmable initializers are admitted, with a separate class descriptor tag. Recursive inline fields, nested declarations, accessors, methods other than the initializer, modifiers and virtual dispatch remain outside this profile.

Instance methods have an implicit contextual receiver, e.g. `func Add(t_int64 delta) -> t_int64`, invoked as `counter.Add(3)` or `(@alias).Add(3)`. The source expression `this` denotes the actual receiver designation, not the argument slot that stores it. The compiler supplies the explicit argument-zero ABI; ordinary user parameters follow it. The receiver is evaluated once as a designation, then the remaining arguments in source order. The exact nominal owner and name select an internal callable; the existing verified CALL loan protocol grants only the inferred requirements. Different nominal types may have methods with the same name. Ordinary evaluated aggregate values are not receivers. This first method profile admits expression calls with results; void method statement calls, virtual dispatch, access modifiers and common-medium receivers remain unadmitted.

Instance calls can also be standalone statements: `counter.Reset(7)` invokes a void method with no result stack cell, while `counter.Add(2)` invokes a value-returning method and discards only its actual result. The same receiver resolution, argument validation and loan protocol is used in expressions and statements; a void invocation cannot appear inside a value expression. Existing explicit stack-oriented CALL syntax retains its previous semantics.

Explicit public and internal members (fields, accessor-free properties, methods and initializers) are admitted in the closed single-module nominal profile. Default visibility is internal. Explicit member modifiers are included in the trusted nominal definition digest. A common visibility evaluator compares independently established authority, module, version and nominal owner; visibility is never dynamic storage authority. Private and protected members are deliberately rejected by executable admission until per-function owner evidence is authenticated and all ordinal-based selection, projection, construction and call paths enforce it. There is no cross-module nominal linking in this profile.

A closed nominal source caller can explicitly request a contextual loan as an immediate call argument: `Observe(lend this.Value using observeCapability)`. Lowering evaluates the designation once and records the exact caller, CALL site, callee, argument ordinal, subject type and authority name. The trusted host must independently authorize that request and select its read/write ceiling. A name in source never creates authority; unknown or unapproved requests fail admission. The ceiling applies even to unconfined arguments. The existing CALL and runtime loan bank enforce actual effects and live targets. LEND cannot be stored, returned or used as an ordinary expression, and is not supported by the native/legacy profiles. This is a static host-admitted loan authority, not yet a dynamic guest capability slot or an introspection operation.

The compact authority spelling is also admitted for a direct designation call argument: `Observe(this.Value<observeCapability>)` is equivalent to `Observe(lend this.Value using observeCapability)` in the closed nominal loan profile. The parser recognizes contiguous authority suffixes on member/index/designation expressions, preserving spaced comparison syntax. The host still resolves and authorizes the named loan. Other authority operations retain their existing profiles; this does not add dynamic capability slots. THIS is unavailable in module functions and value-returning initializers, which do not yet have a bound receiver. Explicit first-receiver syntax is no longer the method ABI convention; an owning-type parameter is an ordinary argument.

A method can explicitly expose a restricted descendant as a designation: `public func GetDesignation() -> t_int64& { return this.Value<exposeCapability> }` (body on separate lines in source). In a designation-return position the compact authority application is a return request, not a call loan or a load. Trusted host policy selects the exact permitted aggregate argument origins for that return instruction (argument zero is the implicit receiver). Every possible origin must be a selected descendant of an admitted parent loan. The existing runtime return check still requires a live canonical descendant known by the immediate caller. This operation exposes identity; it neither grants new read/write rights nor changes lifetime, confidentiality, parent visibility or inter-context resolution. A caller that already has write rights over the parent can write the exposed component. Return exposure is not a read-only capability and must not be used as one. No dynamic guest capability or cross-module derived-return ABI is introduced.

Dynamic direct member resolution is available as `member(parent, ordinal)` in the closed nominal profile. Ordinals are zero-based declaration positions, not flattened cell offsets; invisible positions are not renumbered. The parent designation and ordinal are evaluated once. Lowering emits a bounded SELECT over the visible alternatives, each followed by an independently verified SELECT_ELEMENT or SELECT_SUBTREE; unavailable or out-of-range ordinals trap. The result is a designation, not a loaded value, and all visible alternatives must have the same exact content type. A method can resolve its own restricted fields, which retain normal confinement. Mixed-type candidate sets, dynamic names, arbitrary descriptor operands, common-medium targets and dynamic invocation are not yet admitted. No new opcode, raw memory addressing or implicit authority grant is introduced.

Heterogeneous nominal declarations can be selected with an explicit compile-time content type operand, e.g. `member(p, @ordinal, t_int64)` or `member(p, @ordinal, t_Inner)`. The type operand is not evaluated and cannot be supplied by an ordinary binding or by runtime data. The candidate set is the intersection of exact content type and admitted visibility, with original declaration ordinals preserved. A wrong type or inaccessible ordinal traps, including structurally identical but nominally distinct types. With no filter, the original homogeneous rule remains. This profile admits scalar and named nominal filters; array-shaped filters and arbitrary runtime type descriptors remain unadmitted.

Dynamic nominal invocation uses `invoke(receiver, @ordinal, arguments...)`. Method ordinals are zero-based in the canonical ordinal-name order used by the nominal definition digest, excluding constructors but retaining inaccessible and incompatible positions. The receiver, ordinal and arguments are evaluated once in source order. The compiler emits a closed SELECT and direct CALL alternatives with exact receiver and argument signatures and a common exact non-void result contract. Each call independently undergoes visibility, flow, loan effect, return provenance and explicit authority request verification. An inaccessible or incompatible ordinal traps; no raw function index is exposed to source. Designation results retain their verified origin. Void and mixed-result dynamic invocation, dynamic method names and cross-module dispatch remain outside this expression profile.

The owned nominal executors accept a host-owned runtime authority bank created from an exact ownership receipt. Each explicitly admitted loan CALL or exposure RETURN is a revocable site; a revocation disables all grants at that site. The bank is receipt-scoped even if two receipts admit identical bytes. Serial execution checks before exercising the boundary, and temporal execution checks at commit rather than speculative preparation. Revocation is monotonic within a bank and affects future authorization checks only, not previously returned designations or already admitted activations. Default owned execution creates a fresh enabled bank for compatibility; the deployment host must retain and reuse its selected bank to retain revocations. Guest code cannot create or revoke this bank. This is a runtime enforcement layer, not yet guest capability slots or deterministic replay of external revocation events.

Named loan and exposure capabilities now retain a typed slot in the exact ownership receipt. In the closed nominal profile each slot is scoped by caller function and name, with one invariant operation and contextual subject contract; individual uses retain their own verified effect or origin limits. A runtime bank issues one opaque capability individual per slot. Multiple use sites in that function depend on the same individual, and revoking it invalidates every future dependent use atomically. Same-spelled names in another function and handles issued by another bank are distinct; matching fields do not manufacture identity. Guest source still exercises capabilities through the existing named authority syntax, not ordinary storage, serialization, arithmetic or parameter passing. Anonymous host grants remain site-scoped. Explicit delegation of capability individuals between activations, guest declaration syntax and replayable temporal revocation remain separate work.

A function can explicitly declare its authority contracts in its initial prelude: `capability observeCapability loan t_int64` and `capability exposeCapability expose t_Inner`. The type names the exact content of a contextual designation subject, not a scalar permission value. Loan declarations are valid only at admitted call arguments and exposure declarations only at admitted designation returns. Duplicate declarations, declarations after executable instructions, unknown types and mismatched use kinds or subject contracts are rejected. A function with explicit declarations must declare all its named authority uses; functions without declarations retain implicit host requests for now. Declarations do not allocate storage or create permission: only independently host-approved use sites receive runtime authority individuals. Unused declarations grant nothing. This is a closed nominal source profile; delegation of those individuals as guest arguments is not yet admitted.

The host can now bind a destination loan capability slot to the immediate caller's live capability via an exact verified CALL edge. Delegated slots fail closed outside the selected invocation edge. Each activation holds a nontransferable lease, and every use checks the full live ancestor chain and revocation state. The destination effect ceiling must be a subset of the source's conservative intersection of admitted site ceilings; subject and operation contracts must match. Both executors create and close leases with their activations. This first delegation profile is configured by the host; it introduces no guest capability operand, no new static site authority, no exposure delegation, and no cross-context transfer. Guest call syntax for selecting a delegation edge and explicit attenuation remain separate work.

Activation admission is bank-local by object identity: even an activation issued by a different bank for the same ownership receipt cannot authorize a use or create a lease. Closing a foreign, forged or already retired activation is rejected; retirement removes membership without retaining retired handles in the bank. This does not grant guest code access to activation handles.

In the closed owned nominal expression profile, `Child(@target)<borrowed=original>` requests a delegation at the exact lowered CALL. The left slot belongs to the callee and the right slot to the caller; both must be explicitly declared loan capabilities with identical subject contracts and independently approved use sites. The host must additionally approve each exact edge. The resulting immutable ownership receipt retains the delegation policy, which cannot be removed or replaced when creating a runtime bank. A capability binding is not an ordinary assignment, argument or result. The initial source profile supports named free-function calls used as expressions; void statement calls, instance and dynamic calls, exposure delegation, unused forwarding slots, and portable standalone authority receipts remain outside this profile.

A single free-function call can bind several capabilities with `Child(@target)<a=x,b=y>`. The contiguous binding list is distinct from ordinary arguments and each destination must be unique. Every binding independently requires host approval, the same exact CALL identity, a matching declaration and a non-widening effect ceiling. Ordinary arguments are evaluated once, and the callee activation is created only after the runtime validates all source leases. Denying any binding rejects the entire source admission; no partial receipt is returned.

Named instance calls (`counter.Read()<borrowed=original>`) and value-returning dynamic calls (`invoke(counter,ordinal)<borrowed=original>`) now share the delegation machinery. Dynamic dispatch requires every visible signature-compatible candidate to declare the exact destination contract, and every lowered CALL edge must be independently admitted. No runtime ordinal can select an unapproved alternative. The receiver, ordinal and ordinary arguments are evaluated once; only the selected alternative creates a lease. Void statement delegation remains outside the current profile.

Delegated invocation can be used as a standalone expression statement: `Child(n)<borrowed=original>`, `counter.First(n)<borrowed=original>`, or `invoke(counter,ordinal,n)<borrowed=original>`. A void target creates no result cell; a non-void target's result is discarded by this statement form. Void delegation in a value context fails type checking. Dynamic alternatives must agree on the exact result contract, including absence of a result. The explicit low-level `call` instruction keeps its existing stack semantics; the delegated statement is written directly without that prefix.

A delegation can explicitly attenuate the source capability with `Child(n)<borrowed=original.read>` (also `.write` and `.readwrite`). This is authority metadata, not member access or a value expression. The requested mask must be a subset of the conservative source ceiling and must cover every independently admitted destination use ceiling. A destination that needs wider authority is rejected rather than silently changing its contract. The immutable receipt binds the mask to the exact edge; subsequent delegation remains bounded by the destination slot's admitted ceilings. Neither the source slot nor its grants are mutated. This closed profile enforces attenuation at admission; it does not yet support dynamic permission masks or arbitrary capability values.

The owned nominal temporal executor accepts a trusted schedule of named capability revocations. Each is resolved to a stable, receipt-local slot ordinal (function index, then ordinal name order) and queued in the existing admission journal. A revocation commits in context zero before workers prepare that logical round, publishes a nominal revocation admission event, and invalidates subsequent uses and descendant leases; it does not undo completed effects. Later typed call/instruction/fault events carry the latest admission as a conservative causal dependency. Journaled execution uses a fresh bank, disallows external mutable banks, and can replay a completed snapshot using the same exact admitted image and ownership policy, with full coordinator trace/journal/state comparison. This is the managed nominal profile, not a standalone portable authority wire format, a confidential capability schedule or live guest revocation. Legacy externally supplied banks still support pre-revocation, but that mode is not journal replay.

Journaled nominal snapshots also bind a domain-separated SHA-256 digest of the exact admitted image and canonical ownership policy (owner identities, visibility, loan and return grants, typed capability uses, delegation edges and attenuation limits). Equivalent independently issued receipts have the same digest, but a different policy for the same executable does not. Replay rejects missing or mismatched policy metadata before consuming the journal. This is a trusted managed snapshot binding, not a signed transferable receipt or a new UBCM section.

A canonical bounded binary request descriptor (version 0) now encodes typed capability uses by function, instruction ordinal, argument (or return), name, kind and recursive portable entity type; it encodes delegation by exact caller/CALL/callee and source/destination names plus optional attenuation mask. Its independent verifier checks the exact decoded instruction and signature, uniqueness and matching slot contracts. The owned source compiler round-trips and validates this descriptor before consulting host authorization. It is not yet a PMF section: all unowned loaders and linkers must first reject authority-requiring images, including scalar-only images. No grant, runtime identity or host ownership is encoded by this descriptor.

The nominal authority request descriptor now resides in critical PMF section 0x001C. Its SHA-256 digest is embedded in the typed executable v21 header; v20 remains unchanged for modules without requests. Readers reject absent, unexpected or mismatched descriptors and require a closed executable. Decoded v21 functions carry an owned-authority marker; unowned reference, temporal and linking paths reject those functions. Only exact-image ownership admission checks that the host policy covers the serialized request sites and edges. A digest is not a signature, and rewriting executable bytes is not authenticated by this mechanism. Native/autonomous v21 execution and binary-only issuance of trusted ownership remain unsupported.

Binary admission is now independent of recompiling UBC: the host supplies an independently trusted exact-image digest, nominal origin/catalog, function ownership and visibility attribution, then authorizes the verified binary request sites and edges. The source compiler uses the same admission path. The embedded AST and producer metadata are not authenticated ownership evidence; a distribution signature/trust store and a standalone catalog transport remain future work. The managed binary adapter is restricted to closed typed modules.

Guest-side surrender is distinct from host revocation. A function-local capability ordinal selects the slot of the current live activation only. Relinquishing a borrowed slot leaves the source and sibling leases untouched; relinquishing a root invalidates descendants through that activation. Other concurrent or later invocations remain unaffected. The bank rejects foreign, unbound, invalid or retired activation/slot pairs; repeat surrender is idempotent, and activation retirement removes surrender state. The runtime primitive is implemented; the source statement and portable opcode will be wired separately with the versioned extension binding, without changing existing v20/v21 opcode identities.

The statement `surrender borrowed` lowers to the stack-neutral `typed-designation::SURRENDER` opcode, with a zero-based local slot ordinal over actual admitted uses ordered by name. It requires an explicitly declared capability that has an admitted use. Typed executable v22 selects the updated 0.6.0 extension manifest; v20/v21 retain their previous link binding and reject the new instruction. Both managed executors execute surrender; the temporal executor publishes a single ordered NominalCapabilitySurrender event with the exact instruction, slot and changed bit, and replay recomputes it from the guest execution. No new host authority is granted. The standalone runtime does not yet execute v22.

The expression `capability_active(original)` yields an ordinary boolean describing whether the current activation's exact local slot and delegation chain are live and not revoked or surrendered. It cannot materialize the authority handle, and the result is not proof of permission at a later instruction. It requires a declared capability with an admitted use. The stack-neutral operand is the same local slot ordinal as SURRENDER; CAPABILITY_ACTIVE pushes one boolean. Typed executable v23 uses the typed-designation 0.7.0 binding, retaining v20–v22 unchanged. Temporal queries evaluate exclusively at commit and publish a NominalCapabilityQuery event with the exact site, ordinal and observed result; replay recomputes rather than trusts the result. The autonomous runtime still does not execute this profile.
