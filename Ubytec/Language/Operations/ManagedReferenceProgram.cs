using Ubytec.Language.AST;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using SourceFunction = Ubytec.Language.HighLevel.Func;
using Id = Ubytec.Language.Portable.PortableScopedBindingInstanceId;
using CellValue = Ubytec.Language.Operations.RuntimeCellValue;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Operations;

/// <summary>
/// Restricted source-level reference executor. It does not admit UBCM, expose
/// native addresses, or replace the scalar execution profiles. All functions
/// are type checked before any invocation. Structured control preserves
/// semantic evaluation stack types at every reachable join. Invocation identities are local to a fresh run.
/// </summary>
internal sealed class ManagedReferenceProgram
{
    private sealed record Plan(string Name, uint FunctionIndex, EntityType Result, FrameBindingLayout.Binding[] Bindings,
        EntityType[] Contents, int ArgumentCount, IOpCode[] Body, ManagedControlFlow Flow,
        int[] DeclarationSites, int[][] BindingRegions)
    {
        internal SourceInstruction[] Core { get; set; } = [];
    }

    private sealed record SourceInstruction(CoreInstruction Operation, ScalarExpressionFragment? Expression = null,
        Operand? Initial = null);
    private readonly Dictionary<string, Plan> plans;
    private ManagedReferenceProgram(Dictionary<string, Plan> plans) => this.plans = plans;

    internal static ManagedReferenceProgram Compile(string source)
    {
        var module = SourceCompiler.ParseReferenceDeclarations(source);
        if (module.Fields.Length != 0 || module.Properties.Length != 0 || module.Actions.Length != 0 ||
            module.Classes.Length != 0 || module.Structs.Length != 0 || module.Records.Length != 0 ||
            module.Enums.Length != 0 || module.Interfaces.Length != 0 || module.SubModules.Length != 0 ||
            module.LocalContext is not null || module.GlobalContext is not null ||
            (module.Requires?.Length ?? 0) != 0)
            throw Invalid("Managed reference profile admits module-level functions only.");

        var plans = new Dictionary<string, Plan>(StringComparer.Ordinal);
        foreach (SourceFunction function in module.Functions)
        {
            if (function.Definition is null || function.Locals is not null)
                throw Invalid("Managed reference profile requires a body without nested contexts.");
            var bindings = FrameBindingLayout.Collect(function.Arguments, function.Locals, function.Definition);
            var body = FunctionEmitter.Instructions(function.Definition).ToArray();
            var flow = ManagedControlFlow.Build(body);
            int[] sites = bindings.Select(binding => binding.IsLocal
                ? Array.FindIndex(body, op => op is VAR varOp && varOp.Variable.Name == binding.Name)
                : -1).ToArray();
            int[][] regions = sites.Select(site => site < 0
                ? new[] { -1 } : flow.Regions(site).ToArray()).ToArray();
            var plan = new Plan(function.Name, checked((uint)plans.Count), Declared(function.ReturnType), bindings,
                bindings.Select(binding => Declared(binding.Type)).ToArray(),
                function.Arguments.Length, body, flow, sites, regions);
            if (!plans.TryAdd(function.Name, plan))
                throw Invalid($"Duplicate function '{function.Name}'.");
        }
        var program = new ManagedReferenceProgram(plans);
        foreach (Plan plan in plans.Values)
        {
            program.Validate(plan);
            plan.Core = plan.Body.Select((op, pc) => LowerCore(plan, op, pc)).ToArray();
        }
        return program;
    }

    private static EntityType Declared(UType type)
    {
        // Deliberately narrow value domain until the shared scalar conversions
        // and aggregate storage contracts are integrated with this executor.
        if (type.Type is not (PrimitiveType.Int64 or PrimitiveType.UInt64 or PrimitiveType.Bool) ||
            (type.Modifiers & ~(TypeModifiers.Const | TypeModifiers.ReadOnly)) != 0)
            throw Invalid($"Type '{type}' is outside the managed reference profile.");
        return EntityType.FromDeclared(type);
    }

    private Plan Find(string name) => plans.TryGetValue(name, out var plan)
        ? plan : throw Invalid($"Unknown function '{name}'.");

