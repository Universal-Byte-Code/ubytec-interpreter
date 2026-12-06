using System.Security.Cryptography;
using System.Text;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.Scopes;
using Ubytec.Language.Syntax.Scopes.Contexts;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>
/// Linux x86-64 NASM emitted from the typed portable binary model. Labels are index-derived and
/// therefore do not depend on source names, parser objects, or AST identity.
/// </summary>
public sealed record PortableX64Compilation(
    string Assembly,
    IReadOnlyList<string> FunctionLabels,
    IReadOnlyList<string> ImportLabels,
    IReadOnlyList<string> ExportLabels)
{
    /// <summary>Returns the native label assigned to one portable FunctionIndex.</summary>
    public string GetFunctionLabel(int index) => FunctionLabels[index];

    /// <summary>Returns the unresolved native symbol assigned to one portable ImportIndex.</summary>
    public string GetImportLabel(int index) => ImportLabels[index];

    /// <summary>Returns the object-local native alias assigned to one portable ExportIndex.</summary>
    public string GetExportLabel(int index) => ExportLabels[index];
}

/// <summary>Semantic cause of an emitted intentional trap, not a host signal classification.</summary>
public enum PortableTrapKind
{
    /// <summary>Unclassified intentional trap.</summary>
    Unknown,
    /// <summary>Explicit TRAP instruction.</summary>
    ExplicitTrap,
    /// <summary>Checked block input conversion failure.</summary>
    CheckedBlockInput,
    /// <summary>Checked block result conversion failure.</summary>
    CheckedBlockResult,
    /// <summary>Invalid callable selector.</summary>
    InvalidCallableSelector
}

/// <summary>One intentional trap marker and its optional checked input ordinal.</summary>
public sealed record PortableNativeTrap(string Label, PortableTrapKind Kind, int? InputIndex);

/// <summary>Assembly-symbol interval for one verified occurrence; zero-length intervals are permitted.</summary>
[CLSCompliant(false)]
public sealed record PortableNativeSite(PortableInstructionOccurrence Occurrence,
    string BeginLabel, string EndLabel, IReadOnlyList<string> Ud2Labels)
{
    /// <summary>Semantic annotations for emitted UD2 sites, in emission order.</summary>
    public IReadOnlyList<PortableNativeTrap> Traps { get; init; } = Array.Empty<PortableNativeTrap>();
}

/// <summary>Optional observer-only INT3 at the entry or normal exit of a portable function.</summary>
[CLSCompliant(false)]
public sealed record PortableNativeActivationMarker(uint FunctionIndex, bool Enter, string Label);

/// <summary>Observed control edge admitting a lexical path, not a dynamic identity.</summary>
[CLSCompliant(false)]
public sealed record PortableNativeScopeMarker(uint FunctionIndex, string Label,
    IReadOnlyList<int> Regions, int? Reenter = null);

/// <summary>Provenance candidate for emitted NASM, not a resolved or authenticated ELF address map.</summary>
[CLSCompliant(false)]
public sealed record PortableX64Provenance(PortableX64Compilation Compilation,
    string AssemblyDigest, IReadOnlyList<PortableNativeSite> Sites)
{
    /// <summary>Optional observer-only activation markers in emitted assembly.</summary>
    public IReadOnlyList<PortableNativeActivationMarker> ActivationMarkers { get; init; } =
        Array.Empty<PortableNativeActivationMarker>();
    /// <summary>Optional lexical control-edge markers in emitted assembly.</summary>
    public IReadOnlyList<PortableNativeScopeMarker> ScopeMarkers { get; init; } =
        Array.Empty<PortableNativeScopeMarker>();
}

/// <summary>
/// Reference x64 backend for indexed Portable Module Format v0.
///
/// The backend consumes only verified portable bytes or <see cref="PortableBinaryModule"/>. It does
/// not inspect source text, <c>SourceCompilation</c>, parser state, or AST entities. Portable imports
/// remain unresolved external symbols keyed by ImportIndex; native binding is a later loader/linker
/// responsibility.
/// </summary>
public static class PortableX64Backend
{

    /// <summary>Verifies, decodes, and compiles canonical UBCM bytes to Linux x86-64 NASM.</summary>
    public static PortableX64Compilation Compile(ReadOnlySpan<byte> bytes, bool optimizeTailCalls = false, bool optimizeScalarRegions = false, bool optimizeScalarFrameRegisters = false, bool optimizeScalarImmediates = false, bool optimizeScalarBranches = false, bool optimizeScalarCoalescing = false, bool optimizeByteReductions = false, bool optimizeAdaptiveByteReductions = false)
    {
        PortableBinaryVerifier.Verify(bytes);
        return Compile(PortableBinaryCodec.Decode(bytes), optimizeTailCalls, optimizeScalarRegions, optimizeScalarFrameRegisters, optimizeScalarImmediates, optimizeScalarBranches, optimizeScalarCoalescing, optimizeByteReductions, optimizeAdaptiveByteReductions);
    }

    /// <summary>Compiles a typed portable module to Linux x86-64 NASM.</summary>
    [CLSCompliant(false)]
    public static PortableX64Compilation Compile(PortableBinaryModule module, bool optimizeTailCalls = false, bool optimizeScalarRegions = false, bool optimizeScalarFrameRegisters = false, bool optimizeScalarImmediates = false, bool optimizeScalarBranches = false, bool optimizeScalarCoalescing = false, bool optimizeByteReductions = false, bool optimizeAdaptiveByteReductions = false) =>
        CompileCore(module, optimizeTailCalls, null, 0, null, null, optimizeScalarRegions || optimizeScalarFrameRegisters || optimizeScalarImmediates || optimizeScalarBranches || optimizeScalarCoalescing, optimizeScalarFrameRegisters || optimizeScalarCoalescing, optimizeScalarImmediates, optimizeScalarBranches, optimizeScalarCoalescing, optimizeByteReductions || optimizeAdaptiveByteReductions, optimizeAdaptiveByteReductions);

