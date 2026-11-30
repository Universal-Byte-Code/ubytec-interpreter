using System.Text.RegularExpressions;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.AST;

/// <summary>One source spelling for type shape and declaration modifiers.</summary>
internal static class SourceTypeSyntax
{
    private static readonly Regex Shape = new(
        @"\A(?:(?<array>\[)t_(?<name>[A-Za-z0-9_]+)(?<items>\?)?(?::(?<extent>[1-9][0-9]{0,3}))?\](?<outer>\?)?|t_(?<name>[A-Za-z0-9_]+)(?<single>\?)?)\z",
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
        int first = token.Source.IndexOf('&');
        string spelling = first < 0 ? token.Source : token.Source[..first];
        int depth = 0;
        DesignationDomainLayer? domains = null;
        if (first >= 0)
        {
            int offset = first;
            while (offset < token.Source.Length)
            {
                if (token.Source[offset++] != '&' || ++depth > 128)
                    throw new SyntaxException(0xBAD06A, "Invalid designation layer or nesting exceeds 128.");
                Guid? binder = null;
                if (offset < token.Source.Length && token.Source[offset] == '[')
                {
                    int end = token.Source.IndexOf(']', offset + 1);
                    if (end < 0) throw new SyntaxException(0xBAD06A, "Unterminated designation domain.");
                    string domainName = token.Source[(offset + 1)..end];
                    try { binder = EntityDomain.SourceBinder(domainName); }
                    catch (ArgumentException) { throw new SyntaxException(0xBAD06A, "Invalid designation domain."); }
                    offset = end + 1;
                }
                domains = new(binder, domains);
            }
        }
        var baseToken = depth == 0 ? token : new SyntaxToken(spelling, token.Line,
            token.StartColumn, token.EndColumn - (token.Source.Length - spelling.Length), [.. token.Scopes.DataSource]);
        var (primitive, name, flags) = Read(baseToken);
        var extent = Shape.Match(spelling).Groups["extent"];
        nuint size = extent.Success ? nuint.Parse(extent.Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
        if (size > 4096) throw new SyntaxException(0xBAD06A, "Fixed array extent exceeds 4096.");
        if (depth != 0 && primitive is PrimitiveType.Void or PrimitiveType.Default or PrimitiveType.Unknown)
            throw new SyntaxException(0xBAD06A, "Designation target must be a resolved value type.");
        return primitive == PrimitiveType.CustomType
            ? new UType(primitive, flags | declaration, (nominalResolver ?? throw new SyntaxException(0xBAD06A,
                $"Nominal type '{name}' requires an explicit lexical context."))(name), name, fixedArraySize: size, designationDepth: depth, designationDomains: domains)
            : new UType(primitive, flags | declaration, FromPrimitive(primitive), primitive.ToString(), fixedArraySize: size, designationDepth: depth, designationDomains: domains);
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
