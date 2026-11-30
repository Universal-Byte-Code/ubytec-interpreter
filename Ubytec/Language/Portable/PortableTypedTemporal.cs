using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Id = Ubytec.Language.Portable.PortableScopedBindingInstanceId;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;
using Update = Ubytec.Language.Operations.EntityBindingStorage<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>.PreparedUpdate;

namespace Ubytec.Language.Portable;

internal sealed record PortableTypedTemporalResult(RuntimeCellValue? Value, Exception? Fault);

/// <summary>Closed typed plan adapter over the common temporal execution
/// kernel. Preparation uses private stacks and binding overlays. Calls,
/// returns and lexical retirement are coordinator-owned transitions.</summary>
internal static class PortableTypedTemporal
{
    internal static RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> Run(
        IReadOnlyList<PortableTypedFunction> functions, IReadOnlyList<int> entries,
        int fuel = 100_000, int maxDepth = 128, int maxStack = 4096, bool parallel = false)
    {
        if (fuel is < 1 or > 1_000_000 || maxDepth is < 1 or > 128 ||
            entries.Count is < 1 or > 128 || functions.Count == 0 ||
            functions.Count > PortableTypedFlow.MaxInstructions ||
            functions.Sum(f => (long)f.Code.Count) > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Invalid typed temporal execution extent.");
        // Canonical binary roundtrip provides an owned immutable decoded plan,
        // with the same admission rules as the standalone typed executable.
        var plan = PortableTypedBinary.DecodePayload(PortableTypedBinary.EncodePayload(
            new(PortableTypedBinary.NoEntry, functions)));
        var admitted = plan.Functions;
        var roots = entries.ToArray();
        foreach (int root in roots)
            if ((uint)root >= (uint)admitted.Count || admitted[root].ArgumentCount != 0 ||
                admitted[root].Result.IsDesignation)
                throw new InvalidDataException("Invalid typed temporal root.");
        var summaries = PortableDesignationProvenance.InferModule(admitted, maxStack);
        var topology = admitted.Select(f => new PortableTypedLexicalTopology(f)).ToArray();
        // Fuel is per context; reserve room for fault cleanup. Cap the batch
        // to avoid an unbounded host trace even with many admitted contexts.
        long eventBound = (long)roots.Length * (fuel + (long)maxDepth * 130 + 8);
        if (eventBound > 4_000_000) throw new InvalidDataException("Typed temporal event budget.");
        using var coordinator = new PortableTemporalCoordinator(maxEvents: (int)eventBound, maxContexts: roots.Length);
        var loaded = coordinator.Identity.RegisterManagedSource(admitted.Select(f => (uint)f.Bindings.Count).ToArray(),
            admitted.Select(f => f.Code.Count).ToArray());
        return RuntimeExecutionSession.Run<int, Context, RuntimePreparedTurn<int, Operand, Update, Boundary>, PortableTypedTemporalResult>(
            coordinator, loaded, roots,
            (id, root) => new Context(coordinator, loaded, admitted, topology, summaries, id, root, fuel, maxDepth, maxStack),
            state => state.Prepare(), (key, state, proposal) => state.Commit(key, proposal),
            state => state.Result(), parallel);
    }

    private sealed class Frame(int function, IReadOnlyList<Operand> arguments) : RuntimeFrame<int, Operand>(function, arguments)
    {
        internal RuntimeEntityAuthority Authority = null!;
        internal int? Reentry;
        internal PortableActivationId Live => Activation!.Value;
    }

    private sealed record Boundary(Exception? Error = null, int? Reentry = null);

    private sealed class Context(PortableTemporalCoordinator coordinator, PortableLoadedInstanceId loaded,
        IReadOnlyList<PortableTypedFunction> functions, PortableTypedLexicalTopology[] topology,
        IReadOnlyList<PortableLoanSummary> summaries, PortableRuntimeContextId context,
        int root, int initialFuel, int maxDepth, int maxStack)
    {
        private readonly RuntimeExecutionContext<Frame, Operand> execution = new();
        private RuntimeActivations<Frame> frames => execution.Frames;
        private readonly HashSet<Id> live = [];
        private EntityBindingStorage<Id, RuntimeCellValue>? bank;
        private EntityBindingStorage<Id, RuntimeCellValue> Storage =>
            bank ??= new(id => live.Contains(id) && coordinator.Identity.IsScopeLive(id.Scope),
                value => EntityType.Of(value.Type));
        private int fuel = initialFuel;
        private Exception? fault;

        internal PortableTypedTemporalResult Result() =>
            new((execution.TakeCompletedResult() as Operand.Value)?.Content, fault);

        private static RuntimePreparedTurn<int, Operand, Update, Boundary> Proposal(
            RuntimeTurnDecision decision, int? pc = null, RuntimePreparedFrame<Operand>? workspace = null,
            Update? bindings = null, Operand? result = null, RuntimeCall<int, Operand>? invocation = null,
            Exception? error = null, int? reentry = null) =>
            new(decision, new(error, reentry), pc, workspace, bindings, result, invocation);

        internal RuntimePreparedTurn<int, Operand, Update, Boundary> Prepare()
        {
            var decision = execution.PlanTurn<int>(f => f,
                f => new(topology[f.Plan].Path(f.Pc), Reenter: f.Reentry));
            if (decision.Kind != RuntimeTurnKind.Execute || fuel <= 0)
                return Proposal(decision, result: decision.Kind == RuntimeTurnKind.Return ? frames.Peek().Returned : null);
            var frame = frames.Peek();
            try
            {
                var function = functions[frame.Plan];
                var workspace = frame.OpenWorkspace();
                var stack = workspace.Stack;
                var bindings = Storage.PrepareUpdate();
                var ins = function.Code[frame.Pc];
                int next = frame.Pc + 1;
                Operand Pop() => CoreInstruction.Pop(stack);
                Id Target(Operand operand) => operand is Operand.Designation designation
                    ? designation.Identity : throw new InvalidDataException("Expected designation.");
                    switch (ins.Operation)
                    {
                        case PortableTypedOperation.Nop: break;
                        case PortableTypedOperation.EnterBlock:
                            if (!RuntimeCellOperand.TryEnterBlock(stack, ins.Block!))
                                throw new InvalidDataException("Checked BLOCK input conversion failed.");
                            break;
                        case PortableTypedOperation.Push:
                            stack.Add(RuntimeCellOperand.Typed(ins.LiteralType!.Primitive, ins.LiteralBits)); break;
                        case PortableTypedOperation.Designate:
                            stack.Add(new Operand.Designation(frame.Owned[ins.Argument])); break;
                        case PortableTypedOperation.Evaluate:
                            stack.Add(bindings.Read(Target(Pop()), frame.Authority.Access)); break;
                        case PortableTypedOperation.Initialize:
                            bindings.Initialize(frame.Owned[ins.Argument], RuntimeCellOperand.CanonicalizeTyped(Pop())); break;
                        case PortableTypedOperation.Store:
                        case PortableTypedOperation.StoreResult:
                        {
                            var value = RuntimeCellOperand.CanonicalizeTyped(Pop());
                            var target = Target(Pop());
                            var stored = bindings.Write(target, value, frame.Authority.Access);
                            if (ins.Operation == PortableTypedOperation.StoreResult) stack.Add(stored);
                            break;
                        }
                        case PortableTypedOperation.Stack:
                            new CoreInstruction(CoreInstructionKind.Stack, ins.Argument, ins.Opcode).Apply(stack, 0, maxStack);
                            break;
                        case PortableTypedOperation.Scalar:
                        {
                            var right = RuntimeCellOperand.Scalar(stack[^1]);
                            var left = RuntimeCellOperand.IsUnary(ins.Opcode) ? right : RuntimeCellOperand.Scalar(stack[^2]);
                            var type = RuntimeOperandTypes.ScalarResult(ins.Opcode, EntityType.Of(left.Type), EntityType.Of(right.Type));
                            if (!RuntimeCellOperand.TryApplyScalar(stack, ins.Opcode, type))
                                throw new InvalidDataException("Typed reference scalar trap.");
                            break;
                        }
                        case PortableTypedOperation.Power:
                        {
                            var right = Pop();
                            var left = Pop();
                            stack.Add(RuntimeCellOperand.Power(left, right, RuntimeCellOperand.Scalar(left).Type));
                            break;
                        }
                        case PortableTypedOperation.Select:
                            next = ins.Selection!.Resolve(RuntimeCellOperand.Bits(Pop()));
                            break;
                        case PortableTypedOperation.IdentityEqual:
                        case PortableTypedOperation.IdentityNotEqual:
                        {
                            bool equal = Target(Pop()) == Target(Pop());
                            stack.Add(RuntimeCellOperand.Typed(PrimitiveType.Bool,
                                equal == (ins.Operation == PortableTypedOperation.IdentityEqual) ? 1UL : 0UL));
                            break;
                        }
                        case PortableTypedOperation.Call:
                        {
                            if (frames.Count >= maxDepth)
                                throw new InvalidDataException("Typed temporal activation depth limit.");
                            var call = RuntimeCall<int, Operand>.FromStack(ins.Argument, stack, functions[ins.Argument].ArgumentCount);
                            return Proposal(new(RuntimeTurnKind.Call), pc: next,
                                workspace: workspace.Seal(next), bindings: bindings, invocation: call,
                                reentry: topology[frame.Plan].Reentry(frame.Pc, next));
                        }
                        case PortableTypedOperation.BranchFalse:
                            if (RuntimeCellOperand.Bits(Pop()) == 0) next = ins.Argument;
                            break;
                        case PortableTypedOperation.Jump:
                            if (ins.CompleteBlock is int header &&
                                !RuntimeCellOperand.TryExitBlock(stack, function.Code[header].Block!))
                                throw new InvalidDataException("Checked BLOCK result conversion failed.");
                            next = ins.Argument; break;
                        case PortableTypedOperation.Return:
                        {
                            var result = function.Result.Primitive == PrimitiveType.Void ? null :
                                RuntimeCellOperand.CanonicalizeTyped(Pop());
                            if (result is Operand.Designation designation)
                                frame.Authority.RequireVerifiedReturn(designation.Identity);
                            return Proposal(new(RuntimeTurnKind.ReturnPending), pc: frame.Pc,
                                workspace: workspace.Seal(frame.Pc), bindings: bindings, result: result);
                        }
                        case PortableTypedOperation.Trap: throw new InvalidDataException("Typed reference explicit trap.");
                        default: throw new InvalidDataException("Unsupported typed reference operation.");
                    }

                if (stack.Count > maxStack) throw new InvalidDataException("Typed temporal stack limit.");
                return Proposal(decision, pc: next, workspace: workspace.Seal(next), bindings: bindings,
                    reentry: topology[frame.Plan].Reentry(frame.Pc, next));
            }
            catch (Exception error) when (error is SyntaxException or InvalidDataException)
            {
                return Proposal(decision, error: error);
            }
        }

        internal void Commit(PortableTurnKey key, RuntimePreparedTurn<int, Operand, Update, Boundary> proposal)
        {
            if (key.Context != context) throw new InvalidOperationException("Foreign typed context.");
            var decision = proposal.Decision;
            bool cleanup = decision.Kind is RuntimeTurnKind.Fault or RuntimeTurnKind.Terminate ||
                execution.Phase == RuntimeExecutionPhase.Aborting;
            int before = coordinator.Events.Count;
            try
            {
                if (!cleanup && fuel-- <= 0)
                    throw new InvalidDataException("Typed temporal fuel exhausted.");
                execution.CommitTurn(proposal, f => f, maxDepth,
                    () => Enter(key, new(root, [])),
                    _ => throw new InvalidOperationException("Typed activation must enter at call admission."),
                    (frame, step) => Scope(key, frame, step),
                    frame =>
                    {
                        // CALL publishes the callee entry as its primary event.
                        if (decision.Kind != RuntimeTurnKind.Call)
                            coordinator.AdmitSourceStatement(key, frame.Live, frame.Pc);
                        if (proposal.Metadata.Error is { } error) throw error;
                        proposal.ApplyState(frame, update => update.Validate(Storage), update => update.Commit(Storage));
                        frame.Reentry = proposal.Metadata.Reentry;
                    },
                    call => Enter(key, call),
                    (caller, result) => { if (result is not null) caller.AppendStack(result); },
                    (caller, result) => { if (result is not null) caller.ReserveStack(1, maxStack); },
                    (frame, aborted) =>
                    {
                        coordinator.LeaveSource(key, frame.Live, aborted);
                        frame.Authority.Close();
                    },
                    () => coordinator.RecordSourceFault(key),
                    () => coordinator.TerminateSource(key, fault is not null));
            }
            catch (Exception error) when (!cleanup && (error is SyntaxException or InvalidDataException))
            {
                fault = error;
                execution.RequestFault();
                if (coordinator.Events.Count == before)
                {
                    coordinator.RecordSourceFault(key);
                    execution.CommitFault();
                }
            }
        }

        private Frame Enter(PortableTurnKey key, RuntimeCall<int, Operand> call)
        {
            var frame = new Frame(call.Target, call.Arguments)
            {
                Activation = coordinator.EnterSource(key, loaded, checked((uint)call.Target))
            };
            frame.Authority = new RuntimeEntityAuthority(coordinator.Identity, frame.Live, live.Contains);
            return frame;
        }

        private void Scope(PortableTurnKey key, Frame frame, RuntimeScopeStep step)
        {
            var function = functions[frame.Plan];
            frame.ScopeStack.Commit(step,
                _ => coordinator.EnterScope(key, frame.Live),
                (region, instance) =>
                {
                    coordinator.LeaveScope(key, instance);
                    foreach (int index in frame.Owned.Where(p => p.Value.Scope == instance).Select(p => p.Key).ToArray())
                    {
                        Id id = frame.Owned[index];
                        frame.Owned.Remove(index);
                        frame.Authority.RetireOwned(id);
                        live.Remove(id);
                        Storage.Retire(id);
                    }
                    // Consume the forced reentry exactly when the old
                    // iteration is retired, not when the new one is entered.
                    if (frame.Reentry == region) frame.Reentry = null;
                },
                (region, instance) =>
                {
                    for (int i = 0; i < function.Bindings.Count; i++)
                    {
                        if (topology[frame.Plan].Owner(i) != region) continue;
                        var type = function.Bindings[i];
                        bool readOnly = (type.Modifiers & (TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0;
                        Id id = coordinator.Identity.ResolveScopedBindingIdentity(instance, (uint)i);
                        frame.Owned.Add(i, id);
                        live.Add(id);
                        Storage.Declare(id, type.ToEntityType(), readOnly);
                        frame.Authority.AdmitOwned(id, readOnly);
                    }
                });
            if (execution.Phase != RuntimeExecutionPhase.Aborting && frame.Arguments is { } args)
            {
                var loans = args.Select(a => a is Operand.Designation d ? (Id?)d.Identity : null).ToArray();
                if (frames.Count == 1) frame.Authority.AdmitSourceLoans(null, loans);
                else frame.Authority.AdmitVerifiedLoans(frames.Caller.Authority, loans, summaries[frame.Plan]);
                for (int i = 0; i < args.Count; i++)
                    Storage.Initialize(frame.Owned[i], RuntimeCellOperand.CanonicalizeTyped(args[i]));
                frame.CompleteEntry();
            }
        }
    }
}