    private static int BindingIndex(Plan plan, string name)
    {
        int index = Array.FindIndex(plan.Bindings, binding => binding.Name == name);
        return index >= 0 ? index : throw Invalid($"Unknown binding '{name}'.");
    }

    private static int VisibleBinding(Plan plan, string name, int pc)
    {
        int index = BindingIndex(plan, name);
        var owner = plan.BindingRegions[index];
        var current = plan.Flow.Regions(pc);
        if (plan.DeclarationSites[index] >= pc || RuntimeScopePath.CommonDepth(owner, current) != owner.Length)
            throw Invalid($"Binding '{name}' is not visible at this statement.");
        return index;
    }

    private EntityExpressionTypes Types(Plan plan, int pc) => new(
        name => plan.Contents[VisibleBinding(plan, name, pc)],
        callable: name =>
        {
            var target = Find(name);
            return new(target.Contents[..target.ArgumentCount], target.Result);
        });

    private static Operand Literal(string text)
    {
        var type = (EntityType.Ordinary)EntityExpressionTypes.ScalarLiteralType(text);
        return new Operand.Value(new CellValue(type.Type.Type, ScalarLiterals.Cell(text)));
    }

    private static CellValue Unary(string operation, CellValue value)
    {
        if (operation == "positive") return value;
        byte opcode = operation switch
        {
            "negative" => 0x27,
            "pre++" or "post++" => 0x25,
            "pre--" or "post--" => 0x26,
            _ => throw Invalid("Unsupported unary operation.")
        };
        return ((Operand.Value)RuntimeCellOperand.Unary(opcode, new Operand.Value(value), value.Type)).Content;
    }

    private static CellValue Binary(string operation, CellValue left, CellValue right)
    {
        var l = new Operand.Value(left);
        var r = new Operand.Value(right);
        PrimitiveType resultType = operation is "<" or "<=" or ">" or ">="
            ? PrimitiveType.Bool : left.Type;
        if (operation == "^")
            return ((Operand.Value)RuntimeCellOperand.Power(l, r, resultType)).Content;
        if (!RuntimeCellOperand.TryBinary(
            ScalarExpressions.BinaryOpcode(operation, () => left.Type == PrimitiveType.UInt64),
            l, r, resultType, out var result))
            throw Invalid("Scalar arithmetic trap.");
        return ((Operand.Value)result).Content;
    }

    private static Operand Initial(Plan plan, int index, VAR declaration)
    {
        if (plan.Contents[index] is not EntityType.Ordinary ordinary)
            throw Invalid("A designation binding requires an explicit typed initializer.");
        return new Operand.Value(new CellValue(ordinary.Type.Type,
            FunctionCode.InitialValue(ordinary.Type, declaration.Variable.Value)));
    }

    private static SourceInstruction LowerCore(Plan plan, IOpCode op, int pc)
    {
        var edge = plan.Flow[pc];
        if (edge.Kind == ManagedControlFlow.Kind.Branch)
            return new(new(CoreInstructionKind.BranchFalse, edge.Target), edge.Predicate);
        if (edge.Kind == ManagedControlFlow.Kind.Jump)
            return new(new(CoreInstructionKind.Jump, edge.Target));
        return op switch
        {
            VAR declaration => new(new(CoreInstructionKind.Initialize, BindingIndex(plan, declaration.Variable.Name)),
                declaration.Expression, declaration.Expression is null ? Initial(plan, BindingIndex(plan, declaration.Variable.Name), declaration) : null),
            StackOperations.POP { Expression: { } expr } => new(new(CoreInstructionKind.Discard), expr),
            StackOperations.PUSH { Expression: { } expr } => new(new(CoreInstructionKind.Push), expr),
            MemoryOperations.LOAD load => new(new(CoreInstructionKind.Load),
                MemoryOperations.DesignationOperand(load.VariableName, load.AccessType, load.TargetExpression)),
            MemoryOperations.STORE store => new(new(CoreInstructionKind.Store),
                MemoryOperations.DesignationOperand(store.VariableName, store.AccessType, store.TargetExpression)),
            RETURN ret => new(new(CoreInstructionKind.Return), ret.Expression),
            LOOP or END or NOP => new(new(CoreInstructionKind.Nop)),
            _ when CoreInstruction.IsStack(op.OpCode) => new(new(CoreInstructionKind.Stack, op switch
            {
                StackOperations.DROP drop => drop.stackIndex,
                StackOperations.PICK pick => pick.n,
                StackOperations.ROLL roll => roll.n,
                _ => 0
            }, op.OpCode)),
            _ => throw Invalid($"Instruction '{op.GetType().Name}' is outside the managed reference profile.")
        };
    }

