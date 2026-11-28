using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Operations;

/// <summary>
/// Equality for owned roots of one activation and their inline composition
/// trees. Preorder ordinals distinguish ancestors from descendants even when
/// their physical addresses coincide. They are local lowering artifacts, not
/// serialized identities, addresses, or transferable references.
/// </summary>
internal static class StaticDesignationIdentity
{
    private sealed record Selection(StaticStorageLayout? Layout, Action EmitOrdinal);

    internal static void Emit(EntityDesignation left, EntityDesignation right, bool equality,
        Func<string, StaticStorageLayout?> rootLayout, Action<ScalarExpressionFragment> evaluate,
        Action<ulong> push, Action<byte> emit)
    {
        var l = Resolve(left.Path);
        var r = Resolve(right.Path);
        bool sameRoot = StringComparer.Ordinal.Equals(left.RootName, right.RootName);
        if (left.Path.Operator == "symbol" && right.Path.Operator == "symbol")
        {
            push(sameRoot == equality ? 1UL : 0UL);
            return;
        }
        l.EmitOrdinal();
        r.EmitOrdinal();
        if (sameRoot)
            emit(equality ? ComparisonOperations.EQ.OP : ComparisonOperations.NEQ.OP);
        else
        {
            // Preserve both selections' effects and validation even when
            // distinct owned roots establish the result statically.
            emit(StackOperations.POP.OP);
            emit(StackOperations.POP.OP);
            push(equality ? 0UL : 1UL);
        }

        Selection Resolve(ScalarExpressionFragment node)
        {
            if (EntityDesignation.TryRoot(node, out string name, out _))
            {
                var layout = rootLayout(name);
                if (layout is not null) _ = NodeCount(layout);
                return new(layout, () => push(0));
            }
            var parent = Resolve(node.Operands[0]);
            var shape = parent.Layout ?? throw Invalid("Component identity requires a resolved inline composition.");
            if (node.Operator == "member" && node.Value is { } nameOfMember)
            {
                var field = shape.Field(nameOfMember);
                ulong delta = 1;
                foreach (var member in shape.Members)
                {
                    if (ReferenceEquals(member, field)) break;
                    delta = checked(delta + NodeCount(member.Layout));
                }
                return new(field.Layout, () =>
                {
                    parent.EmitOrdinal();
                    push(delta);
                    emit(ArithmeticOperations.ADD.OP);
                });
            }
            if (node.Operator == "index" && shape.Element is { } element && shape.Length is { } length)
            {
                ulong stride = NodeCount(element);
                return new(element, () =>
                {
                    parent.EmitOrdinal();
                    StaticPlaceResolver.EmitCheckedIndex(node.Operands[1], length, evaluate, push, emit);
                    if (stride != 1)
                    {
                        push(stride);
                        emit(ArithmeticOperations.MUL.OP);
                    }
                    push(1);
                    emit(ArithmeticOperations.ADD.OP);
                    emit(ArithmeticOperations.ADD.OP);
                });
            }
            throw Invalid("Invalid component identity selector.");
        }
    }

    private static ulong NodeCount(StaticStorageLayout layout)
    {
        if (layout.Element is { } element && layout.Length is { } length)
            return checked(1 + length * NodeCount(element));
        ulong count = 1;
        foreach (var member in layout.Members)
            count = checked(count + NodeCount(member.Layout));
        return count;
    }

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
