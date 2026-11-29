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
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.ManagedReferenceProgram.CellValue>;

namespace Ubytec.Language.Operations;

/// <summary>
/// Restricted source-level reference executor. It does not admit UBCM, expose
/// native addresses, or replace the scalar execution profiles. All functions
/// are type checked before any invocation. Structured control preserves
/// semantic evaluation stack types at every reachable join. Invocation identities are local to a fresh run.
/// </summary>
internal sealed class ManagedReferenceProgram
{
    internal sealed record CellValue(PrimitiveType Type, long Bits);
    private sealed record Plan(string Name, uint FunctionIndex, EntityType Result, FrameBindingLayout.Binding[] Bindings,
        EntityType[] Contents, int ArgumentCount, IOpCode[] Body, ManagedControlFlow Flow,
        int[] DeclarationSites, int[][] BindingRegions);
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
        foreach (Plan plan in plans.Values) program.Validate(plan);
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
        if (plan.DeclarationSites[index] >= pc || owner.Length > current.Count ||
            !owner.SequenceEqual(current.Take(owner.Length)))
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

    private static CellValue Unary(string operation, CellValue value) => value with
    {
        Bits = operation switch
        {
            "positive" => value.Bits,
            "negative" => unchecked(-value.Bits),
            "pre++" or "post++" => unchecked(value.Bits + 1),
            "pre--" or "post--" => unchecked(value.Bits - 1),
            _ => throw Invalid("Unsupported unary operation.")
        }
    };

    private static CellValue Binary(string operation, CellValue left, CellValue right)
    {
        ulong l = unchecked((ulong)left.Bits), r = unchecked((ulong)right.Bits);
        ulong result;
        if (operation == "^") result = ScalarCellOperations.Power(l, r);
        else if (!ScalarCellOperations.TryBinary(
            ScalarExpressions.BinaryOpcode(operation, () => left.Type == PrimitiveType.UInt64),
            l, r, out result))
            throw Invalid("Scalar arithmetic trap.");
        return new CellValue(operation is "<" or "<=" or ">" or ">="
            ? PrimitiveType.Bool : left.Type, unchecked((long)result));
    }

