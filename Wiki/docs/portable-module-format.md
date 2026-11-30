# Portable Module Format v0

The interpreter can emit and verify the architecture-neutral Portable Module Format
(PMF) defined by the `Universal-Byte-Code/schema` repository.

PMF v0 is a deterministic binary container around the normalized semantic AST and
portable contract/capability metadata. It is deliberately upstream of the x86-64
backend: the container contains no NASM, ELF addresses, host ABI values or other
target-specific code.

## Emit a portable module

Emit the canonical AST-based PMF container:

```text
dotnet run --project Ubytec/Ubytec.csproj -- examples/answer.ubc \
  -o answer.nasm \
  --portable-module answer.ubcm
```

Emit the same PMF container with the indexed executable profile as well:

```text
dotnet run --project Ubytec/Ubytec.csproj -- examples/answer.ubc \
  -o answer.nasm \
  --portable-module answer.ubcm \
  --indexed-executable
```

`--indexed-executable` requires `--portable-module`. The AST-only PMF form remains
the default so existing portable artifacts are not silently changed.

The normal source compilation and semantic validation still run. The compiler then
encodes the normalized module into `answer.ubcm` while independently producing the
current Linux x86-64 NASM output.

For modules with source-level imports/exports, the indexed profile consumes the
semantic portable contract view produced during compilation. Source aliases,
runtime bridge handles, generated host adapter symbols and process addresses are
not serialized into the indexed tables.

The existing textual `UBC1` contract manifest remains a native module-isolation
artifact: it contains runtime bridge handles and generated host adapter symbols.
The CLI therefore omits that legacy manifest from `--indexed-executable` PMF output;
portable module-boundary contracts are represented by indexed Import/Export tables
instead. Native ELF generation and isolation continue to use the legacy manifest
unchanged.

## Verify a portable module

```text
dotnet run --project Ubytec/Ubytec.csproj -- --verify-module answer.ubcm
```

Verification is bounded and does not compile the file. The v0 verifier checks:

- `UBCM` magic and supported format version;
- the 64 MiB runtime size limit and 32-section limit;
- strictly increasing unique section kinds;
- reserved flag bits and unknown critical sections;
- exact end-of-file with no truncation or trailing bytes;
- required critical Semantic AST presence;
- canonical UTF-8 JSON for semantic AST and capability payloads;
- canonical UTF-8/LF contract-manifest text;
- sorted unique capability names;
- all-or-none indexed executable section presence when that profile is included;
- canonical indexed String/Type/Import/Export/Constant tables;
- function code ranges and referenced table-index bounds;
- `CALL` target kinds and local/import target indices;
- frame binding references and supported opcode operand widths;
- module-boundary passing modes and loan carrier types;
- export boundary signatures against their referenced function signatures.

Unknown non-critical sections are retained in the decoded image and may be skipped
by consumers.

## Canonical encoding

The 12-byte file header contains `UBCM`, major/minor version `0.0`, and the section
count. Every section then has a 12-byte little-endian header containing a 16-bit
kind, 16-bit flags and 64-bit payload length.

The reference encoder writes the normalized AST as a minified UTF-8 JSON object
with object properties sorted ordinally. Arrays retain their semantic order.
Encoding the same normalized module therefore produces the same PMF bytes.

Current standard section kinds are:

| Kind | Payload |
| ---: | --- |
| `0x0001` | normalized Semantic AST (required, critical) |
| `0x0002` | portable Contract manifest when independently available (optional, critical) |
| `0x0003` | execution Capability manifest (optional, critical) |
| `0x0010` | indexed String table (profile-critical) |
| `0x0011` | indexed Type table (profile-critical) |
| `0x0012` | indexed Function table (profile-critical) |
| `0x0013` | indexed Import table (profile-critical) |
| `0x0014` | indexed Export table (profile-critical) |
| `0x0015` | indexed Constant table (profile-critical) |
| `0x0016` | indexed Code stream (profile-critical) |

The seven indexed sections are present as a complete group or absent as a complete
group. The authoritative framing rules are in `schema/docs/portable-module-format.md`;
the executable wire contract is in `schema/docs/indexed-executable-v0.md`.

## Indexed executable profile

The indexed profile removes source names from executable references:

- functions use `FunctionIndex`;
- frame arguments/locals use per-function `BindingIndex`;
- language types use `TypeIndex`;
- module imports use `ImportIndex`;
- exported public symbols are resolved through the Export table.

`CALL` keeps core opcode `0x60` and carries an explicit target kind:

```text
60 00 <u32 FunctionIndex>   local call
60 01 <u32 ImportIndex>     supervised module-boundary call
```

`FNADDR` remains local-only. An import is not a portable process address.

Every import declaration remains a distinct authority slot. Two imports may have
byte-identical module/symbol/signature rows but still occupy different
`ImportIndex` values so a loader can grant one and deny the other. Their source
aliases are used only during lowering and are not part of the indexed table bytes.

For supervised import calls, value arguments consume one caller cell and loan
arguments consume `(local_address, logical_length)`, followed by `budget_ms` and
`result_address`. The imported `CALL` pushes supervisor status; the receiver return
value is written to `result_address`. The exact legacy four-`UInt64`/`Int64` bridge
retains its existing five-control-cell calling form.

## Scope of v0

The indexed profile is architecture-neutral executable Ubytec, not native code. It
contains no x86-64/ARM64 instructions, target relocations, process addresses or host
ABI bindings.

The reference lowerer currently covers the scalar executable subset whose operand
wire contracts are explicitly defined. An opcode or source metadata shape without a
v0 binary contract is rejected rather than silently discarded. Extended opcode
identities remain reserved by the recursive `0xFF` scheme but their profile-specific
operand contracts must be defined before this lowerer accepts them.

A local binding's static declaration and structured lexical owner constrain indexed
LOAD/STORE admission: a local must have been declared earlier in the instruction
stream, and its owner must still enclose the access (IF alternatives are distinct).
Arguments belong to the invocation root. The independent wire verifier and the
bounded self-hosted admission reconstruct this information from existing
instructions; no additional wire fields are required. Native scalar storage may
reuse the same physical slot because each admitted local access stays within
its lexical lifetime. This does not yet publish dynamic scope identity events
for portable execution or admit escaping designations.

