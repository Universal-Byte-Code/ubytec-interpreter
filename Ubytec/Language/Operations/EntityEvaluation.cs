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
    EntityExpressionTypes? types = null)
{
    private static TIdentity Target(EntityOperand<TIdentity, TValue> operand) =>
        operand is EntityOperand<TIdentity, TValue>.Designation target ? target.Identity
            : throw Invalid("Operation requires a designation-valued operand.");

    internal EntityOperand<TIdentity, TValue> Load(EntityOperand<TIdentity, TValue> operand) =>
        read(Target(operand));

    internal EntityOperand<TIdentity, TValue> Store(EntityOperand<TIdentity, TValue> target,
        EntityOperand<TIdentity, TValue> value) => write(Target(target), value);

    internal EntityOperand<TIdentity, TValue> Evaluate(ScalarExpressionFragment node)
    {
        // Type resolution is pure and completes before any runtime effects.
        _ = types?.Infer(node);
        return EvaluateCore(node);
    }

    private EntityOperand<TIdentity, TValue> EvaluateCore(ScalarExpressionFragment node)
    {
        // Old source-fragment leaf format is supported only as a projection.
        if (EntityDesignation.TryRoot(node, out string name, out bool evaluated))
        {
            var designation = new EntityOperand<TIdentity, TValue>.Designation(resolve(name));
            return evaluated ? Load(designation) : designation;
        }
        switch (node.Operator)
        {
            case "value" when node.Value is { } text && node.Operands.Length == 0:
                return new EntityOperand<TIdentity, TValue>.Value(literal(text));
            case "evaluate" when node.Operands.Length == 1:
                return Load(EvaluateCore(node.Operands[0]));
            case "member" when node.Operands.Length == 1 && node.Value is { } field:
                return new EntityOperand<TIdentity, TValue>.Designation(
                    (member ?? throw Invalid("Missing member resolver."))(Target(EvaluateCore(node.Operands[0])), field));
            case "index" when node.Operands.Length == 2:
                return new EntityOperand<TIdentity, TValue>.Designation(
                    (index ?? throw Invalid("Missing index resolver."))(Target(EvaluateCore(node.Operands[0])),
                        EvaluateCore(node.Operands[1])));
            case "call" when node.Value is { } function:
                return (call ?? throw Invalid("Missing callable resolver."))(function,
                    node.Operands.Select(EvaluateCore).ToArray());
            case "=" when node.Operands.Length == 2:
            {
                // Prepare the designation once before evaluating the right side.
                var target = Target(EvaluateCore(node.Operands[0]));
                return write(target, EvaluateCore(node.Operands[1]));
            }
            case "==" or "!=" when node.Operands.Length == 2:
            {
                var left = EvaluateCore(node.Operands[0]);
                var right = EvaluateCore(node.Operands[1]);
                bool same = EntityOperandContract.Compare(left.Kind, right.Kind) == EntityOperandKind.Designation
                    ? sameIdentity(Target(left), Target(right))
                    : equalValues(((EntityOperand<TIdentity, TValue>.Value)left).Content,
                        ((EntityOperand<TIdentity, TValue>.Value)right).Content);
                return new EntityOperand<TIdentity, TValue>.Value(boolean(same == (node.Operator == "==")));
            }
            default:
                throw Invalid($"Operator '{node.Operator}' has no reference evaluation contract.");
        }
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