    private void Validate(Plan plan)
    {
        var entries = new Dictionary<int, EntityType[]>();
        var pending = new Queue<int>();
        void Reach(int target, Stack<EntityType> state)
        {
            if (target < 0 || target >= plan.Body.Length)
                throw Invalid($"Function '{plan.Name}' has a reachable path without RETURN.");
            var snapshot = state.Reverse().ToArray();
            if (entries.TryGetValue(target, out var prior))
            {
                if (!prior.SequenceEqual(snapshot))
                    throw Invalid("Control-flow join has incompatible evaluation stack types.");
            }
            else { entries.Add(target, snapshot); pending.Enqueue(target); }
        }
        Reach(0, new Stack<EntityType>());
        while (pending.TryDequeue(out int pc))
        {
            var types = Types(plan, pc);
            var stack = new Stack<EntityType>(entries[pc]);
            EntityType Pop() => stack.TryPop(out var type) ? type : throw Invalid("Evaluation stack underflow.");
            IOpCode operation = plan.Body[pc];
            var edge = plan.Flow[pc];
            if (edge.Kind == ManagedControlFlow.Kind.Branch)
            {
                RequirePredicate(edge.Predicate is { } condition ? types.Infer(condition) : Pop());
                Reach(edge.Target, stack);
                Reach(pc + 1, stack);
                continue;
            }
            if (edge.Kind == ManagedControlFlow.Kind.Jump)
            {
                if (edge.LoopOwner is int owner && !entries[owner].SequenceEqual(stack.Reverse()))
                    throw Invalid("Loop transfer changes evaluation stack types.");
                Reach(edge.Target, stack);
                continue;
            }
            switch (operation)
            {
                case VAR declaration:
                {
                    int index = BindingIndex(plan, declaration.Variable.Name);
                    if (declaration.Expression is { } expression)
                        types.RequireAssignable(plan.Contents[index], types.Infer(expression));
                    else
                        _ = Initial(plan, index, declaration);
                    break;
                }
                case StackOperations.POP { Expression: { } expression } when ScalarExpressions.IsMutation(expression):
                    _ = types.Infer(expression);
                    break;
                case StackOperations.PUSH { Expression: { } expression }:
                    stack.Push(types.Infer(expression));
                    break;
                case MemoryOperations.LOAD load:
                    stack.Push(EntityExpressionTypes.Load(types.Infer(MemoryOperations.DesignationOperand(
                        load.VariableName, load.AccessType, load.TargetExpression))));
                    break;
                case MemoryOperations.STORE store:
                    _ = types.Store(types.Infer(MemoryOperations.DesignationOperand(
                        store.VariableName, store.AccessType, store.TargetExpression)), Pop());
                    break;
                case RETURN { BlockType: null } ret:
                    types.RequireAssignable(plan.Result, ret.Expression is { } returnExpression
                        ? types.Infer(returnExpression) : Pop());
                    if (stack.Count != 0) throw Invalid("Unbalanced evaluation stack at RETURN.");
                    continue;
                case LOOP or END or NOP:
                    break;
                case IOpCode op when CoreInstruction.IsStack(op.OpCode):
                {
                    var values = stack.Reverse().ToList();
                    try { _ = LowerCore(plan, op, pc).Operation.Apply(values, pc + 1); }
                    catch (InvalidOperationException error) { throw Invalid(error.Message); }
                    stack = new Stack<EntityType>(values);
                    break;
                }
                default:
                    throw Invalid($"Instruction '{operation.GetType().Name}' is outside the managed reference profile.");
            }
            Reach(pc + 1, stack);
        }
    }

