using System.Text.RegularExpressions;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.AST;

/// <summary>One source spelling for type shape and declaration modifiers.</summary>
internal static class SourceTypeSyntax
{
    private static readonly Regex Shape = new(
        @"\A(?:(?<array>\[)t_(?<name>[A-Za-z0-9_]+)(?<items>\?)?\](?<outer>\?)?|t_(?<name>[A-Za-z0-9_]+)(?<single>\?)?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static (PrimitiveType Primitive, string Name, TypeModifiers Flags) Read(SyntaxToken token)
    {
        var match = Shape.Match(token.Source);
        if (!match.Success)
            throw new SyntaxException(0xBAD06A, $"Malformed type spelling '{token.Source}'.");
        string name = match.Groups["name"].Value;
        TypeModifiers flags = TypeModifiers.None;
        if (match.Groups["array"].Success) flags |= TypeModifiers.IsArray;
        if (match.Groups["items"].Success) flags |= TypeModifiers.NullableItems;
        if (match.Groups["outer"].Success) flags |= TypeModifiers.NullableArray;
        if (match.Groups["single"].Success) flags |= TypeModifiers.Nullable;
        var primitive = Enum.TryParse<PrimitiveType>(name, true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed : PrimitiveType.CustomType;
        return (primitive, name, flags);
    }

    internal static UType Resolve(SyntaxToken token, TypeModifiers declaration = TypeModifiers.None,
        Func<string, Guid>? nominalResolver = null)
    {
        string spelling = token.Source.TrimEnd('&');
        int depth = token.Source.Length - spelling.Length;
        if (depth > 128)
            throw new SyntaxException(0xBAD06A, "Designation type nesting exceeds 128.");
        var baseToken = depth == 0 ? token : new SyntaxToken(spelling, token.Line,
            token.StartColumn, token.EndColumn - depth, [.. token.Scopes.DataSource]);
        var (primitive, name, flags) = Read(baseToken);
        if (depth != 0 && primitive is PrimitiveType.Void or PrimitiveType.Default or PrimitiveType.Unknown)
            throw new SyntaxException(0xBAD06A, "Designation target must be a resolved value type.");
        return primitive == PrimitiveType.CustomType
            ? new UType(primitive, flags | declaration, (nominalResolver ?? throw new SyntaxException(0xBAD06A,
                $"Nominal type '{name}' requires an explicit lexical context."))(name), name, designationDepth: depth)
            : new UType(primitive, flags | declaration, FromPrimitive(primitive), primitive.ToString(), designationDepth: depth);
    }

    internal static TypeModifiers ReadModifier(SyntaxToken token) =>
        Modifiers.TryGetValue(token.Source, out var modifier)
            ? modifier : throw new SyntaxException(0xBAD06A, $"Unknown declaration modifier '{token.Source}'.");

    private static readonly Dictionary<string, TypeModifiers> Modifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(TypeModifiers.Public)]    = TypeModifiers.Public,
        [nameof(TypeModifiers.Private)]   = TypeModifiers.Private,
        [nameof(TypeModifiers.Protected)] = TypeModifiers.Protected,
        [nameof(TypeModifiers.Internal)]  = TypeModifiers.Internal,
        [nameof(TypeModifiers.Secret)]    = TypeModifiers.Secret,

        [nameof(TypeModifiers.Abstract)]  = TypeModifiers.Abstract,
        [nameof(TypeModifiers.Virtual)]   = TypeModifiers.Virtual,
        [nameof(TypeModifiers.Override)]  = TypeModifiers.Override,
        [nameof(TypeModifiers.Sealed)]    = TypeModifiers.Sealed,
        [nameof(TypeModifiers.ReadOnly)]  = TypeModifiers.ReadOnly,
        [nameof(TypeModifiers.Const)]     = TypeModifiers.Const,

        [nameof(TypeModifiers.Local)]     = TypeModifiers.Local,
        [nameof(TypeModifiers.Global)]    = TypeModifiers.Global
    };

}
