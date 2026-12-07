using System.Text.Json.Serialization;
using Ubytec.Language.Syntax.Interfaces;
using Ubytec.Language.Syntax.Model;

namespace Ubytec.Language.Syntax.ExpressionFragments;

/// <summary>
/// A short-circuit logical OR. Each alternative is an ordered conjunction of
/// comparison or nested disjunction fragments, as in SyntaxExpression.
/// </summary>
public readonly record struct DisjunctionExpressionFragment(IUbytecExpressionFragment[][] Alternatives)
    : IUbytecExpressionFragment
{
    /// <summary>The lexical tokens covering this disjunction.</summary>
    [JsonInclude]
    public required SyntaxToken[] Tokens { get; init; } = [];
}
