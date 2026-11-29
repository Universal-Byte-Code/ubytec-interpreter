using Ubytec.Language.Operations;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;
using BindingBank = Ubytec.Language.Operations.RuntimeBindingBank<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType, Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>>;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Portable;

public enum PortableScalarBoundaryKind
{
    Enter, Budget, Return, Trap, Abort, Terminate, Call,
    ScopeEnter = 9, ScopeLeave, ScopeTransfer, ReturnPending
}

/// <summary>One admitted semantic boundary; fuel counts attempted verified instructions.</summary>
public sealed record PortableScalarBoundary(ulong Round, PortableScalarBoundaryKind Kind,
    PortablePublishedEvent Event, ulong Fuel, PortableInstructionOccurrence? Occurrence, ulong? Result);

/// <summary>Null result denotes a void or trapped context; lifecycle events distinguish the cases.</summary>
public sealed record PortableScalarOutcome(IReadOnlyList<PortableScalarBoundary> Trace, IReadOnlyList<ulong?> Results,
    PortableTemporalSnapshot SemanticState);

/// <summary>Managed restricted temporal reference. Supports DirectOnly and explicitly
/// selected CallableLocal profiles. Admission covers direct calls and all static CAP_BIND targets.
/// Callable slots are private activation state, never evaluation cells or native addresses.</summary>
public static class PortableTemporalScalarReference
{
    private sealed record Plan(uint Function, PortableInstruction[] Code, PortableInstructionOccurrence[] Sites,
        int[] Targets, int[][] Cases, PortableInstruction?[] BlockExit, PrimitiveType ReturnType,
        PrimitiveType[] Bindings, int Arguments, int CallableSlots, CoreInstruction?[] Core)
    {
        internal LexicalScopes Lexical { get; init; } = null!;
    }
    private sealed class Frame(Plan plan, IReadOnlyList<Operand> arguments) : RuntimeFrame<Plan, Operand>(plan, arguments)
    {
        internal BindingBank? Bindings;
        internal uint?[] Slots = new uint?[plan.CallableSlots];
        internal int? Reenter;

        private void Declare(int index, PortableScopedBindingInstanceId key)
        {
            if (!Bindings!.TryDeclare(key, Plan.Bindings[index]))
                throw new InvalidOperationException("Duplicate live binding.");
            Owned.Add(index, key);
            if (Arguments is { } args && index < args.Count)
                Bindings.Set(key, RuntimeCellOperand.Typed(Plan.Bindings[index], RuntimeCellOperand.Bits(args[index])));
        }

        internal void CommitScope(PortableTemporalCoordinator coordinator, PortableTurnKey turn, RuntimeScopeStep step)
        {
            ScopeStack.Commit(step,
                _ => coordinator.EnterScope(turn, Activation!.Value),
                (region, scope) =>
                {
                    coordinator.LeaveScope(turn, scope);
                    foreach (int index in Owned.Where(pair => pair.Value.Scope == scope).Select(pair => pair.Key).ToArray())
                    {
                        Bindings!.Remove(Owned[index]);
                        Owned.Remove(index);
                    }
                    if (Reenter == region) Reenter = null;
                },
                (region, scope) =>
                {
                    for (int i = 0; i < Plan.Bindings.Length; i++)
                        if (Plan.Lexical.Owner(i)[^1] == region)
                            Declare(i, coordinator.Identity.ResolveScopedBindingIdentity(scope, checked((uint)i)));
                    if (region == -1) CompleteEntry();
                });
        }

        internal void AdmitBindings()
        {
            if (Activation is null || Bindings is not null)
                throw new InvalidOperationException("Invalid binding admission.");
            Bindings = new BindingBank();
        }
    }
    private sealed class State
    {
        internal readonly PortableRuntimeContextId Context;
        internal readonly RuntimeExecutionContext<Frame, Operand> Execution = new();
        internal RuntimeActivations<Frame> Frames => Execution.Frames;
        internal State(PortableRuntimeContextId context, Frame root)
        {
            Context = context;
            Execution.Start(root, 1);
        }
        internal ulong Fuel;
    }

    private sealed record WireBoundary(PortableScalarBoundaryKind Kind, ulong Fuel,
        PortableInstructionOccurrence? Occurrence, string? Fault, uint?[]? Slots, int? Reenter);