    /// <summary>Emit unoptimized NASM with object-local marker symbols for each verified instruction
    /// and each emitted UD2. The returned map must still be resolved and bound to the assembled artifact.</summary>
    [CLSCompliant(false)]
    public static PortableX64Provenance CompileWithProvenance(ReadOnlySpan<byte> bytes,
        int maxInstructions = 1_000_000, bool traceActivations = false)
    {
        PortableBinaryVerifier.Verify(bytes);
        var sites = new List<PortableNativeSite>();
        var markers = traceActivations ? new List<PortableNativeActivationMarker>() : null;
        var scopeMarkers = traceActivations ? new List<PortableNativeScopeMarker>() : null;
        var compilation = CompileCore(PortableBinaryCodec.Decode(bytes), false, sites, maxInstructions, markers, scopeMarkers, false, false, false, false, false, false, false);
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(compilation.Assembly)));
        return new PortableX64Provenance(compilation, digest, sites.AsReadOnly())
        {
            ActivationMarkers = markers is null ? Array.Empty<PortableNativeActivationMarker>() : markers.AsReadOnly(),
            ScopeMarkers = scopeMarkers is null ? Array.Empty<PortableNativeScopeMarker>() : scopeMarkers.AsReadOnly()
        };
    }

    private static PortableX64Compilation CompileCore(PortableBinaryModule module, bool optimizeTailCalls,
        List<PortableNativeSite>? sites, int maxInstructions, List<PortableNativeActivationMarker>? markers,
        List<PortableNativeScopeMarker>? scopeMarkers, bool optimizeScalarRegions, bool optimizeScalarFrameRegisters, bool optimizeScalarImmediates, bool optimizeScalarBranches, bool optimizeScalarCoalescing, bool optimizeByteReductions, bool optimizeAdaptiveByteReductions)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (module.Executable is not { } executable)
            throw new NotSupportedException("x64 code generation requires the indexed executable PMF profile.");

        // Re-encoding validates caller-constructed typed models without consulting source state.
        byte[] canonical = PortableBinaryCodec.Encode(module);
        PortableBinaryVerifier.Verify(canonical);
        // Emit from a private decoded snapshot of the exact verified bytes, not mutable
        // caller-owned instruction/array objects.
        executable = PortableBinaryCodec.Decode(canonical).Executable!;
        if (executable.Contexts.Restricted && (optimizeTailCalls || optimizeScalarRegions || optimizeByteReductions))
            throw new InvalidDataException("Restricted profiles do not permit experimental scalar lowering or frame-reusing tail calls.");
        int dispatchBudget = 65536;
        var occurrences = sites is null ? null :
            PortableBinaryVerifier.IdentifyInstructions(canonical, maxInstructions)
                .GroupBy(site => site.FunctionIndex)
                .ToDictionary(group => group.Key, group => group.ToArray());

        string[] functionLabels = Enumerable.Range(0, executable.Functions.Count)
            .Select(FunctionLabel)
            .ToArray();
        string[] importLabels = Enumerable.Range(0, executable.Imports.Count)
            .Select(ImportLabel)
            .ToArray();
        string[] exportLabels = Enumerable.Range(0, executable.Exports.Count)
            .Select(ExportLabel)
            .ToArray();

        var moduleScope = BuildModuleScope(executable, functionLabels, importLabels);
        var output = new StringBuilder();
        output.AppendLine("bits 64");
        output.AppendLine("default rel");
        output.AppendLine("section .text");
        foreach (string import in importLabels)
            output.AppendLine($"extern {import}");

        for (int index = 0; index < executable.Functions.Count; index++)
            EmitFunction(output, executable, index, functionLabels, moduleScope, optimizeTailCalls, ref dispatchBudget,
                occurrences?.GetValueOrDefault((uint)index) ?? Array.Empty<PortableInstructionOccurrence>(), sites, markers, scopeMarkers, optimizeScalarRegions, optimizeScalarFrameRegisters, optimizeScalarImmediates, optimizeScalarBranches, optimizeScalarCoalescing, optimizeByteReductions, optimizeAdaptiveByteReductions);

        for (int index = 0; index < executable.Exports.Count; index++)
        {
            PortableExecutableExport export = executable.Exports[index];
            string alias = exportLabels[index];
            string target = functionLabels[checked((int)export.FunctionIndex)];
            // ExportIndex is module-local. Only the ABI projection may publish host-facing symbols.
            // Keeping this alias local allows independently assembled objects to share indices.
            output.AppendLine($"{alias}:");
            output.AppendLine($"  jmp {target}");
        }

        output.AppendLine("section .note.GNU-stack noalloc noexec nowrite progbits");
        return new PortableX64Compilation(
            output.ToString().ReplaceLineEndings("\n"),
            functionLabels,
            importLabels,
            exportLabels);
    }

    private static ScopeContext BuildModuleScope(
        PortableExecutableModule executable,
        IReadOnlyList<string> functionLabels,
        IReadOnlyList<string> importLabels)
    {
        var scope = new ScopeContext
        {
            StartLabel = "ubytec_binary_module_start",
            EndLabel = "ubytec_binary_module_end",
            DeclaredByKeyword = "module"
        };

        for (int index = 0; index < executable.Functions.Count; index++)
        {
            PortableExecutableFunction function = executable.Functions[index];
            scope.Callables.Add(
                FunctionName(index),
                new CallableBinding(
                    FunctionName(index),
                    functionLabels[index],
                    function.ArgumentTypeIndices.Count,
                    ResolveType(executable, function.ReturnTypeIndex)));
        }

        for (int index = 0; index < executable.Imports.Count; index++)
        {
            PortableExecutableImport import = executable.Imports[index];
            scope.Callables.Add(
                ImportName(index),
                new CallableBinding(
                    ImportName(index),
                    importLabels[index],
                    ImportCallCellCount(executable, import),
                    new UType(PrimitiveType.Int64)));
        }

        return scope;
    }

    private static void EmitFunction(
        StringBuilder output,
        PortableExecutableModule executable,
        int functionIndex,
        IReadOnlyList<string> functionLabels,
        ScopeContext moduleScope,
        bool optimizeTailCalls,
        ref int dispatchBudget,
        IReadOnlyList<PortableInstructionOccurrence> occurrences,
        List<PortableNativeSite>? sites, List<PortableNativeActivationMarker>? markers,
        List<PortableNativeScopeMarker>? scopeMarkers, bool optimizeScalarRegions, bool optimizeScalarFrameRegisters, bool optimizeScalarImmediates, bool optimizeScalarBranches, bool optimizeScalarCoalescing, bool optimizeByteReductions, bool optimizeAdaptiveByteReductions)
    {
        PortableExecutableFunction function = executable.Functions[functionIndex];
        UType returnType = ResolveType(executable, function.ReturnTypeIndex);
        if (returnType.Type != PrimitiveType.Void && !FunctionCode.IsCellType(returnType))
            throw new NotSupportedException($"FunctionIndex {functionIndex} return type is not supported by the x64 cell ABI.");

        string label = functionLabels[functionIndex];
        int slotCount = executable.CallableSlots?.Banks[functionIndex].Count ?? 0;
        int switchCount = function.Instructions.Count(instruction => instruction.OpCode == SWITCH.OP);
        // Scalar bindings keep their original offsets. The callable bank sits below all
        // locals, above the evaluation-stack baseline and has no BindingIndex.
        int localCount = function.LocalTypeIndices.Count;
        var storage = new ActivationStorageLayout();
        var localOffsets = new int[localCount];
        for (int index = 0; index < localCount; index++) localOffsets[index] = storage.ReserveCell();
        for (int index = 0; index < slotCount; index++) storage.ReserveCell();
        var switchOffsets = new int[switchCount];
        for (int index = 0; index < switchCount; index++) switchOffsets[index] = storage.ReserveCell();
        uint[] bindTargets = function.Instructions.OfType<PortableCallableInstruction>()
            .Where(instruction => instruction.Operation == 0)
            .Select(instruction => instruction.Second!.Value).Distinct().OrderBy(target => target).ToArray();
        if (bindTargets.Length > 256)
            throw new NotSupportedException("CallableLocal x64 supports at most 256 distinct bind targets per function.");
        // Promote explicitly initialized prefix locals in eligible leaf
        // functions. Save slots extend the frame without changing binding offsets.
        var promoted = new Dictionary<int, (string Register, int SaveOffset)>();
        if (optimizeScalarFrameRegisters && sites is null &&
            function.Instructions.All(ScalarRegionInstructionEligible))
        {
            foreach (var instruction in function.Instructions)
            {
                if (instruction is not PortableVariableInstruction variable) break;
                int index = checked((int)variable.BindingIndex);
                int local = index - function.ArgumentTypeIndices.Count;
                if (local < 0 || local >= localCount || promoted.ContainsKey(index)) continue;
                UType type = ResolveType(executable, function.LocalTypeIndices[local]);
                if (type.Type is not (PrimitiveType.Int64 or PrimitiveType.UInt64) || IsReadOnly(type))
                    continue;
                if (promoted.Count == 4) break;
                promoted.Add(index, ($"r{12 + promoted.Count}", storage.ReserveCell()));
            }
        }
        var frame = new ScopeContext
        {
            StartLabel = label,
            EndLabel = label + "__end",
            DeclaredByKeyword = "func",
            ExpectedReturnType = returnType,
            ArgumentCount = function.ArgumentTypeIndices.Count,
            FrameSize = storage.FrameSize
        };
        frame.Callables.Add(
            FunctionName(functionIndex),
            new CallableBinding(FunctionName(functionIndex), label, function.ArgumentTypeIndices.Count, returnType));

        for (int index = 0; index < function.ArgumentTypeIndices.Count; index++)
        {
            UType type = ResolveType(executable, function.ArgumentTypeIndices[index]);
            RequireCellType(type, functionIndex, index);
            int offset = ActivationStorageLayout.ArgumentOffset(function.ArgumentTypeIndices.Count, index);
            frame.Symbols.Add(BindingName(index), new StackBinding(
                BindingName(index),
                type,
                offset,
                IsReadOnly(type)));
        }

        for (int local = 0; local < function.LocalTypeIndices.Count; local++)
        {
            UType type = ResolveType(executable, function.LocalTypeIndices[local]);
            int bindingIndex = checked(function.ArgumentTypeIndices.Count + local);
            RequireCellType(type, functionIndex, bindingIndex);
            frame.Symbols.Add(BindingName(bindingIndex), new StackBinding(
                BindingName(bindingIndex),
                type,
                localOffsets[local],
                IsReadOnly(type)));
        }

        for (int index = 0; index < switchCount; index++)
            frame.SwitchSlots.Enqueue(switchOffsets[index]);

        var scopes = new CompilationScopes { EmitProcessEntryPoint = false };
        scopes.Push(CloneModuleScope(moduleScope));
        scopes.Push(frame);

        var rejected = optimizeScalarRegions
            ? function.Instructions.FirstOrDefault(instruction => !ScalarRegionInstructionEligible(instruction))
            : null;
        if (rejected is not null)
            output.AppendLine($"  ; scalar-rejected f{functionIndex} {rejected.GetType().Name} opcode=0x{rejected.OpCode:X2}");
        output.AppendLine($"{label}:");
        if (markers is not null) EmitActivationMarker(output, markers, (uint)functionIndex, true);
        output.AppendLine("  push rbp");
        output.AppendLine("  mov rbp, rsp");
        if (frame.FrameSize != 0)
            output.AppendLine($"  sub rsp, {frame.FrameSize}");
        foreach (var entry in promoted)
        {
            output.AppendLine($"  ; scalar-frame f{functionIndex} b{entry.Key} {entry.Value.Register}");
            output.AppendLine($"  mov qword [rbp - {-entry.Value.SaveOffset}], {entry.Value.Register}");
        }
        for (int slot = 0; slot < slotCount; slot++)
            output.AppendLine($"  mov qword {CallableAddress(localCount, (uint)slot)}, 0");

        if (sites is not null && occurrences.Count != function.Instructions.Count)
            throw new InvalidDataException("Verified instruction boundaries disagree with typed decoder.");
        var lexical = scopeMarkers is null ? null : new PortableLexicalScopeLayout(function.Instructions);
        var regions = optimizeScalarRegions && sites is null && rejected is null
            ? PortableScalarValueGraph.AnalyzeFunction(function, functionIndex).ToDictionary(region => region.StartInstruction)
            : null;
        var byteReduction = optimizeByteReductions && sites is null && promoted.Count == 0 &&
            slotCount == 0 && switchCount == 0
            ? PortableByteReductionPlan.TryCreate(function, frame) : null;
        for (int index = 0; index < function.Instructions.Count; index++)
        {
            // The exact recognized prefix initializes both locals. The fast
            // path branches to the common epilogue or falls through to the
            // original LOOP, with no stack writes before its alias guard.
            if (index == 2 && byteReduction is not null)
                AppendIndented(output, byteReduction.Emit(frame, optimizeAdaptiveByteReductions));
            if (regions is not null && regions.TryGetValue(index, out var region))
            {
                int next = index + region.InstructionCount;
                bool fuseIf = optimizeScalarBranches && next < function.Instructions.Count &&
                    function.Instructions[next] is PortableOperandFreeInstruction { OpCode: IF.OP };
                if (TryEmitScalarRegion(region, frame, promoted, optimizeScalarImmediates, optimizeScalarCoalescing, fuseIf,
                    out string? falseCondition) is string lowered)
                {
                    output.AppendLine($"  ; scalar-region f{functionIndex} site{index} count{region.InstructionCount}");
                    AppendIndented(output, lowered);
                    index += region.InstructionCount - 1;
                    if (falseCondition is not null)
                    {
                        // Retain the normal IF scope transition and its exact labels.
                        // Only the stack predicate consumption changes.
                        string branch = CompileStructuredOperandFree(IF.OP, scopes).ReplaceLineEndings("\n");
                        const string stackPredicate = "pop rax\n  test rax, rax\n  je ";
                        if (!branch.Contains(stackPredicate, StringComparison.Ordinal))
                            throw new InvalidDataException("Unexpected portable IF lowering contract.");
                        output.AppendLine("  ; scalar-branch");
                        AppendIndented(output, branch.Replace(stackPredicate, $"j{falseCondition} ", StringComparison.Ordinal));
                        index++;
                    }
                    continue;
                }
                output.AppendLine($"  ; scalar-fallback f{functionIndex} site{index} count{region.InstructionCount} inputs{region.LiveIns.Count}");
            }
            if (optimizeTailCalls &&
                PortableX64TailCallOptimizer.TryEmit(executable, function, index, functionLabels) is string tail)
            {
                AppendIndented(output, tail);
                index++; // The verified adjacent RETURN is included in the tail transfer.
                continue;
            }

            PortableInstruction instruction = function.Instructions[index];
            string assembly;
            if (instruction is PortableVariableInstruction variable &&
                promoted.TryGetValue(checked((int)variable.BindingIndex), out var initializer))
                assembly = $"mov {initializer.Register}, 0x{variable.InitialCell:X16}";
            else if (instruction is PortableMemoryInstruction { Mode: PortableMemoryAccessMode.Binding,
                BindingIndex: uint bindingIndex } memory &&
                promoted.TryGetValue(checked((int)bindingIndex), out var resident))
                assembly = memory.MemoryOpCode == 0x50
                    ? $"push {resident.Register}"
                    : $"pop {resident.Register}";
            else
                assembly = instruction is PortableCallableInstruction callable
                    ? CompileCallable(callable, executable, functionIndex, index, localCount, bindTargets, scopes, ref dispatchBudget)
                    : CompileInstruction(instruction, executable, functionIndex, function, scopes, frame);
            if (scopeMarkers is not null)
                assembly = InstrumentScopeEdge(assembly, function.Instructions,
                    (uint)functionIndex, index, lexical!, scopeMarkers);
            if (sites is null)
                AppendIndented(output, assembly);
            else
                AppendWithProvenance(output, assembly, occurrences[index], function.Instructions[index], sites);
        }

        if (scopes.Count != 2)
            throw new InvalidDataException(
                $"FunctionIndex {functionIndex} ended with {scopes.Count - 2} unterminated portable control scope(s).");

        if (returnType.Type == PrimitiveType.Void)
            output.AppendLine("  xor eax, eax");
        output.AppendLine(frame.EndLabel + ":");
        foreach (var entry in promoted.Values)
            output.AppendLine($"  mov {entry.Register}, qword [rbp - {-entry.SaveOffset}]");
        output.AppendLine("  mov rsp, rbp");
        output.AppendLine("  pop rbp");
        if (markers is not null) EmitActivationMarker(output, markers, (uint)functionIndex, false);
        output.AppendLine("  ret");
    }

    // First register lowering: no raw memory, calls, indirect control,
    // address-taking or unknown instructions in the enclosing function.
    // In particular, do not change physical stack traffic in code that
    // can inspect arbitrary addresses or cross an opaque call boundary.
    private static bool ScalarRegionInstructionEligible(PortableInstruction instruction) =>
        instruction switch
        {
            PortablePushInstruction or PortableVariableInstruction or PortableReturnInstruction => true,
            // Normalized WHILE uses a structured BREAK guard. These edges
            // end regions; no register state crosses the transfer.
            PortableControlTransferInstruction transfer => transfer.OpCode is 0x07 or 0x08,
            PortableMemoryInstruction { Mode: PortableMemoryAccessMode.Binding } => true,
            // Stack permutations are conventional lowering barriers. The
            // preceding region materializes its complete outgoing window.
            PortableStackIndexInstruction stack => stack.StackOpCode is 0x18 or 0x1D or 0x1E,
            PortableOperandFreeInstruction op => op.OpCode is
                >= 0x20 and <= 0x2A or >= 0x30 and <= 0x36 or
                >= 0x40 and <= 0x49 or >= 0x12 and <= 0x17 or >= 0x19 and <= 0x1C
                or 0x01 or 0x03 or 0x04 or 0x05 or 0x06 or 0x0C or 0x0D or 0x0F,
            _ => false
        };

    // A conservative caller-scratch-register allocator over the region's SSA-like
    // value IDs. No spills, no code motion, no elimination of frame effects.
    // Reject the entire candidate before emitting anything if unsupported.
    private static string? TryEmitScalarRegion(PortableScalarValueRegion region, ScopeContext frame,
        IReadOnlyDictionary<int, (string Register, int SaveOffset)> promoted, bool optimizeScalarImmediates,
        bool optimizeScalarCoalescing, bool fuseIf, out string? falseCondition)
    {
        falseCondition = null;
        string[] available = ["rax", "rcx", "rdx", "r8", "r9", "r10", "r11"];
        if (region.InstructionCount < 2 || region.LiveIns.Count > available.Length)
            return null;
        var registers = new Dictionary<int, string>();
        // Coalesce a single read -> nontrapping destructive left-operand
        // chain -> write of the same promoted local. No intervening access
        // to that binding is permitted; subsequent reads observe the committed
        // value. All effects remain ordered within this nontrapping chain.
        // The enclosing function is already a no-call, no-raw-memory leaf.
        var coalescedReads = new Dictionary<int, string>();
        if (optimizeScalarCoalescing)
        {
            foreach (var entry in promoted)
            {
                var accesses = region.Nodes.Where(n => n.BindingIndex == entry.Key).ToArray();
                if (accesses.Length < 2 ||
                    accesses[0].Kind != PortableScalarValueKind.FrameRead ||
                    accesses[1].Kind != PortableScalarValueKind.FrameWrite ||
                    accesses[0].Result is not int readId) continue;
                // Later reads/writes execute after the original commit point.
                // Reject any trap-capable/unsupported op before the write,
                // even if it is independent of the destructive value chain.
                if (region.Nodes.Any(n =>
                    n.InstructionIndex > accesses[0].InstructionIndex &&
                    n.InstructionIndex < accesses[1].InstructionIndex &&
                    n.Kind == PortableScalarValueKind.Scalar &&
                    n.Opcode is not (0x20 or 0x21 or 0x22 or 0x25 or 0x26 or 0x27 or 0x30 or 0x31 or 0x32 or 0x33
                        or >= 0x40 and <= 0x49))) continue;
                int value = readId;
                bool changed = false;
                foreach (var node in region.Nodes)
                {
                    if (node.InstructionIndex <= accesses[0].InstructionIndex ||
                        node.InstructionIndex >= accesses[1].InstructionIndex) continue;
                    if (!node.Inputs.Contains(value)) continue;
                    if (node.Kind != PortableScalarValueKind.Scalar ||
                        node.Inputs[0] != value || node.Result is not int next ||
                        node.Opcode is not (0x20 or 0x21 or 0x22 or 0x25 or 0x26 or 0x27 or 0x30 or 0x31 or 0x32 or 0x33))
                    {
                        value = -1;
                        break;
                    }
                    value = next;
                    changed = true;
                }
                if (changed && value == accesses[1].Inputs[0])
                    coalescedReads.Add(readId, entry.Value.Register);
            }
        }
        // An immediately following IF consumes exactly one boolean. The
        // linear graph has single-use values; the final comparison can
        // leave its result in flags instead of writing a cell. Recognize
        // also the compare/zero/EQ normalization emitted for source WHILE.
        int compareSite = -1;
        bool branchFalseOnTrue = false;
        int skippedZero = -1;
        if (fuseIf && region.LiveOuts.Count == 1 &&
            region.Nodes[^1] is { Kind: PortableScalarValueKind.Scalar, Opcode: >= 0x40 and <= 0x49 } last &&
            last.Result == region.LiveOuts[0])
        {
            compareSite = last.InstructionIndex;
            if (region.Nodes.Count >= 3 && last.Opcode is 0x40 or 0x41)
            {
                var comparison = region.Nodes[^3];
                var zero = region.Nodes[^2];
                if (comparison.Kind == PortableScalarValueKind.Scalar &&
                    comparison.Opcode is >= 0x40 and <= 0x49 &&
                    zero.Kind == PortableScalarValueKind.Constant &&
                    StackCode.DecodeImmediate(zero.Immediate.ToArray()) == 0 &&
                    comparison.Result is int predicate && zero.Result is int literalId &&
                    last.Inputs.Count == 2 && last.Inputs[0] == predicate && last.Inputs[1] == literalId)
                {
                    compareSite = comparison.InstructionIndex;
                    skippedZero = literalId;
                    branchFalseOnTrue = last.Opcode == 0x40;
                }
            }
        }
        // Value IDs are single-use in this linear stack graph. Defer only
        // a literal consumed as the RHS of an explicitly supported op.
        // x64 sign-extends imm32; do not truncate unsigned large literals.
        var immediateValues = new Dictionary<int, int>();
        if (optimizeScalarImmediates)
        {
            var rightOperands = region.Nodes.Where(node =>
                node.Kind == PortableScalarValueKind.Scalar && node.Inputs.Count == 2 &&
                node.Opcode is 0x20 or 0x21 or 0x22 or 0x30 or 0x31 or 0x32 or >= 0x40 and <= 0x49)
                .Select(node => node.Inputs[1]).ToHashSet();
            foreach (var node in region.Nodes)
            {
                if (node.Kind != PortableScalarValueKind.Constant ||
                    node.Result is not int id || id == skippedZero || !rightOperands.Contains(id)) continue;
                ulong bits = StackCode.DecodeImmediate(node.Immediate.ToArray());
                int encoded = unchecked((int)bits);
                if (unchecked((ulong)(long)encoded) == bits)
                    immediateValues.Add(id, encoded);
            }
        }
        var lines = new List<string>();
        string? Allocate(int id)
        {
            string? reg = available.FirstOrDefault(r => !registers.ContainsValue(r));
            if (reg is not null) registers.Add(id, reg);
            return reg;
        }

        // Pop only the consumed part of the incoming stack, top first.
        foreach (int id in region.LiveIns.Reverse())
        {
            string? reg = Allocate(id);
            if (reg is null) return null;
            lines.Add($"pop {reg}");
        }

        foreach (var node in region.Nodes)
        {
            if (compareSite >= 0 && node.InstructionIndex > compareSite) continue;
            if (node.Kind == PortableScalarValueKind.Constant)
            {
                if (immediateValues.ContainsKey(node.Result!.Value)) continue;
                string? reg = Allocate(node.Result!.Value);
                if (reg is null) return null;
                ulong bits = StackCode.DecodeImmediate(node.Immediate.ToArray());
                lines.Add($"mov {reg}, 0x{bits:X16}");
                continue;
            }
            if (node.Kind is PortableScalarValueKind.FrameRead or PortableScalarValueKind.FrameWrite)
            {
                if (node.BindingIndex is not int bindingIndex ||
                    !frame.Symbols.TryGetValue(BindingName(bindingIndex), out var binding) ||
                    binding.Type.Type is not (PrimitiveType.Int64 or PrimitiveType.UInt64) ||
                    binding.Region is not null || binding.Register is not null)
                    return null;
                if (node.Kind == PortableScalarValueKind.FrameRead)
                {
                    if (coalescedReads.TryGetValue(node.Result!.Value, out var direct))
                    {
                        registers.Add(node.Result.Value, direct);
                        lines.Add("  ; scalar-coalesced");
                        continue;
                    }
                    string? reg = Allocate(node.Result!.Value);
                    if (reg is null) return null;
                    lines.Add(promoted.TryGetValue(bindingIndex, out var resident)
                        ? $"mov {reg}, {resident.Register}" : $"mov {reg}, qword {binding.Address}");
                }
                else
                {
                    if (binding.ReadOnly || !registers.Remove(node.Inputs[0], out string? reg))
                        return null;
                    if (promoted.TryGetValue(bindingIndex, out var resident))
                    {
                        if (resident.Register != reg)
                            lines.Add($"mov {resident.Register}, {reg}");
                    }
                    else lines.Add($"mov qword {binding.Address}, {reg}");
                }
                continue;
            }

            if (!registers.Remove(node.Inputs[0], out string? left))
                return null;
            if (node.Inputs.Count == 2)
            {
                bool immediate = immediateValues.Remove(node.Inputs[1], out int literal);
                string? right;
                if (immediate)
                    right = literal.ToString(System.Globalization.CultureInfo.InvariantCulture);
                else if (!registers.Remove(node.Inputs[1], out right))
                    return null;
                string? mnemonic = node.Opcode switch
                {
                    0x20 => "add", 0x21 => "sub", 0x22 => "imul",
                    0x30 => "and", 0x31 => "or", 0x32 => "xor", _ => null
                };
                if (mnemonic is not null)
                {
                    if (immediate)
                        lines.Add("  ; scalar-immediate");
                    lines.Add(immediate && node.Opcode == 0x22
                        ? $"imul {left}, {left}, {right}"
                        : $"{mnemonic} {left}, {right}");
                }
                else
                {
                    string? condition = node.Opcode switch
                    {
                        0x40 => "e", 0x41 => "ne", 0x42 => "l", 0x43 => "le",
                        0x44 => "g", 0x45 => "ge", 0x46 => "b", 0x47 => "be",
                        0x48 => "a", 0x49 => "ae", _ => null
                    };
                    if (condition is null) return null;
                    (string low, string low32) = left switch
                    {
                        "rax" => ("al", "eax"), "rcx" => ("cl", "ecx"), "rdx" => ("dl", "edx"),
                        _ => (left + "b", left + "d")
                    };
                    if (immediate) lines.Add("  ; scalar-immediate");
                    lines.Add($"cmp {left}, {right}");
                    if (node.InstructionIndex == compareSite)
                    {
                        falseCondition = branchFalseOnTrue ? condition : condition switch
                        {
                            "e" => "ne", "ne" => "e", "l" => "ge", "le" => "g",
                            "g" => "le", "ge" => "l", "b" => "ae", "be" => "a",
                            "a" => "be", "ae" => "b",
                            _ => throw new InvalidDataException("Unknown scalar predicate.")
                        };
                        continue;
                    }
                    lines.Add($"set{condition} {low}");
                    lines.Add($"movzx {low32}, {low}");
                }
            }
            else
            {
                string? mnemonic = node.Opcode switch
                {
                    0x25 => "inc", 0x26 => "dec", 0x27 => "neg", 0x33 => "not", _ => null
                };
                if (mnemonic is null) return null;
                lines.Add($"{mnemonic} {left}");
            }
            registers.Add(node.Result!.Value, left);
        }

        if (falseCondition is null)
        {
            foreach (int id in region.LiveOuts)
            {
                if (!registers.Remove(id, out string? reg)) return null;
                lines.Add($"push {reg}");
            }
        }
        if (registers.Count != 0 || immediateValues.Count != 0) return null;
        return string.Join("\n", lines);
    }

    // The lowering owns the real branch labels. A marker after a condition
    // is reached only on its successful edge; an END marker is reached after
    // any shared result guard. Unmatched SWITCH comparisons do not admit
    // branch scopes. LOOP entry is also its back-edge destination.
    private static string InstrumentScopeEdge(string assembly, IReadOnlyList<PortableInstruction> code,
        uint function, int index, PortableLexicalScopeLayout layout, List<PortableNativeScopeMarker> markers)
    {
        int[] before = layout.Before[index], after = layout.After[index];
        string Marker(int[] path, int? reenter = null)
        {
            string label = $"..@ubytec_prov_scope_{function}_{index}_{markers.Count}";
            markers.Add(new(function, label, Array.AsReadOnly(path), reenter));
            return label + ":\n  int3";
        }

        // Placement is backend-specific; the target lexical path is not.
        switch (code[index].OpCode)
        {
            case WHILE.OP:
                int newline = assembly.IndexOf('\n');
                if (newline < 0) throw new InvalidDataException("Missing WHILE condition lowering.");
                return assembly.Insert(newline + 1, Marker(before) + "\n") + "\n" + Marker(after);
            case LOOP.OP:
                return assembly + "\n" + Marker(after, index);
            case IF.OP: case BLOCK.OP: case BRANCH.OP: case ELSE.OP:
                return assembly + "\n" + Marker(after);
            case DEFAULT.OP when !before.SequenceEqual(after):
                return assembly + "\n" + Marker(after);
            case END.OP:
                // A matched BRANCH jumps over remaining comparisons; an
                // unmatched comparison reaches its END without admitting it.
                // Retirement occurs at the common SWITCH exit.
                return code[before[^1]].OpCode == BRANCH.OP ? assembly : assembly + "\n" + Marker(after);
            default:
                return assembly;
        }
    }

    private static void EmitActivationMarker(StringBuilder output,
        List<PortableNativeActivationMarker> markers, uint function, bool enter)
    {
        string label = $"..@ubytec_prov_activation_{function}_{(enter ? "enter" : "leave")}";
        markers.Add(new PortableNativeActivationMarker(function, enter, label));
        output.AppendLine(label + ":");
        output.AppendLine("  int3");
    }

    private static string CompileInstruction(
        PortableInstruction instruction,
        PortableExecutableModule executable,
        int functionIndex,
        PortableExecutableFunction function,
        CompilationScopes scopes,
        ScopeContext frame) => instruction switch
    {
        PortableOperandFreeInstruction operandFree => CompileOperandFree(operandFree.OpCode, scopes),
        PortableReturnInstruction ret => CompileReturn(ret, executable, functionIndex, function, frame),
        PortableVariableInstruction variable => CompileVariable(variable, function, frame),
        PortablePushInstruction push => new StackOperations.PUSH(push.Immediate.ToArray()).Compile(scopes),
        PortableStackIndexInstruction stack => CompileStackIndex(stack, scopes),
        PortableExtendedStackInstruction extended => CompileExtendedStack(extended, scopes),
        PortableBranchInstruction branch => new BRANCH(unchecked((long)branch.CaseCell)).Compile(scopes),
        PortableControlTransferInstruction transfer => CompileTransfer(transfer, scopes),
        PortableContractBlockInstruction contract => CompileContractBlock(contract, executable, scopes),
        PortableBlockInstruction block => new BLOCK(block.ResultTypeIndex is uint typeIndex
            ? ResolveType(executable, typeIndex) : null).Compile(scopes),
        PortableCallInstruction call => CompileCall(call, executable, scopes),
        PortableFunctionAddressInstruction address =>
            new FunctionOperations.FNADDR(FunctionName(checked((int)address.FunctionIndex))).Compile(scopes),
        PortableCallIndirectInstruction indirect =>
            new FunctionOperations.CALLI(indirect.ArgumentCount, indirect.ReturnType).Compile(scopes),
        PortableMemoryInstruction memory => CompileMemory(memory, scopes),
        _ => throw new NotSupportedException(
            $"Portable instruction type '{instruction.GetType().Name}' has no x64 lowering contract.")
    };

    private static string CallableAddress(int localCount, uint slot) =>
        $"[rbp - {-ActivationStorageLayout.CellOffset(checked(localCount + (int)slot))}]";

    private static string CompileCallable(
        PortableCallableInstruction instruction, PortableExecutableModule executable,
        int functionIndex, int instructionIndex, int localCount, IReadOnlyList<uint> bindTargets,
        CompilationScopes scopes, ref int dispatchBudget)
    {
        PortableCallableTable table = executable.CallableSlots
            ?? throw new InvalidDataException("Callable instruction has no slot bank.");
        PortableCallableSignature signature = table.Get(functionIndex, instruction.Slot);
        string destination = CallableAddress(localCount, instruction.Slot);
        switch (instruction.Operation)
        {
            case 0:
                // Zero is Empty. Selectors are private, never guest scalar values.
                return $"mov qword {destination}, {checked(instruction.Second!.Value + 1)}";
            case 1:
                return $"mov rax, {CallableAddress(localCount, instruction.Second!.Value)}\n  mov qword {destination}, rax";
            case 2:
                return $"mov qword {destination}, 0";
            case 3:
            {
                // A slot may acquire any compatible target minted by this activation,
                // including via COPY. Restrict dispatch to that finite set, not all code.
                dispatchBudget -= Math.Max(1, bindTargets.Count);
                if (dispatchBudget < 0)
                    throw new NotSupportedException("CallableLocal x64 dispatch expansion limit exceeded.");
                string prefix = $"ubytec_binary_f_{functionIndex}__cap_{instructionIndex}";
                var output = new StringBuilder();
                uint[] allowed = bindTargets.Where(target =>
                {
                    PortableExecutableFunction function = executable.Functions[(int)target];
                    return signature.Matches(function.ReturnTypeIndex, function.ArgumentTypeIndices);
                }).ToArray();
                foreach (uint target in allowed)
                {
                    output.AppendLine($"cmp qword {destination}, {checked(target + 1)}");
                    output.AppendLine($"je {prefix}_target_{target}");
                }
                output.AppendLine("ud2 ; empty or invalid callable selector");
                foreach (uint target in allowed)
                {
                    output.AppendLine($"{prefix}_target_{target}:");
                    output.AppendLine(CompileCall(new PortableCallInstruction(PortableCallTargetKind.LocalFunction, target), executable, scopes));
                    output.AppendLine($"jmp {prefix}_end");
                }
                output.AppendLine($"{prefix}_end:");
                return output.ToString();
            }
            default:
                throw new InvalidDataException("Unknown callable opcode.");
        }
    }

    private static string CompileReturn(
        PortableReturnInstruction instruction,
        PortableExecutableModule executable,
        int functionIndex,
        PortableExecutableFunction function,
        ScopeContext frame)
    {
        UType expected = ResolveType(executable, function.ReturnTypeIndex);
        if (instruction.TypeIndex is uint explicitIndex)
        {
            UType actual = ResolveType(executable, explicitIndex);
            if (actual.Type != expected.Type || actual.Modifiers != expected.Modifiers ||
                actual.FixedArraySize != expected.FixedArraySize)
                throw new InvalidDataException(
                    $"FunctionIndex {functionIndex} RETURN type does not match its function result type.");
        }

        return (expected.Type == PrimitiveType.Void
                ? "xor eax, eax"
                : "pop rax\n  " + FunctionCode.Canonicalize(expected)) +
            $"\n  jmp {frame.EndLabel}";
    }

    private static string CompileVariable(
        PortableVariableInstruction instruction,
        PortableExecutableFunction function,
        ScopeContext frame)
    {
        int index = checked((int)instruction.BindingIndex);
        if (index < function.ArgumentTypeIndices.Count)
            throw new InvalidDataException("VAR cannot initialize an argument BindingIndex.");
        if (!frame.Symbols.TryGetValue(BindingName(index), out StackBinding? binding))
            throw new InvalidDataException("VAR BindingIndex is outside the function frame.");
        return $"mov rax, 0x{instruction.InitialCell:X16}\n  mov qword {binding.Address}, rax";
    }

    private static string CompileContractBlock(
        PortableContractBlockInstruction instruction, PortableExecutableModule executable, CompilationScopes scopes)
    {
        string assembly = new BLOCK(ResolveType(executable, instruction.ResultTypeIndex)).Compile(scopes);
        ScopeContext block = scopes.Peek();
        block.IsContractBlock = true;
        block.CheckedBlockResult = instruction.Checked;
        var output = new System.Text.StringBuilder(assembly).AppendLine();
        for (int i = 0; i < instruction.InputTypeIndices.Count; i++)
        {
            int offset = checked((instruction.InputTypeIndices.Count - 1 - i) * 8);
            UType type = ResolveType(executable, instruction.InputTypeIndices[i]);
            output.AppendLine($"  mov rax, qword [rsp + {offset}]");
            output.AppendLine(FunctionCode.CanonicalizeBlockCell(type, instruction.Checked, scopes));
            output.AppendLine($"  mov qword [rsp + {offset}], rax");
        }
        return output.ToString();
    }

    private static string CompileTransfer(PortableControlTransferInstruction instruction, CompilationScopes scopes)
    {
        uint ordinal = instruction.TargetOrdinal;
        bool continuing = instruction.Operation == CONTINUE.OP;
        foreach (ScopeContext scope in scopes.All)
        {
            if (scope.DeclaredByKeyword is "func" or "action") break;
            if (!scope.IsLoop && (continuing || (scope.DeclaredByKeyword != "switch" && !scope.IsContractBlock))) continue;
            if (ordinal == 0)
                return continuing ? $"jmp {scope.StartLabel} ; CONTINUE" : $"jmp {scope.EndLabel} ; BREAK";
            ordinal--;
        }
        throw new InvalidDataException("Verified control target does not exist in native scopes.");
    }

    private static string CompileExtendedStack(PortableExtendedStackInstruction instruction, CompilationScopes scopes) =>
        instruction.Operation switch
        {
            0x11 => new ExtendedStackOperations.PUSH16(instruction.Index).Compile(scopes),
            0x18 => new ExtendedStackOperations.DROP16(instruction.Index).Compile(scopes),
            0x1D => new ExtendedStackOperations.PICK16(instruction.Index).Compile(scopes),
            0x1E => new ExtendedStackOperations.ROLL16(instruction.Index).Compile(scopes),
            _ => throw new InvalidDataException("Unknown extended stack opcode.")
        };

    private static string CompileStackIndex(PortableStackIndexInstruction instruction, CompilationScopes scopes) =>
        instruction.StackOpCode switch
        {
            StackOperations.DROP.OP => new StackOperations.DROP(instruction.Index).Compile(scopes),
            StackOperations.PICK.OP => new StackOperations.PICK(instruction.Index).Compile(scopes),
            StackOperations.ROLL.OP => new StackOperations.ROLL(instruction.Index).Compile(scopes),
            _ => throw new InvalidDataException(
                $"Opcode 0x{instruction.StackOpCode:X2} is not a portable stack-index instruction.")
        };

    private static string CompileCall(
        PortableCallInstruction instruction,
        PortableExecutableModule executable,
        CompilationScopes scopes)
    {
        string name = instruction.TargetKind switch
        {
            PortableCallTargetKind.LocalFunction when instruction.TargetIndex < executable.Functions.Count =>
                FunctionName(checked((int)instruction.TargetIndex)),
            PortableCallTargetKind.Import when instruction.TargetIndex < executable.Imports.Count =>
                ImportName(checked((int)instruction.TargetIndex)),
            PortableCallTargetKind.LocalFunction => throw new InvalidDataException("FunctionIndex is outside the Function table."),
            PortableCallTargetKind.Import => throw new InvalidDataException("ImportIndex is outside the Import table."),
            _ => throw new InvalidDataException($"Reserved CALL TargetKind {(byte)instruction.TargetKind}.")
        };
        return new FunctionOperations.CALL(name).Compile(scopes);
    }

    private static string CompileMemory(PortableMemoryInstruction instruction, CompilationScopes scopes) =>
        instruction.Mode switch
        {
            PortableMemoryAccessMode.Address => MemoryOperation(instruction.MemoryOpCode, null, null, scopes),
            PortableMemoryAccessMode.RawTyped when instruction.RawType is PrimitiveType type =>
                MemoryOperation(instruction.MemoryOpCode, null, type, scopes),
            PortableMemoryAccessMode.Binding when instruction.BindingIndex is uint index =>
                MemoryOperation(instruction.MemoryOpCode, BindingName(checked((int)index)), null, scopes),
            _ => throw new InvalidDataException("Malformed portable LOAD/STORE operands.")
        };

    private static string MemoryOperation(
        byte opcode,
        string? binding,
        PrimitiveType? accessType,
        CompilationScopes scopes) => opcode switch
    {
        MemoryOperations.LOAD.OP => new MemoryOperations.LOAD(binding, accessType).Compile(scopes),
        MemoryOperations.STORE.OP => new MemoryOperations.STORE(binding, accessType).Compile(scopes),
        _ => throw new InvalidDataException($"Opcode 0x{opcode:X2} is not LOAD or STORE.")
    };

    private static string CompileOperandFree(byte opcode, CompilationScopes scopes)
    {
        if (opcode is LOOP.OP or IF.OP or ELSE.OP or END.OP or WHILE.OP or SWITCH.OP)
            return CompileStructuredOperandFree(opcode, scopes);

        if (!PortableCoreWireContract.IsOperandFree(opcode))
            throw new NotSupportedException($"Opcode 0x{opcode:X2} has no operand-free x64 lowering contract.");
        IOpCode operation = OpcodeFactory.Create(opcode, [], []);

        int depth = scopes.Count;
        string assembly = operation.Compile(scopes);
        if (scopes.Count != depth)
            throw new InvalidDataException(
                $"Opcode 0x{opcode:X2} unexpectedly changed portable structured scope state.");
        return assembly;
    }

    private static string CompileStructuredOperandFree(byte opcode, CompilationScopes scopes)
    {
        if (opcode == END.OP && scopes.Count <= 2)
            throw new InvalidDataException("Portable END cannot close the function or module scope.");

        int depth = scopes.Count;
        IOpCode operation = opcode switch
        {
            LOOP.OP => new LOOP(),
            IF.OP => new IF(),
            ELSE.OP => new ELSE(),
            END.OP => new END(),
            WHILE.OP => new WHILE(),
            SWITCH.OP => new SWITCH(null),
            _ => throw new InvalidDataException($"Opcode 0x{opcode:X2} is not normalized structured control flow.")
        };

        string assembly = operation.Compile(scopes);
        int expectedDepth = opcode switch
        {
            BLOCK.OP or LOOP.OP or IF.OP or WHILE.OP or SWITCH.OP => depth + 1,
            END.OP => depth - 1,
            _ => depth
        };
        if (scopes.Count != expectedDepth)
            throw new InvalidDataException(
                $"Opcode 0x{opcode:X2} produced an invalid portable scope transition {depth}->{scopes.Count}; expected {expectedDepth}.");
        return assembly;
    }

    private static ScopeContext CloneModuleScope(ScopeContext source)
    {
        var clone = new ScopeContext
        {
            StartLabel = source.StartLabel,
            EndLabel = source.EndLabel,
            DeclaredByKeyword = source.DeclaredByKeyword
        };
        foreach ((string name, CallableBinding binding) in source.Callables)
            clone.Callables.Add(name, binding);
        return clone;
    }

    private static UType ResolveType(PortableExecutableModule executable, uint typeIndex)
    {
        if (typeIndex >= executable.Types.Count)
            throw new InvalidDataException("TypeIndex is outside the Type table.");
        PortableExecutableType type = executable.Types[checked((int)typeIndex)];
        string? name = null;
        if (type.NameStringIndex is uint nameIndex)
        {
            if (nameIndex >= executable.Strings.Count)
                throw new InvalidDataException("Type name StringIndex is outside the String table.");
            name = executable.Strings[checked((int)nameIndex)];
        }
        return new UType(
            type.Primitive,
            type.Modifiers,
            name: name,
            fixedArraySize: checked((nuint)type.FixedArraySize));
    }

    private static int ImportCallCellCount(
        PortableExecutableModule executable,
        PortableExecutableImport import)
    {
        bool legacyBuffer = import.Arguments.Count == 4 &&
            import.Arguments.All(argument =>
                argument.PassingMode == PortablePassingMode.Value &&
                ResolveType(executable, argument.TypeIndex).Type == PrimitiveType.UInt64) &&
            ResolveType(executable, import.ReturnTypeIndex).Type == PrimitiveType.Int64;
        if (legacyBuffer)
            return 5;

        int cells = 2; // budget_ms + result_address
        foreach (PortableBoundaryDescriptor argument in import.Arguments)
            cells += argument.PassingMode is PortablePassingMode.LoanRead or PortablePassingMode.LoanWrite ? 2 : 1;
        return cells;
    }

    private static void RequireCellType(UType type, int functionIndex, int bindingIndex)
    {
        if (!FunctionCode.IsCellType(type))
            throw new NotSupportedException(
                $"FunctionIndex {functionIndex} BindingIndex {bindingIndex} is not supported by the x64 cell ABI.");
    }

    private static bool IsReadOnly(UType type) =>
        (type.Modifiers & (TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0;


    private static string FunctionName(int index) => $"f{index}";
    private static string ImportName(int index) => $"i{index}";
    private static string BindingName(int index) => $"b{index}";
    private static string FunctionLabel(int index) => $"ubytec_binary_f_{index}";
    private static string ImportLabel(int index) => $"ubytec_binary_import_{index}";
    private static string ExportLabel(int index) => $"ubytec_binary_export_{index}";

    private static void AppendWithProvenance(StringBuilder output, string assembly,
        PortableInstructionOccurrence occurrence, PortableInstruction instruction, List<PortableNativeSite> sites)
    {
        // NASM ..@ labels do not change the scope of ordinary local labels.
        // Symbols are object-local (no global directive) and may be stripped by a linker.
        string prefix = $"..@ubytec_prov_{occurrence.FunctionIndex}_{occurrence.InstructionOffset}";
        string begin = prefix + "_begin", end = prefix + "_end";
        var traps = new List<string>();
        var reasons = new List<PortableNativeTrap>();
        output.AppendLine(begin + ":");
        foreach (string line in assembly.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length == 0) continue;
            string mnemonic = line.Split(';', 2)[0].Trim();
            if (string.Equals(mnemonic, "ud2", StringComparison.OrdinalIgnoreCase))
            {
                string trap = prefix + "_ud2_" + traps.Count;
                int ordinal = traps.Count;
                traps.Add(trap);
                // Classification derives from the lowering contract. A BREAK jumps to its
                // owning END's shared result guard; that guard's actual site remains END.
                var reason = instruction switch
                {
                    PortableContractBlockInstruction { Checked: true } block when ordinal < block.InputTypeIndices.Count =>
                        new PortableNativeTrap(trap, PortableTrapKind.CheckedBlockInput, ordinal),
                    PortableCallableInstruction { Operation: 3 } =>
                        new PortableNativeTrap(trap, PortableTrapKind.InvalidCallableSelector, null),
                    _ when instruction.OpCode == TRAP.OP =>
                        new PortableNativeTrap(trap, PortableTrapKind.ExplicitTrap, null),
                    _ when instruction.OpCode == END.OP =>
                        new PortableNativeTrap(trap, PortableTrapKind.CheckedBlockResult, null),
                    _ => new PortableNativeTrap(trap, PortableTrapKind.Unknown, null)
                };
                reasons.Add(reason);
                output.AppendLine(trap + ":");
            }
            output.Append("  ").AppendLine(line);
        }
        output.AppendLine(end + ":");
        sites.Add(new PortableNativeSite(occurrence, begin, end, traps.AsReadOnly()) { Traps = reasons.AsReadOnly() });
    }

    private static void AppendIndented(StringBuilder output, string assembly)
    {
        foreach (string line in assembly.ReplaceLineEndings("\n").Split('\n'))
            if (line.Length != 0)
                output.Append("  ").AppendLine(line);
    }
}
