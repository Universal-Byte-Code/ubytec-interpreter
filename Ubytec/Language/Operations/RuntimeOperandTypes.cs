using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>Representation-independent, pure operand typing transitions.
/// A type is never a runtime identity or a permission. Source admission
/// and future typed portable verification supply their own error boundary.
/// </summary>
internal static class RuntimeOperandTypes
{
    internal static EntityType Designate(EntityType content, EntityDomain? domain = null) =>
        new EntityType.Designation(content, domain);

    // Within a context, identity comparison is meaningful only in the same
    // resolution domain. Content types need not coincide. At a context
    // boundary the domain binder must first be instantiated compatibly.
    internal static void RequireIdentityComparable(EntityType first, EntityType second)
    {
        if (first is not EntityType.Designation left || second is not EntityType.Designation right ||
            left.Domain != right.Domain)
            throw new InvalidDataException("Identity comparison requires a common designation domain.");
    }

    internal static EntityType Evaluate(EntityType operand) =>
        operand is EntityType.Designation designation ? designation.Content
            : throw new InvalidDataException("Operation requires a designation-valued operand.");

    internal static void RequireAssignable(EntityType expected, EntityType actual,
        Func<EntityType.Ordinary, EntityType.Ordinary, bool>? ordinaryConversion = null)
    {
        if (expected == actual) return;
        if (expected is EntityType.Ordinary left && actual is EntityType.Ordinary right &&
            ordinaryConversion?.Invoke(left, right) == true) return;
        throw new InvalidDataException("Incompatible semantic operand types.");
    }

    internal static void RequireIndex(EntityType type)
    {
        if (type is not EntityType.Ordinary ordinary || ordinary.Type.Modifiers != TypeModifiers.None ||
            !RuntimeCellOperand.IsInteger(ordinary.Type.Type))
            throw new InvalidDataException("Array index requires an ordinary integer.");
    }

    internal static void RequirePredicate(EntityType type)
    {
        if (type is not EntityType.Ordinary ordinary ||
            ordinary.Type.Modifiers != TypeModifiers.None ||
            !(ordinary.Type.Type == PrimitiveType.Bool || RuntimeCellOperand.IsInteger(ordinary.Type.Type)))
            throw new InvalidDataException("Predicate requires an ordinary boolean or integer.");
    }

    internal static PrimitiveType ScalarResult(byte opcode, EntityType left, EntityType right)
    {
        if (left is not EntityType.Ordinary l || right is not EntityType.Ordinary r ||
            l.Type.Modifiers != TypeModifiers.None || r.Type.Modifiers != TypeModifiers.None)
            throw new InvalidDataException("Scalar opcode requires compatible ordinary operands.");
        return ScalarResult(opcode, l.Type.Type, r.Type.Type);
    }

    // Already materialized scalar cells have no designation or shape
    // modifiers. Share the same primitive rule with the semantic verifier.
    internal static PrimitiveType ScalarResult(byte opcode, PrimitiveType left, PrimitiveType right)
    {
        if (!RuntimeCellOperand.IsScalar(opcode) || left != right ||
            (!RuntimeCellOperand.IsInteger(left) && !(left == PrimitiveType.Bool && opcode is 0x40 or 0x41)))
            throw new InvalidDataException("Scalar opcode requires compatible ordinary operands.");
        return opcode is >= 0x40 and <= 0x49 ? PrimitiveType.Bool : left;
    }

    // Bottom-to-top stack types. An invalid operation cannot consume even
    // part of the input state. No reference identity is represented as bits.
    internal static void ApplyScalar(List<EntityType> stack, byte opcode, int floor = 0)
    {
        int arity = RuntimeCellOperand.IsUnary(opcode) ? 1 : 2;
        RequireDepth(stack, floor, arity);
        var result = EntityType.Of(ScalarResult(opcode, stack[stack.Count - arity], stack[^1]));
        stack.RemoveRange(stack.Count - arity, arity);
        stack.Add(result);
    }

    internal static void ApplyStack(List<EntityType> stack, byte opcode, int index = 0,
        int floor = 0, int limit = int.MaxValue)
    {
        RequireDepth(stack, floor, 0);
        if (!CoreInstruction.IsStack(opcode) || floor != 0 && opcode == 0x0D)
            throw new InvalidDataException("Invalid stack operation or protected BLOCK prefix.");
        var suffix = stack.GetRange(floor, stack.Count - floor);
        try { new CoreInstruction(CoreInstructionKind.Stack, index, opcode).Apply(suffix, 0, limit - floor); }
        catch (InvalidOperationException error) { throw new InvalidDataException(error.Message, error); }
        stack.RemoveRange(floor, stack.Count - floor);
        stack.AddRange(suffix);
    }

    internal static void RequireJoin(IReadOnlyList<EntityType> expected, IReadOnlyList<EntityType> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw new InvalidDataException("Control-flow join has incompatible evaluation stack types.");
    }

    private static void RequireDepth(List<EntityType> stack, int floor, int arity)
    {
        if (floor < 0 || floor > stack.Count || stack.Count - floor < arity)
            throw new InvalidDataException("Evaluation stack underflow or protected BLOCK prefix.");
    }
}