    private static Operand Initial(Plan plan, int index, VAR declaration)
    {
        if (plan.Contents[index] is not EntityType.Ordinary ordinary)
            throw Invalid("A designation binding requires an explicit typed initializer.");
        return new Operand.Value(new CellValue(ordinary.Type.Type,
            FunctionCode.InitialValue(ordinary.Type, declaration.Variable.Value)));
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

    internal ObservedResult RunObserved(string entry = "Main", int fuel = 100_000, int maxDepth = 128)
    {
        if (fuel <= 0 || maxDepth is <= 0 or > 128)
            throw new ArgumentOutOfRangeException(nameof(fuel));
        var plan = Find(entry);
        if (plan.ArgumentCount != 0 || plan.Result is not EntityType.Ordinary)
            throw Invalid("Entry requires zero arguments and an ordinary result.");
        var execution = new Execution(this, fuel, maxDepth);
        return execution.Run(plan);
    }

    private sealed class Frame(PortableActivationId activation, Plan plan)
    {
        internal readonly PortableActivationId Activation = activation;
        internal readonly Plan Plan = plan;
        internal readonly Dictionary<Id, EntityAccess> Rights = [];
        internal readonly Dictionary<int, Id> Owned = [];
        internal readonly List<int> Regions = [];
        internal readonly List<PortableScopeInstanceId> ScopeInstances = [];
        internal readonly Stack<Operand> Stack = new();
        internal int Pc;
        internal EntityEvaluation<Id, CellValue> Evaluator = null!;
        internal EntityEvaluation<Id, CellValue>.Continuation? Pending;
        internal Action<Operand>? Accept;
        internal Operand? Result;
        internal Id IdAt(int index) => Owned.TryGetValue(index, out var id)
            ? id : throw Invalid("Binding has no live scope instance.");
        internal EntityAccess Access(Id id) => Rights.GetValueOrDefault(id);
    }

    private sealed class Execution
    {
        private readonly ManagedReferenceProgram program;
        private readonly PortableTemporalCoordinator coordinator;
        private readonly PortableRuntimeContextId context;
        private readonly PortableLoadedInstanceId loaded;
        private readonly HashSet<Id> live = [];
        private readonly EntityBindingStorage<Id, CellValue> storage;
        private int fuel;
        private readonly int maxDepth;
        private readonly Stack<Frame> frames = new();

        internal Execution(ManagedReferenceProgram program, int fuel, int maxDepth)
        {
            this.program = program;
            this.fuel = fuel;
            this.maxDepth = maxDepth;
            // Each charged statement/activation enters at most one new scope.
            // Reserve enough publication capacity for all exits and termination,
            // including fuel exhaustion and failure during nested invocation.
            coordinator = new PortableTemporalCoordinator(maxEvents: checked(8 * fuel + 8), maxContexts: 1);
            var ordered = program.plans.Values.OrderBy(plan => plan.FunctionIndex).ToArray();
            loaded = coordinator.Identity.RegisterManagedSource(
                ordered.Select(plan => checked((uint)plan.Bindings.Length)).ToArray(),
                ordered.Select(plan => plan.Body.Length).ToArray());
            context = coordinator.CreateContext();
            storage = new(id => live.Contains(id) && coordinator.Identity.IsScopeLive(id.Scope),
                value => EntityType.Of(value.Type));
        }

        internal ObservedResult Run(Plan plan)
        {
            bool aborted = true;
            CellValue result;
            try
            {
                Enter(plan, [], null);
                Operand? completed = null;
                while (frames.TryPeek(out var frame))
                {
                    if (frame.Result is { } returned)
                    {
                        if (returned is Operand.Designation target &&
                            (!live.Contains(target.Identity) || target.Identity.Activation == frame.Activation))
                            throw Invalid("Cannot return a retired or activation-owned designation.");
                        Close(frame, false);
                        if (frames.TryPeek(out var caller))
                            caller.Pending!.Resume(returned);
                        else completed = returned;
                        continue;
                    }
                    if (frame.Pending is { } pending)
                    {
                        pending.Advance();
                        if (pending.PendingCall is { } request)
                        {
                            Enter(program.Find(request.Function), request.Arguments, frame);
                            continue;
                        }
                        var value = pending.Result;
                        var accept = frame.Accept!;
                        frame.Pending = null;
                        frame.Accept = null;
                        accept(value);
                        continue;
                    }
                    Step(frame);
                }
                result = ((Operand.Value)(completed ?? throw Invalid("Missing return."))).Content;
                aborted = false;
            }
            finally
            {
                while (frames.TryPeek(out var frame)) Close(frame, true);
                coordinator.TerminateSource(context, aborted);
                coordinator.Identity.Unload(loaded);
            }
            return new(result, coordinator.Capture(), coordinator.Events.ToArray());
        }

        private void Charge()
        {
            if (fuel <= 0) throw Invalid("Managed reference execution fuel exhausted.");
            fuel--;
        }

        private void Transition(Frame frame, IReadOnlyList<int> target)
        {
            int common = 0;
            while (common < frame.Regions.Count && common < target.Count &&
                frame.Regions[common] == target[common]) common++;
            for (int level = frame.Regions.Count - 1; level >= common; level--)
            {
                int region = frame.Regions[level];
                foreach (int index in frame.Owned.Keys.Where(index => frame.Plan.BindingRegions[index][^1] == region).ToArray())
                {
                    Id id = frame.Owned[index];
                    frame.Owned.Remove(index);
                    frame.Rights.Remove(id);
                    live.Remove(id);
                    storage.Retire(id);
                }
                coordinator.LeaveSourceScope(frame.ScopeInstances[level]);
                frame.ScopeInstances.RemoveAt(level);
                frame.Regions.RemoveAt(level);
            }
            for (int level = common; level < target.Count; level++)
            {
                int region = target[level];
                var instance = coordinator.EnterSourceScope(frame.Activation);
                frame.ScopeInstances.Add(instance);
                frame.Regions.Add(region);
                for (int i = 0; i < frame.Plan.Bindings.Length; i++)
                {
                    if (frame.Plan.BindingRegions[i][^1] != region) continue;
                    Id id = new(instance, checked((uint)i));
                    frame.Owned.Add(i, id);
                    live.Add(id);
                    storage.Declare(id, frame.Plan.Contents[i], frame.Plan.Bindings[i].ReadOnly);
                    frame.Rights.Add(id, EntityAccess.Read | EntityAccess.Write);
                }
            }
        }

        private void Enter(Plan plan, IReadOnlyList<Operand> arguments, Frame? caller)
        {
            Charge();
            if (frames.Count >= maxDepth || arguments.Count != plan.ArgumentCount)
                throw Invalid("Invocation depth or argument count exceeds the admitted contract.");
            var frame = new Frame(coordinator.EnterSource(context, loaded, plan.FunctionIndex), plan);
            frames.Push(frame);
            Transition(frame, [-1]);
            for (int i = 0; i < arguments.Count; i++)
            {
                var value = arguments[i];
                if (value is Operand.Designation designation && caller is not null)
                    frame.Rights[designation.Identity] = caller.Access(designation.Identity);
                storage.Initialize(frame.IdAt(i), value);
            }
            frame.Evaluator = new EntityEvaluation<Id, CellValue>(
                name => frame.IdAt(VisibleBinding(plan, name, frame.Pc)),
                id => storage.Read(id, frame.Access),
                (id, value) => storage.Write(id, value, frame.Access),
                text => ((Operand.Value)Literal(text)).Content,
                b => new CellValue(PrimitiveType.Bool, b ? 1 : 0),
                (a, b) => a == b, (a, b) => a == b,
                unary: Unary, binary: Binary, truth: value => value.Bits != 0);
        }

        private void Close(Frame frame, bool aborted)
        {
            Transition(frame, []);
            coordinator.LeaveSource(frame.Activation, aborted);
            frames.Pop();
        }

        private static void Begin(Frame frame, ScalarExpressionFragment expression, Action<Operand> accept)
        {
            frame.Pending = frame.Evaluator.Begin(expression);
            frame.Accept = accept;
        }

        private void Step(Frame frame)
        {
            var plan = frame.Plan;
            int pc = frame.Pc;
            if (pc >= plan.Body.Length) throw Invalid("Missing return.");
            Charge();
            Transition(frame, plan.Flow.Regions(pc));
            coordinator.AdmitSourceStatement(frame.Activation, pc);
            IOpCode operation = plan.Body[pc];
            var edge = plan.Flow[pc];
            void Advance() => frame.Pc = pc + 1;
            void Branch(Operand predicate)
            {
                if (predicate is not Operand.Value value)
                    throw Invalid("Predicate requires an ordinary value.");
                frame.Pc = value.Content.Bits != 0 ? pc + 1 : edge.Target;
            }
            if (edge.Kind == ManagedControlFlow.Kind.Branch)
            {
                if (edge.Predicate is { } condition) Begin(frame, condition, Branch);
                else Branch(frame.Stack.Pop());
                return;
            }
            if (edge.Kind == ManagedControlFlow.Kind.Jump)
            {
                frame.Pc = edge.Target;
                return;
            }
            switch (operation)
            {
                case VAR declaration:
                {
                    int index = BindingIndex(plan, declaration.Variable.Name);
                    void Initialize(Operand value)
                    {
                        storage.Initialize(frame.IdAt(index), value);
                        Advance();
                    }
                    if (declaration.Expression is { } expr) Begin(frame, expr, Initialize);
                    else Initialize(Initial(plan, index, declaration));
                    break;
                }
                case StackOperations.POP { Expression: { } expression }:
                    Begin(frame, expression, _ => Advance());
                    break;
                case StackOperations.PUSH { Expression: { } pushed }:
                    Begin(frame, pushed, value => { frame.Stack.Push(value); Advance(); });
                    break;
                case MemoryOperations.LOAD load:
                    Begin(frame, MemoryOperations.DesignationOperand(load.VariableName, load.AccessType,
                        load.TargetExpression), target =>
                    {
                        frame.Stack.Push(frame.Evaluator.Load(target));
                        Advance();
                    });
                    break;
                case MemoryOperations.STORE store:
                    Begin(frame, MemoryOperations.DesignationOperand(store.VariableName, store.AccessType,
                        store.TargetExpression), target =>
                    {
                        _ = frame.Evaluator.Store(target, frame.Stack.Pop());
                        Advance();
                    });
                    break;
                case RETURN ret:
                    if (ret.Expression is { } returned) Begin(frame, returned, value => frame.Result = value);
                    else frame.Result = frame.Stack.Pop();
                    break;
                case LOOP or END or NOP:
                    Advance();
                    break;
                default:
                    throw Invalid("Unadmitted instruction.");
            }
        }

    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
