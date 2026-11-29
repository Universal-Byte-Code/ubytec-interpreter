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
    internal sealed record Value(TValue Content) : EntityOperand<TIdentity, TValue>;
    internal EntityOperandKind Kind => this is Designation
        ? EntityOperandKind.Designation : EntityOperandKind.Value;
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

    /// <summary>Explicit expression continuation. No host call stack is retained
    /// while an invocation is pending. Resume supplies exactly one result.</summary>
    internal sealed class Continuation
    {
        private readonly Stack<Action> work = new();
        private readonly Stack<EntityOperand<TIdentity, TValue>> values = new();
        internal CallRequest? PendingCall { get; private set; }
        internal bool Complete => work.Count == 0 && PendingCall is null;
        internal EntityOperand<TIdentity, TValue> Result =>
            Complete && values.Count == 1 ? values.Peek() : throw Invalid("Expression is not complete.");
        internal void Push(Action action) => work.Push(action);
        internal void Put(EntityOperand<TIdentity, TValue> value) => values.Push(value);
        internal EntityOperand<TIdentity, TValue> Take() => values.Pop();
        internal void Request(string function, int arity)
        {
            var arguments = new EntityOperand<TIdentity, TValue>[arity];
            for (int i = arity - 1; i >= 0; i--) arguments[i] = Take();
            PendingCall = new(function, Array.AsReadOnly(arguments));
        }
        internal int Advance(int quantum = int.MaxValue)
        {
            if (quantum <= 0) throw new ArgumentOutOfRangeException(nameof(quantum));
            if (PendingCall is not null) throw Invalid("Expression awaits a call result.");
            int steps = 0;
            while (steps < quantum && PendingCall is null && work.TryPop(out var action))
            {
                action();
                steps++;
            }
            return steps;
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
        var continuation = new Continuation();
        continuation.Push(() => Schedule(node, continuation));
        return continuation;
    }

    // Synchronous adapter for clients that do not require resumable calls.
    internal EntityOperand<TIdentity, TValue> Evaluate(ScalarExpressionFragment node)
    {
        var continuation = Begin(node);
        while (!continuation.Complete)
        {
            continuation.Advance();
            if (continuation.PendingCall is { } request)
                continuation.Resume((call ?? throw Invalid("Missing callable resolver."))(
                    request.Function, request.Arguments));
        }
        return continuation.Result;
    }

    private void Schedule(ScalarExpressionFragment node, Continuation state)
    {
        void Child(int index) => state.Push(() => Schedule(node.Operands[index], state));
        void PutValue(TValue value) => state.Put(new EntityOperand<TIdentity, TValue>.Value(value));
        if (EntityDesignation.TryRoot(node, out string name, out bool evaluated))
        {
            var designation = new EntityOperand<TIdentity, TValue>.Designation(resolve(name));
            state.Put(evaluated ? Load(designation) : designation);
            return;
        }
        switch (node.Operator)
        {
            case "value" when node.Value is { } text && node.Operands.Length == 0:
                PutValue(literal(text));
                return;
            case "evaluate" when node.Operands.Length == 1:
                state.Push(() => state.Put(Load(state.Take())));
                Child(0);
                return;
            case "member" when node.Operands.Length == 1 && node.Value is { } field:
                state.Push(() => state.Put(new EntityOperand<TIdentity, TValue>.Designation(
                    (member ?? throw Invalid("Missing member resolver."))(Target(state.Take()), field))));
                Child(0);
                return;
            case "index" when node.Operands.Length == 2:
                state.Push(() =>
                {
                    var target = Target(state.Take());
                    state.Push(() => state.Put(new EntityOperand<TIdentity, TValue>.Designation(
                        (index ?? throw Invalid("Missing index resolver."))(target, state.Take()))));
                    Child(1);
                });
                Child(0);
                return;
            case "call" when node.Value is { } function:
                state.Push(() => state.Request(function, node.Operands.Length));
                for (int i = node.Operands.Length - 1; i >= 0; i--) Child(i);
                return;
            case "=" when node.Operands.Length == 2:
                state.Push(() =>
                {
                    var target = Target(state.Take());
                    state.Push(() => state.Put(write(target, state.Take())));
                    Child(1);
                });
                Child(0);
                return;
            case "==" or "!=" when node.Operands.Length == 2:
                state.Push(() =>
                {
                    var right = state.Take();
                    var left = state.Take();
                    bool same = EntityOperandContract.Compare(left.Kind, right.Kind) == EntityOperandKind.Designation
                        ? sameIdentity(Target(left), Target(right))
                        : equalValues(Ordinary(left), Ordinary(right));
                    PutValue(boolean(same == (node.Operator == "==")));
                });
                Child(1);
                Child(0);
                return;
            case "pre++" or "pre--" or "post++" or "post--" when node.Operands.Length == 1:
                state.Push(() =>
                {
                    var target = Target(state.Take());
                    var previous = read(target);
                    var result = new EntityOperand<TIdentity, TValue>.Value(
                        (unary ?? throw Invalid("Missing unary operation."))(node.Operator, Ordinary(previous)));
                    var stored = write(target, result);
                    state.Put(node.Operator.StartsWith("post", StringComparison.Ordinal) ? previous : stored);
                });
                Child(0);
                return;
            case "positive" or "negative" when node.Operands.Length == 1:
                state.Push(() => PutValue((unary ?? throw Invalid("Missing unary operation."))(
                    node.Operator, Ordinary(state.Take()))));
                Child(0);
                return;
            case "!" when node.Operands.Length == 1:
                state.Push(() => PutValue(boolean(
                    !(truth ?? throw Invalid("Missing truth operation."))(Ordinary(state.Take())))));
                Child(0);
                return;
            case "&&" or "||" when node.Operands.Length == 2:
                state.Push(() =>
                {
                    var predicate = truth ?? throw Invalid("Missing truth operation.");
                    bool first = predicate(Ordinary(state.Take()));
                    if (node.Operator == "&&" ? !first : first)
                        PutValue(boolean(first));
                    else
                    {
                        state.Push(() => PutValue(boolean(predicate(Ordinary(state.Take())))));
                        Child(1);
                    }
                });
                Child(0);
                return;
            case "+" or "-" or "*" or "/" or "%" or "^" or "&" or "<<" or "<<<" or ">>" or ">>>" or
                "<" or "<=" or ">" or ">=" when node.Operands.Length == 2:
                state.Push(() =>
                {
                    var left = Ordinary(state.Take());
                    state.Push(() => PutValue((binary ?? throw Invalid("Missing binary operation."))(
                        node.Operator, left, Ordinary(state.Take()))));
                    Child(1);
                });
                Child(0);
                return;
            default:
                throw Invalid($"Operator '{node.Operator}' has no reference evaluation contract.");
        }
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
