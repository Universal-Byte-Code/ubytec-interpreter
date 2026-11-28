using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>
/// Resolves inline access paths without evaluating them. The storage provider
/// supplies an authorized, live root region of the declared layout and an
/// emitter that pushes its base address. The region must remain valid for the
/// entire expression and its address range must not wrap.
/// </summary>
internal sealed class StaticPlaceResolver(
    Func<string, StaticPlaceResolver.Root> resolveRoot,
    Action<ulong> push, Action<byte> emit,
    Action<PrimitiveType> load, Action<PrimitiveType> store)
{
    internal sealed record Root(StaticStorageLayout Layout, Action Address, bool ReadOnly = false);
    private sealed record Path(StaticStorageLayout Layout, Action Address, bool ReadOnly);
    private const TypeModifiers Mutability = TypeModifiers.Const | TypeModifiers.ReadOnly;

    internal ScalarPlace Resolve(ScalarExpressionFragment node, Action<ScalarExpressionFragment> evaluate)
    {
        var path = Walk(node, evaluate);
        var primitive = path.Layout.Type.Type;
        var type = new UType(primitive, path.ReadOnly ? TypeModifiers.ReadOnly : TypeModifiers.None);
        if (path.Layout.Element is not null || path.Layout.Members.Count != 0 || !FunctionCode.IsCellType(type))
            throw Invalid("Access path must end at an executable scalar cell.");
        return ScalarPlace.Address(type, path.Address, () => load(primitive), () =>
        {
            if (path.ReadOnly) throw Invalid("Cannot write through a readonly access path.");
            store(primitive);
        }, emit);
    }

    private Path Walk(ScalarExpressionFragment node, Action<ScalarExpressionFragment> evaluate)
    {
        if (EntityDesignation.TryRoot(node, out string name, out _))
        {
            var root = resolveRoot(name);
            if (root.Layout.Size > long.MaxValue)
                throw Invalid("Inline region exceeds the supported signed address extent.");
            return new(root.Layout, root.Address, root.ReadOnly || IsReadOnly(root.Layout));
        }
        if (node.Operator == "member" && node.Operands.Length == 1 && node.Value is { } member)
        {
            var parent = Walk(node.Operands[0], evaluate);
            var field = parent.Layout.Field(member);
            return new(field.Layout, () =>
            {
                parent.Address();
                if (field.Offset != 0)
                {
                    push(field.Offset);
                    emit(ArithmeticOperations.ADD.OP);
                }
            }, parent.ReadOnly || IsReadOnly(field.Layout));
        }
        if (node.Operator == "index" && node.Operands.Length == 2)
        {
            var parent = Walk(node.Operands[0], evaluate);
            if (parent.Layout.Element is not { } element || parent.Layout.Length is not { } length)
                throw Invalid("Indexing requires a fixed inline array.");
            ulong stride = parent.Layout.ElementStride;
            return new(element, () =>
            {
                parent.Address();
                EmitCheckedIndex(node.Operands[1], length, evaluate, push, emit);
                if (stride != 1)
                {
                    push(stride);
                    emit(ArithmeticOperations.MUL.OP);
                }
                emit(ArithmeticOperations.ADD.OP);
            }, parent.ReadOnly || IsReadOnly(element));
        }
        throw Invalid("Access path requires a named inline storage root.");
    }

    // Shared selector validation for physical access and logical identity.
    internal static void EmitCheckedIndex(ScalarExpressionFragment index, ulong length,
        Action<ScalarExpressionFragment> evaluate, Action<ulong> push, Action<byte> emit)
    {
        if (length == 0 || length > long.MaxValue)
            throw Invalid("Index extent exceeds the supported range.");
        evaluate(index);
        emit(StackOperations.DUP.OP);
        push(length);
        emit(ComparisonOperations.UGE.OP);
        emit(IF.OP);
        emit(TRAP.OP);
        emit(ELSE.OP);
        emit(END.OP);
    }

    private static bool IsReadOnly(StaticStorageLayout layout) => (layout.Type.Modifiers & Mutability) != 0;
    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
