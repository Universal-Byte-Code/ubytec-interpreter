using System.Text.Json;
using System.Text.RegularExpressions;
using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Xunit;

namespace Ubytec.Tests;

/// <summary>Every highlighted operator and instruction word has an explicit source status.</summary>
public class SourceLexicalCoverageTests
{
    private static JsonDocument Grammar() => JsonDocument.Parse(
        typeof(OpcodeFactory).Assembly.GetManifestResourceStream("Ubytec.Language.Grammar.ubytec.tmLanguage.json")!);

    [Fact]
    public void InstructionReservationsMatchTheActualSourceFactory()
    {
        using var grammar = Grammar();
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in grammar.RootElement.GetProperty("repository").GetProperty("keywords").GetProperty("patterns").EnumerateArray())
        {
            string scope = pattern.GetProperty("name").GetString()!;
            if (scope is "keyword.control.declaration.ubytec" or "keyword.control.ubytec" or "keyword.storage.var.ubytec")
                continue;
            string regex = pattern.GetProperty("match").GetString()!;
            var group = Regex.Match(regex, @"\((?<words>[A-Za-z0-9_|]+)\)\\b$");
            Assert.True(group.Success, $"Unclassified instruction group: {scope}");
            foreach (string word in group.Groups["words"].Value.Split('|'))
                if (!OpcodeFactory.TryResolveMnemonic(word, out _)) pending.Add(word);
        }
        string[] reserved = """
            alloc free memcpy memset jmp jz jnz ret enter leave arg retval
            syscall print input file_open file_write file_read
            thread_create thread_join thread_exit lock unlock atomic_inc
            hash encrypt decrypt sign gen_random_bytes hmac verify_signature
            try catch throw finally halt assert try_finally log_error
            get_system_time get_cpu_usage get_ram_usage log_event
            sleep wake low_power_mode battery_status cpu_throttle
            """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(reserved.OrderBy(x => x, StringComparer.Ordinal), pending.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("vadd")]
    [InlineData("fft")]
    [InlineData("neural_predict")]
    [InlineData("qmeasure")]
    public void LibraryVocabularyIsAvailableToOrdinaryCallables(string name)
    {
        Assert.False(OpcodeFactory.TryResolveMnemonic(name, out _));
        string source = $$"""
            module (name:"library-vocabulary", version:"0.1", author:"Ubytec")
            {
                func {{name}}() -> t_int64
                {
                    return 42
                }
                func Main() -> t_int64
                {
                    return {{name}}()
                }
            }
            """;
        _ = SourceCompiler.CompileSemantic(source);
        Assert.Equal(42L, ManagedReferenceProgram.Compile(source).Run().Bits);
    }

    [Fact]
    public void OperatorsAreEitherExecutableSourceOrExplicitlyReserved()
    {
        using var grammar = Grammar();
        var samples = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unsigned-right-shift"] = "4 >>> 1", ["unsigned-left-shift"] = "1 <<< 2",
            ["left-shift"] = "1 << 2", ["right-shift"] = "4 >> 1",
            ["inline-return"] = "2 + 3",
            ["equality"] = "2 == 2", ["inequality"] = "2 != 3",
            ["less-than-equals"] = "2 <= 3", ["greater-than-equals"] = "3 >= 2",
            ["less-than"] = "2 < 3", ["greater-than"] = "3 > 2",
            ["negation"] = "!0", ["increment"] = "++x", ["decrement"] = "x--",
            ["logical-and"] = "1 && 1", ["logical-or"] = "0 || 1",
            ["addition"] = "2 + 3", ["subtraction"] = "3 - 2", ["division"] = "6 / 2",
            ["multiplication"] = "2 * 3", ["exponentiation"] = "2 ^ 3", ["modulo"] = "7 % 3",
            ["bitwise-and"] = "3 & 1", ["assign"] = "x = 3"
        };
        var reserved = new HashSet<string>(StringComparer.Ordinal)
        {
            "pipe", "pipe-in", "pipe-out", "optional-chaining", "nullable-coalescence",
            "spread", "schematize", "hash"
        };
        var actual = grammar.RootElement.GetProperty("repository").GetProperty("operators").GetProperty("patterns")
            .EnumerateArray().Select(pattern => pattern.GetProperty("name").GetString()!.Split('.')[1]).ToArray();
        Assert.Equal(actual.OrderBy(x => x, StringComparer.Ordinal),
            samples.Keys.Concat(reserved).OrderBy(x => x, StringComparer.Ordinal));
        foreach (var sample in samples)
        {
            string body = sample.Key == "inline-return" ?
                $"func Main() -> t_int64 => {sample.Value};" :
                $"func Main() -> t_int64\n{{\nlocal t_int64 x 2\nreturn {sample.Value}\n}}";
            string source = $"module (name:\"lexical\", version:\"0.1\", author:\"Ubytec\")\n{{\n{body}\n}}";
            _ = SourceCompiler.CompileSemantic(source);
        }
    }
}