Unsafe raw memory operations remain unsafe. Structural verification establishes
framing, reference and operand integrity; it does not claim memory safety.

### Candidate closed typed designation executable (critical 0x001B, section version 3)

This experimental section is admitted only alongside the required critical Semantic AST, never together with indexed scalar code, external contracts, capabilities or extension bindings. It has a distinct admission entry, not an indexed execution profile or opcode registry assignment. The existing indexed execution and instruction-occurrence APIs reject it. Ordinary container verification validates it using the shared typed payload parser and semantic verifier (a second independent typed raw parser is not yet implemented). The AST is not used to execute or establish authority and is not proven equivalent to the payload.

All numeric fields are little-endian. Payload starts with u32 version (3), i32 entry function, i32 function count, then a canonical indexed type table (u32 count and unique 25-byte entries in encoded-byte order). Per function: i32 argument count, i32 binding count, i32 result type index and i32 binding type indices, i32 instruction count, variable-length instructions, i32 owner per binding, i32 iteration count and strictly increasing i32 iteration region IDs, then one path per instruction (u8 non-root depth followed by i32 region IDs; root -1 implicit). Functions and instruction targets use indices, never addresses. The 25-byte entity type entry uses the existing candidate depth field. No dynamic identity or authority is serialized.

Instructions begin with canonical recursive OpcodeId bytes. Core identities: TRAP 00, NOP 01, BLOCK 02, RETURN 09, SWITCH 0B, PUSH 11, LOAD 50 (evaluate designation), STORE 51, CALL 60, and the existing stack/scalar opcode ranges. Operand framing is specific to the typed profile, never the untyped indexed stream. The trusted relocatable typed-designation package supplies DESIGNATE, STORE_RESULT, INITIALIZE, IDENTITY_EQ, IDENTITY_NEQ, BRANCH_FALSE, JUMP and POWER. Their local group is depth 1/group 0; the current host link relocates them to depth 1/group F0, opcodes 0..7. PUSH carries i32 type index and u64 bits; DESIGNATE/INITIALIZE/CALL/BRANCH_FALSE carry i32 index; JUMP carries i32 target and completion header (-1 absent); DROP/PICK/ROLL carry i32 index; other stack and scalar operations have no additional operands. SWITCH carries i32 fallback, i32 case count and ordered (u64 bits,i32 target) entries; BLOCK carries i32 input count (-1 absent), u8 primitive types, u8 result, u8 checked flag. After all function records, an i32 binding byte count and the exact host-selected PortableExtensionBindings payload pin the registry and package digests and effective allocations. Root-only layout is explicit. Bounds and entry restrictions remain as in v2.

Typed section v3 has an independent allocation-free structural preflight before normalized plan construction. It checks raw type entries, counts, operation tags/operands, local index bounds, lexical path shape, iteration ordering and exact extent. A combined evidence budget includes declaration depth, literal depth, BLOCK input counts and lexical path cells (1M); selection edges have their own 1M limit. Semantic verification remains shared, and charges comparisons at every incoming provenance edge, not only changes to fixed-point evidence. Structural validity alone does not establish typed execution admission.

The experimental v1 inline type encoding is superseded, not accepted as a compatibility profile. Version 2 uses the same type-table writer and byte-order comparer as indexed scalar PMF, while the designation-aware entry decoder remains explicitly separate. Every table entry must be referenced; preflight verifies canonical ordering and marks use in a bounded stack bitset. Type reference depth is charged per occurrence (not once per interned type), so deduplication cannot bypass analysis limits. Maximum distinct types: 8192. The section-local operation tags remain provisional; registry opcode identities and general extension linkage are the next migration step.

Version 3 replaces section-local operation tags with linked recursive opcode identities. No v2 compatibility decoder is retained. The existing scalar built-in manifest set and registry are unchanged. The typed package is relocatable and is not registered in the source/native opcode factory; typed admission resolves only its trusted effective IDs and the supported core subset. Arbitrary external package execution and module-level linking remain unimplemented.

### Typed static module linking candidate

The current host-side typed linker accepts verified v3 images with separately supplied import/export descriptors. An import is a local trap-only signature stub with explicit allowed loan access per argument and possible returned argument indices; an export names an actual function. The host selects provider images by module/symbol identity, not a numeric address. The linker checks the exact declared types (including depth/modifiers), independently checks consumers with conservative import summaries, relocates local/import calls deterministically and recomputes closed-world provenance; actual provider effects and return origins must be subsets of the contract. The executable oracle uses actual inferred effects and dynamic activation loans, never contract-declared grants. Contract descriptors are not yet part of the wire format, and the result is a single closed plan, not a dynamic loader or cross-instance ABI. Source image digests and relocation maps are retained as link metadata.

### Typed section version 4 — embedded boundary contracts

Version 4 supersedes v3 without a compatibility decoder. Between the function records and the existing trusted extension binding append i32 import count, imports in increasing stub index order: i32 stub, module and symbol (i32 UTF-8 byte length + strict UTF-8), i32 access count and u8 flags per argument (0..3), i32 return-origin count and increasing i32 argument indices. Then i32 export count and exports in ordinal symbol order: symbol string, i32 function index. Names are nonempty trimmed, no ::, maximum 1024 UTF-16 units/4096 bytes. Signatures derive from referenced declarations. Raw preflight checks bounds, names, flags and ordered origins; semantic admission checks stub signature, unique names, private export exclusion and consumer code against assumptions. The static linker accepts only host-selected named images and reads contracts from verified payloads. Unresolved modules cannot be executed by RunModule; linked output has no unresolved contracts. No dynamic loader, source declaration lowering or signed provider authentication is implied.

### Typed source boundary declarations (candidate syntax)

The dedicated typed frontend accepts pre-module declarations, e.g. `import Change from provider.change (t_int64& readwrite) -> t_int64& returns (0)` and `export Mutate as change`. Ordinary parameters have no access annotation; designation parameters require exactly one of read, write, readwrite, identity (identity-only). Designation results require returns(...) with explicit zero-based argument origins. Export signatures are inferred from actual declarations. Typed import declarations generate trap-only function signature stubs through the ordinary declaration parser. Separate compilation produces v4 UBCM with verified contracts; static linking checks provider effects and closes the executable. This syntax is a candidate, restricted to the managed typed profile and not exposed via the scalar/native CLI. Modules currently require a zero-argument scalar/void entry (default Main); library-only modules remain pending.

