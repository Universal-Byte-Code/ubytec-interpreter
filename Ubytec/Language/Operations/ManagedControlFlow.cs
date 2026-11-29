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
    internal enum Kind { Next, Branch, Jump, Select }
    internal sealed record Edge(Kind Kind, int Target = -1,
        ScalarExpressionFragment? Predicate = null, int? LoopOwner = null, RuntimeSelection? Selection = null);
    private sealed class Scope(int start, byte opcode)
    {
        internal int Start = start;
        internal byte Opcode = opcode;
        internal bool Loop => Opcode is LOOP.OP or WHILE.OP;
        internal int Region = start;
        internal int? Else;
        internal int? Default;
        internal List<int> Breaks = [];
        internal List<int> BranchEnds = [];
        internal List<(ulong Cell, int Target)> Cases = [];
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
            if (scopes.TryPeek(out var direct) && direct.Opcode == SWITCH.OP &&
                direct.Default is null && code[pc] is not (BRANCH or DEFAULT or END))
                throw Invalid("SWITCH requires BRANCH or DEFAULT before executable statements.");
            switch (code[pc])
            {
                case IF conditional:
                    ValidateType(conditional.BlockType);
                    scopes.Push(new Scope(pc, IF.OP));
                    result[pc] = new(Kind.Branch, Predicate: Predicate(conditional.Condition));
                    break;
                case WHILE loop:
                    ValidateType(loop.BlockType);
                    if (loop.LabelIDxs is { Length: > 0 })
                        throw Invalid("Managed WHILE does not yet admit labeled transfers.");
                    scopes.Push(new Scope(pc, WHILE.OP));
                    result[pc] = new(Kind.Branch, Predicate: Predicate(loop.Condition));
                    break;
                case LOOP loop:
                    ValidateType(loop.BlockType);
                    scopes.Push(new Scope(pc, LOOP.OP));
                    break;
                case SWITCH selection:
                    ValidateType(selection.BlockType);
                    if (selection.TableIDx is not null) throw Invalid("Labeled SWITCH is not yet admitted.");
                    scopes.Push(new Scope(pc, SWITCH.OP));
                    result[pc] = new(Kind.Select, Predicate: selection.Expression);
                    break;
                case BRANCH candidate:
                {
                    ValidateType(candidate.BlockType);
                    if (candidate.LabelIDx is not null || !scopes.TryPeek(out var parent) ||
                        parent.Opcode != SWITCH.OP || parent.Default is not null)
                        throw Invalid("BRANCH requires a directly enclosing SWITCH before DEFAULT.");
                    parent.Cases.Add((unchecked((ulong)FunctionCode.InitialValue(new(PrimitiveType.Int64), candidate.CaseValue)), pc + 1));
                    scopes.Push(new Scope(pc, BRANCH.OP));
                    break;
                }
                case DEFAULT when scopes.TryPeek(out var selectionScope) && selectionScope.Opcode == SWITCH.OP:
                    if (selectionScope.Default is not null) throw Invalid("Duplicate SWITCH DEFAULT.");
                    selectionScope.Default = pc + 1;
                    selectionScope.Region = pc;
                    break;
                case DEFAULT:
                    break;
                case ELSE:
                    if (!scopes.TryPeek(out var branch) || branch.Opcode != IF.OP || branch.Else is not null)
                        throw Invalid("ELSE has no unmatched IF.");
                    branch.Else = pc;
                    branch.Region = pc;
                    result[branch.Start] = result[branch.Start] with { Target = pc + 1 };
                    break;
                case END:
                    if (!scopes.TryPop(out var closed)) throw Invalid("END has no enclosing scope.");
                    if (closed.Opcode == BRANCH.OP)
                    {
                        scopes.Peek().BranchEnds.Add(pc);
                        break;
                    }
                    if (closed.Opcode == SWITCH.OP)
                    {
                        int fallback = closed.Default ?? pc + 1;
                        result[closed.Start] = result[closed.Start] with
                        {
                            Target = fallback,
                            Selection = new(fallback, Array.AsReadOnly(closed.Cases.ToArray()))
                        };
                        foreach (int exit in closed.BranchEnds)
                            result[exit] = new(Kind.Jump, pc + 1);
                        foreach (int exit in closed.Breaks)
                            result[exit] = new(Kind.Jump, pc + 1, LoopOwner: closed.Start);
                        break;
                    }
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
                    var owner = scopes.FirstOrDefault(scope => scope.Loop || !continuing && scope.Opcode == SWITCH.OP);
                    if (label is not null || owner is null)
                        throw Invalid("Managed control transfer requires an eligible unlabeled enclosing scope.");
                    if (continuing) result[pc] = new(Kind.Jump, owner.Start, LoopOwner: owner.Start);
                    else owner.Breaks.Add(pc);
                    break;
                }
                case VAR or RETURN or StackOperations.POP or StackOperations.PUSH or
                     MemoryOperations.LOAD or MemoryOperations.STORE or NOP or TRAP:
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