    private static void RequirePredicate(EntityType type)
    {
        if (type != EntityType.Of(PrimitiveType.Bool) && type != EntityType.Of(PrimitiveType.Int64) &&
            type != EntityType.Of(PrimitiveType.UInt64))
            throw Invalid("Predicate requires an ordinary boolean or integer.");
    }

    internal sealed record ObservedResult(CellValue Result, PortableTemporalSnapshot Snapshot,
        IReadOnlyList<PortablePublishedEvent> Events);

    internal CellValue Run(string entry = "Main", int fuel = 100_000, int maxDepth = 128) =>
        RunObserved(entry, fuel, maxDepth).Result;

    internal sealed record ContextResult(PortableRuntimeContextId Context, CellValue? Result, SyntaxException? Fault);
    internal sealed record ObservedSession(IReadOnlyList<ContextResult> Results,
        PortableTemporalSnapshot Snapshot, IReadOnlyList<PortablePublishedEvent> Events);

    internal ObservedResult RunObserved(string entry = "Main", int fuel = 100_000, int maxDepth = 128)
    {
        var session = RunContexts([entry], fuel, maxDepth);
        var result = session.Results[0];
        if (result.Fault is { } fault) throw fault;
        return new(result.Result!, session.Snapshot, session.Events);
    }

    internal ObservedSession RunContexts(IReadOnlyList<string> entries, int fuel = 100_000,
        int maxDepth = 128, int quantum = 16, bool parallelPreparation = false)
    {
        if (fuel <= 0 || maxDepth is <= 0 or > 128 || quantum <= 0 || entries.Count is <= 0 or > 128)
            throw new ArgumentOutOfRangeException(nameof(fuel));
        var roots = entries.Select(Find).ToArray();
        if (roots.Any(plan => plan.ArgumentCount != 0 || plan.Result is not EntityType.Ordinary))
            throw Invalid("Entry requires zero arguments and an ordinary result.");
        // A charged turn creates at most one scope or activation. Cleanup
        // consumes at most one further turn per such creation, plus fault and termination.
        var coordinator = new PortableTemporalCoordinator(
            maxEvents: checked(entries.Count * (3 * fuel + 8)), maxContexts: entries.Count);
        var ordered = plans.Values.OrderBy(plan => plan.FunctionIndex).ToArray();
        var loaded = coordinator.Identity.RegisterManagedSource(
            ordered.Select(plan => checked((uint)plan.Bindings.Length)).ToArray(),
            ordered.Select(plan => plan.Body.Length).ToArray());
        var executions = roots.Select(root => new Execution(this, coordinator, loaded,
            coordinator.CreateContext(), root, fuel, maxDepth, quantum)).ToArray();
        var contexts = executions.ToDictionary(execution => execution.Context);
        while (coordinator.LiveCount != 0)
        {
            var progress = coordinator.RunScalarRound(key => contexts[key.Context].Prepare(),
                (key, decision) => contexts[key.Context].Turn(key, decision), parallelPreparation);
            if (progress == PortableRoundState.Quiescent)
                throw Invalid("Managed source execution unexpectedly quiesced.");
        }
        coordinator.Identity.Unload(loaded);
        return new(executions.Select(execution => execution.Outcome).ToArray(),
            coordinator.Capture(), coordinator.Events.ToArray());
    }

    private sealed class Frame(Plan plan, IReadOnlyList<Operand> arguments) : RuntimeFrame<Plan, Operand>(plan, arguments)
    {
        internal PortableActivationId LiveActivation => Activation
            ?? throw Invalid("Activation has not entered.");
        internal readonly Dictionary<Id, EntityAccess> Rights = [];
        internal EntityEvaluation<Id, CellValue>.Continuation? Pending;
        internal Id IdAt(int index) => Owned.TryGetValue(index, out var id)
            ? id : throw Invalid("Binding has no live scope instance.");
        internal EntityAccess Access(Id id) => Rights.GetValueOrDefault(id);
    }