### Typed version 5 — libraries and CLI

Version 5 uses the existing signed entry field with -1 meaning no entry (library). Other negative values are invalid. A library may contain only exported argument-taking functions; it cannot be run directly or selected as the executable root of a static link. Libraries can supply exports without synthetic Main. Source compilation selects the mode explicitly: `ubytec --compile-typed library.ubc -o library.ubcm --library`, or `ubytec --compile-typed main.ubc -o main.ubcm [--entry Main]`. Link via `ubytec --link-typed consumer -o linked.ubcm consumer=main.ubcm provider=library.ubcm`, then `ubytec --run-typed linked.ubcm`. Run prints the signed scalar cell bits (void prints nothing); exit status denotes success/failure, not program result. The CLI does not generate native code. The linked container uses a transitional empty semantic AST object; it makes no merged AST or source provenance claim. Typed code, not this AST, is verified for execution. Version 4 is superseded without compatibility decoding.

### Independently attributed module residences (serial oracle)

`ubytec --run-typed-modules consumer consumer=main.ubcm provider=library.ubcm` verifies and binds the original images in memory, then executes using a distinct loaded-instance identity per source module. Linker-produced maps partition the closed analysis/dispatch indices into original module-local function indices. Activation and lexical lifetime observations retain the loaded instance; shared context-local designation identity and activation authority banks preserve exact borrowed individuals across calls. Source digests and names are diagnostic residence metadata, not authority. The runtime retires the context and unloads each instance after execution. The closed projection remains the actual instruction representation used by the serial oracle; this is not yet independent code dispatch, a persistent dynamic loader, hot reload, or persisted residence provenance in a flattened linked image. The existing --link-typed/--run-typed path remains a single closed residence. No wire revision.

### Resident-local typed dispatch

The multi-image executor now reads each original decoded function body. A call operand is local to the current resident module: it selects either a local function or an explicitly resolved import slot. Trusted link results retain read-only original function lists and module/local destinations. The flattened graph remains an analysis and static-output projection only; admission checks every resident instruction against its projected counterpart, including relocation of call operands. Runtime loan summaries are looked up by the corresponding analysis index; execution, lexical scopes and activation identities use resident-local functions. No dynamic linking, persistent loader or hot reload yet. No binary format revision.

### Persistent serial typed runtime session

The internal PortableTypedReference.Session owns verified copies of independently loaded UBCM images. Load allocates a fresh loaded-instance identity, even when an identical digest is reloaded. Runs bind and verify the currently loaded dependency closure of the chosen executable, creating a fresh execution context and binding bank while retaining residence IDs. Unrelated images do not participate. Load/unload/run operations are serialized; unload requires the exact live residence token, and stale tokens cannot unload replacements. Unloading a provider invalidates subsequent dependency resolution; loading a replacement requires fresh signature/effect admission on the next run. No bindings or loan grants survive a run. This is a managed host API, not in-program dynamic linking or a temporal loader; no wire changes.

### Typed temporal execution adapter (first phase)

PortableTypedTemporal.Run admits an owned canonical closed typed plan and executes one or more independent zero-argument roots using RuntimeExecutionSession, RuntimeExecutionContext, RuntimeFrame and PortableTemporalCoordinator. Preparation copies the evaluation stack and uses the binding update overlay; committed turns publish a single primary boundary. Calls suspend frames instead of recursing through the host stack. Scope retirement/reentry, faults and context termination are ordered by the same coordinator as the existing source/scalar adapters. Per-context fuel and bounded batch events apply. The first phase uses the closed projection as one residence and the existing source boundary ledger categories; it does not yet integrate persistent multi-image residency, temporal resource operations or in-program spawn. Serial reference remains a differential oracle.

### Temporal multimodule residency

The temporal adapter now dispatches original resident-local code and resolves call operands using verified module import slots. The closed graph supplies only provenance/effect summaries and analysis indices. Each activation is associated with its local function and loaded instance; diagnostic lifecycle records returned per context preserve this association. One-shot multi-image execution retires all residences after the batch. Host sessions created with temporalExecution:true retain a single coordinator, identity namespace and cumulative semantic ledger across RunTemporal batches, re-linking the exact dependency closure each time. Contexts and binding storage remain fresh; module replacement requires re-admission. Host operations must execute on the coordinator owner thread. Session-wide event/context budgets are finite (4M events, 4096 contexts); snapshots include the cumulative ledger, not just the last batch. Serial sessions retain their separate oracle mode. Temporal resource opcodes and full typed ledger attribution remain pending.

### Typed temporal occurrence attribution

Typed activation entry/leave/abort, instruction admission, calls and faults have distinct semantic ledger categories. The typed occurrence index is registered from the verified original decoded local bodies, retaining the canonical recursive ISA opcode encoding and the admitted artifact SHA-256. For one-shot in-memory closed plans the digest is of the canonical typed payload; for resident modules it is of the original complete UBCM image. Typed instruction ordinal is a local function ordinal (not a byte offset). Each event's session/context comes from its event ID; typed metadata identifies instance ordinal, activation ordinal, local function index and digest. CALL combines the caller instruction and newly admitted callee activation into one primary event. Instruction admission does not assert successful completion; a failure produces a separate fault and unwind. Scope effects remain shared and attributable through activation ordinal. Capture includes typed metadata using session-local ordinals, preserving deterministic replay comparison without random session GUIDs. No wire revision; byte-offset occurrences and typed temporal resource instructions are not implemented here.

### Typed section v6 — first temporal pipe extension

