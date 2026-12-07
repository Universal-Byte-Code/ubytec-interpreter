using TextMateSharp.Grammars;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Syntax.Model;

namespace Ubytec.Language.Grammar;

/// <summary>
/// Provides lexical analysis functionality using a TextMate grammar for Ubytec code.
/// </summary>
public static class LexicalAnalyst
{
    private const string UBYTEC_SOURCE = "source.ubytec";
    private static readonly object GrammarGate = new();
    private static IGrammar? _grammar;
    private static TextMateSharp.Registry.Registry? _registry;
    private static UbytecRegistryOptions _options = new();
    private static string? _loadedJson;
    private static readonly Lazy<string> BundledGrammar = new(() =>
    {
        using var stream = typeof(LexicalAnalyst).Assembly.GetManifestResourceStream("Ubytec.Language.Grammar.ubytec.tmLanguage.json")
            ?? throw new InvalidOperationException("Bundled Ubytec grammar is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    // Keep initialization and tokenization under the same lock, including
    // callers that supply a different local grammar.
    internal static List<SyntaxToken> TokenizeWithGrammar(string code, string? grammarJson)
    {
        lock (GrammarGate)
        {
            InitializeCore(grammarJson);
            return TokenizeCore(code);
        }
    }

    /// <summary>
    /// Initializes the bundled Ubytec grammar or an explicitly supplied JSON grammar.
    /// </summary>
    /// <param name="grammarJson">Optional local TextMate grammar JSON.</param>
    /// <exception cref="FetchLexiconException">Thrown when the grammar could not be loaded.</exception>
    public static void InitializeGrammar(string? grammarJson = null)
    {
        lock (GrammarGate) InitializeCore(grammarJson);
    }

    private static void InitializeCore(string? grammarJson)
    {
        try
        {
            grammarJson ??= BundledGrammar.Value;
            if (_grammar is not null && string.Equals(_loadedJson, grammarJson, StringComparison.Ordinal))
                return;
            // Construct the replacement first. A failed grammar load must not
            // poison the previously admitted grammar or mutate its options.
            // The compiler consumes lexical scopes, not editor colors. A local
            // default theme keeps registry construction independent of network I/O.
            var options = new UbytecRegistryOptions
            {
                GrammarJson = grammarJson,
                ThemeJson = """{"name":"Ubytec compiler","settings":[{"settings":{"foreground":"#000000","background":"#FFFFFF"}}]}"""
            };
            var registry = new TextMateSharp.Registry.Registry(options);
            var grammar = registry.LoadGrammar(UBYTEC_SOURCE)
                ?? throw new FetchLexiconException(0x9E1B2DAEBFC4E73B, "Ubytec lexicon was not correctly loaded.");
            _options = options;
            _registry = registry;
            _grammar = grammar;
            _loadedJson = grammarJson;
        }
        catch (Exception ex)
        {
            throw new FetchLexiconException(0xBAD075, $"Cannot initialize Ubytec grammar: {ex.Message}");
        }
    }

    /// <summary>
    /// Tokenizes Ubytec source code into a list of syntax tokens.
    /// </summary>
    /// <param name="code">The Ubytec code to tokenize.</param>
    /// <returns>List of syntax tokens extracted from the input.</returns>
    /// <exception cref="TokenizationOperationException">Thrown when tokenization fails or the grammar is uninitialized.</exception>
    /// <exception cref="AggregateException">Wraps internal exceptions during tokenization.</exception>
    public static List<SyntaxToken> Tokenize(string code)
    {
        // TextMate's grammar and registry may contain mutable rule caches.
        // Never swap the grammar while another caller is tokenizing a document.
        lock (GrammarGate) return TokenizeCore(code);
    }

    private static List<SyntaxToken> TokenizeCore(string code)
    {
        try
        {
            if (_grammar is null)
                throw new TokenizationOperationException(0xA89A8C2ED5267C03, "Grammar not initialized. Call InitializeGrammar first.");

            var tokens = new List<SyntaxToken>(code.Length / 4);
            IStateStack? ruleStack = null;
            var lines = code.Split('\n');

            for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
            {
                var lineSpan = lines[lineIndex].AsSpan().TrimEnd('\r');
                var lineText = lineSpan.ToString();

                var result = _grammar.TokenizeLine(lineText, ruleStack, TimeSpan.MaxValue)
                    ?? throw new TokenizationOperationException(0xD9AA53092CB09456, $"Failed to tokenize line {lineIndex}. Grammar: {_options.LexiconUrl}");

                ruleStack = result.RuleStack;

                foreach (var token in result.Tokens)
                {
                    int start = Math.Min(token.StartIndex, lineSpan.Length);
                    int end = Math.Min(token.EndIndex, lineSpan.Length);
                    var tokenText = lineSpan[start..end].ToString();

                    tokens.Add(new SyntaxToken(tokenText, lineIndex, start, end, [.. token.Scopes]));
                }
            }

            return tokens;
        }
        catch (Exception ex)
        {
            throw new AggregateException(ex, new TokenizationOperationException(0x27C625DB73BE6F75, "Tokenization failed."));
        }
    }
}