    private sealed class Execution
    {
        private readonly ManagedReferenceProgram program;
        private readonly PortableTemporalCoordinator coordinator;
        private readonly PortableLoadedInstanceId loaded;
        private readonly Plan root;
        private readonly HashSet<Id> live = [];
        private readonly EntityBindingStorage<Id, CellValue> storage;
        private int fuel;
        private readonly int maxDepth;
        private readonly int quantum;
        private readonly RuntimeExecutionContext<Frame, Operand> execution = new();
        private RuntimeActivations<Frame> frames => execution.Frames;
        private SyntaxException? fault;
        internal PortableRuntimeContextId Context { get; }
        internal ContextResult Outcome => new(Context, (execution.Result as Operand.Value)?.Content, fault);

        internal Execution(ManagedReferenceProgram program, PortableTemporalCoordinator coordinator,
            PortableLoadedInstanceId loaded, PortableRuntimeContextId context, Plan root,
            int fuel, int maxDepth, int quantum)
        {
            this.program = program;
            this.coordinator = coordinator;
            this.loaded = loaded;
            Context = context;
            this.root = root;
            this.fuel = fuel;
            this.maxDepth = maxDepth;
            this.quantum = quantum;
            storage = new(id => live.Contains(id) && coordinator.Identity.IsScopeLive(id.Scope),
                value => EntityType.Of(value.Type));
        }

        internal sealed record SourceBoundary(bool Statement, int ExpressionSteps,
            EntityEvaluation<Id, CellValue>.Continuation? Pending, SyntaxException? Error);

        private static RuntimePreparedTurn<Plan, Operand, EntityBindingStorage<Id, CellValue>.PreparedUpdate, SourceBoundary> Proposal(RuntimeTurnDecision decision,
            bool Statement = false, int ExpressionSteps = 0,
            EntityEvaluation<Id, CellValue>.Continuation? Pending = null,
            EntityBindingStorage<Id, CellValue>.PreparedUpdate? Bindings = null,
            RuntimePreparedFrame<Operand>? Workspace = null, bool Returning = false, Operand? Result = null,
            SyntaxException? Error = null, RuntimeCall<Plan, Operand>? Invocation = null) =>
            new(Returning ? new(RuntimeTurnKind.ReturnPending) : decision,
                new(Statement, ExpressionSteps, Pending, Error), workspace: Workspace,
                bindings: Bindings, result: Result, invocation: Invocation);

        internal RuntimePreparedTurn<Plan, Operand, EntityBindingStorage<Id, CellValue>.PreparedUpdate, SourceBoundary> Prepare()
        {
            var decision = execution.PlanTurn<Plan>(frame => frame,
                frame => new(frame.Pending is null && frame.Pc < frame.Plan.Body.Length
                    ? frame.Plan.Flow.Regions(frame.Pc) : null));
            if (decision.Kind != RuntimeTurnKind.Execute || fuel <= 0)
                return Proposal(decision);
            var frame = frames.Peek();
            bool statement = frame.Pending is null && frame.Pc < frame.Plan.Body.Length;
            try
            {
                if (frame.Pending?.PendingCall is { } request)
                    return Proposal(new(RuntimeTurnKind.Call),
                        Invocation: new RuntimeCall<Plan, Operand>(program.Find(request.Function), request.Arguments));
                if (frame.Pc >= frame.Plan.Body.Length) throw Invalid("Missing return.");
                var bindings = storage.PrepareUpdate();
                var evaluator = CreateEvaluator(frame, bindings);
                var instruction = frame.Plan.Core[frame.Pc];
                if (frame.Pending is null && instruction.Expression is { } expression)
                    return Proposal(decision, Statement: true, Pending: evaluator.Begin(expression));
                var pending = frame.Pending?.Fork();
                int steps = pending?.Advance(evaluator, quantum) ?? 0;
                if (pending is { Complete: false })
                    return Proposal(decision, ExpressionSteps: steps, Pending: pending, Bindings: bindings);
                var workspace = frame.OpenWorkspace();
                var prepared = PrepareStatement(frame, workspace, evaluator, bindings,
                    pending is null ? instruction.Initial : pending.Result);
                return Proposal(decision, statement, steps, Bindings: bindings,
                    Workspace: workspace.Seal(prepared.Returning ? frame.Pc : prepared.NextPc),
                    Returning: prepared.Returning, Result: prepared.Result);
            }
            catch (SyntaxException error)
            {
                // Failed proposals expose neither the copied continuation nor
                // their private binding writes. Retain statement admission
                // ordering for the separate source fault boundary.
                return Proposal(decision, Statement: statement, Error: error);
            }
        }