The host-selected relocatable typed-temporal package introduces SEND and TRY_RECEIVE, each with i32 peer slot (0..127, batch-local context index). SEND consumes an ordinary UInt64; TRY_RECEIVE pushes UInt64 payload followed by Bool received (false and zero if empty). Designations never cross a context boundary. Host grants explicitly authorize directional public channels before a one-shot temporal batch. No channel authority is inferred from the peer slot. Resource effects commit through the existing coordinator and carry typed occurrence metadata; successful receives depend on their send event, empty polls publish MessageReceiveEmpty without queue mutation. No blocking receive, guest spawning, source syntax lowering, secret pipes or persistent batch pipe grants yet. The serial oracle does not execute temporal resource opcodes. Version 6 supersedes version 5 because the trusted extension binding changes.

### Typed section v7 — blocking receive and domain compatibility

The typed-temporal 0.2.0 extension adds RECEIVE (i32 batch peer slot), returning one UInt64. If the granted public queue is empty and its source is live, a MessageReceiveWait event is published once, the context is excluded from subsequent eligible frontiers, and its PC, operand stack and bindings remain unchanged. A later receive commits the payload and references both wait and send events. A retired source with an empty queue produces a typed fault; already queued messages remain receivable. In this closed run-to-completion batch, global quiescence with only typed receive waits is deterministically converted to fault/ordered unwind. This is a host batch policy, not a universal assertion about open systems or external producers. Version 7 replaces v6 without compatibility decoding.

#### Pipe domains and designation typing

A communication relation does not establish a common individuation domain. Designation transport is well-typed only when the channel contract identifies a common medium in which both endpoints can resolve the same individual and agree on its existence/retirement semantics. Authority must be admitted independently of identity. A mediation interface may instead produce an explicitly mediated designation, not an unqualified identity in the receiving domain. Current UInt64 value pipes establish no such medium; designation operands are rejected by type/provenance admission, not merely by runtime access checks. Shared session membership is insufficient. Future medium-aware channels must define domain-indexed designation types, lifetime and resolution contracts, and explicit authority transfer; numeric identities must never substitute for these types.

### Typed section v8 — scalar common-medium operations

The typed-temporal 0.3.0 package adds SHARED_READ, SHARED_WRITE, SHARED_ADD and SHARED_CAS. Each has an i32 local medium slot (0..1023). READ pushes UInt64; WRITE consumes UInt64; ADD consumes UInt64 and returns the post-add UInt64 (modulo 2^64); CAS consumes expected then replacement UInt64 and returns Bool indicating whether it wrote. A one-shot typed host batch admits a common medium containing initial public UInt64 individuals and grants mapping context-local slots to actual locations with independent Read/Write/Atomic rights. Different slots can resolve the same location across contexts. At most one grant per context/location prevents ambiguous alias-specific rights in the current coordinator. Resolution is not authority: each commit checks the rights of its context, and atomic add/CAS require all three. No numeric guest operand is converted into a location identity. Shared effects retain existing versioning and dependencies on the prior writer, and include typed occurrence attribution. These are operations on a host-admitted common medium, not first-class domain-indexed designations. General designation transport, secret resources, persistent medium admissions, source lowering and native execution remain pending. v8 supersedes v7 due to the extension binding change.

### Domain-indexed designation semantics (type kernel)

Every EntityType.Designation now carries a domain binder independently of its recursively typed content. The default contextual binder denotes the current context, not a universal namespace. A nominal CommonMedium binder identifies a resolution contract in the semantic environment; it is not a runtime identity or capability. Assignment and control-flow joins are invariant at each layer; identity comparison requires a common domain (content types may differ). Boundary typing requires explicit endpoint instantiation of common-medium binders to the same admitted medium witness, even if the binders have the same nominal identity. Distinct binders can correspond only through that explicit mapping. Every nested designation layer must be compatible; an outer shared designator cannot implicitly export a context-local inner designation. Ordinary payloads require exact type agreement. Type compatibility alone does not grant authority, establish that a specific individual is live, or implement a resolution interface. Current scalar SEND uses this boundary checker with empty domain environments. The existing UBCM v8 wire type entries and UType declaration syntax represent contextual designations only; noncontextual types are not yet serializable or executable. Future wire types require recursive domain-indexed entries, trusted medium binding evidence, and corresponding operand/storage and authority support rather than reinterpreting reserved bytes.

### Typed section v9 — recursive domain-indexed type descriptors

The fixed 25-byte depth-only typed entry is replaced (only in the typed executable profile) by a canonical length-delimited recursive type descriptor. Each table row is i32 byte length followed by zero or more outer-to-inner layers: tag 1 contextual, tag 2 common-medium with 16-byte nonzero nominal GUID in RFC/network byte order, then terminal tag 0 with primitive u8 and modifiers u32 little-endian. The terminal is exactly six bytes; maximum depth 128 and descriptor length 2182. The table remains deduplicated and lexicographically sorted by descriptor bytes. Raw structural preflight independently scans each descriptor, bounds aggregate type evidence, rejects invalid tags/binders/extent and checks every type reference. Contextual declarations roundtrip without loss; common-medium binders at every layer are preserved by the standalone type codec and semantic type projection. They are nominal declarations, not medium instance identities or authority. ToDeclared rejects common-medium types rather than silently erasing them. Executable flow verification rejects all noncontextual declaration and literal types until dynamic domain resolution and lifetime/authority admission are implemented. The raw verifier can recognize their structure, but it does not grant semantic executable admission. No compatibility decoder for v8. The legacy indexed scalar executable type table is unchanged.

### Typed section v10 — executable common-medium designation prototype

The typed-temporal 0.4.0 extension adds SHARED_DESIGNATE (i32 local slot, i32 type-table reference). Its descriptor must be exactly a common-medium designator of UInt64. Host grants may name the nominal binder for a location; the executor requires an exact slot/binder match and creates a distinct opaque medium-designation operand with the batch medium witness and actual location identity. It is not a scalar or a lexical binding identity. Local typed storage can hold these designations, including contextual layers around the common designator; the storage type check uses the admitted medium resolver. LOAD/STORE/STORE_RESULT dispatch through the existing ordered shared resource engine when the target is a medium designator, preserving the original opcode occurrence in the ledger. Equality compares live admitted individuals in the same nominal domain without reading contents. Existing per-context Read/Write grants remain authoritative at commit. A shared location must already have an explicit grant; no identity-only grant yet. First phase is public scalar individuals, one host medium per batch, no common-domain function arguments/results, no designation pipes or shared storage containing other designations. Serial oracle rejects this profile before execution. No new source syntax or compatibility decoder for v9.