    private static RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Proposal(PortableScalarBoundaryKind kind, int pc, ulong fuel,
        RuntimePreparedFrame<Operand>? workspace, BindingBank.Update? bindings, PortableInstructionOccurrence? occurrence,
        Operand? result, RuntimeCall<Plan, Operand>? invocation = null, string? Fault = null,
        uint?[]? Slots = null, RuntimeScopeStep Scope = default, int? Reenter = null)
    {
        var decision = new RuntimeTurnDecision(kind switch
        {
            PortableScalarBoundaryKind.Enter => RuntimeTurnKind.Enter,
            PortableScalarBoundaryKind.ScopeEnter or PortableScalarBoundaryKind.ScopeLeave => RuntimeTurnKind.Scope,
            PortableScalarBoundaryKind.Return => RuntimeTurnKind.Return,
            PortableScalarBoundaryKind.Abort => RuntimeTurnKind.Abort,
            PortableScalarBoundaryKind.Terminate => RuntimeTurnKind.Terminate,
            PortableScalarBoundaryKind.ReturnPending => RuntimeTurnKind.ReturnPending,
            PortableScalarBoundaryKind.ScopeTransfer => RuntimeTurnKind.ScopeTransfer,
            PortableScalarBoundaryKind.Call => RuntimeTurnKind.Call,
            PortableScalarBoundaryKind.Trap => RuntimeTurnKind.Trap,
            PortableScalarBoundaryKind.Budget => RuntimeTurnKind.Execute,
            _ => throw new InvalidOperationException("Unknown prepared boundary.")
        }, Scope);
        return new(decision, new(kind, fuel, occurrence, Fault, Slots, Reenter), pc,
            workspace, bindings, result, invocation);
    }

    private static bool ConvertAt(List<Operand> stack, int index, PrimitiveType type, bool check)
    {
        if (!RuntimeCellOperand.TryConvert(stack[index], type, check, out var converted)) return false;
        stack[index] = converted;
        return true;
    }

    private static ulong PopBits(List<Operand> stack) =>
        RuntimeCellOperand.Bits(CoreInstruction.Pop(stack));

    private static ulong Immediate(byte[] bytes)
    {
        ulong value = 0;
        for (int i = 0; i < bytes.Length; i++) value |= (ulong)bytes[i] << (i * 8);
        return value;
    }

    private static bool IsPrivate(byte op) => op is 0x0D or 0x0F or >= 0x12 and <= 0x17
        or >= 0x19 and <= 0x1C or >= 0x20 and <= 0x2A or >= 0x30 and <= 0x36 or >= 0x40 and <= 0x49;

    private static void Reserve(List<Operand> stack, int count, int limit)
    {
        CoreInstruction.Reserve(stack, count, limit);
    }

    private static void ApplyIndexed(List<Operand> stack, byte op, int index, int limit, bool extendedWord = false)
    {
        if (extendedWord)
        {
            Reserve(stack, 1, limit);
            ulong ReadByte(int offset) => (RuntimeCellOperand.Bits(stack[stack.Count - 1 - offset / 8]) >> (8 * (offset % 8))) & 255UL;
            stack.Add(RuntimeCellOperand.Raw(ReadByte(index) | (ReadByte(index + 1) << 8)));
            return;
        }
        _ = new CoreInstruction(CoreInstructionKind.Stack, index, op).Apply(stack, 0, limit);
    }

