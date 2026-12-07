using System.Text.RegularExpressions;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.Model;

namespace Ubytec.Language.Operations;

/// <summary>
/// Logical selection of an entity, independent of its address and value.
/// Existing serialized @-leaves remain readable; the normalized path contains
/// only symbol/member/index designations, not an implicit load. Index operands
/// remain expressions and are evaluated when resolving the selected instance.
/// </summary>
internal sealed record EntityDesignation(string RootName, ScalarExpressionFragment Path, bool Evaluated)
{
    internal static bool TryRoot(ScalarExpressionFragment node, out string name, out bool evaluated)
    {
        evaluated = node.Operator == "value" && node.Value is { } value && value.StartsWith('@');
        if (node.Operands.Length == 0 && (evaluated || node.Operator == "symbol") && node.Value is { } raw)
        {
            name = FunctionCode.Identifier(raw);
            return true;
        }
        name = "";
        return false;
    }

    internal static bool TryResolve(ScalarExpressionFragment node, out EntityDesignation designation)
    {
        if (TryRoot(node, out string name, out bool evaluated))
        {
            designation = new(name, node with { Operator = "symbol", Value = name }, evaluated);
            return true;
        }
        if (node.Operator == "evaluate" && node.Operands.Length == 1 &&
            TryResolve(node.Operands[0], out var operand) && !operand.Evaluated)
        {
            designation = operand with { Evaluated = true };
            return true;
        }
        if ((node.Operator == "member" && node.Operands.Length == 1 ||
             node.Operator == "index" && node.Operands.Length == 2) &&
            TryResolve(node.Operands[0], out var parent) && !parent.Evaluated)
        {
            designation = new(parent.RootName,
                node with { Operands = [parent.Path, .. node.Operands.Skip(1)] }, parent.Evaluated);
            return true;
        }
        designation = null!;
        return false;
    }

    internal static bool StartsPathStatement(IEnumerable<SyntaxToken> tokens) =>
        Regex.IsMatch(string.Join(" ", tokens.Select(token => token.Source)),
            @"\A[A-Za-z_]\w*\s*(?:[.\[]|=(?!=)|\+\s*\+|-\s*-)");
}
