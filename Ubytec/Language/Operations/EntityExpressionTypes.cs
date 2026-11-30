using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>
/// Pure typing for reference expressions. The environment supplies declarations,
/// not runtime values. Exact designation target types are invariant: no
/// numeric casts or implicit loads can manufacture a reference.
/// </summary>
internal sealed class EntityExpressionTypes(
    Func<string, EntityType> bindingContent,
    Func<string, EntityType>? literalType = null,
    Func<EntityType, string, EntityType>? memberContent = null,
    Func<EntityType, EntityType, EntityType>? indexContent = null,
    Func<string, EntityExpressionTypes.EntityCallableSignature>? callable = null,
    Func<EntityType.Ordinary, EntityType.Ordinary, bool>? canAssignOrdinary = null)
{
    internal sealed record EntityCallableSignature(IReadOnlyList<EntityType> Arguments, EntityType Result);

    internal static EntityType Load(EntityType operand) =>
        operand is EntityType.Designation designation ? designation.Content
            : throw Invalid("Operation requires a designation-valued operand.");

    internal EntityType Store(EntityType target, EntityType value)
    {
        EntityType content = Load(target);
        RequireAssignable(content, value);
        return content;
    }

    internal void RequireAssignable(EntityType expected, EntityType actual)
    {
        if (expected == actual) return;
        if (expected is EntityType.Ordinary left && actual is EntityType.Ordinary right &&
            canAssignOrdinary?.Invoke(left, right) == true) return;
        throw Invalid("Incompatible semantic operand types.");
    }

    internal EntityType Infer(ScalarExpressionFragment node)
    {
        if (EntityDesignation.TryRoot(node, out string name, out bool evaluated))
        {
            var type = new EntityType.Designation(bindingContent(name));
            return evaluated ? Load(type) : type;
        }
        switch (node.Operator)
        {
            case "authority-apply" or "declassify" or "authority":
                throw Invalid("Authority expressions require an admitted capability typing environment.");
            case "value" when node.Value is { } text && node.Operands.Length == 0:
                return literalType?.Invoke(text) ?? ScalarLiteralType(text);
            case "evaluate" when node.Operands.Length == 1:
                return Load(Infer(node.Operands[0]));
            case "member" when node.Operands.Length == 1 && node.Value is { } field:
                return new EntityType.Designation(
                    (memberContent ?? throw Invalid("Missing member type resolver."))(
                        Load(Infer(node.Operands[0])), field));
            case "index" when node.Operands.Length == 2:
                return new EntityType.Designation(
                    (indexContent ?? throw Invalid("Missing index type resolver."))(
                        Load(Infer(node.Operands[0])), Infer(node.Operands[1])));
            case "call" when node.Value is { } function:
            {
                var signature = (callable ?? throw Invalid("Missing callable type resolver."))(function);
                if (signature.Arguments.Count != node.Operands.Length)
                    throw Invalid("Callable argument count mismatch.");
                for (int i = 0; i < node.Operands.Length; i++)
                    RequireAssignable(signature.Arguments[i], Infer(node.Operands[i]));
                return signature.Result;
            }
            case "=" when node.Operands.Length == 2:
                return Store(Infer(node.Operands[0]), Infer(node.Operands[1]));
            case "==" or "!=" when node.Operands.Length == 2:
            {
                var left = Infer(node.Operands[0]);
                var right = Infer(node.Operands[1]);
                _ = EntityOperandContract.Compare(
                    left is EntityType.Designation ? EntityOperandKind.Designation : EntityOperandKind.Value,
                    right is EntityType.Designation ? EntityOperandKind.Designation : EntityOperandKind.Value);
                // Unlike assignment, identity equality does not require matching
                // target types. Ordinary equality must have compatible operands.
                if (left is EntityType.Ordinary l && right is EntityType.Ordinary r &&
                    l != r && canAssignOrdinary?.Invoke(l, r) != true &&
                    canAssignOrdinary?.Invoke(r, l) != true)
                    throw Invalid("Incompatible ordinary equality operand types.");
                return EntityType.Of(PrimitiveType.Bool);
            }
            case "pre++" or "pre--" or "post++" or "post--" when node.Operands.Length == 1:
                return Integer(Load(Infer(node.Operands[0])));
            case "positive" or "negative" when node.Operands.Length == 1:
                return Integer(Infer(node.Operands[0]));
            case "!" when node.Operands.Length == 1:
                _ = Truth(Infer(node.Operands[0]));
                return EntityType.Of(PrimitiveType.Bool);
            case "&&" or "||" when node.Operands.Length == 2:
                _ = Truth(Infer(node.Operands[0]));
                _ = Truth(Infer(node.Operands[1]));
                return EntityType.Of(PrimitiveType.Bool);
            case "+" or "-" or "*" or "/" or "%" or "^" or "&" or "<<" or "<<<" or ">>" or ">>>" or
                "<" or "<=" or ">" or ">=" when node.Operands.Length == 2:
            {
                var first = Integer(Infer(node.Operands[0]));
                var second = Integer(Infer(node.Operands[1]));
                RequireAssignable(first, second);
                return node.Operator is "<" or "<=" or ">" or ">="
                    ? EntityType.Of(PrimitiveType.Bool) : first;
            }
            default:
                throw Invalid($"Operator '{node.Operator}' has no reference typing contract.");
        }
    }

    private static EntityType.Ordinary Integer(EntityType type) =>
        type is EntityType.Ordinary ordinary &&
            RuntimeCellOperand.IsInteger(ordinary.Type.Type) &&
            ordinary.Type.Modifiers == TypeModifiers.None
            ? ordinary : throw Invalid("Operation requires an ordinary integer scalar.");

    private static EntityType Truth(EntityType type) =>
        type == EntityType.Of(PrimitiveType.Bool) ? type : Integer(type);

    internal static EntityType ScalarLiteralType(string text)
    {
        long cell = ScalarLiterals.Cell(text);
        return EntityType.Of(ScalarLiterals.IsBoolean(text) ? PrimitiveType.Bool :
            ScalarLiterals.IsCharacter(text) ? PrimitiveType.Char16 :
            ScalarLiterals.ExplicitIntegerType(text) ??
                (cell < 0 && !text.StartsWith('-') ? PrimitiveType.UInt64 : PrimitiveType.Int64));
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