    // Only the top frame is privately copied; callers remain suspended until a return commit.
    private static RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Prepare(State state, IReadOnlyDictionary<uint, Plan> plans,
        IReadOnlyList<PortableExecutableType> types, int quantum, int maxStackCells, int maxDepth)
    {
        var decision = state.Execution.PlanTurn<Plan>(frame => frame, frame =>
            frame.Pc == frame.Plan.Code.Length
                ? new(null, ImplicitReturn: frame.Plan.ReturnType == PrimitiveType.Void)
                : new(frame.Plan.Lexical.Regions[frame.Pc], Reenter: frame.Reenter));
        if (decision.Kind == RuntimeTurnKind.Terminate)
            return Proposal(PortableScalarBoundaryKind.Terminate, 0, state.Fuel, null, null, null, state.Execution.Result);
        Frame frame = state.Frames.Peek();
        var plan = frame.Plan;
        switch (decision.Kind)
        {
            case RuntimeTurnKind.Enter:
                return Proposal(PortableScalarBoundaryKind.Enter, frame.Pc, state.Fuel, null, null, null, null);
            case RuntimeTurnKind.Scope:
                return Proposal(decision.Scope.Change == RuntimeScopeChange.Enter ? PortableScalarBoundaryKind.ScopeEnter :
                    PortableScalarBoundaryKind.ScopeLeave, frame.Pc, state.Fuel, null, null, null, null, Scope: decision.Scope);
            case RuntimeTurnKind.Return:
                return Proposal(PortableScalarBoundaryKind.Return, frame.Pc, state.Fuel, null, null, null, frame.Returned);
            case RuntimeTurnKind.Abort:
                return Proposal(PortableScalarBoundaryKind.Abort, frame.Pc, state.Fuel, null, null, null, null);
            case RuntimeTurnKind.Execute:
                break;
            default:
                throw new InvalidOperationException("Unexpected wire execution boundary.");
        }
        var workspace = frame.OpenWorkspace();
        var stack = workspace.Stack;
        var bindings = frame.Bindings!.BeginUpdate();
        PortableScopedBindingInstanceId Binding(int index) => frame.Owned[index];
        var slots = (uint?[])frame.Slots.Clone();
        int pc = frame.Pc;
        ulong fuel = state.Fuel;
        for (int charged = 0; charged < quantum; charged++)
        {
            if (pc == plan.Code.Length && plan.ReturnType == PrimitiveType.Void)
                return Proposal(PortableScalarBoundaryKind.Return, pc, fuel, workspace.Seal(pc), bindings, null, null, Slots: slots);
            if ((uint)pc >= (uint)plan.Code.Length) throw new InvalidDataException("Missing terminal instruction.");
            int site = pc++;
            var instruction = plan.Code[site];
            var occurrence = plan.Sites[site];
            fuel = checked(fuel + 1);
            RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Fault(string reason) => Proposal(PortableScalarBoundaryKind.Trap, pc, fuel, workspace.Seal(pc),
                bindings, occurrence, null, Fault: reason, Slots: slots);
            RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Call(uint targetIndex)
            {
                state.Frames.RequireSpace(maxDepth);
                frame.ReturnContinuation.RequireAvailable();
                var target = plans[targetIndex];
                var call = RuntimeCall<Plan, Operand>.FromStack(target, stack, target.Arguments);
                return Proposal(PortableScalarBoundaryKind.Call, pc, fuel, workspace.Seal(pc), bindings, occurrence,
                    null, call, Slots: slots);
            }
            bool ExitBlock(PortableInstruction? block)
            {
                uint? result = block switch
                {
                    PortableContractBlockInstruction c => c.ResultTypeIndex,
                    PortableBlockInstruction b => b.ResultTypeIndex,
                    _ => null
                };
                return result is not uint index || types[(int)index].Primitive == PrimitiveType.Void ||
                    ConvertAt(stack, stack.Count - 1, types[(int)index].Primitive,
                        block is PortableContractBlockInstruction { Checked: true });
            }

            if (plan.Core[site] is { } common)
            {
                int index = common.Argument;
                if (common.Kind == CoreInstructionKind.Load && !bindings.Get(Binding(index)).Slot.Initialized)
                    return Fault("UninitializedBinding");
                if (common.Kind == CoreInstructionKind.Initialize &&
                    bindings.Get(Binding(index)).Slot.Initialized)
                    throw new InvalidDataException("Scoped binding initialized twice.");
                var prepared = workspace.Execute(common, pc, maxStackCells,
                    input: instruction switch
                    {
                        PortablePushInstruction push => () => RuntimeCellOperand.Raw(Immediate(push.Immediate)),
                        PortableVariableInstruction variable => () => RuntimeCellOperand.Raw(variable.InitialCell),
                        _ => null
                    },
                    read: () => bindings.Get(Binding(index)).Slot.TryRead(out Operand value)
                        ? RuntimeCellOperand.Typed(plan.Bindings[index], RuntimeCellOperand.Canonical(plan.Bindings[index], RuntimeCellOperand.Bits(value)))
                        : throw new InvalidOperationException("Uninitialized binding."),
                    write: value => bindings.Set(Binding(index), RuntimeCellOperand.Typed(plan.Bindings[index],
                        common.Kind == CoreInstructionKind.Initialize ? RuntimeCellOperand.Bits(value)
                            : RuntimeCellOperand.Canonical(plan.Bindings[index], RuntimeCellOperand.Bits(value)))),
                    truth: value => RuntimeCellOperand.Bits(value) != 0);
                pc = prepared.NextPc;
            }
            else switch (instruction)
            {
                case PortableContractBlockInstruction contract:
                    int first = stack.Count - contract.InputTypeIndices.Count;
                    for (int i = 0; i < contract.InputTypeIndices.Count; i++)
                        if (!ConvertAt(stack, first + i, types[(int)contract.InputTypeIndices[i]].Primitive, contract.Checked))
                            return Fault("CheckedBlockInput");
                    break;
                case PortableBlockInstruction:
                case PortableOperandFreeInstruction op when op.OpCode is NOP.OP or LOOP.OP:
                    break;

                case PortableOperandFreeInstruction op when op.OpCode == SWITCH.OP:
                    ulong selector = PopBits(stack);
                    pc = plan.Targets[site];
                    foreach (int branch in plan.Cases[site])
                        if (((PortableBranchInstruction)plan.Code[branch]).CaseCell == selector)
                        {
                            pc = branch + 1;
                            break;
                        }
                    break;
                case PortableOperandFreeInstruction op when op.OpCode == DEFAULT.OP:
                    Reserve(stack, 1, maxStackCells);
                    stack.Add(RuntimeCellOperand.Raw(1));
                    break;

                case PortableOperandFreeInstruction op when op.OpCode == END.OP:
                case PortableControlTransferInstruction:
                    if (!ExitBlock(plan.BlockExit[site])) return Fault("CheckedBlockResult");
                    pc = plan.Targets[site];
                    break;
                case PortableStackIndexInstruction indexed:
                    ApplyIndexed(stack, indexed.StackOpCode, indexed.Index, maxStackCells);
                    break;
                case PortableExtendedStackInstruction extended:
                    ApplyIndexed(stack, extended.Operation, extended.Index, maxStackCells, extendedWord: extended.Operation == 0x11);
                    break;
                case PortableOperandFreeInstruction op when IsPrivate(op.OpCode):
                    if (!RuntimeCellOperand.TryApplyWireScalar(stack, op.OpCode, maxStackCells)) return Fault("ArithmeticFault");
                    break;
                case PortableCallInstruction call:
                    return Call(call.TargetIndex);
                case PortableCallableInstruction capability:
                    int slot = checked((int)capability.Slot);
                    switch (capability.Operation)
                    {
                        case 0: // CAP_BIND: static visible target, exact signature verified at admission.
                            slots[slot] = capability.Second!.Value;
                            break;
                        case 1: // CAP_COPY: preserve the empty state as well as the identity.
                            slots[slot] = slots[checked((int)capability.Second!.Value)];
                            break;
                        case 2: // CAP_CLEAR
                            slots[slot] = null;
                            break;
                        case 3: // CAP_CALL: the slot never enters the scalar stack.
                            if (slots[slot] is not uint targetIndex) return Fault("EmptyCallableSlot");
                            return Call(targetIndex);
                        default: throw new InvalidDataException("Unknown admitted capability operation.");
                    }
                    break;
                case PortableReturnInstruction:
                    var returning = workspace.Execute(new CoreInstruction(CoreInstructionKind.Return), pc, maxStackCells,
                        returnsValue: plan.ReturnType != PrimitiveType.Void,
                        normalizeReturn: value => RuntimeCellOperand.Typed(plan.ReturnType,
                            RuntimeCellOperand.Canonical(plan.ReturnType, RuntimeCellOperand.Bits(value))));
                    return Proposal(PortableScalarBoundaryKind.ReturnPending, returning.NextPc, fuel,
                        workspace.Seal(returning.NextPc), bindings, occurrence, returning.Result, Slots: slots);
                case PortableOperandFreeInstruction op when op.OpCode == TRAP.OP:
                    return Fault("ExplicitTrap");
                default:
                    throw new InvalidDataException("Unexpected admitted instruction.");
            }
            // End preparation at an edge that changes lifetimes. No worker
            // allocates identities or mutates the live scope stack.
            var scopes = plan.Lexical;
            if (scopes.Transfer(site, pc).Length != 0)
                return Proposal(PortableScalarBoundaryKind.ScopeTransfer, pc, fuel, workspace.Seal(pc), bindings, occurrence, null,
                    Slots: slots, Reenter: pc == scopes.Targets[site] ? scopes.Reentries[site] : null);
            if (charged + 1 == quantum)
                return Proposal(PortableScalarBoundaryKind.Budget, pc, fuel, workspace.Seal(pc), bindings, occurrence, null, Slots: slots);
        }
        throw new InvalidOperationException("Invalid quantum.");
    }

