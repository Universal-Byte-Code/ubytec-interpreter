using System.Security.Cryptography;
using Ubytec.Language.Operations;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;
using BindingBank = Ubytec.Language.Operations.RuntimeBindingBank<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType, Ubytec.Language.Operations.RuntimeCellValue>;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Portable;

/// <summary>Admitted boundaries in scalar reference execution.</summary>
public enum PortableScalarBoundaryKind
{
    /// <summary>Activation entry.</summary>
    Enter,
    /// <summary>Execution budget boundary.</summary>
    Budget,
    /// <summary>Normal return boundary.</summary>
    Return,
    /// <summary>Execution trap.</summary>
    Trap,
    /// <summary>Aborted activation.</summary>
    Abort,
    /// <summary>Context termination.</summary>
    Terminate,
    /// <summary>Callable invocation boundary.</summary>
    Call,
    /// <summary>Lexical scope entry.</summary>
    ScopeEnter = 9,
    /// <summary>Lexical scope exit.</summary>
    ScopeLeave,
    /// <summary>Lexical control transfer.</summary>
    ScopeTransfer,
    /// <summary>Pending return boundary.</summary>
    ReturnPending,
    /// <summary>Revocation boundary.</summary>
    Revoked
}

/// <summary>One admitted semantic boundary; fuel counts attempted verified instructions.</summary>
[CLSCompliant(false)]
public sealed record PortableScalarBoundary(ulong Round, PortableScalarBoundaryKind Kind,
    PortablePublishedEvent Event, ulong Fuel, PortableInstructionOccurrence? Occurrence, ulong? Result);

/// <summary>Public result projection. A secret result is always redacted,
/// including whether its underlying value is null.</summary>
[CLSCompliant(false)]
public sealed record PortableScalarResultProjection(PortableRuntimeContextId Context,
    PortableEventVisibility Visibility, ulong? Value);

/// <summary>Null result denotes a void or trapped context; lifecycle events distinguish the cases.</summary>
[CLSCompliant(false)]
public sealed record PortableScalarOutcome(IReadOnlyList<PortableScalarBoundary> Trace, IReadOnlyList<ulong?> Results,
    PortableTemporalSnapshot SemanticState) : IDisposable
{
    /// <summary>Payload-free placeholders for secret events, including context creation.</summary>
    public IReadOnlyList<PortableOrderedEvent> PublicTimeline { get; internal init; } = Array.Empty<PortableOrderedEvent>();

    /// <summary>Result identities and labels in root admission order, with secret values omitted.</summary>
    public IReadOnlyList<PortableScalarResultProjection> PublicResults { get; internal init; } =
        Array.Empty<PortableScalarResultProjection>();

    // The outcome itself is a trusted-host object; Trace and SemanticState
    // are not safe to send to an observer without full ledger authority.
    internal PortableEventObservationAuthority? ObservationAuthority { get; init; }

    /// <summary>Return the trusted observation authority owned by this admitted outcome.</summary>
    public PortableEventObservationAuthority CreateObservationAuthority() => ObservationAuthority ??
        throw new InvalidOperationException("Outcome was not produced by an admitted execution.");

    private bool snapshotTransferred;
    internal PortableTemporalSnapshot TakeSemanticState()
    {
        if (snapshotTransferred) throw new InvalidOperationException("Replay snapshot already transferred.");
        snapshotTransferred = true;
        return SemanticState;
    }

    // The returned observation authority belongs to this outcome. Dispose
    // only after all trusted trace and observation consumers have finished.
    /// <summary>Dispose the owned trace, results, observation authority and untransferred semantic state.</summary>
    public void Dispose()
    {
        try { (Trace as IDisposable)?.Dispose(); }
        finally
        {
            try { (Results as IDisposable)?.Dispose(); }
            finally
            {
                try { ObservationAuthority?.Dispose(); }
                finally { if (!snapshotTransferred) SemanticState.Dispose(); }
            }
        }
    }
}

/// <summary>Managed restricted temporal reference. Supports DirectOnly and explicitly
/// selected CallableLocal profiles. Admission covers direct calls and all static CAP_BIND targets.
/// Callable slots are private activation state, never evaluation cells or native addresses.</summary>
public static class PortableTemporalScalarReference
{
    private sealed record WireOperands(PortableInstruction? Instruction, PortableInstructionOccurrence Occurrence);