### Typed section v11 — common-medium designation channels

The typed-temporal 0.5.0 package adds SEND_DESIGNATION and blocking RECEIVE_DESIGNATION, with i32 batch peer slot and i32 type-table reference (exact common-medium designator of UInt64). Host directional pipe grants may specify both nominal endpoint binders; otherwise the grant denotes an ordinary scalar pipe. A designation channel binds both endpoints to the same admitted batch medium and to the intersection of explicitly resoluble locations in their endpoint slot tables. Sending requires a proven common-medium origin and runtime contract match; contextual designations cannot satisfy the type. The coordinator queues the opaque designation (not a scalar ordinal), delivers the same individual with the destination binder, and preserves send/wait causal dependencies. No authority is copied. Host grants with a binder and zero rights admit identity-only resolution without adding a read/write/atomic grant. Resource access still uses the coordinator's independent rights checks. Public ledger designation-message metadata is separate from scalar Message payloads and uses replay-local location ordinals and nominal binders, not the dynamic medium witness. Existing closed-batch suspension/deadlock policy applies. A single directional endpoint pair has a single contract. No nonblocking optional designation, cross-batch/open-world medium lifetime, authority delegation, arbitrary nested shared content or source syntax yet. v11 supersedes v10.

### Typed section v12 — closed process topology

Before the trusted extension binding, v12 appends i32 process count (zero for ordinary modules), then ordered (length-prefixed ASCII name, i32 local function index) entries. For a nonempty topology an i32 edge count follows, then lexicographically sorted distinct (i32 source slot, i32 destination slot) pairs. Limits: 128 roots, 1024 directional edges. This first format is public UInt64 only; the directed edges are the canonical lowering of the three source relation operators. Source declaration order is semantic. A batch has no conventional entry or imports, must have unique aliases and zero-argument scalar/void roots, and its reachable code cannot access an undeclared pipe or medium. Raw preflight independently bounds names, indices and canonical edge order; semantic admission rechecks per-root transitive call graphs, including helper functions and recursion. No runtime grant is inferred for an existing external context; explicit batch execution creates fresh contexts and grants exactly these relations. Module linking, persistent ordinary residency and serial module execution reject topology-bearing images. The process CLI compiles and executes the binary without source. Ledger artifact digest covers the complete original UBCM, including topology. No v11 compatibility decoder. No medium topology, external imports, multiple channel contracts per directed pair or dynamic process creation yet.

### Typed section v13 — exact scalar pipe payload contracts

SEND, RECEIVE and TRY_RECEIVE append a primitive u8 after the peer i32. Each topology edge appends the same primitive u8 after its source and destination i32. The scalar signature whitelist is reused (no Void, aggregates or wide integers). Independent raw preflight checks primitive tags; typed flow and per-root topology admission require exact operand and edge agreement; runtime queue admission and commit repeat the contract check. Scalar payload bits are canonicalized at send; an empty TRY_RECEIVE produces a typed zero plus false. Event metadata and resource snapshots preserve the scalar contract. The legacy untyped resource API remains separate; designation channels retain the v11 common-medium UInt64 referent contract. No v12 compatibility decoder. No additional opcodes. Mixed incoming/outgoing source peer types use explicit type-suffixed intrinsic names when necessary.

### Typed section v14 — common-medium topology

Before the edge count, a nonempty process topology writes a u8 medium presence flag. Present medium: name, i32 resource count, ordered (name, initial u64) entries, i32 grant count, grants sorted by context/slot: context i32, slot i32, location i32, rights u8, binder presence u8 and optional nonzero RFC GUID. Each edge now appends a u8 kind after the v13 primitive (0 scalar, 1 designation followed by source and destination nonzero RFC GUIDs). A designation edge requires endpoint binder declarations and UInt64 referents in the same batch medium; the coordinator computes the resoluble intersection and enforces independent access rights. Raw preflight bounds names/counts/indices/flags/order; semantic admission validates unique resources, grants and reachable direct resource and designation operations against the per-root topology. Runtime LOAD/STORE through a designator still checks actual authority at commit. Binary-only execution creates a fresh medium instance with these grants; digest covers all topology bytes. Source medium/resource/grant declarations and scalar resource intrinsics lower to existing opcodes. Designation source types, multiple dynamic media, aggregate resources and external medium admissions remain pending. No v13 compatibility decoder.

### Typed section v15 — multiple admitted common media

The v14 presence byte is replaced by an i32 medium count (0..128), followed by that many unchanged named medium records. Declaration order is semantic. Resource and grant budgets are aggregate (1024 and 131072). Process-local slots are unique across media, locations are indexed within each medium, and each (context, binder) resolves to exactly one medium record. A designation edge must resolve both endpoint binders to the same medium record, not merely the same session. Raw scan independently enforces counts and per-medium canonical grant order; semantic and runtime admission share the binder/slot proof. Runtime allocates independent opaque witnesses and resolves each dynamic designator against its exact witness, location and endpoint binder. Resource ordinals remain deterministic within the coordinator trace. Source namespace resolution supports multiple medium declarations; ordinary scalar and designation opcodes unchanged. No v14 compatibility decoder or dynamic lifecycle yet.

### Typed section v16 — explicit individual retirement

Typed-temporal registry v0.6.0 adds RETIRE_DESIGNATION (local opcode 10). Wire operand is one type-table i32 referencing a direct common-medium UInt64 designation; instruction consumes exactly that opaque typed operand and produces no value. Raw structural verification, typed flow, medium provenance and runtime occurrence/authority checks remain separate. Medium grant rights bit 3 (8) denotes retirement, independently of read/write/atomic, and requires a nominal binder. Retirement commits SharedRetire with Value equal to the replay-local identity ordinal (not contents); tombstone snapshot records its event. Subsequent content effects and sends fail; a queued invalidated receive has an explicit causal effect with original send and retirement dependencies. No identity reuse or silent reassignment. Existing resource budgets count lifetime allocations, not just live cells. No v15 compatibility decoder. No dynamic creation instruction yet.

