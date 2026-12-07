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
    Func<EntityType.Ordinary, EntityType.Ordinary, bool>? canAssignOrdinary = null,
    Func<string, EntityAuthoritySignature>? authority = null,
    Func<ScalarExpressionFragment, EntityType.Designation?>? qualifiedDesignation = null,
    Func<ScalarExpressionFragment, Func<ScalarExpressionFragment, EntityType>, EntityType?>? special = null)
{
    internal sealed record EntityCallableSignature(IReadOnlyList<EntityType> Arguments, EntityType Result);

    // Resolve a declared capability slot, not a runtime token. This is a
    // pure typing operation and cannot consume or exercise any authority.
    internal EntityAuthorityUse ResolveAuthority(ScalarExpressionFragment node)
    {
        if (node.Operator is not ("authority-apply" or "declassify") ||
            node.Operands.Length != 2 ||
            node.Operands[1] is not { Operator: "authority", Value: { } name, Operands.Length: 0 })
            throw Invalid("Invalid authority application.");
        var signature = (authority ?? throw Invalid("Missing admitted capability typing environment."))(name)
            ?? throw Invalid("Unknown authority.");
        if (node.Operator == "declassify" && signature.Operation != EntityAuthorityOperation.Release)
            throw Invalid("DECLASSIFY requires a release capability.");

        var subject = node.Operands[0];
        // A read capability must mediate the load itself, not inspect an
        // already evaluated value. Keep the designation until authorization.
        if (signature.Operation == EntityAuthorityOperation.Read)
        {
            if (subject.Operator != "evaluate" || subject.Operands.Length != 1)
                throw Invalid("Read authority requires an explicit evaluation of a designation.");
            subject = subject.Operands[0];
        }
        // Authority signatures are invariant even if ordinary arithmetic
        // assignment admits conversions.
        if (Infer(subject) != signature.Subject)
            throw Invalid("Authority subject type mismatch.");
        return new(signature, subject);
    }

    internal static EntityType Load(EntityType operand)
    {
        try { return RuntimeOperandTypes.Evaluate(operand); }
        catch (InvalidDataException error) { throw Invalid(error.Message); }
    }

    internal EntityType Store(EntityType target, EntityType value)
    {
        EntityType content = Load(target);
        RequireAssignable(content, value);
        return content;
    }

    internal void RequireAssignable(EntityType expected, EntityType actual)
    {
        try { RuntimeOperandTypes.RequireAssignable(expected, actual, canAssignOrdinary); }
        catch (InvalidDataException error) { throw Invalid(error.Message); }
    }

    internal EntityType Infer(ScalarExpressionFragment node)
    {
        if (EntityDesignation.TryRoot(node, out string name, out bool evaluated))
        {
            var type = RuntimeOperandTypes.Designate(bindingContent(name));
            return evaluated ? Load(type) : type;
        }
        // A declared namespace can directly designate an individual.
        // This is distinct from selecting a member of an evaluated value.
        if (qualifiedDesignation?.Invoke(node) is { } qualified) return qualified;
        if (special?.Invoke(node, Infer) is { } intrinsic) return intrinsic;
        switch (node.Operator)
        {
            case "authority-apply" or "declassify":
                return ResolveAuthority(node).Signature.Result;
            case "authority":
                throw Invalid("A capability is not an ordinary value or designation.");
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
                if (left is EntityType.Designation && right is EntityType.Designation)
                {
                    try { RuntimeOperandTypes.RequireIdentityComparable(left, right); }
                    catch (InvalidDataException error) { throw Invalid(error.Message); }
                }
                // Unlike assignment, identity equality does not require matching
                // target types, but requires the same individuation domain.
                // Ordinary equality must have compatible operands.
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
            case "+" or "-" or "*" or "/" or "%" or "^" or "&" or "|" or "<<" or "<<<" or ">>" or ">>>" or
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