    private static Plan BuildPlan(PortableExecutableModule module, uint functionIndex,
        PortableInstructionOccurrence[] sites, int maxStackCells)
    {
        var function = module.Functions[(int)functionIndex];
        var code = function.Instructions.ToArray();
        if (code.Length != sites.Length) throw new InvalidDataException("Decoded code and verified boundaries disagree.");
        var bindingTypes = function.ArgumentTypeIndices.Concat(function.LocalTypeIndices)
            .Select(index => module.Types[(int)index].Primitive).ToArray();
        if (bindingTypes.Length > maxStackCells) throw new InvalidOperationException("Frame binding limit.");
        foreach (var instruction in code)
        {
            bool supported = instruction switch
            {
                PortablePushInstruction => true,
                PortableVariableInstruction => true,
                PortableMemoryInstruction memory => memory.Mode == PortableMemoryAccessMode.Binding,
                PortableBlockInstruction or PortableContractBlockInstruction or PortableBranchInstruction => true,
                PortableCallInstruction call => call.TargetKind == PortableCallTargetKind.LocalFunction,
                PortableCallableInstruction => module.Contexts.Profile == PortableExecutionProfile.CallableLocal,
                PortableStackIndexInstruction indexed => indexed.StackOpCode is 0x18 or 0x1D or 0x1E,
                PortableExtendedStackInstruction extended => extended.Operation is 0x11 or 0x18 or 0x1D or 0x1E,
                PortableOperandFreeInstruction op => IsPrivate(op.OpCode) || op.OpCode is TRAP.OP or NOP.OP
                    or LOOP.OP or END.OP or IF.OP or ELSE.OP or WHILE.OP or SWITCH.OP or DEFAULT.OP,
                PortableControlTransferInstruction transfer => transfer.Operation is BREAK.OP or CONTINUE.OP,
                PortableReturnInstruction => true,
                _ => false
            };
            if (!supported) throw new NotSupportedException($"Unsupported temporal scalar opcode 0x{instruction.OpCode:X2}.");
        }

        int[] targets = Enumerable.Range(1, code.Length).ToArray();
        var blockExit = new PortableInstruction?[code.Length];
        var scopes = new Stack<int>();
        var elseSites = new Dictionary<int, int>();
        var exits = new Dictionary<int, int>();
        var breaks = new List<(int Site, int Scope)>();
        var cases = new Dictionary<int, List<int>>();
        var defaults = new HashSet<int>();
        var branchEnds = new List<(int Site, int Scope)>();
        for (int i = 0; i < code.Length; i++)
        {
            byte op = code[i].OpCode;
            if (op == SWITCH.OP)
            {
                cases.Add(i, new List<int>());
                scopes.Push(i);
            }
            else if (op == BRANCH.OP)
            {
                cases[scopes.Peek()].Add(i);
                scopes.Push(i);
            }
            else if (op == DEFAULT.OP && scopes.TryPeek(out int selection) && code[selection].OpCode == SWITCH.OP)
            {
                defaults.Add(selection);
                targets[selection] = i + 1;
            }
            else if (op is LOOP.OP or WHILE.OP or IF.OP or BLOCK.OP) scopes.Push(i);
            else if (op == ELSE.OP)
            {
                int start = scopes.Peek();
                elseSites.Add(start, i);
                targets[start] = i + 1;
            }
            else if (op == END.OP)
            {
                int start = scopes.Pop();
                exits.Add(start, i + 1);
                switch (code[start].OpCode)
                {
                    case BRANCH.OP: branchEnds.Add((i, scopes.Peek())); break;
                    case SWITCH.OP:
                        if (!defaults.Contains(start)) targets[start] = i + 1;
                        break;
                    case LOOP.OP: targets[i] = start + 1; break;
                    case WHILE.OP: targets[i] = start; targets[start] = i + 1; break;
                    case IF.OP:
                        if (elseSites.TryGetValue(start, out int alternative)) targets[alternative] = i + 1;
                        else targets[start] = i + 1;
                        break;
                    case BLOCK.OP: blockExit[i] = code[start]; break;
                }
            }
            else if (code[i] is PortableControlTransferInstruction transfer)
            {
                int start = scopes.Where(s => code[s].OpCode is LOOP.OP or WHILE.OP ||
                    transfer.Operation == BREAK.OP && (code[s].OpCode == SWITCH.OP || code[s] is PortableContractBlockInstruction))
                    .ElementAt(checked((int)transfer.TargetOrdinal));
                if (transfer.Operation == CONTINUE.OP) targets[i] = code[start].OpCode == LOOP.OP ? start + 1 : start;
                else breaks.Add((i, start));
            }
        }
        foreach (var site in breaks)
        {
            targets[site.Site] = exits[site.Scope];
            if (code[site.Scope] is PortableContractBlockInstruction block) blockExit[site.Site] = block;
        }
        foreach (var branch in branchEnds) targets[branch.Site] = exits[branch.Scope];
        int[][] dispatch = Enumerable.Range(0, code.Length)
            .Select(i => cases.TryGetValue(i, out var entries) ? entries.ToArray() : Array.Empty<int>()).ToArray();
        int slots = module.CallableSlots?.Banks[(int)functionIndex].Count ?? 0;
        if (slots > maxStackCells) throw new InvalidOperationException("Callable slot limit.");
        CoreInstruction?[] common = code.Select((instruction, site) => LowerCore(instruction, targets[site], blockExit[site])).ToArray();
        return new(functionIndex, code, sites, targets, dispatch, blockExit,
            module.Types[(int)function.ReturnTypeIndex].Primitive, bindingTypes, function.ArgumentTypeIndices.Count, slots, common);
    }

