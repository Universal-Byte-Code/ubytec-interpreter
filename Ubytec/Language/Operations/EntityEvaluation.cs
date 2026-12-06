using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;

namespace Ubytec.Language.Operations;

internal enum EntityOperandKind { Designation, Value }

/// <summary>Dispatch by semantic result category, never by an operand's spelling.</summary>
internal static class EntityOperandContract
{
    internal static EntityOperandKind Compare(EntityOperandKind left, EntityOperandKind right)
    {
        if (left != right)
            throw new SyntaxException(0xBAD08C, "Cannot compare a designation with an evaluated value.");
        return left;
    }
}

/// <summary>Reference interpreter operand. Identity representation and ordinary
/// value representation are independently supplied by the execution environment.</summary>
internal abstract record EntityOperand<TIdentity, TValue>
{
    private EntityOperand() { }
    internal sealed record Designation(TIdentity Identity) : EntityOperand<TIdentity, TValue>;
    internal sealed record ElementDesignation(TIdentity Parent, Ubytec.Language.Portable.PortableAggregateContract Contract, int Leaf) : EntityOperand<TIdentity, TValue>;
    internal sealed record SubtreeDesignation : EntityOperand<TIdentity, TValue>
    {
        internal TIdentity Parent { get; }
        internal Ubytec.Language.Portable.PortableAggregateContract.Selection Selection { get; }
        internal SubtreeDesignation(TIdentity parent, Ubytec.Language.Portable.PortableAggregateContract.Selection selection)
        {
            if (selection.Contract is null)
                throw new InvalidDataException("A compound designation requires a compound selection.");
            Parent = parent;
            Selection = selection;
        }
    }
    // No scalar representation or contextual binding identity is manufactured.
    // Only the typed temporal adapter admits this distinct operand variant.
    internal sealed record MediumDesignation(Ubytec.Language.Portable.PortableMediumDesignation Identity)
        : EntityOperand<TIdentity, TValue>;
    internal sealed record MediumElementDesignation(Ubytec.Language.Portable.PortableAggregateDesignation Parent,
        Ubytec.Language.Portable.PortableAggregateContract Contract, int Leaf) : EntityOperand<TIdentity, TValue>;
    internal sealed record Value(TValue Content) : EntityOperand<TIdentity, TValue>;
    internal sealed record AggregateValue(Ubytec.Language.Portable.PortableAggregateValue Content) : EntityOperand<TIdentity, TValue>;
    internal EntityOperandKind Kind => this is Designation or MediumDesignation or ElementDesignation or MediumElementDesignation or SubtreeDesignation
        ? EntityOperandKind.Designation : EntityOperandKind.Value;
}

// Bounded activation-local cache of immutable operands. A static binding
// ordinal is only a slot hint; identity equality is mandatory. Retirement
// erases the exact cached identity, never an unrelated colliding binding.
internal sealed class RuntimeDesignationMemo<TIdentity, TValue> where TIdentity : notnull
{
    internal const int Capacity = 16;
    private readonly EntityOperand<TIdentity, TValue>.Designation?[] slots =
        new EntityOperand<TIdentity, TValue>.Designation?[Capacity];
    internal long Hits { get; private set; }

    internal EntityOperand<TIdentity, TValue>.Designation Get(int ordinal, TIdentity identity)
    {
        int slot = ordinal & (Capacity - 1);
        var prior = slots[slot];
        if (prior is not null && EqualityComparer<TIdentity>.Default.Equals(prior.Identity, identity))
        {
            Hits++;
            return prior;
        }
        var designation = new EntityOperand<TIdentity, TValue>.Designation(identity);
        slots[slot] = designation;
        return designation;
    }

    internal void Retire(int ordinal, TIdentity identity)
    {
        int slot = ordinal & (Capacity - 1);
        if (slots[slot] is { } prior && EqualityComparer<TIdentity>.Default.Equals(prior.Identity, identity))
            slots[slot] = null;
    }
}

