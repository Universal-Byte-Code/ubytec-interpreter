using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Ubytec.Language.Operations.Interfaces;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Interfaces;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Tools.Optimization;

[Flags]
internal enum ValueEffects
{
    None = 0, Stack = 1, ReadFrame = 2, WriteFrame = 4, ReadRaw = 8,
    WriteRaw = 16, Call = 32, Control = 64, Unknown = 128
}

/// <summary>Source-level effects retained before register selection and NASM lowering.</summary>
internal sealed record ValueInstruction(IOpCode Opcode, ValueEffects Effects,
    string[] Reads, string[] Writes, int LoopDepth, string[] Clobbers, int? AccessWidth);

/// <summary>A conservative structured-function effect IR; not an SSA or memory-alias solver.</summary>
internal sealed class FunctionValueIR
{
    internal List<ValueInstruction> Instructions { get; } = [];

    internal static FunctionValueIR Lower(SyntaxSentence definition)
    {
        var ir = new FunctionValueIR();
        void Visit(SyntaxNode node, int depth)
        {
            if (node.Entity is IOpCode op)
            {
                if (op is WHILE or LOOP) depth++;
                string[] reads = op switch
                {
                    MemoryOperations.LOAD { VariableName: { } name } => [name],
                    WHILE { Condition: { } condition } => ConditionReads(condition),
                    IF { Condition: { } condition } => ConditionReads(condition),
                    _ => []
                };
                string[] writes = op switch
                {
                    MemoryOperations.STORE { VariableName: { } name } => [name],
                    VAR variable => [variable.Variable.Name],
                    _ => []
                };
                ValueEffects effects = op switch
                {
                    MemoryOperations.LOAD { VariableName: null } => ValueEffects.Stack | ValueEffects.ReadRaw,
                    MemoryOperations.LOAD => ValueEffects.Stack | ValueEffects.ReadFrame,
                    MemoryOperations.STORE { VariableName: null } => ValueEffects.Stack | ValueEffects.WriteRaw,
                    MemoryOperations.STORE or VAR => ValueEffects.WriteFrame | ValueEffects.Stack,
                    FunctionOperations.CALL or FunctionOperations.CALLI => ValueEffects.Call,
                    FunctionOperations.FNADDR => ValueEffects.Stack,
                    WHILE or LOOP or IF or ELSE or BLOCK or END or BREAK or CONTINUE or RETURN or TRAP => ValueEffects.Control,
                    CLEAR or NULL or DEFAULT => ValueEffects.Stack,
                    _ => op.GetType().DeclaringType == typeof(StackOperations) ||
                        op.GetType().DeclaringType == typeof(ArithmeticOperations) ||
                        op.GetType().DeclaringType == typeof(BitwiseOperations) ||
                        op.GetType().DeclaringType == typeof(ComparisonOperations) ||
                        op.GetType().DeclaringType == typeof(ExtendedStackOperations)
                            ? ValueEffects.Stack : ValueEffects.Unknown
                };
                if (reads.Length != 0) effects |= ValueEffects.ReadFrame;
                string[] clobbers = op switch
                {
                    StackOperations.TwoSWAP => ["r8"],
                    StackOperations.TwoROT => ["r8", "r9", "r10"],
                    _ => []
                };
                ir.Instructions.Add(new(op, effects, reads, writes, depth, clobbers, RawWidth(op)));
            }
            foreach (var child in node.Children ?? []) Visit(child, depth);
        }
        void Sentence(SyntaxSentence sentence)
        {
            foreach (var node in sentence.Nodes.Reverse()) Visit(node, 0);
            foreach (var child in sentence.Sentences) Sentence(child);
        }
        Sentence(definition);
        return ir;
    }

    // Unknown target writes may alias any frame cell. A returning call also destroys
    // all volatile register copies. Raw reads observe write-through memory but do not
    // invalidate it. These boundaries are classified in the IR, before NASM emission.
    internal static bool InvalidatesFrameCopies(IOpCode op) => op is
        MemoryOperations.STORE { VariableName: null } or FunctionOperations.CALL or FunctionOperations.CALLI;

    private static int? RawWidth(IOpCode op)
    {
        Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType? type = op switch
        {
            MemoryOperations.LOAD { VariableName: null, AccessType: var t } => t ?? Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            MemoryOperations.STORE { VariableName: null, AccessType: var t } => t ?? Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            _ => null
        };
        return type switch
        {
            null => null,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Bool or Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte or
                Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.SByte or Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Char8 => 1,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int16 or Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt16 or
                Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Char16 => 2,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int32 or Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt32 => 4,
            _ => 8
        };
    }

    private static IEnumerable<string> ConditionReferences(IEnumerable<IUbytecExpressionFragment> fragments)
    {
        foreach (var fragment in fragments)
        {
            if (fragment is ConditionExpressionFragment condition)
            {
                foreach (var operand in new[] { condition.Left, condition.Right })
                {
                    string text = Convert.ToString(operand, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                    if (text.StartsWith('@')) yield return FunctionCode.Identifier(text);
                }
            }
            else if (fragment is ScalarExpressionFragment scalar)
                foreach (string name in ScalarExpressions.References(scalar)) yield return name;
            else if (fragment is DisjunctionExpressionFragment disjunction)
                foreach (var alternative in disjunction.Alternatives)
                    foreach (var nested in ConditionReferences(alternative))
                        yield return nested;
        }
    }

    private static string[] ConditionReads(SyntaxExpression expression) => ConditionReferences(expression.Syntaxes).ToArray();
}