### Typed section v17 — managed host-batch individual creation

Typed-temporal registry v0.7.0 adds CREATE_DESIGNATION (local opcode 11), with one type-table i32 operand selecting a direct common-medium UInt64 designation. Stack effect: UInt64 initial content to opaque designation. Execution currently requires a trusted managed host batch with a separate bounded creation grant for the exact contextual binder; the grant defines initial individual rights independently of allocation. SharedCreate commits a fresh monotonic ordinal and public initial content (Auxiliary), becoming the first writer dependency. Retiring does not refund either allocation budget. The created identity resolves only in its creator context; no channel membership or authority is implicitly extended. Closed portable process topology rejects the operation until creation grants have a portable representation; standalone reference execution also rejects it. No v16 compatibility decoder.

Managed host-batch dynamic transport extends v17 execution without changing its instruction encoding. An explicitly enabled designation relation and separately admitted destination resolution policy must name the same actual medium. Newly created identities enter the destination's resolution set only on committed delivery; optional destination rights are independently preadmitted, not transferred from the sender. The portable topology rejects the host-only flag until wire contracts are defined.

### Typed section v18 — closed dynamic medium authority

After each medium's existing static grants, encode i32 creation count and records `(i32 context, 16-byte binder, u8 rights, i32 lifetime quota)`, followed by i32 dynamic resolution count and records `(i32 context, 16-byte binder, u8 rights)`. Both tables are strictly sorted by context then Guid (canonical big-endian bytes), with aggregate limits of 16384 each, rights mask 15, and creation quota 1..1024. An initially empty medium requires a creation grant. Relation kind 2 is a designation edge with dynamic delivery enabled; kind 0/1 retain scalar/static meanings. Semantic admission requires matching medium witnesses and explicit destination resolution policy; reachable CREATE_DESIGNATION requires the root's matching creation grant. Native/autonomous execution is not admitted. No v17 compatibility decoder.

### Typed v19 — heterogeneous scalar resources and authority

Static resource records now contain `name, u8 primitive, u64 canonical bits`. Creation/resolution records add `u8 primitive` after binder and before rights, ordered strictly by `(context, binder, primitive)`, with the same aggregate bounds. Designation edges retain kinds 1/2 and carry their exact scalar referent primitive. Semantic topology verifies slot, creation grant, retirement domain and endpoint primitive against every reachable instruction. Raw preflight validates scalar IDs, canonical bits and grant ordering. No v18 compatibility decoder. Legacy direct slot and atomic effects remain UInt64.

### Aggregate descriptor candidate (not admitted in typed executable v19)

The recursive entity descriptor retains terminal tag `0` (scalar), contextual layer `1` and common-medium layer `2`. Terminal `3` is followed by 32 fingerprint bytes. Its ordinary semantic type is an exact aggregate contract, not a scalar or declaration identifier. The contract body is the existing SHA-256 preimage after the `UBYTEC-AGGREGATE-CONTENT-V0` NUL-terminated domain separator: little-endian i32 node tag 0 + scalar enum as i32; tag 1 + fixed count i32 + child; tag 2 + three length-prefixed UTF-8 nominal origin strings + RFC UUID + 32-byte definition digest + field count + ordered length-prefixed field names and child nodes. A descriptor must byte-match a host-admitted independently bound contract; bytes alone do not authenticate the nominal claim. Descriptor extent 4 MiB, depth 32, leaves 4096, nodes 8192. v19 raw and flow admission continue rejecting aggregate terminals pending a closed executable contract table and instruction semantics.

The candidate aggregate contract table consists of `i32 count`, followed by sorted unique rows (`32-byte fingerprint`, `i32 descriptor byte count`, `descriptor bytes`). Maximum 4096 rows and 16 MiB total. Raw preflight checks lengths, order, digest, and exact end; semantic resolution checks each descriptor against a trusted contract and requires exact coverage of referenced aggregate types. This is a preparatory codec, not yet a v20 executable section.

### Typed executable revision 20 (first aggregate slice)

When type entries contain an aggregate terminal, a length-prefixed aggregate contract table follows the type table. Every aggregate reference must resolve to an exact table entry, and every entry must be used. This executable slice admits only structural fixed scalar array descriptors (`i32 1, i32 count, i32 0, i32 primitive`). `typed-designation` 0.2.0 adds PACK (local opcode 8, type index) and PROJECT (local opcode 9, type index then leaf ordinal i32). PACK consumes the canonical scalar leaf sequence and produces one immutable aggregate; PROJECT consumes the exact aggregate type and returns the selected scalar. No aggregate local binding, callable signature, or nominal type admission in this slice.

The v20 managed structural profile additionally permits aggregate local bindings and internal function argument/result descriptors (including contextual designation layers). Exact contract closure still derives from PACK/PROJECT instruction evidence in the module; roots remain scalar/void. Contextual designation operations keep their existing opcode and lifetime/loan semantics. PACK is subject to a 16 MiB cumulative canonical content construction budget per executing context.

The v20 type-index operands of CREATE_DESIGNATION, RETIRE_DESIGNATION, SEND_DESIGNATION and RECEIVE_DESIGNATION can now resolve structural aggregate contracts. The opcode encoding is unchanged. The managed temporal executor admits a host-selected dynamic aggregate medium independently of the payload; serialized aggregate topology and aggregate SHARED_DESIGNATE remain rejected until resource and authority rows encode their exact contract references.

For v20 closed process batches containing aggregate type entries, after the scalar topology edge table a byte indicates presence (0/1) of a dynamic aggregate topology block. A present block has i32 scalar medium anchor (-1 for independent), creator count and sorted rows `(i32 context, RFC UUID binder, 32-byte contract fingerprint, u8 rights, i32 limit)`, receiver count and sorted rows without limit, then edge count and sorted rows `(i32 source, i32 destination, RFC UUID source binder, RFC UUID destination binder, 32-byte fingerprint)`. Rights are Read/Write/Retire only. References must resolve to admitted executable contracts; anchoring permits scalar and aggregate grants to share the same actual medium, not merely a nominal name. Root transitive code must have matching lifecycle/edge admission. Static aggregate resources and additional aggregate media are not yet represented.