    // Lexical lifetime analysis of verified structured wire code.
    internal sealed class LexicalScopes
    {
        internal readonly int[][] Regions;
        internal readonly int[] DeclarationSites;
        internal readonly int[] Targets;
        internal readonly int?[] Reentries;

        internal LexicalScopes(int[][] regions, int[] declarations, int[] targets, int?[] reentries)
        {
            Regions = regions;
            DeclarationSites = declarations;
            Targets = targets;
            Reentries = reentries;
        }

        internal IReadOnlyList<int> Owner(int binding) =>
            DeclarationSites[binding] < 0 ? new[] { -1 } : Regions[DeclarationSites[binding]];

        internal bool IsVisible(int binding, int pc)
        {
            var owner = Owner(binding);
            return DeclarationSites[binding] < pc &&
                RuntimeScopePath.CommonDepth(owner, Regions[pc]) == owner.Count;
        }

        internal RuntimeScopeStep[] Transfer(int from, int to) =>
            RuntimeScopePath.Plan(Regions[from], to == Regions.Length ? Array.Empty<int>() : Regions[to],
                to == Targets[from] ? Reentries[from] : null);
    }

    internal static LexicalScopes InspectLexicalScopes(ReadOnlySpan<byte> image, uint functionIndex,
        PortableExecutionProfile profile = PortableExecutionProfile.DirectOnly)
    {
        var occurrences = PortableBinaryVerifier.IdentifyInstructions(image, 1_000_000, profile)
            .Where(site => site.FunctionIndex == functionIndex).ToArray();
        var module = PortableBinaryCodec.Decode(image).Executable!;
        if (functionIndex >= (uint)module.Functions.Count)
            throw new ArgumentOutOfRangeException(nameof(functionIndex));
        return AnalyzeLexicalScopes(BuildPlan(module, functionIndex, occurrences, 4096));
    }

