using System.Text.Json.Serialization;
using Ubytec.Language.Syntax.Interfaces;
using Ubytec.Language.Syntax.Model;

namespace Ubytec.Language.Syntax.ExpressionFragments;

/// <summary>A scalar expression node. Leaves carry a literal or binding spelling;
/// other nodes carry an operator and its ordered operands.</summary>
public sealed record ScalarExpressionFragment(string Operator, string? Value, ScalarExpressionFragment[] Operands)
    : IUbytecExpressionFragment
{
    /// <inheritdoc/>
    [JsonInclude]
    public required SyntaxToken[] Tokens { get; init; }
}