/// <summary>
/// Reference semantics for designation-valued expressions. The environment must
/// validate lifetime, permissions and type compatibility on resolve/read/write/select.
/// This is not the integer-cell ABI and does not encode references as integers.
/// </summary>
internal sealed class EntityEvaluation<TIdentity, TValue>(
    Func<string, TIdentity> resolve,
    Func<TIdentity, EntityOperand<TIdentity, TValue>> read,
    Func<TIdentity, EntityOperand<TIdentity, TValue>, EntityOperand<TIdentity, TValue>> write,
    Func<string, TValue> literal,
    Func<bool, TValue> boolean,
    Func<TIdentity, TIdentity, bool> sameIdentity,
    Func<TValue, TValue, bool> equalValues,
    Func<TIdentity, string, TIdentity>? member = null,
    Func<TIdentity, EntityOperand<TIdentity, TValue>, TIdentity>? index = null,
    Func<string, IReadOnlyList<EntityOperand<TIdentity, TValue>>, EntityOperand<TIdentity, TValue>>? call = null,
    EntityExpressionTypes? types = null,
    Func<string, TValue, TValue>? unary = null,
    Func<string, TValue, TValue, TValue>? binary = null,
    Func<TValue, bool>? truth = null)
{
    private static TIdentity Target(EntityOperand<TIdentity, TValue> operand) =>
        operand is EntityOperand<TIdentity, TValue>.Designation target ? target.Identity
            : throw Invalid("Operation requires a designation-valued operand.");

    private static TValue Ordinary(EntityOperand<TIdentity, TValue> operand) =>
        operand is EntityOperand<TIdentity, TValue>.Value value ? value.Content
            : throw Invalid("Operation requires an ordinary value.");

    internal EntityOperand<TIdentity, TValue> Load(EntityOperand<TIdentity, TValue> operand) =>
        read(Target(operand));

    internal EntityOperand<TIdentity, TValue> Store(EntityOperand<TIdentity, TValue> target,
        EntityOperand<TIdentity, TValue> value) => write(Target(target), value);

    internal sealed record CallRequest(string Function, IReadOnlyList<EntityOperand<TIdentity, TValue>> Arguments);

    // The work stack contains data only. Captured operands are immutable
    // values/designations, never delegates, environments or continuation objects.
    internal enum WorkKind { Evaluate, Load, Member, IndexTarget, Index, Call,
        AssignmentTarget, Assign, Compare, Mutate, Unary, Not, ShortCircuit,
        Truth, BinaryLeft, Binary }

    internal readonly record struct Work(WorkKind Kind, ScalarExpressionFragment Node,
        EntityOperand<TIdentity, TValue>? Captured = null);

    /// <summary>Copyable evaluation frontier. The environment is supplied at
    /// advancement, so a prepared continuation can read/write a private bank
    /// without capturing the live execution environment.</summary>
    internal sealed class Continuation
    {
        private readonly Stack<Work> work;
        private readonly Stack<EntityOperand<TIdentity, TValue>> values;

        internal Continuation(ScalarExpressionFragment root)
        {
            work = new();
            values = new();
            work.Push(new(WorkKind.Evaluate, root));
        }

        private Continuation(string function, IReadOnlyList<EntityOperand<TIdentity, TValue>> arguments)
        {
            work = new();
            values = new();
            PendingCall = new(function, Array.AsReadOnly(arguments.ToArray()));
        }

        internal static Continuation ForCall(string function, IReadOnlyList<EntityOperand<TIdentity, TValue>> arguments) =>
            new(function, arguments);

        private Continuation(Continuation source)
        {
            work = new(source.work.Reverse());
            values = new(source.values.Reverse());
            PendingCall = source.PendingCall;
        }

        internal Continuation Fork() => new(this);
        internal CallRequest? PendingCall { get; private set; }
        internal bool Complete => work.Count == 0 && PendingCall is null;
        internal EntityOperand<TIdentity, TValue> Result =>
            Complete && values.Count == 1 ? values.Peek() : throw Invalid("Expression is not complete.");
        internal void Push(Work item) => work.Push(item);
        internal void Put(EntityOperand<TIdentity, TValue> value) => values.Push(value);
        internal EntityOperand<TIdentity, TValue> Take() => values.Pop();
        internal void Request(string function, int arity)
        {
            var arguments = new EntityOperand<TIdentity, TValue>[arity];
            for (int i = arity - 1; i >= 0; i--) arguments[i] = Take();
            PendingCall = new(function, Array.AsReadOnly(arguments));
        }

        internal int Advance(EntityEvaluation<TIdentity, TValue> environment, int quantum = int.MaxValue)
        {
            ArgumentNullException.ThrowIfNull(environment);
            if (quantum <= 0) throw new ArgumentOutOfRangeException(nameof(quantum));
            if (PendingCall is not null) throw Invalid("Expression awaits a call result.");
            int steps = 0;
            while (steps < quantum && PendingCall is null && work.TryPop(out var item))
            {
                environment.Execute(item, this);
                steps++;
            }
            return steps;
        }

        internal bool CanResumeVoid => PendingCall is not null && work.Count == 0 && values.Count == 0;

        internal void ResumeVoid()
        {
            if (!CanResumeVoid) throw Invalid("Void call cannot satisfy a pending expression operand.");
            PendingCall = null;
        }

        internal void Resume(EntityOperand<TIdentity, TValue> result)
        {
            if (PendingCall is null) throw Invalid("Expression has no pending call.");
            ArgumentNullException.ThrowIfNull(result);
            PendingCall = null;
            Put(result);
        }
    }

    internal Continuation Begin(ScalarExpressionFragment node)
    {
        _ = types?.Infer(node);
        // No effectful authority execution in a forkable evaluator until
        // it can emit a proposal for the serial coordinator. Reject before
        // resolving or evaluating any nested subject (including mutations).
        static void RequireReferenceProfile(ScalarExpressionFragment expression)
        {
            if (expression.Operator is "authority-apply" or "declassify" or "authority")
                throw Invalid("Authority execution requires a commit-mediated capability environment.");
            foreach (var child in expression.Operands) RequireReferenceProfile(child);
        }
        RequireReferenceProfile(node);
        return new(node);
    }

    internal EntityOperand<TIdentity, TValue> Evaluate(ScalarExpressionFragment node)
    {
        var continuation = Begin(node);
        while (!continuation.Complete)
        {
            continuation.Advance(this);
            if (continuation.PendingCall is { } request)
                continuation.Resume((call ?? throw Invalid("Missing callable resolver."))(
                    request.Function, request.Arguments));
        }
        return continuation.Result;
    }

    private void Schedule(ScalarExpressionFragment node, Continuation state)
    {
        void Child(int index) => state.Push(new(WorkKind.Evaluate, node.Operands[index]));
        void Next(WorkKind kind) => state.Push(new(kind, node));
        if (EntityDesignation.TryRoot(node, out string name, out bool evaluated))
        {
            var designation = new EntityOperand<TIdentity, TValue>.Designation(resolve(name));
            state.Put(evaluated ? Load(designation) : designation);
            return;
        }
        switch (node.Operator)
        {
            case "value" when node.Value is { } text && node.Operands.Length == 0:
                state.Put(new EntityOperand<TIdentity, TValue>.Value(literal(text)));
                return;
            case "evaluate" when node.Operands.Length == 1:
                Next(WorkKind.Load); Child(0); return;
            case "member" when node.Operands.Length == 1 && node.Value is not null:
                Next(WorkKind.Member); Child(0); return;
            case "index" when node.Operands.Length == 2:
                Next(WorkKind.IndexTarget); Child(0); return;
            case "call" when node.Value is not null:
                Next(WorkKind.Call);
                for (int i = node.Operands.Length - 1; i >= 0; i--) Child(i);
                return;
            case "=" when node.Operands.Length == 2:
                Next(WorkKind.AssignmentTarget); Child(0); return;
            case "==" or "!=" when node.Operands.Length == 2:
                Next(WorkKind.Compare); Child(1); Child(0); return;
            case "pre++" or "pre--" or "post++" or "post--" when node.Operands.Length == 1:
                Next(WorkKind.Mutate); Child(0); return;
            case "positive" or "negative" when node.Operands.Length == 1:
                Next(WorkKind.Unary); Child(0); return;
            case "!" when node.Operands.Length == 1:
                Next(WorkKind.Not); Child(0); return;
            case "&&" or "||" when node.Operands.Length == 2:
                Next(WorkKind.ShortCircuit); Child(0); return;
            case "+" or "-" or "*" or "/" or "%" or "^" or "&" or "|" or "<<" or "<<<" or ">>" or ">>>" or
                "<" or "<=" or ">" or ">=" when node.Operands.Length == 2:
                Next(WorkKind.BinaryLeft); Child(0); return;
            default:
                throw Invalid($"Operator '{node.Operator}' has no reference evaluation contract.");
        }
    }

    private void Execute(Work item, Continuation state)
    {
        var node = item.Node;
        void PutValue(TValue value) => state.Put(new EntityOperand<TIdentity, TValue>.Value(value));
        void Capture(WorkKind next, EntityOperand<TIdentity, TValue> operand)
        {
            state.Push(new(next, node, operand));
            state.Push(new(WorkKind.Evaluate, node.Operands[1]));
        }
        switch (item.Kind)
        {
            case WorkKind.Evaluate:
                Schedule(node, state);
                return;
            case WorkKind.Load:
                state.Put(Load(state.Take()));
                return;
            case WorkKind.Member:
                state.Put(new EntityOperand<TIdentity, TValue>.Designation(
                    (member ?? throw Invalid("Missing member resolver."))(Target(state.Take()), node.Value!)));
                return;
            case WorkKind.IndexTarget:
            case WorkKind.AssignmentTarget:
            {
                var target = state.Take();
                _ = Target(target);
                Capture(item.Kind == WorkKind.IndexTarget ? WorkKind.Index : WorkKind.Assign, target);
                return;
            }
            case WorkKind.Index:
                state.Put(new EntityOperand<TIdentity, TValue>.Designation(
                    (index ?? throw Invalid("Missing index resolver."))(Target(item.Captured!), state.Take())));
                return;
            case WorkKind.Call:
                state.Request(node.Value!, node.Operands.Length);
                return;
            case WorkKind.Assign:
                state.Put(write(Target(item.Captured!), state.Take()));
                return;
            case WorkKind.Compare:
            {
                var right = state.Take();
                var left = state.Take();
                bool same = EntityOperandContract.Compare(left.Kind, right.Kind) == EntityOperandKind.Designation
                    ? sameIdentity(Target(left), Target(right))
                    : equalValues(Ordinary(left), Ordinary(right));
                PutValue(boolean(same == (node.Operator == "==")));
                return;
            }
            case WorkKind.Mutate:
            {
                var target = Target(state.Take());
                var previous = read(target);
                var result = new EntityOperand<TIdentity, TValue>.Value(
                    (unary ?? throw Invalid("Missing unary operation."))(node.Operator, Ordinary(previous)));
                var stored = write(target, result);
                state.Put(node.Operator.StartsWith("post", StringComparison.Ordinal) ? previous : stored);
                return;
            }
            case WorkKind.Unary:
                PutValue((unary ?? throw Invalid("Missing unary operation."))(node.Operator, Ordinary(state.Take())));
                return;
            case WorkKind.Not:
                PutValue(boolean(!(truth ?? throw Invalid("Missing truth operation."))(Ordinary(state.Take()))));
                return;
            case WorkKind.ShortCircuit:
            {
                var predicate = truth ?? throw Invalid("Missing truth operation.");
                bool first = predicate(Ordinary(state.Take()));
                if (node.Operator == "&&" ? !first : first)
                    PutValue(boolean(first));
                else
                {
                    state.Push(new(WorkKind.Truth, node));
                    state.Push(new(WorkKind.Evaluate, node.Operands[1]));
                }
                return;
            }
            case WorkKind.Truth:
                PutValue(boolean((truth ?? throw Invalid("Missing truth operation."))(Ordinary(state.Take()))));
                return;
            case WorkKind.BinaryLeft:
            {
                var left = state.Take();
                _ = Ordinary(left);
                Capture(WorkKind.Binary, left);
                return;
            }
            case WorkKind.Binary:
                PutValue((binary ?? throw Invalid("Missing binary operation."))(
                    node.Operator, Ordinary(item.Captured!), Ordinary(state.Take())));
                return;
            default:
                throw Invalid("Unknown expression work item.");
        }
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