    private static LexicalScopes AnalyzeLexicalScopes(Plan plan)
    {
        var layout = new PortableLexicalScopeLayout(plan.Code);
        var declarations = Enumerable.Repeat(-1, plan.Bindings.Length).ToArray();
        for (int pc = 0; pc < plan.Code.Length; pc++)
            if (plan.Code[pc] is PortableVariableInstruction variable)
                declarations[checked((int)variable.BindingIndex)] = pc;
        return new(layout.Before, declarations, plan.Targets, layout.Reentries);
    }

    private static CoreInstruction? LowerCore(PortableInstruction instruction, int target,
        PortableInstruction? blockExit) => instruction switch
    {
        PortablePushInstruction => new(CoreInstructionKind.Push),
        PortableVariableInstruction variable => new(CoreInstructionKind.Initialize, checked((int)variable.BindingIndex)),
        PortableMemoryInstruction memory when memory.Mode == PortableMemoryAccessMode.Binding =>
            new(memory.OpCode == 0x50 ? CoreInstructionKind.Load : CoreInstructionKind.Store,
                checked((int)memory.BindingIndex!.Value)),
        PortableOperandFreeInstruction op when op.OpCode is IF.OP or WHILE.OP =>
            new(CoreInstructionKind.BranchFalse, target),
        PortableOperandFreeInstruction op when op.OpCode == ELSE.OP => new(CoreInstructionKind.Jump, target),
        PortableOperandFreeInstruction op when op.OpCode == END.OP && blockExit is null => new(CoreInstructionKind.Jump, target),
        PortableControlTransferInstruction when blockExit is null => new(CoreInstructionKind.Jump, target),
        PortableOperandFreeInstruction op when CoreInstruction.IsStack(op.OpCode) =>
            new(CoreInstructionKind.Stack, Opcode: op.OpCode),
        PortableStackIndexInstruction indexed => new(CoreInstructionKind.Stack, indexed.Index, indexed.StackOpCode),
        PortableExtendedStackInstruction extended when extended.Operation != 0x11 =>
            new(CoreInstructionKind.Stack, extended.Index, extended.Operation),
        _ => null
    };

