using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ubytec.Language.AST;

// Temporary migration tool; never participates in compilation or execution.
// Only complete UBC module literals and callable fragments recognized by
// Roslyn are automatically rewritten. Invalid and dynamic fixtures are reported.
if (args.Length != 1) throw new ArgumentException("Expected repository root.");
string root = Path.GetFullPath(args[0]);
string[] directories = ["Ubytec.Tests", "Ubytec", "benchmarks"];
var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
int edited = 0, pending = 0;
foreach (string path in directories.SelectMany(directory => Directory.EnumerateFiles(
    Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories)).OrderBy(x => x, StringComparer.Ordinal))
{
    string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
    if (relative.Split('/').Any(s => s is "bin" or "obj") ||
        relative is "Ubytec.Tests/LexicalParserContractTests.cs" or "Ubytec.Tests/UbcFormatterTests.cs") continue;
    string before = File.ReadAllText(path);
    var syntax = CSharpSyntaxTree.ParseText(before, parseOptions).GetRoot();
    var edits = new List<Edit>();
    foreach (var literal in syntax.DescendantNodes().OfType<LiteralExpressionSyntax>()
        .Where(x => x.IsKind(SyntaxKind.StringLiteralExpression)))
    {
        string original = literal.Token.ValueText;
        int offset = ModuleOffset(original);
        if (offset < 0 && !Regex.IsMatch(original, @"^\s*(?:func|action)\s+\w+\s*\(")) continue;
        // A partial module prefix (used in concatenation) is not a complete literal.
        if (!original.TrimEnd().EndsWith('}')) continue;
        try
        {
            string normalized = original.ReplaceLineEndings("\n");
            int prefix = ModuleOffset(normalized);
            if (prefix < 0) prefix = 0;
            string migrated = normalized[..prefix] +
                SourceCompiler.MigrateStatementTerminators(normalized[prefix..]);
            if (normalized == migrated) continue;
            string replacement = RewriteToken(literal.Token, normalized, migrated);
            edits.Add(new(literal.SpanStart, literal.Span.Length, replacement));
        }
        catch (Exception error)
        {
            pending++;
            Console.WriteLine("UBC_EMBEDDED_REVIEW " + JsonSerializer.Serialize(new
            {
                path = relative, line = literal.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                reason = error.GetType().Name + ": " + error.Message
            }));
        }
    }
    foreach (var interpolation in syntax.DescendantNodes().OfType<InterpolatedStringExpressionSyntax>())
    {
        if (!Regex.IsMatch(interpolation.ToString(), @"\bmodule\s*\(")) continue;
        pending++;
        Console.WriteLine("UBC_EMBEDDED_REVIEW " + JsonSerializer.Serialize(new
        {
            path = relative, line = interpolation.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
            reason = "Interpolated module template"
        }));
    }
    if (edits.Count == 0) continue;
    string after = before;
    foreach (var edit in edits.OrderByDescending(x => x.Start))
        after = after.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
    if (CSharpSyntaxTree.ParseText(after, parseOptions).GetDiagnostics().Count(x => x.Severity == DiagnosticSeverity.Error) >
        CSharpSyntaxTree.ParseText(before, parseOptions).GetDiagnostics().Count(x => x.Severity == DiagnosticSeverity.Error))
        throw new InvalidDataException("C# syntax regression in " + relative);
    edited += edits.Count;
    Console.WriteLine("UBC_EMBEDDED_PLAN " + JsonSerializer.Serialize(new
    {
        path = relative, beforeSha256 = Hash(before), afterSha256 = Hash(after), edits
    }));
}
Console.WriteLine($"Embedded migration: {edited} literals prepared; {pending} candidates require review.");

static int ModuleOffset(string value)
{
    var m = Regex.Match(value, @"(?m)^[ \t]*(?:global\s+)?module\s*\(\s*name\s*:");
    return m.Success ? m.Index : -1;
}

static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

static string RewriteToken(SyntaxToken token, string before, string after)
{
    string text = token.Text;
    if (text.StartsWith("@\""))
        return "@\"" + after.Replace("\"", "\"\"") + "\"";
    if (!text.StartsWith("\"\"\""))
        return SyntaxFactory.Literal(after).Text;
    // Keep multiline raw strings readable. The raw literal's closing
    // indentation is omitted from ValueText, but remains in the token text.
    string[] oldLines = before.Split('\n'), newLines = after.Split('\n');
    string[] raw = text.ReplaceLineEndings("\n").Split('\n');
    if (oldLines.Length != newLines.Length) throw new InvalidDataException("Migration changed line count.");
    if (raw.Length == 1)
    {
        int start = text.IndexOf(before, StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException("Cannot map inline raw string.");
        return text.Remove(start, before.Length).Insert(start, after);
    }
    if (raw.Length != oldLines.Length + 2) throw new InvalidDataException("Unexpected raw literal line mapping.");
    for (int i = 0; i < oldLines.Length; i++)
    {
        if (oldLines[i] == newLines[i]) continue;
        if (!raw[i + 1].EndsWith(oldLines[i], StringComparison.Ordinal))
            throw new InvalidDataException("Cannot map raw literal indentation.");
        raw[i + 1] = raw[i + 1][..(raw[i + 1].Length - oldLines[i].Length)] + newLines[i];
    }
    return string.Join('\n', raw);
}
record Edit(int Start, int Length, string Text);