The latest v20 draft supersedes the earlier single-block presence byte: closed batches with aggregate type entries encode an i32 aggregate medium count followed by each medium's i32 anchor, resource count and rows (name, 32-byte contract fingerprint, i32 canonical byte extent, bytes), slot count and sorted rows (context, slot, location, binder UUID, rights), creator and receiver tables as above, and edge table as above with an additional u8 AllowCreated flag. Independent witnesses are distinct per unanchored row; anchors are unique. The combined scalar/aggregate topology is bounded, and slot indices are unique per context across all media. Static payloads are validated against the exact admitted contract. v20 is an unmerged draft, not a released compatibility promise.

`typed-designation` 0.3.0 adds SELECT_ELEMENT (local opcode 10, aggregate type index and i32 leaf ordinal). In this draft it consumes a direct contextual aggregate designation and produces a scalar component designation; its parent identity/lifetime is retained. The verifier forbids storing or passing component designations across callable boundaries, pending path-scoped authority. Existing EVALUATE, STORE and identity operations act on the component; PROJECT continues to operate only on ordinary aggregate values.

Component loans now use the same callable signature and existing access/return summaries; the dynamic authority bank keys the actual designation by parent identity, contract and leaf. A returned component must exactly match an admitted argument identity. Derived-path return summaries are not admitted yet; no new wire field is introduced for these exact-argument loans.

`typed-designation` 0.4.0 adds SELECT_ELEMENT_DYNAMIC (local opcode 11, aggregate type index only). The stack holds the parent designation followed by an ordinary integer index. It consumes both and returns the selected element designation after checking the full 64-bit index against the admitted homogeneous array extent. Constant selection retains opcode 10 and its immediate ordinal. No dynamic index is encoded into the contract or re-evaluated through a stored designation.

SELECT_ELEMENT and SELECT_ELEMENT_DYNAMIC now infer the result designation's domain from the verified parent operand rather than assuming a contextual domain. The contract operand encoding is unchanged. For common-medium parents, leaf access uses the coordinator's aggregate read/write event with parent location, contract fingerprint and canonical leaf ordinal; a component is not an independent shared location. Direct transmission and retirement of such a component are rejected by provenance admission. Parent-level grants govern leaf access in this profile.

Aggregate static slot rows now append an i32 leaf-grant count and sorted `(i32 leaf, u8 rights)` rows; only Read/Write or their union is legal. The total batch leaf grant budget is 131072, with at most 4096 per slot. The ordinal is validated against the slot's exact contract. Whole-parent rights do not gain any authority from leaf grants. This extends the unreleased v20 draft.

Aggregate creation and dynamic resolution rows now append the same canonical leaf-grant table as static slots (i32 count followed by sorted i32 leaf/u8 rights). The combined 131072-entry leaf-policy budget covers static, creator and receiver declarations. Dynamic authorization requires the actual birth principal or committed delivery membership; mere existence of a policy does not grant access. This remains an unreleased v20 draft.

`typed-temporal` 0.8.0 adds SEND_COMPONENT (local 12) and RECEIVE_COMPONENT (local 13), encoded as peer index and aggregate parent designation type index. Their stack operand/result is the homogeneous scalar element designation in the same binder domain. Aggregate topology edge flags bit 0 = AllowCreated, bit 1 = Component. Queued identity carries parent location and canonical leaf ordinal; dynamic delivery admits that ordinal only. No parent designation or authority is returned. The current component profile admits homogeneous scalar arrays and one relation per directed endpoint pair.

The typed-temporal 0.9.0 registry adds SEND_AGGREGATE_VALUE (local opcode 14) and RECEIVE_AGGREGATE_VALUE (local opcode 15), encoded as peer i32 and ordinary aggregate type-table index i32. In closed v20 aggregate batches, after the aggregate media table, an i32 value-edge count precedes sorted unique (source i32, destination i32, 32-byte contract fingerprint) rows. These edges have no binder or medium witness. Their exact contract and directed authority are checked transitively from each process root; queue admission shares the existing endpoint and message budgets and bounds queued content to 16 MiB. Public immutable content is transmitted, not identity or access rights. UBC accepts `A >-> B : [t_int64:2]` (and reverse/bidirectional forms); adding `&[M]` selects the distinct designation contract. Compiler-owned send/receive signatures lower to the appropriate opcodes. Dynamic/component modifiers require a designation domain. This is still an unreleased v20 managed profile; general nominal contracts, secret aggregate transport and autonomous/native parity are not admitted.

Host-pinned nominal aggregate executable admission: v20 descriptor tag 2 may be used for independently bound Struct/Record content contracts, including heterogeneous scalar leaves and nested fixed fields. The typed payload/module decoder accepts an explicit trusted aggregate contract map; the default decoder still rejects nominal descriptors, and a matching fingerprint alone cannot replace exact descriptor bytes. PACK, PROJECT and constant SELECT_ELEMENT use canonical flattened logical leaf ordinals, not native offsets; replacement reconstructs the logical field/index path. The managed temporal adapter accepts the same explicit trust map. This does not admit user-source nominal declarations, classes, untrusted embedded nominal claims, dynamic heterogeneous indexing or heterogeneous component channels. CLI/default binary admission remains closed to nominal content.

Compound selection foundation: a canonical logical field/index path (field ordinal and array index, each delimited) is rooted in the original aggregate contract fingerprint. Equal flattened offsets and counts do not imply identity: wrappers and their sole children remain distinct. A selected subtree has the exact embedded descriptor and its independently reproducible fingerprint, with descriptor coordinates rebased for independent ordinary values. Content projection and replacement validate the exact child contract and copy only the selected logical interval; the original snapshot and siblings remain unchanged. The containment predicate is directional and must be combined with a live parent binding identity and explicit rights before admitting loans. Compound designation operands, opcode encoding, provenance and runtime authority wiring are not admitted yet.

Local invocation authority can now represent exact compound selection targets alongside existing whole-binding and scalar-leaf targets. A granted subtree covers only descendants of the same live parent binding and root contract; equal byte/cell extent does not permit upward access. Scalar ordinal identity remains canonical for existing instructions. Nested loans intersect the requested rights with actual caller authority and verified returns remain exact argument identities. This is the authority foundation; compound designation operands and instructions still need to construct and consume these targets through admitted storage adapters.