        internal void Turn(PortableTurnKey key, RuntimePreparedTurn<Plan, Operand, EntityBindingStorage<Id, CellValue>.PreparedUpdate, SourceBoundary> proposal)
        {
            var decision = proposal.Decision;
            var boundary = proposal.Metadata;
            if (decision.Kind == RuntimeTurnKind.Fault)
            {
                coordinator.RecordSourceFault(key);
                execution.CommitFault();
                return;
            }
            if (decision.Kind == RuntimeTurnKind.Terminate)
            {
                coordinator.TerminateSource(key, fault is not null);
                execution.Terminate();
                return;
            }
            if (execution.Phase == RuntimeExecutionPhase.Aborting)
            {
                var failed = frames.Peek();
                if (decision.Kind == RuntimeTurnKind.Scope) CommitScope(key, failed, decision.Scope);
                else if (decision.Kind == RuntimeTurnKind.Abort) Close(key, failed, true);
                else throw Invalid("Unexpected abort boundary.");
                return;
            }

            int before = coordinator.Events.Count;
            try
            {
                Charge();
                if (decision.Kind == RuntimeTurnKind.Start)
                {
                    Enter(key, new RuntimeCall<Plan, Operand>(root, []));
                    return;
                }
                var frame = frames.Peek();
                if (frame.Returning && frame.Returned is Operand.Designation target &&
                    (!live.Contains(target.Identity) || target.Identity.Activation == frame.LiveActivation))
                    throw Invalid("Cannot return a retired or activation-owned designation.");

                if (decision.Kind == RuntimeTurnKind.Scope)
                {
                    CommitScope(key, frame, decision.Scope);
                    if (frame.Arguments is { } args)
                    {
                        for (int i = 0; i < args.Count; i++)
                        {
                            var value = args[i];
                            if (value is Operand.Designation designation && frames.Count > 1)
                                frame.Rights[designation.Identity] = frames.Caller.Access(designation.Identity);
                            storage.Initialize(frame.IdAt(i), value);
                        }
                        frame.CompleteEntry();
                    }
                    return;
                }
                if (decision.Kind == RuntimeTurnKind.Return)
                {
                    Close(key, frame, false, frame.Returned);
                    return;
                }
                if (decision.Kind == RuntimeTurnKind.Call)
                {
                    var pending = frame.Pending ?? throw Invalid("Missing expression continuation.");
                    frame.ReturnContinuation.RequireAvailable();
                    Enter(key, proposal.Invocation ?? throw Invalid("Missing prepared invocation."));
                    frame.ReturnContinuation.Suspend(
                        result => pending.Resume(result!),
                        result =>
                        {
                            if (result is null || pending.PendingCall is null)
                                throw Invalid("Expression call requires one result.");
                        });
                    return;
                }
                if (decision.Kind is not (RuntimeTurnKind.Execute or RuntimeTurnKind.ReturnPending))
                    throw Invalid("Unexpected source execution boundary.");
                if (boundary.Statement)
                    coordinator.AdmitSourceStatement(key, frame.LiveActivation, frame.Pc);
                if (boundary.Error is { } error) throw error;
                proposal.ApplyState(frame, update => update.Validate(storage), update => update.Commit(storage));
                if (decision.Kind == RuntimeTurnKind.ReturnPending) frame.RequestReturn(proposal.Result);
                frame.Pending = boundary.Pending;
                if (!boundary.Statement)
                    coordinator.RecordSourceExpression(key, frame.LiveActivation, boundary.ExpressionSteps);
            }
            catch (SyntaxException error)
            {
                // A statement/entry may have already published its boundary.
                // Publish a distinct fault on the next turn in that case.
                fault = error;
                execution.RequestFault();
                if (coordinator.Events.Count == before)
                {
                    coordinator.RecordSourceFault(key);
                    execution.CommitFault();
                }
            }
        }