    /// <summary>Execute verified scalar code with mandatory dynamic lexical identities.</summary>
    public static PortableScalarOutcome Run(ReadOnlySpan<byte> image, IReadOnlyList<uint> functions,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000, bool parallel = false,
        int maxStackCells = 4096, int maxDepth = 128,
        PortableExecutionProfile profile = PortableExecutionProfile.DirectOnly)
    {
        ArgumentNullException.ThrowIfNull(functions);
        if (profile is not (PortableExecutionProfile.DirectOnly or PortableExecutionProfile.CallableLocal))
            throw new NotSupportedException("Temporal execution requires a restricted profile.");
        if (quantum <= 0 || maxEvents <= 0 || maxInstructions <= 0 || maxStackCells <= 0 || maxDepth <= 0 ||
            functions.Count is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(quantum), "Invalid reference limits or context count.");
        uint[] selected = functions.ToArray();
        byte[] bytes = image.ToArray();
        var verified = PortableBinaryVerifier.IdentifyInstructions(bytes, maxInstructions, profile);
        var module = PortableBinaryCodec.Decode(bytes).Executable!;
        var byFunction = verified.GroupBy(site => site.FunctionIndex).ToDictionary(g => g.Key, g => g.ToArray());
        var plans = new Dictionary<uint, Plan>();
        foreach (uint index in selected)
        {
            if (index >= (uint)module.Functions.Count) throw new InvalidDataException("Unknown function index.");
            if (module.Functions[(int)index].ArgumentTypeIndices.Count != 0)
                throw new NotSupportedException("Initial contexts require zero-argument functions.");
        }
        var pending = new Queue<uint>(selected.Distinct());
        while (pending.TryDequeue(out uint index))
        {
            if (plans.ContainsKey(index)) continue;
            var plan = BuildPlan(module, index, byFunction.GetValueOrDefault(index) ?? [], maxStackCells);
            plan = plan with { Lexical = AnalyzeLexicalScopes(plan) };
            plans.Add(index, plan);
            foreach (var call in plan.Code.OfType<PortableCallInstruction>()) pending.Enqueue(call.TargetIndex);
            foreach (var bind in plan.Code.OfType<PortableCallableInstruction>().Where(cap => cap.Operation == 0))
                pending.Enqueue(bind.Second!.Value);
        }

        var coordinator = new PortableTemporalCoordinator(maxEvents);
        var identity = coordinator.Identity;
        var loaded = identity.Load(bytes, profile, maxInstructions);
        var publication = coordinator.Publication;
        var states = selected.Select(index => new State(coordinator.CreateContext(), new Frame(plans[index], []))).ToArray();
        var byContext = states.ToDictionary(state => state.Context);
        var trace = new List<PortableScalarBoundary>();
        while (coordinator.LiveCount != 0)
        {
            coordinator.RunScalarRound(key => Prepare(byContext[key.Context], plans, module.Types, quantum, maxStackCells, maxDepth),
                (key, next) =>
            {
                publication.RequireCapacity();
                var state = byContext[key.Context];
                var boundary = next.Metadata;
                state.Fuel = boundary.Fuel;
                var data = new PortableScalarEventData(coordinator.Round, boundary.Kind, boundary.Fuel,
                    boundary.Occurrence, RuntimeCellOperand.ProjectBits(next.Result), next.Invocation?.Target.Function, boundary.Fault);
                PortablePublishedEvent published;
                if (next.Decision.Kind == RuntimeTurnKind.Terminate)
                {
                    coordinator.TerminateScalar(key);
                    state.Execution.Terminate();
                    published = coordinator.Events[^1];
                }
                else
                {
                    var frame = state.Frames.Peek();
                    next.ApplyState(frame, update => update.Validate(frame.Bindings!),
                        update => update.Commit(frame.Bindings!));
                    if (boundary.Slots is not null) frame.Slots = boundary.Slots;
                    switch (next.Decision.Kind)
                    {
                        case RuntimeTurnKind.Enter:
                            var entry = identity.EnterObserved(key.Context, loaded, frame.Plan.Function);
                            frame.Activation = entry.Activation;
                            frame.AdmitBindings();
                            published = publication.PublishScalar(entry, data);
                            break;
                        case RuntimeTurnKind.Scope:
                            frame.CommitScope(coordinator, key, next.Decision.Scope);
                            published = coordinator.Events[^1];
                            break;
                        case RuntimeTurnKind.Return:
                        case RuntimeTurnKind.Abort:
                            bool aborted = next.Decision.Kind == RuntimeTurnKind.Abort;
                            published = state.Frames.CloseInvocation<Plan, Operand, PortablePublishedEvent>(
                                frame, aborted, next.Result,
                                () => publication.PublishScalar(identity.CloseObserved(frame.Activation!.Value, aborted), data),
                                caller => caller, () => state.Execution.Complete(next.Result));
                            break;
                        case RuntimeTurnKind.ReturnPending:
                        case RuntimeTurnKind.ScopeTransfer:
                        case RuntimeTurnKind.Call:
                        case RuntimeTurnKind.Trap:
                        case RuntimeTurnKind.Execute:
                            published = publication.PublishScalar(identity.Record(frame.Activation!.Value,
                                boundary.Occurrence!.Value.InstructionOffset), data);
                            if (next.Decision.Kind == RuntimeTurnKind.ReturnPending)
                            {
                                frame.RequestReturn(next.Result);
                            }
                            if (next.Decision.Kind == RuntimeTurnKind.ScopeTransfer)
                                frame.Reenter = boundary.Reenter;
                            if (next.Decision.Kind == RuntimeTurnKind.Call)
                            {
                                frame.ReturnContinuation.Suspend(
                                    result => { if (result is not null) frame.Stack.Add(result); },
                                    result =>
                                    {
                                        if (result is not null)
                                            CoreInstruction.Reserve(frame.Stack, 1, maxStackCells);
                                    });
                                state.Frames.Enter(new Frame(next.Invocation!.Target, next.Invocation.Arguments), maxDepth);
                            }
                            if (next.Decision.Kind == RuntimeTurnKind.Trap)
                            {
                                state.Execution.RequestFault();
                                state.Execution.CommitFault();
                            }
                            break;
                        default: throw new InvalidOperationException("Unknown boundary.");
                    }
                }
                trace.Add(new(coordinator.Round, boundary.Kind, published, boundary.Fuel, boundary.Occurrence,
                    RuntimeCellOperand.ProjectBits(next.Result)));
            }, parallel);
        }
        identity.Unload(loaded);
        return new PortableScalarOutcome(trace.AsReadOnly(), Array.AsReadOnly(states.Select(s => RuntimeCellOperand.ProjectBits(s.Execution.Result)).ToArray()), coordinator.Capture());
    }
}