    private sealed record Plan(RuntimeFunctionPlan<WireOperands, PrimitiveType, PrimitiveType> Runtime,
        int CallableSlots, ConfidentialResidentInstructions? ResidentCode = null,
        ConfidentialLexicalStorage? ResidentLexical = null,
        ConfidentialTypeStorage? ResidentTypes = null,
        ConfidentialInstructionStorage<WireOperands>? ResidentInstructions = null);
    private sealed class Frame(Plan plan, IReadOnlyList<Operand> arguments,
        ConfidentialPlaintextMemory memory) : RuntimeFrame<Plan, Operand>(plan, arguments,
            borrowArguments: memory != ConfidentialPlaintextMemory.Managed)
    {
        internal ConfidentialPlaintextMemory StorageMemory { get; private set; } = memory;
        internal PortableLoadedInstanceId? ResidentInstance;
        internal BindingBank? Bindings;
        internal ConfidentialBindingStorage? NativeBindings;
        private ConfidentialBindingStorage? nativeOverlay;
        private BindingBank.Update? pendingOverlay;
        internal ConfidentialStackStorage? NativeStack;
        private ConfidentialStackStorage? nativeStackScratch;
        private ConfidentialStackStorage? nativeTransfer;
        private ConfidentialStackStorage? preparedTransfer;
        private Operand[]? preparedManagedArguments;

        internal void ReleasePreparedTransfer()
        {
            var owner = preparedTransfer;
            preparedTransfer = null;
            if (preparedManagedArguments is not null) Array.Clear(preparedManagedArguments);
            preparedManagedArguments = null;
            owner?.Dispose();
        }

        internal RuntimeCall<Plan, Operand> PrepareCall(Plan target, IList<Operand> stack)
        {
            int arity = target.Runtime.ArgumentCount;
            if (StorageMemory == ConfidentialPlaintextMemory.Managed)
            {
                if (arity < 0 || arity > stack.Count || preparedManagedArguments is not null)
                    throw new InvalidOperationException("Invalid managed call arguments.");
                var arguments = preparedManagedArguments = new Operand[arity];
                int start = stack.Count - arity;
                for (int i = 0; i < arity; i++) arguments[i] = stack[start + i];
                for (int i = 0; i < arity; i++) stack.RemoveAt(stack.Count - 1);
                // Borrow only through admission; caller erases after the callee
                // has copied to its owned managed or guarded transfer storage.
                return RuntimeCall<Plan, Operand>.BorrowPreparedArguments(target, Array.AsReadOnly(arguments));
            }
            if (stack is not ConfidentialStackStorage native || arity < 0 || arity > native.Count)
                throw new InvalidOperationException("Invalid guarded call arguments.");
            if (preparedTransfer is not null) throw new InvalidOperationException("Transfer already prepared.");
            var buffer = preparedTransfer = new ConfidentialStackStorage(Math.Max(1, arity), StorageMemory);
            buffer.CopyRangeFrom(native, native.Count - arity, arity);
            for (int i = 0; i < arity; i++) native.RemoveAt(native.Count - 1);
            return RuntimeCall<Plan, Operand>.BorrowPreparedArguments(target, buffer);
        }

        internal Func<Operand?> PrepareGuardedReturn(RuntimeCellValue result)
        {
            if (StorageMemory == ConfidentialPlaintextMemory.Managed)
                throw new InvalidOperationException("Guarded return requires protected storage.");
            if (preparedTransfer is not null) throw new InvalidOperationException("Transfer already prepared.");
            var buffer = preparedTransfer = new ConfidentialStackStorage(1, StorageMemory);
            buffer.AppendScalar(result);
            // Only the commit path materializes the common continuation operand.
            return () => buffer[0];
        }

        internal void ProtectPendingTransfer()
        {
            if (StorageMemory == ConfidentialPlaintextMemory.Managed) return;
            nativeTransfer = new ConfidentialStackStorage(Math.Max(1, Plan.Runtime.ArgumentCount), StorageMemory);
            AttachTransferBacking(nativeTransfer);
        }
        internal uint?[] Slots = new uint?[plan.CallableSlots];
        internal int? Reenter;

        private void Declare(int index, PortableScopedBindingInstanceId key)
        {
            if (!Bindings!.TryDeclare(key, Plan.Runtime.Bindings[index]))
                throw new InvalidOperationException("Duplicate live binding.");
            Owned.Add(index, key);
            if (Arguments is { } args && index < args.Count)
            {
                var value = args is ConfidentialStackStorage native ? native.ReadScalar(index) : RuntimeCellOperand.Scalar(args[index]);
                Bindings.Set(key, value with { Type = Plan.Runtime.Bindings[index] });
            }
        }

        internal void CommitScope(PortableTemporalCoordinator coordinator, PortableTurnKey turn, RuntimeScopeStep step,
            PortableEventVisibility visibility)
        {
            ScopeStack.Commit(step,
                _ => coordinator.EnterScope(turn, Activation!.Value, visibility),
                (region, scope) =>
                {
                    coordinator.LeaveScope(turn, scope, visibility);
                    foreach (int index in Owned.Where(pair => pair.Value.Scope == scope).Select(pair => pair.Key).ToArray())
                    {
                        Bindings!.Remove(Owned[index]);
                        Owned.Remove(index);
                    }
                    if (Reenter == region) Reenter = null;
                },
                (region, scope) =>
                {
                    for (int i = 0; i < Plan.Runtime.Bindings.Count; i++)
                        if (Plan.Runtime.Lexical.Owner(i)[^1] == region)
                            Declare(i, coordinator.Identity.ResolveScopedBindingIdentity(scope, checked((uint)i)));
                    if (region == -1) CompleteEntry();
                });
        }

        internal void AdmitBindings(int maxStackCells)
        {
            if (Activation is null || Bindings is not null)
                throw new InvalidOperationException("Invalid binding admission.");
            if (StorageMemory != ConfidentialPlaintextMemory.Managed)
            {
                AllocateStateStorage(maxStackCells);
                AttachStackBacking(NativeStack!, nativeStackScratch);
            }
            Bindings = new BindingBank(NativeBindings);
        }

        private void AllocateStateStorage(int maxStackCells)
        {
            if (Plan.Runtime.Bindings.Count != 0)
            {
                NativeBindings = new ConfidentialBindingStorage(Plan.Runtime.Bindings.Count, StorageMemory);
                nativeOverlay = new ConfidentialBindingStorage(Plan.Runtime.Bindings.Count, StorageMemory);
            }
            NativeStack = new ConfidentialStackStorage(maxStackCells, StorageMemory);
            nativeStackScratch = new ConfidentialStackStorage(maxStackCells, StorageMemory);
        }

        internal void PromoteStorage(ConfidentialPlaintextMemory mode, int maxStackCells)
        {
            if (StorageMemory != ConfidentialPlaintextMemory.Managed ||
                mode == ConfidentialPlaintextMemory.Managed) return;
            StorageMemory = mode;
            nativeTransfer = new ConfidentialStackStorage(Math.Max(1, Plan.Runtime.ArgumentCount), mode);
            MigrateTransferBacking(nativeTransfer);
            if (Bindings is null) return; // pending activation; Enter allocates the rest
            AllocateStateStorage(maxStackCells);
            MigrateStackBacking(NativeStack!, nativeStackScratch!);
            if (NativeBindings is not null) Bindings.MigrateBacking(NativeBindings);
        }

        // At most one worker prepares a given context at a time. A reprepare
        // happens on the coordinator after the original workers have joined;
        // discard the old private proposal before borrowing the scratch again.
        internal BindingBank.Update BeginBindingUpdate()
        {
            pendingOverlay?.Discard();
            return pendingOverlay = Bindings!.BeginUpdate(nativeOverlay);
        }

        internal void DiscardPreparation()
        {
            ReleasePreparedTransfer();
            pendingOverlay?.Discard();
            pendingOverlay = null;
            DiscardWorkspace();
        }

        internal void DisposePrivateStorage()
        {
            // Whole-buffer disposal also erases failed/abandoned preparation,
            // without attempting to publish it or depend on its version.
            var retirement = new ConfidentialRetirement();
            retirement.Attempt(ReleasePreparedTransfer);
            retirement.Attempt(() => pendingOverlay?.Discard());
            pendingOverlay = null;
            retirement.Attempt(RetireManagedReferences);
            Bindings = null;
            retirement.Dispose(nativeTransfer);
            nativeTransfer = null;
            retirement.Dispose(nativeOverlay);
            nativeOverlay = null;
            retirement.Dispose(nativeStackScratch);
            nativeStackScratch = null;
            retirement.Dispose(NativeStack);
            NativeStack = null;
            retirement.Dispose(NativeBindings);
            NativeBindings = null;
            retirement.ThrowIfFailed();
        }
    }
    private sealed class State
    {
        internal PortableEventVisibility Visibility;
        internal ConfidentialPlaintextMemory GuardMemory;
        internal readonly RuntimeExecutionContext<Frame, Operand> Execution = new();
        internal RuntimeActivations<Frame> Frames => Execution.Frames;
        internal State(Frame root, int ordinal)
        {
            Ordinal = ordinal;
            Execution.Start(root, 1);
        }
        internal int Ordinal { get; }
        internal ulong Fuel;
    }

    private sealed record WireBoundary(PortableScalarBoundaryKind Kind, ulong Fuel,
        PortableInstructionOccurrence? Occurrence, string? Fault, uint?[]? Slots, int? Reenter, uint? RevokedSlot = null,
        PortableEventVisibility ControlVisibility = PortableEventVisibility.Public);