        private void Charge()
        {
            if (fuel <= 0) throw Invalid("Managed reference execution fuel exhausted.");
            fuel--;
        }

        // Exactly one scope transition per turn, in lexical LIFO order.
        private void CommitScope(PortableTurnKey key, Frame frame, RuntimeScopeStep transition)
        {
            frame.ScopeStack.Commit(transition,
                _ => coordinator.EnterScope(key, frame.LiveActivation),
                (_, instance) =>
                {
                    coordinator.LeaveScope(key, instance);
                    foreach (int index in frame.Owned.Where(pair => pair.Value.Scope == instance)
                        .Select(pair => pair.Key).ToArray())
                    {
                        Id id = frame.Owned[index];
                        frame.Owned.Remove(index);
                        frame.Rights.Remove(id);
                        live.Remove(id);
                        storage.Retire(id);
                    }
                },
                (region, instance) =>
                {
                    for (int i = 0; i < frame.Plan.Bindings.Length; i++)
                    {
                        if (frame.Plan.BindingRegions[i][^1] != region) continue;
                        Id id = coordinator.Identity.ResolveScopedBindingIdentity(instance, checked((uint)i));
                        frame.Owned.Add(i, id);
                        live.Add(id);
                        storage.Declare(id, frame.Plan.Contents[i], frame.Plan.Bindings[i].ReadOnly);
                        frame.Rights.Add(id, EntityAccess.Read | EntityAccess.Write);
                    }
                });
        }

        private void Enter(PortableTurnKey key, RuntimeCall<Plan, Operand> call)
        {
            var plan = call.Target;
            if (frames.Count >= maxDepth || call.Arguments.Count != plan.ArgumentCount)
                throw Invalid("Invocation depth or argument count exceeds the admitted contract.");
            var frame = new Frame(plan, call.Arguments)
            {
                Activation = coordinator.EnterSource(key, loaded, plan.FunctionIndex)
            };
            if (execution.Phase == RuntimeExecutionPhase.Pending) execution.Start(frame, maxDepth);
            else frames.Enter(frame, maxDepth);
        }

        private static EntityEvaluation<Id, CellValue> CreateEvaluator(Frame frame,
            EntityBindingStorage<Id, CellValue>.PreparedUpdate bindings) => new(
                name => frame.IdAt(VisibleBinding(frame.Plan, name, frame.Pc)),
                id => bindings.Read(id, frame.Access),
                (id, value) => bindings.Write(id, value, frame.Access),
                text => ((Operand.Value)Literal(text)).Content,
                b => new CellValue(PrimitiveType.Bool, b ? 1 : 0),
                (a, b) => a == b, (a, b) => a == b,
                unary: Unary, binary: Binary, truth: value => value.Bits != 0);

        private void Close(PortableTurnKey key, Frame frame, bool aborted, Operand? returned = null)
        {
            frames.CloseInvocation<Plan, Operand, bool>(frame, aborted, returned,
                () => { coordinator.LeaveSource(key, frame.LiveActivation, aborted); return true; },
                caller => caller, () => execution.Complete(returned));
        }

        private static RuntimeInstructionResult<Operand> PrepareStatement(Frame frame,
            RuntimeInstructionWorkspace<Operand> workspace, EntityEvaluation<Id, CellValue> evaluator,
            EntityBindingStorage<Id, CellValue>.PreparedUpdate bindings, Operand? operand)
        {
            int pc = frame.Pc;
            var operation = frame.Plan.Core[pc].Operation;
            return workspace.Execute(operation, pc + 1,
                input: operand is null ? null : () => operand,
                read: () => evaluator.Load(operand!),
                write: value =>
                {
                    if (operation.Kind == CoreInstructionKind.Initialize)
                        bindings.Initialize(frame.IdAt(operation.Argument), value);
                    else _ = evaluator.Store(operand!, value);
                },
                truth: predicate => predicate is Operand.Value value
                    ? value.Content.Bits != 0 : throw Invalid("Predicate requires an ordinary value."));
        }

    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
