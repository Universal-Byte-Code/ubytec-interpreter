using System.Globalization;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Interfaces;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Operations.CoreOperations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>Resolve structured source control into explicit local successors.
/// No runtime values or storage addresses participate in target resolution.</summary>
internal sealed class ManagedControlFlow
{
    internal enum Kind { Next, Branch, Jump }
    internal sealed record Edge(Kind Kind, int Target = -1,
        ScalarExpressionFragment? Predicate = null, int? LoopOwner = null);
    private sealed class Scope(int start, bool loop)
    {
        internal int Start = start;
        internal bool Loop = loop;
        internal int Region = start;
        internal int? Else;
        internal List<int> Breaks = [];
    }

    private readonly Edge[] edges;
    private readonly int[][] regions;
    internal Edge this[int pc] => edges[pc];
    internal IReadOnlyList<int> Regions(int pc) => regions[pc];
    private ManagedControlFlow(Edge[] edges, int[][] regions)
    {
        this.edges = edges;
        this.regions = regions;
    }

    internal static ManagedControlFlow Build(IOpCode[] code)
    {
        var result = Enumerable.Repeat(new Edge(Kind.Next), code.Length).ToArray();
        var scopes = new Stack<Scope>();
        var regions = new int[code.Length][];
        for (int pc = 0; pc < code.Length; pc++)
        {
            regions[pc] = [-1, .. scopes.Reverse().Select(scope => scope.Region)];
            switch (code[pc])
            {
                case IF conditional:
                    ValidateType(conditional.BlockType);
                    scopes.Push(new Scope(pc, false));
                    result[pc] = new(Kind.Branch, Predicate: Predicate(conditional.Condition));
                    break;
                case WHILE loop:
                    ValidateType(loop.BlockType);
                    if (loop.Condition is null || loop.LabelIDxs is { Length: > 0 })
                        throw Invalid("Managed WHILE requires an expression predicate and no label.");
                    scopes.Push(new Scope(pc, true));
                    result[pc] = new(Kind.Branch, Predicate: Predicate(loop.Condition));
                    break;
                case LOOP loop:
                    ValidateType(loop.BlockType);
                    scopes.Push(new Scope(pc, true));
                    break;
                case ELSE:
                    if (!scopes.TryPeek(out var branch) || branch.Loop || branch.Else is not null)
                        throw Invalid("ELSE has no unmatched IF.");
                    branch.Else = pc;
                    branch.Region = pc;
                    result[branch.Start] = result[branch.Start] with { Target = pc + 1 };
                    break;
                case END:
                    if (!scopes.TryPop(out var closed)) throw Invalid("END has no enclosing scope.");
                    if (closed.Else is int alternate)
                        result[alternate] = new(Kind.Jump, pc + 1);
                    else if (result[closed.Start].Kind == Kind.Branch)
                        result[closed.Start] = result[closed.Start] with { Target = pc + 1 };
                    if (closed.Loop)
                    {
                        result[pc] = new(Kind.Jump, closed.Start, LoopOwner: closed.Start);
                        foreach (int exit in closed.Breaks)
                            result[exit] = new(Kind.Jump, pc + 1, LoopOwner: closed.Start);
                    }
                    break;
                case BREAK or CONTINUE:
                {
                    bool continuing = code[pc] is CONTINUE;
                    int? label = continuing ? ((CONTINUE)code[pc]).LabelIDx : ((BREAK)code[pc]).LabelIDx;
                    var owner = scopes.FirstOrDefault(scope => scope.Loop);
                    if (label is not null || owner is null)
                        throw Invalid("Managed control transfer requires an unlabeled enclosing loop.");
                    if (continuing) result[pc] = new(Kind.Jump, owner.Start, LoopOwner: owner.Start);
                    else owner.Breaks.Add(pc);
                    break;
                }
                case VAR or RETURN or StackOperations.POP or StackOperations.PUSH or
                     MemoryOperations.LOAD or MemoryOperations.STORE or NOP:
                    break;
                case IOpCode op when CoreInstruction.IsStack(op.OpCode) || RuntimeCellOperand.IsScalar(op.OpCode):
                    break;
                default:
                    throw Invalid($"Instruction '{code[pc].GetType().Name}' is outside the managed reference profile.");
            }
        }
        if (scopes.Count != 0) throw Invalid("Unclosed managed control scope.");
        return new(result, regions);
    }

    private static void ValidateType(UType? type)
    {
        if (type is { } value && (value.Type != PrimitiveType.Default || value.DesignationDepth != 0 ||
            value.Modifiers != TypeModifiers.None))
            throw Invalid("Explicit scalar condition or block type is not admitted by the managed reference profile.");
    }

    // The existing condition frontend projects simple comparisons and logical
    // groups into fragments. Restore their expression semantics without
    // introducing another evaluator or changing the legacy optimized IR.
    private static ScalarExpressionFragment? Predicate(SyntaxExpression? condition) =>
        condition is null ? null : Conjoin(condition.Syntaxes);

    private static ScalarExpressionFragment Conjoin(IEnumerable<IUbytecExpressionFragment> fragments) =>
        Combine("&&", fragments.Select(Fragment));

    private static ScalarExpressionFragment Fragment(IUbytecExpressionFragment fragment) => fragment switch
    {
        ScalarExpressionFragment scalar => scalar,
        ConditionExpressionFragment { Left: { } left, Operand: { } op, Right: { } right } =>
            Node(op, Leaf(left), Leaf(right)),
        DisjunctionExpressionFragment disjunction =>
            Combine("||", disjunction.Alternatives.Select(Conjoin)),
        _ => throw Invalid("Unsupported managed predicate fragment.")
    };

    private static ScalarExpressionFragment Leaf(object value)
    {
        string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        return ScalarExpressions.Parse([new SyntaxToken(text, 1, 0, text.Length, [])]);
    }

    private static ScalarExpressionFragment Combine(string op, IEnumerable<ScalarExpressionFragment> values)
    {
        using var iterator = values.GetEnumerator();
        if (!iterator.MoveNext()) throw Invalid("Empty managed predicate.");
        var result = iterator.Current;
        while (iterator.MoveNext()) result = Node(op, result, iterator.Current);
        return result;
    }

    private static ScalarExpressionFragment Node(string op, params ScalarExpressionFragment[] values) =>
        new(op, null, values) { Tokens = [] };

    private static SyntaxException Invalid(string message) => new(0xBAD08C, message);
}