    private static RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Proposal(PortableScalarBoundaryKind kind, int pc, ulong fuel,
        RuntimePreparedFrame<Operand>? workspace, BindingBank.Update? bindings, PortableInstructionOccurrence? occurrence,
        Operand? result, RuntimeCall<Plan, Operand>? invocation = null, string? Fault = null,
        uint?[]? Slots = null, RuntimeScopeStep Scope = default, int? Reenter = null, uint? RevokedSlot = null,
        Func<Operand?>? ReadResult = null, PortableEventVisibility ControlVisibility = PortableEventVisibility.Public)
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
            PortableScalarBoundaryKind.Revoked => RuntimeTurnKind.Fault,
            PortableScalarBoundaryKind.Budget => RuntimeTurnKind.Execute,
            _ => throw new InvalidOperationException("Unknown prepared boundary.")
        }, Scope);
        return new(decision, new(kind, fuel, occurrence, Fault, Slots, Reenter, RevokedSlot, ControlVisibility), pc,
            workspace, bindings, result, invocation, ReadResult);
    }

    private static bool IsPrivate(byte op) => op is 0x0D or 0x0F or >= 0x12 and <= 0x17
        or >= 0x19 and <= 0x1C or >= 0x20 and <= 0x2A or >= 0x30 and <= 0x36 or >= 0x40 and <= 0x49;

    private static void Reserve(IList<Operand> stack, int count, int limit)
    {
        CoreInstruction.Reserve(stack, count, limit);
    }

    private static RuntimeCellValue ReadScalarAt(IList<Operand> stack, int index) =>
        stack is IRuntimeScalarStack native ? native.ReadScalar(index) : RuntimeCellOperand.Scalar(stack[index]);

    private static void PushRaw(IList<Operand> stack, ulong bits, int limit,
        PortableEventVisibility visibility = PortableEventVisibility.Public)
    {
        Reserve(stack, 1, limit);
        if (stack is ConfidentialStackStorage native)
            native.AppendScalar(new(PrimitiveType.Default, unchecked((long)bits), visibility));
        else stack.Add(RuntimeCellOperand.Typed(PrimitiveType.Default, bits, visibility));
    }

    private static void ApplyIndexed(IList<Operand> stack, byte op, int index, int limit, bool extendedWord = false, PortableEventVisibility floor = PortableEventVisibility.Public)
    {
        if (extendedWord)
        {
            Reserve(stack, 1, limit);
            var first = ReadScalarAt(stack, stack.Count - 1 - index / 8);
            var second = ReadScalarAt(stack, stack.Count - 1 - (index + 1) / 8);
            ulong lo = (first.UnsignedBits >> (8 * (index % 8))) & 255UL;
            ulong hi = (second.UnsignedBits >> (8 * ((index + 1) % 8))) & 255UL;
            PushRaw(stack, lo | (hi << 8), limit,
                RuntimeCellValue.Join(floor, RuntimeCellValue.Join(first.Visibility, second.Visibility)));
            return;
        }
        _ = new CoreInstruction(CoreInstructionKind.Stack, index, op).Apply(stack, 0, limit);
    }

    // Only the top frame is privately copied; callers remain suspended until a return commit.
    private static RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Prepare(State state, IReadOnlyDictionary<uint, Plan> plans,
        IReadOnlyList<PortableExecutableType> types, int quantum, int maxStackCells, int maxDepth,
        Func<uint, uint, uint, bool>? allowCall)
    {
        var decision = state.Execution.PlanTurn<Plan>(frame => frame, frame =>
            frame.Pc == frame.Plan.Runtime.Instructions.Count
                ? new(null, ImplicitReturn: frame.Plan.Runtime.Result == PrimitiveType.Void)
                : new(frame.Plan.Runtime.Lexical.Regions[frame.Pc], Reenter: frame.Reenter));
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
                return Proposal(PortableScalarBoundaryKind.Return, frame.Pc, state.Fuel, null, null, null,
                    null, ReadResult: () => frame.Returned);
            case RuntimeTurnKind.Abort:
                return Proposal(PortableScalarBoundaryKind.Abort, frame.Pc, state.Fuel, null, null, null, null);
            case RuntimeTurnKind.Execute:
                break;
            default:
                throw new InvalidOperationException("Unexpected wire execution boundary.");
        }
        // A rejected call can be prepared again only after workers join.
        // Erase the earlier proposal before touching the scratch stack.
        frame.ReleasePreparedTransfer();
        var control = new RuntimeControlVisibility(state.Visibility);
        var workspace = frame.OpenWorkspace();
        var stack = workspace.Stack;
        var scalarStack = (stack as ConfidentialStackStorage)?.ScalarView;
        var bindings = frame.BeginBindingUpdate();
        PortableScopedBindingInstanceId Binding(int index) => frame.Owned[index];
        var slots = (uint?[])frame.Slots.Clone();
        int pc = frame.Pc;
        ulong fuel = state.Fuel;
        for (int charged = 0; charged < quantum; charged++)
        {
            if (pc == plan.Runtime.Instructions.Count && plan.Runtime.Result == PrimitiveType.Void)
                return Proposal(PortableScalarBoundaryKind.Return, pc, fuel, workspace.Seal(pc), bindings, null, null, Slots: slots, ControlVisibility: control.Floor);
            if ((uint)pc >= (uint)plan.Runtime.Instructions.Count) throw new InvalidDataException("Missing terminal instruction.");
            int site = pc++;
            var admitted = plan.Runtime.Instructions[site];
            var occurrence = admitted.Payload.Occurrence;
            fuel = checked(fuel + 1);
            RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Fault(string reason) => Proposal(PortableScalarBoundaryKind.Trap, pc, fuel, workspace.Seal(pc),
                bindings, occurrence, null, Fault: reason, Slots: slots, ControlVisibility: control.Floor);
            RuntimePreparedTurn<Plan, Operand, BindingBank.Update, WireBoundary> Call(uint targetIndex)
            {
                // Pure policy lookup: preparation may be speculative or parallel.
                if (allowCall is not null && !allowCall(plan.Runtime.FunctionIndex, checked((uint)site), targetIndex))
                    return Fault("ConfidentialInvocationDenied");
                state.Frames.RequireSpace(maxDepth);
                frame.ReturnContinuation.RequireAvailable();
                var target = plans[targetIndex];
                var call = frame.PrepareCall(target, stack);
                return Proposal(PortableScalarBoundaryKind.Call, pc, fuel, workspace.Seal(pc), bindings, occurrence,
                    null, call, Slots: slots, ControlVisibility: control.Floor);
            }
            if (admitted.Operation is { } common)
            {
                int index = common.Argument;
                if (common.Kind == CoreInstructionKind.Load && !bindings.IsInitialized(Binding(index)))
                    return Fault("UninitializedBinding");
                if (common.Kind == CoreInstructionKind.Initialize &&
                    bindings.IsInitialized(Binding(index)))
                    throw new InvalidDataException("Scoped binding initialized twice.");
                RuntimeCellValue Input() => new(PrimitiveType.Default, unchecked((long)(common.Kind switch
                {
                    CoreInstructionKind.Push => plan.ResidentCode is { } resident
                        ? resident.ReadPush(site)
                        : StackCode.DecodeImmediate(((PortablePushInstruction)admitted.Payload.Instruction!).Immediate),
                    CoreInstructionKind.Initialize => plan.ResidentCode is { } resident
                        ? resident.ReadInitializer(site)
                        : ((PortableVariableInstruction)admitted.Payload.Instruction!).InitialCell,
                    _ => throw new InvalidOperationException("Missing scalar input.")
                })), control.Floor);
                RuntimeCellValue Read() => bindings.Get(Binding(index)).Slot.TryRead(out var value)
                    ? new(plan.Runtime.Bindings[index], unchecked((long)RuntimeCellOperand.Canonical(plan.Runtime.Bindings[index], value.UnsignedBits)),
                        RuntimeCellValue.Join(value.Visibility, control.Floor))
                    : throw new InvalidOperationException("Uninitialized binding.");
                void Write(RuntimeCellValue value) => bindings.Set(Binding(index), new(plan.Runtime.Bindings[index],
                    common.Kind == CoreInstructionKind.Initialize ? value.Bits :
                        unchecked((long)RuntimeCellOperand.Canonical(plan.Runtime.Bindings[index], value.UnsignedBits)),
                    RuntimeCellValue.Join(value.Visibility, control.Floor)));
                int Select(RuntimeCellValue value)
                {
                    ulong cell = control.Selector(value);
                    var selection = admitted.Selection!;
                    if (plan.ResidentCode is not { } resident) return selection.Resolve(cell);
                    foreach (var candidate in selection.Cases)
                        if (resident.ReadBranch(candidate.Target - 1) == cell) return candidate.Target;
                    return selection.Fallback;
                }
                // The same generic transition consumes value cells or ordinary
                // operands; policy callbacks and canonicalization are shared.
                if (scalarStack is not null && common.Kind is not (CoreInstructionKind.Trap or CoreInstructionKind.Scalar or CoreInstructionKind.Return))
                    pc = common.Apply(scalarStack, pc, maxStackCells, input:
                        common.Kind is CoreInstructionKind.Push or CoreInstructionKind.Initialize ? Input : null,
                        read: Read, write: Write, truth: control.Truth, select: Select);
                else
                {
                    var prepared = workspace.Execute(common, pc, maxStackCells,
                        input: common.Kind is CoreInstructionKind.Push or CoreInstructionKind.Initialize ? () => new Operand.Value(Input()) : null,
                        read: () => new Operand.Value(Read()),
                        write: value => Write(RuntimeCellOperand.Scalar(value)),
                        truth: value => control.Truth(RuntimeCellOperand.Scalar(value)),
                        scalar: (values, opcode) =>
                        {
                            // Conservative fault/control policy for scalar
                            // operations: observe inputs before executing.
                            int arity = RuntimeCellOperand.IsUnary(opcode) ? 1 : 2;
                            if (values.Count >= arity)
                                for (int i = values.Count - arity; i < values.Count; i++)
                                    control.Observe(ReadScalarAt(values, i));
                            return RuntimeCellOperand.TryApplyScalar(values, opcode, PrimitiveType.Default);
                        },
                        select: value => Select(RuntimeCellOperand.Scalar(value)));
                    if (prepared.Faulted)
                        return Fault(common.Kind == CoreInstructionKind.Trap ? "ExplicitTrap" : "ArithmeticFault");
                    pc = prepared.NextPc;
                }
            }
            else switch (plan.ResidentCode is { } residentCode
                ? residentCode.Decode(site) : admitted.Payload.Instruction!)
            {
                case PortableContractBlockInstruction:
                    var enter = (plan.ResidentTypes is { } protectedTypes
                        ? protectedTypes.Contract(site, exit: false) : admitted.EnterContract)!;
                    if (enter.Checked && enter.Inputs is { } inputs && stack.Count >= inputs.Count)
                        for (int i = stack.Count - inputs.Count; i < stack.Count; i++)
                            control.Observe(ReadScalarAt(stack, i));
                    if (!RuntimeCellOperand.TryEnterBlock(stack, enter))
                        return Fault("CheckedBlockInput");
                    break;
                case PortableBlockInstruction:
                case PortableOperandFreeInstruction op when op.OpCode is NOP.OP or LOOP.OP:
                    break;

                case PortableOperandFreeInstruction op when op.OpCode == DEFAULT.OP:
                    PushRaw(stack, 1, maxStackCells, control.Floor);
                    break;

                case PortableOperandFreeInstruction op when op.OpCode == END.OP:
                case PortableControlTransferInstruction:
                    if ((plan.ResidentTypes is { } exitTypes ? exitTypes.Contract(site, exit: true) : admitted.ExitContract)
                        is { } contract)
                    {
                        if (contract.Checked && contract.Result != PrimitiveType.Void && stack.Count > 0)
                            control.Observe(ReadScalarAt(stack, stack.Count - 1));
                        if (!RuntimeCellOperand.TryExitBlock(stack, contract))
                            return Fault("CheckedBlockResult");
                    }
                    pc = plan.Runtime.Lexical.Targets[site];
                    break;
                case PortableStackIndexInstruction indexed:
                    ApplyIndexed(stack, indexed.StackOpCode, indexed.Index, maxStackCells);
                    break;
                case PortableExtendedStackInstruction extended:
                    ApplyIndexed(stack, extended.Operation, extended.Index, maxStackCells, extendedWord: extended.Operation == 0x11, floor: control.Floor);
                    break;
                case PortableOperandFreeInstruction op when op.OpCode == 0x0F:
                    PushRaw(stack, 0, maxStackCells, control.Floor);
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
                    RuntimeCellValue Normalize(RuntimeCellValue value) => new(plan.Runtime.Result,
                        unchecked((long)RuntimeCellOperand.Canonical(plan.Runtime.Result, value.UnsignedBits)),
                        RuntimeCellValue.Join(value.Visibility, control.Floor));
                    if (scalarStack is not null)
                    {
                        Func<Operand?>? readResult = plan.Runtime.Result == PrimitiveType.Void ? null :
                            frame.PrepareGuardedReturn(CoreInstruction.TakeReturn(scalarStack, normalize: Normalize));
                        return Proposal(PortableScalarBoundaryKind.ReturnPending, pc, fuel,
                            workspace.Seal(pc), bindings, occurrence, null, Slots: slots, ReadResult: readResult, ControlVisibility: control.Floor);
                    }
                    var returning = workspace.Execute(new CoreInstruction(CoreInstructionKind.Return), pc, maxStackCells,
                        returnsValue: plan.Runtime.Result != PrimitiveType.Void,
                        normalizeReturn: value => new Operand.Value(Normalize(RuntimeCellOperand.Scalar(value))));
                    return Proposal(PortableScalarBoundaryKind.ReturnPending, returning.NextPc, fuel,
                        workspace.Seal(returning.NextPc), bindings, occurrence, returning.Result, Slots: slots, ControlVisibility: control.Floor);
                default:
                    throw new InvalidDataException("Unexpected admitted instruction.");
            }
            // End preparation at an edge that changes lifetimes. No worker
            // allocates identities or mutates the live scope stack.
            var scopes = plan.Runtime.Lexical;
            if (scopes.Transfer(site, pc).Length != 0)
                return Proposal(PortableScalarBoundaryKind.ScopeTransfer, pc, fuel, workspace.Seal(pc), bindings, occurrence, null,
                    Slots: slots, Reenter: pc == scopes.Targets[site] ? scopes.Reentries[site] : null, ControlVisibility: control.Floor);
            if (charged + 1 == quantum)
                return Proposal(PortableScalarBoundaryKind.Budget, pc, fuel, workspace.Seal(pc), bindings, occurrence, null, Slots: slots, ControlVisibility: control.Floor);
        }
        throw new InvalidOperationException("Invalid quantum.");
    }

    private static Plan BuildPlan(PortableExecutableModule module, uint functionIndex,
        PortableInstructionOccurrence[] sites, int maxStackCells,
        ConfidentialResidentInstructions? residentCode = null)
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

        int slots = module.CallableSlots?.Banks[(int)functionIndex].Count ?? 0;
        if (slots > maxStackCells) throw new InvalidOperationException("Callable slot limit.");
        RuntimeBlockContract? Contract(PortableInstruction? instruction) => instruction switch
        {
            PortableContractBlockInstruction c => new(c.InputTypeIndices.Select(index => module.Types[(int)index].Primitive).ToArray(),
                module.Types[(int)c.ResultTypeIndex].Primitive, c.Checked),
            PortableBlockInstruction { ResultTypeIndex: uint result } => new(null, module.Types[(int)result].Primitive, false),
            _ => null
        };
        var instructions = code.Select((instruction, site) => new RuntimeInstructionSite<WireOperands>(
            LowerCore(instruction, targets[site], blockExit[site]),
            new(residentCode is null ? instruction : null, sites[site]),
            cases.TryGetValue(site, out var entries)
                ? new RuntimeSelection(targets[site], Array.AsReadOnly(entries.Select(branch =>
                    (residentCode is null ? ((PortableBranchInstruction)code[branch]).CaseCell : 0UL, branch + 1)).ToArray()))
                : null, Contract(instruction), Contract(blockExit[site]))).ToArray();
        var layout = new PortableLexicalScopeLayout(code);
        var declarations = Enumerable.Repeat(-1, bindingTypes.Length).ToArray();
        for (int pc = 0; pc < code.Length; pc++)
            if (code[pc] is PortableVariableInstruction variable)
                declarations[checked((int)variable.BindingIndex)] = pc;
        var lexical = new RuntimeLexicalPlan(layout.Before, declarations, targets, layout.Reentries);
        ConfidentialLexicalStorage? residentLexical = null;
        ConfidentialTypeStorage? residentTypes = null;
        ConfidentialInstructionStorage<WireOperands>? residentInstructions = null;
        IReadOnlyList<RuntimeInstructionSite<WireOperands>> admittedInstructions = instructions;
        IReadOnlyList<PrimitiveType> admittedBindings = bindingTypes;
        try
        {
            if (residentCode is not null)
            {
                residentLexical = new ConfidentialLexicalStorage(lexical, residentCode.Memory);
                lexical = residentLexical.Plan;
                residentTypes = new ConfidentialTypeStorage(bindingTypes,
                    instructions.Select(x => x.EnterContract).ToArray(),
                    instructions.Select(x => x.ExitContract).ToArray(), residentCode.Memory);
                admittedBindings = residentTypes.Bindings;
                Array.Clear(bindingTypes);
                for (int i = 0; i < instructions.Length; i++)
                {
                    if (instructions[i].EnterContract?.Inputs is PrimitiveType[] enter) Array.Clear(enter);
                    if (instructions[i].ExitContract?.Inputs is PrimitiveType[] exit) Array.Clear(exit);
                    instructions[i] = instructions[i] with { EnterContract = null, ExitContract = null };
                }
                residentInstructions = new ConfidentialInstructionStorage<WireOperands>(instructions,
                    static payload => payload.Occurrence, static occurrence => new WireOperands(null, occurrence), residentCode.Memory);
                admittedInstructions = residentInstructions.Sites;
                Array.Clear(instructions);
            }
            return new(new(functionIndex, admittedInstructions, admittedBindings, function.ArgumentTypeIndices.Count,
                module.Types[(int)function.ReturnTypeIndex].Primitive, lexical), slots, residentCode, residentLexical, residentTypes, residentInstructions);
        }
        catch
        {
            try { residentInstructions?.Dispose(); }
            finally
            {
                try { residentTypes?.Dispose(); }
                finally { residentLexical?.Dispose(); }
            }
            throw;
        }
    }

    internal static RuntimeLexicalPlan InspectLexicalScopes(ReadOnlySpan<byte> image, uint functionIndex,
        PortableExecutionProfile profile = PortableExecutionProfile.DirectOnly)
    {
        var occurrences = PortableBinaryVerifier.IdentifyInstructions(image, 1_000_000, profile)
            .Where(site => site.FunctionIndex == functionIndex).ToArray();
        var module = PortableBinaryCodec.Decode(image).Executable!;
        if (functionIndex >= (uint)module.Functions.Count)
            throw new ArgumentOutOfRangeException(nameof(functionIndex));
        return BuildPlan(module, functionIndex, occurrences, 4096).Runtime.Lexical;
    }

    private static CoreInstruction? LowerCore(PortableInstruction instruction, int target,
        PortableInstruction? blockExit) => instruction switch
    {
        PortablePushInstruction => new(CoreInstructionKind.Push),
        PortableOperandFreeInstruction op when op.OpCode == TRAP.OP => new(CoreInstructionKind.Trap),
        PortableOperandFreeInstruction op when op.OpCode == SWITCH.OP => new(CoreInstructionKind.Select),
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
        PortableOperandFreeInstruction op when RuntimeCellOperand.IsScalar(op.OpCode) =>
            new(CoreInstructionKind.Scalar, Opcode: op.OpCode),
        PortableStackIndexInstruction indexed => new(CoreInstructionKind.Stack, indexed.Index, indexed.StackOpCode),
        PortableExtendedStackInstruction extended when extended.Operation != 0x11 =>
            new(CoreInstructionKind.Stack, extended.Index, extended.Operation),
        _ => null
    };

    /// <summary>Execute verified scalar code with mandatory dynamic lexical identities.</summary>
    [CLSCompliant(false)]
    public static PortableScalarOutcome Run(ReadOnlySpan<byte> image, IReadOnlyList<uint> functions,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000, bool parallel = false,
        int maxStackCells = 4096, int maxDepth = 128,
        PortableExecutionProfile profile = PortableExecutionProfile.DirectOnly) =>
        RunCore(image, functions, quantum, maxEvents, maxInstructions, parallel, maxStackCells, maxDepth, profile, null);

    internal static PortableScalarOutcome RunCore(ReadOnlySpan<byte> image, IReadOnlyList<uint> functions,
        int quantum, int maxEvents, int maxInstructions, bool parallel, int maxStackCells, int maxDepth,
        PortableExecutionProfile profile, Func<uint, uint, uint, bool>? allowCall,
        IReadOnlySet<uint>? lazySlots = null,
        Func<uint, (ConfidentialPlaintextBuffer Image, ConfidentialPlaintextMemory Memory)>? openResident = null,
        ConfidentialRevocationSchedule? revocations = null,
        Func<ulong, IReadOnlyList<(uint Slot, ConfidentialRevocationKind Kind)>>? externalRevocations = null,
        Func<int, uint, uint, uint, bool>? allowContextCall = null,
        Func<uint, bool>? isSecretFunction = null)
    {
        if (externalRevocations is not null && revocations is null)
            throw new NotSupportedException("External revocation requires a configured authority domain.");
        if (revocations is not null && lazySlots is null)
            throw new NotSupportedException("Temporal revocation requires lazy protected execution.");
        if ((lazySlots is null) != (openResident is null) ||
            lazySlots is not null && (profile != PortableExecutionProfile.DirectOnly || allowCall is null && allowContextCall is null))
            throw new NotSupportedException("Lazy protected execution requires DirectOnly admission and a call gate.");
        ArgumentNullException.ThrowIfNull(functions);
        if (profile is not (PortableExecutionProfile.DirectOnly or PortableExecutionProfile.CallableLocal))
            throw new NotSupportedException("Temporal execution requires a restricted profile.");
        if (quantum <= 0 || maxEvents <= 0 || maxInstructions <= 0 || maxStackCells <= 0 || maxDepth <= 0 ||
            functions.Count is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(quantum), "Invalid reference limits or context count.");
        uint[] selected = functions.ToArray();
        byte[] bytes = image.ToArray();
        var verified = PortableBinaryVerifier.Admit(bytes, maxInstructions, profile);
        var module = PortableBinaryCodec.Decode(bytes).Executable!;
        var byFunction = verified.Sites.GroupBy(site => site.FunctionIndex).ToDictionary(g => g.Key, g => g.ToArray());
        var plans = new Dictionary<uint, Plan>();
        foreach (uint index in selected)
        {
            if (index >= (uint)module.Functions.Count) throw new InvalidDataException("Unknown function index.");
            if (module.Functions[(int)index].ArgumentTypeIndices.Count != 0)
                throw new NotSupportedException("Initial contexts require zero-argument functions.");
        }
        // Lazy plans may call any declared slot. Only placeholder plans are built here.
        var pending = new Queue<uint>(lazySlots is null ? selected.Distinct() :
            Enumerable.Range(0, module.Functions.Count).Select(i => (uint)i));
        while (pending.TryDequeue(out uint index))
        {
            if (plans.ContainsKey(index)) continue;
            var plan = BuildPlan(module, index, byFunction.GetValueOrDefault(index) ?? [], maxStackCells);
            plans.Add(index, plan);
            var code = plan.Runtime.Instructions.Select(site => site.Payload.Instruction);
            foreach (var call in code.OfType<PortableCallInstruction>()) pending.Enqueue(call.TargetIndex);
            foreach (var bind in code.OfType<PortableCallableInstruction>().Where(cap => cap.Operation == 0))
                pending.Enqueue(bind.Second!.Value);
        }

        // Classification follows the admitted declaration, not the choice of
        // memory protection. A clear helper executing beneath a secret frame
        // inherits secrecy for its events. This is not scalar information-flow tracking.
        var secretFunctions = Enumerable.Range(0, module.Functions.Count).Select(i => (uint)i)
            .Where(i => lazySlots?.Contains(i) == true || isSecretFunction?.Invoke(i) == true).ToHashSet();
        using var coordinator = new PortableTemporalCoordinator(maxEvents);
        if (revocations is not null) coordinator.ConfigureConfidentialRevocations(revocations, lazySlots!);
        var identity = coordinator.Identity;
        var loaded = identity.RegisterVerified(verified);
        var publication = coordinator.Publication;
        var trace = new PortableProtectedSequence<PortableScalarBoundary>();
        PortableTemporalSnapshot? completedSnapshot = null;
        PortableEventObservationAuthority? completedAuthority = null;
        PortableScalarResultStorage? completedResults = null;
        var rootContexts = new PortableRuntimeContextId[selected.Length];
        bool outcomeTransferred = false;
        // Only the serial admission/commit path acquires or retires residence.
        // Prepare uses directory signatures and immutable call permissions.
        var residents = new Dictionary<uint, (Plan Plan, PortableLoadedInstanceId Instance, int Count)>();
        var liveFrames = new HashSet<Frame>();
        Frame NewFrame(Plan plan, IReadOnlyList<Operand> arguments, PortableLoadedInstanceId? instance = null,
            ConfidentialPlaintextMemory inherited = ConfidentialPlaintextMemory.Managed)
        {
            var mode = (ConfidentialPlaintextMemory)Math.Max((int)inherited,
                (int)(plan.ResidentCode?.Memory ?? ConfidentialPlaintextMemory.Managed));
            var frame = new Frame(plan, arguments, mode) { ResidentInstance = instance };
            // Track every activation before any allocation, including
            // managed-only frames and partially admitted calls.
            liveFrames.Add(frame);
            if (mode != ConfidentialPlaintextMemory.Managed)
                frame.ProtectPendingTransfer();
            return frame;
        }
        Frame CreateFrame(uint index, IReadOnlyList<Operand> arguments,
            ConfidentialPlaintextMemory inherited = ConfidentialPlaintextMemory.Managed)
        {
            if (lazySlots?.Contains(index) != true) return NewFrame(plans[index], arguments, inherited: inherited);
            if (revocations?.BlocksActivation(index, coordinator.Round, residents.ContainsKey(index)) == true)
                throw new System.Security.Cryptography.CryptographicException("Confidential admission revoked.");
            if (residents.TryGetValue(index, out var live))
            {
                residents[index] = (live.Plan, live.Instance, checked(live.Count + 1));
                return NewFrame(live.Plan, arguments, live.Instance, inherited);
            }
            var opened = openResident!(index);
            using var bodyOwner = opened.Image;
            ConfidentialResidentInstructions? residentCode = null;
            PortableExecutableFunction? bodyFunction = null;
            Plan? preparedPlan = null;
            bool transferred = false;
            try
            {
                ReadOnlySpan<byte> bodyImage = bodyOwner.ReadOnlySpan;
                var bodyEvidence = PortableBinaryVerifier.Admit(bodyImage, maxInstructions, profile);
                var bodySites = bodyEvidence.Sites.Where(x => x.FunctionIndex == index).ToArray();
                bool guarded = opened.Memory != ConfidentialPlaintextMemory.Managed;
                bodyFunction = PortableBinaryCodec.DecodeVerifiedResidentFunction(bodyImage, index,
                    module.Functions[(int)index], redactLiterals: guarded);
                var restored = module.Functions.ToArray();
                restored[(int)index] = bodyFunction;
                var bodyModule = module with { Functions = restored };
                if (guarded)
                    residentCode = new ConfidentialResidentInstructions(
                        PortableBinaryCodec.BorrowVerifiedFunctionCode(bodyImage, index), bodySites, opened.Memory);
                var plan = preparedPlan = BuildPlan(bodyModule, index, bodySites, maxStackCells, residentCode);
                if (plan.Runtime.ArgumentCount != plans[index].Runtime.ArgumentCount ||
                    plan.Runtime.Result != plans[index].Runtime.Result ||
                    !plan.Runtime.Bindings.Take(plan.Runtime.ArgumentCount).SequenceEqual(
                        plans[index].Runtime.Bindings.Take(plans[index].Runtime.ArgumentCount)))
                    throw new InvalidDataException("Resident plan differs from directory callable signature.");
                var instance = identity.RegisterVerified(bodyEvidence, opened.Memory);
                residents.Add(index, (plan, instance, 1));
                transferred = true;
                return NewFrame(plan, arguments, instance, inherited);
            }
            finally
            {
                // In guarded mode decoded PUSH arrays are temporary; in the
                // managed mode the selected plan owns them until retirement.
                if (bodyFunction is not null && (!transferred || residentCode is not null))
                    foreach (var push in bodyFunction.Instructions.OfType<PortablePushInstruction>())
                        CryptographicOperations.ZeroMemory(push.Immediate);
                if (!transferred)
                {
                    try { preparedPlan?.ResidentInstructions?.Dispose(); }
                    finally
                    {
                        try { preparedPlan?.ResidentTypes?.Dispose(); }
                        finally
                        {
                            try { preparedPlan?.ResidentLexical?.Dispose(); }
                            finally { residentCode?.Dispose(); }
                        }
                    }
                }
                GC.KeepAlive(bodyOwner);
            }
        }
        void ForgetPlan(Plan plan)
        {
            if (plan.ResidentInstructions is null)
                foreach (var site in plan.Runtime.Instructions)
                    if (site.Payload.Instruction is PortablePushInstruction push)
                        CryptographicOperations.ZeroMemory(push.Immediate);
            var retirement = new ConfidentialRetirement();
            retirement.Dispose(plan.ResidentInstructions);
            retirement.Dispose(plan.ResidentCode);
            retirement.Dispose(plan.ResidentLexical);
            retirement.Dispose(plan.ResidentTypes);
            retirement.ThrowIfFailed();
        }
        void RetireFrame(Frame frame, bool aborted, PortableScalarEventData data, PortableEventVisibility visibility)
        {
            publication.PublishScalar(identity.CloseObserved(frame.Activation!.Value, aborted), data, visibility);
            frame.DisposePrivateStorage();
            liveFrames.Remove(frame);
            if (frame.ResidentInstance is not { } instance) return;
            uint index = frame.Plan.Runtime.FunctionIndex;
            var live = residents[index];
            if (live.Instance != instance || live.Count <= 0)
                throw new InvalidOperationException("Invalid confidential residency.");
            if (live.Count > 1) residents[index] = (live.Plan, live.Instance, live.Count - 1);
            else
            {
                // Remove the residence before independent retirement. If
                // either owner fails, the session aborts without double retirement.
                residents.Remove(index);
                var retirement = new ConfidentialRetirement();
                retirement.Attempt(() => identity.Unload(instance));
                retirement.Attempt(() => ForgetPlan(live.Plan));
                retirement.ThrowIfFailed();
            }
        }
        void PromoteContext(State state)
        {
            // A guarded residence establishes a context storage floor. Keep
            // the explicit Managed-only policy as an alternative. New frames
            // inherit the strongest observed mode; existing guarded frames
            // are not remapped merely to strengthen page locking.
            foreach (var frame in state.Frames.LiveFrames)
                state.GuardMemory = (ConfidentialPlaintextMemory)Math.Max((int)state.GuardMemory,
                    (int)frame.StorageMemory);
            if (state.GuardMemory == ConfidentialPlaintextMemory.Managed) return;
            foreach (var frame in state.Frames.LiveFrames)
            {
                if (frame.StorageMemory != ConfidentialPlaintextMemory.Managed) continue;
                frame.PromoteStorage(state.GuardMemory, maxStackCells);
            }
        }

        bool Allows(State state, uint caller, uint ordinal, uint target) =>
            (allowCall?.Invoke(caller, ordinal, target) ?? true) &&
            (allowContextCall?.Invoke(state.Ordinal, caller, ordinal, target) ?? true) &&
            !(revocations?.BlocksActivation(target, coordinator.Round, residents.ContainsKey(target)) ?? false);
        Exception? primaryFailure = null;
        try
        {
        var session = RuntimeExecutionSession.Run(coordinator, loaded,
            selected.Select((index, ordinal) => (Index: index, Ordinal: ordinal)).ToArray(),
            (context, entry) =>
            {
                rootContexts[entry.Ordinal] = context;
                return new State(CreateFrame(entry.Index, []), entry.Ordinal);
            },
            state =>
            {
                // The schedule is immutable and logical Round advances before preparation.
                // An already admitted but not yet entered frame publishes Enter first,
                // then a revocation can unwind it without executing guest code.
                if (revocations is not null && state.Execution.Phase == RuntimeExecutionPhase.Running &&
                    state.Frames.TryPeek(out var current) && current.Activation is not null)
                {
                    var revoked = state.Frames.LiveFrames.FirstOrDefault(f =>
                        revocations.Aborts(f.Plan.Runtime.FunctionIndex, coordinator.Round));
                    if (revoked is not null)
                        return Proposal(PortableScalarBoundaryKind.Revoked, current.Pc, state.Fuel,
                            null, null, null, null, RevokedSlot: revoked.Plan.Runtime.FunctionIndex);
                }
                return Prepare(state, plans, module.Types, quantum, maxStackCells, maxDepth,
                    (caller, ordinal, target) => Allows(state, caller, ordinal, target));
            },
            (key, state, next) =>
            {
                publication.RequireCapacity();
                // A previous ordered commit may have retired the last residence
                // since preparation. Reprepare from the unchanged private state
                // only if the proposed call has lost admission. No provider or
                // guest-visible state was touched during the original prepare.
                if (next.Invocation is { } pendingCall &&
                    revocations?.BlocksActivation(pendingCall.Target.Runtime.FunctionIndex,
                        coordinator.Round, residents.ContainsKey(pendingCall.Target.Runtime.FunctionIndex)) == true)
                {
                    next = Prepare(state, plans, module.Types, quantum, maxStackCells, maxDepth,
                        (caller, ordinal, target) => Allows(state, caller, ordinal, target));
                    if (next.Metadata.Kind != PortableScalarBoundaryKind.Trap)
                        throw new InvalidOperationException("Revoked prepared call must trap before commit.");
                }
                var boundary = next.Metadata;
                state.Fuel = boundary.Fuel;
                if (boundary.Kind == PortableScalarBoundaryKind.Revoked)
                {
                    coordinator.RevokeConfidentialScalar(key, boundary.RevokedSlot!.Value);
                    state.Visibility = PortableEventVisibility.Secret;
                    // No preparation worker is still running. Discard only
                    // speculative state; committed bindings and return slots
                    // remain subject to normal ordered scope/activation unwind.
                    foreach (var revokedFrame in state.Frames.LiveFrames)
                        revokedFrame.DiscardPreparation();
                    state.Execution.RequestFault();
                    state.Execution.CommitFault();
                    trace.Add(new(coordinator.Round, boundary.Kind, coordinator.Events[^1],
                        boundary.Fuel, null, null), secret: true);
                    return;
                }
                var observed = state.Frames.LiveFrames.Any(f => secretFunctions.Contains(f.Plan.Runtime.FunctionIndex)) ||
                    secretFunctions.Contains(selected[state.Ordinal]) ||
                    next.Invocation is { } invocation && secretFunctions.Contains(invocation.Target.Runtime.FunctionIndex) ||
                    boundary.Fault == "ConfidentialInvocationDenied"
                    ? PortableEventVisibility.Secret : PortableEventVisibility.Public;
                // Keep secrecy after returning to a public frame, including
                // implicit control information from void calls and denied calls.
                // Read a deferred native return exactly once on the serial
                // commit path. The same operand supplies evidence and delivery.
                var admittedResult = next.Result;
                observed = RuntimeCellValue.Join(observed, boundary.ControlVisibility);
                if (admittedResult is Operand.Value returned)
                    observed = RuntimeCellValue.Join(observed, returned.Content.Visibility);
                var visibility = state.Visibility = coordinator.ClassifyScalarTurn(key, observed);
                var data = new PortableScalarEventData(coordinator.Round, boundary.Kind, boundary.Fuel,
                    boundary.Occurrence, RuntimeCellOperand.ProjectBits(admittedResult), next.Invocation?.Target.Runtime.FunctionIndex, boundary.Fault);
                state.Frames.TryPeek(out var preparedFrame);
                state.Execution.CommitTurn(next, frame => frame, maxDepth,
                    () => throw new InvalidOperationException("Wire root must already be queued."),
                    frame =>
                    {
                        var entry = identity.EnterObserved(key.Context, frame.ResidentInstance ?? loaded, frame.Plan.Runtime.FunctionIndex);
                        frame.Activation = entry.Activation;
                        // Guarded frames are tracked already, even before Enter.
                        frame.AdmitBindings(maxStackCells);
                        publication.PublishScalar(entry, data, visibility);
                    },
                    (frame, step) => frame.CommitScope(coordinator, key, step, visibility),
                    frame =>
                    {
                        next.ApplyState(frame, update => update.Validate(frame.Bindings!),
                            update => update.Commit(frame.Bindings!));
                        if (boundary.Slots is not null) frame.Slots = boundary.Slots;
                        if (next.Decision.Kind == RuntimeTurnKind.Return) return;
                        publication.PublishScalar(identity.Record(frame.Activation!.Value,
                            boundary.Occurrence!.Value.InstructionOffset), data, visibility);
                        if (next.Decision.Kind == RuntimeTurnKind.ScopeTransfer)
                            frame.Reenter = boundary.Reenter;
                    },
                    call => CreateFrame(call.Target.Runtime.FunctionIndex, call.Arguments, state.GuardMemory),
                    (caller, result) =>
                    {
                        if (result is not null) caller.AppendStack(new Operand.Value(RuntimeCellOperand.Scalar(result).Classify(state.Visibility)));
                    },
                    (caller, result) =>
                    {
                        if (result is not null) caller.ReserveStack(1, maxStackCells);
                    },
                    (frame, aborted) => RetireFrame(frame, aborted, data, visibility),
                    () => throw new InvalidOperationException("Wire faults publish at the trap boundary."),
                    () => coordinator.TerminateScalar(key, visibility), admittedResult: () => admittedResult);
                preparedFrame?.ReleasePreparedTransfer();
                PromoteContext(state);
                var published = coordinator.Events[^1];
                // Return retirement may already have erased the source buffer.
                // Use the authorized scalar projection made before retirement.
                trace.Add(new(coordinator.Round, boundary.Kind, published, boundary.Fuel, boundary.Occurrence,
                    data.Result), published.Visibility == PortableEventVisibility.Secret);
            }, state => RuntimeCellOperand.ProjectBits(state.Execution.TakeCompletedResult()), parallel,
            externalRevocations is null ? null : c =>
            {
                // Poll trusted host only between committed rounds. No worker can
                // add an event or arbitrate input by arrival order.
                ulong next = checked(c.Round + 1);
                var requests = externalRevocations(next);
                ulong ordinal = (ulong)c.Journal.Count;
                foreach (var request in requests)
                    c.QueueAdmission(new(checked(++ordinal), next, PortableAdmissionKind.RevokeConfidential,
                        ConfidentialRevocationSchedule.Encode(request.Slot, request.Kind)));
            }, copyEvents: false, collectResults: (count, read) =>
                completedResults = new PortableScalarResultStorage(count, read, rootContexts,
                    coordinator.ScalarResultVisibility));
        completedSnapshot = session.Snapshot;
        if (residents.Count != 0 || liveFrames.Count != 0)
            throw new InvalidOperationException("Live confidential residency at normal termination.");
        trace.Seal();
        completedAuthority = coordinator.CreateObservationAuthority();
        if (completedResults is null || !ReferenceEquals(session.Results, completedResults))
            throw new InvalidOperationException("Missing protected result collection.");
        var outcome = new PortableScalarOutcome(trace, completedResults, session.Snapshot)
        {
            PublicTimeline = coordinator.ProjectPublicTimeline(),
            PublicResults = completedResults.PublicResults,
            ObservationAuthority = completedAuthority
        };
        outcomeTransferred = true;
        return outcome;
        }
        catch (Exception failure)
        {
            primaryFailure = failure;
            throw;
        }
        finally
        {
            var retirement = new ConfidentialRetirement();
            // Failed commit aborts this entire trusted session. Do not publish a
            // successful unwind or attempt to unload still-live identities.
            foreach (var frame in liveFrames) retirement.Attempt(frame.DisposePrivateStorage);
            liveFrames.Clear();
            foreach (var live in residents.Values) retirement.Attempt(() => ForgetPlan(live.Plan));
            residents.Clear();
            retirement.Attempt(identity.DiscardGuardedEvidence);
            if (lazySlots is not null) CryptographicOperations.ZeroMemory(bytes);
            if (retirement.Failed) outcomeTransferred = false;
            if (!outcomeTransferred)
            {
                retirement.Dispose(trace);
                retirement.Dispose(completedSnapshot);
                retirement.Dispose(completedAuthority);
                retirement.Dispose(completedResults);
            }
            retirement.ThrowIfFailed(primaryFailure);
        }
    }
}