Local compound designation operands now carry the original live parent binding and canonical subtree selection. Binding storage checks both the exact root and selected content contract, uses selected rights for read/write, and supports speculative updates without exposing parent bytes. Managed reference and temporal adapters consume the operand for evaluation, store, identity comparison and verified call/return, charging selected bytes for reads and root bytes for replacement. No instruction produces these operands yet: the next phase is bounded path encoding, typed flow/provenance admission and SELECT_SUBTREE lowering. Common-medium subtree operands remain separate and unimplemented.

SELECT_SUBTREE (typed-designation 0.5.0, local opcode 12) selects a local compound descendant by preorder ordinal, excluding the root and scalar leaves. The root operand contract is explicit. Raw preflight bounds the ordinal; semantic verification resolves it against the admitted descriptor and requires a contextual aggregate designation. Both managed executors preserve the original live parent and compose paths when selecting from a subtree. No new authority is granted by selection itself. Common-medium selection is rejected. Source lowering is a separate integration step.

Host-admitted inline class content uses aggregate descriptor tag 3, with the same authority/module/version, normalized declaration UUID, definition digest and ordered fields as tag 2. Existing struct/record descriptors are unchanged. Class content is ordinary content; identity is introduced by an explicit contextual binding or another admitted individuation operation, never by decoding the descriptor.

Nominal member visibility: explicit public/internal annotations are pinned by the independently selected definition contract. Closed-module execution admits these but not private/protected members. A future restricted-member profile needs independently established code-owner evidence and enforcement on every relevant operation (including PACK, PROJECT, SELECT_ELEMENT, SELECT_SUBTREE, CALL, ordinary snapshots and transport). Guest AST owner annotations or function names are not authority. Secret confidentiality remains a separate axis.

Out-of-band nominal code ownership evidence is issued by the host-selected source compiler after binary verification. It binds the exact module image SHA-256 to a closed function-index map and complete authority/module/version/nominal declaration identities. Module-level functions have no nominal owner; constructor and method entries are mapped from compiler plans, never guest AST claims. A different body with the same nominal definition contract, altered image or re-linked indices cannot reuse this receipt. This is a preparatory host-side evidence API, not an authenticated wire format or a signature. Restricted members remain unadmitted until the opcode verifier consumes this evidence and closes all content access paths.

The host-selected nominal compilation path now runs an independent access pass on a stable copy of the exact admitted module image. Aggregate descriptor nodes retain their resolved nominal owner as host-side metadata; PROJECT and SELECT_ELEMENT check all crossed field boundaries, SELECT_SUBTREE checks its canonical path, PACK checks all nominal construction fields, and CALL checks the admitted callee's visibility. The pass is closed-module only and does not replace type/provenance/authority verification. It rejects unsupported aggregate operations. Private/protected still require enforcement at every execution entry and a non-bypassable policy for whole-content replacement and escaping designations; do not admit them yet.

Whole aggregate STORE and STORE_RESULT are now checked using the destination aggregate type from independently verified flow states. The verifier checks every nominal field of that exact contract, including nested fields and repeated array shapes; scalar writes through selected designations still depend on selection and runtime authority. New identity initialization and ordinary snapshot copying are not whole-content mutation. Owned serial and temporal entry APIs consume the decoded plan of a stable image snapshot after ownership and access verification, and permit only the admitted executable entry. Temporal execution may activate multiple instances of that entry. Existing unowned paths remain limited to the currently admitted public/internal profiles; private/protected admission still requires a mandatory execution gate and non-escaping member authority.

Restricted nominal component selections carry an activation-confined provenance bit. The access verifier derives selection sites from independently admitted field paths and visibility; repeated identical instructions are all tagged. The existing provenance fixed point carries confinement across stack operations, joins, local binding initialization/assignment/evaluation and descendant selection. A confined designation cannot cross a CALL, RETURN or common-medium send/retirement boundary; same-owner calls may instead receive the parent and select anew. Ordinary content read through an authorized designation does not inherit confinement (visibility is not confidentiality). This is a conservative initial policy; restricted fields remain unadmitted until the owned execution gate is mandatory, and adversarial tests currently simulate restricted sites on admitted layouts.

The owned closed-module profile admits private/protected members (protected exact-owner only until inheritance is implemented). Restricted nominal declarations use descriptor tags 4 (struct/record) and 5 (class), with the same canonical field layout and definition digest; nested contracts inherit the owned-admission requirement. Unowned serial/temporal module and direct-plan entries reject restricted contracts. Only exact-image owned admission enters the private execution core. This profile retains activation confinement for restricted designations: explicit capability-based delegation remains a future operation, not an implicit side effect of visibility. Whole-content snapshots are ordinary values, while replacement and projection remain checked. No restricted nominal linking or common-medium transport is admitted.

Explicit host-selected confined loans are admitted on an exact function index, CALL instruction and argument position, with a read/write effect ceiling. The out-of-band ownership receipt snapshots the grants and binds them to the entire image. The provenance fixed point checks inferred callee effects against the ceiling; the delegated parameter is conservatively confined for every invocation of that callable. Returning or forwarding it is denied unless a separate exact call-site grant authorizes forwarding. Runtime loans still require a live exact target and the caller's available rights; a grant does not confer rights to the parent or siblings. No new opcode or transferable bearer token is introduced. This is a host policy primitive for a future explicit source-level delegation capability, not a general reflection bypass. Cross-context delegation and derived designation returns remain unadmitted.

Derived contextual designation returns now have a separate inferred origin set from exact loan returns. A returned component must originate in an explicit aggregate loan; the fixed point propagates descendant provenance through calls and nested selection. Runtime return admission checks strict canonical containment in an admitted argument, a live target and the immediate caller's existing authority bank. Returning a designation does not grant any additional rights, nor change the identity or lifetime of its parent. Derived return summaries are not accepted as external import/export effects in this wire version. Restricted selection remains confined by owned admission; an explicit return-delegation policy is required before restricted descendants can be returned. No new opcode or implicit heap lifetime is introduced.
