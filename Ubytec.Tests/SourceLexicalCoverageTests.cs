using System.Text.Json;
using System.Text.RegularExpressions;
using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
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
            vadd vsub vmul vdot vcross vneg vnorm vlerp vmatrix_mul vmatrix_inv vmatrix_transpose
            play_sound stop_sound set_volume fft mix_audio
            get_system_time get_cpu_usage get_ram_usage log_event
            tensor_add tensor_mul activation_func matrix_inv neural_predict ml_forward_pass ml_backward_pass ml_optimize ml_load_model ml_gradient_descent
            sleep wake low_power_mode battery_status cpu_throttle
            qinit qhadamard qmeasure qfourier qgrover qentangle qswap qphase qmeasure_all
            """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(reserved.OrderBy(x => x, StringComparer.Ordinal), pending.OrderBy(x => x, StringComparer.Ordinal));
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
            ["bitwise-and"] = "3 & 1", ["bitwise-or"] = "3 | 4", ["assign"] = "x = 3"
        };
        var processRelations = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pipe"] = "A <-> B", ["pipe-in"] = "B <-< A", ["pipe-out"] = "A >-> B"
        };
        var reserved = new HashSet<string>(StringComparer.Ordinal)
        {
            "optional-chaining", "nullable-coalescence",
            "spread", "schematize", "hash"
        };
        var actual = grammar.RootElement.GetProperty("repository").GetProperty("operators").GetProperty("patterns")
            .EnumerateArray().Select(pattern => pattern.GetProperty("name").GetString()!.Split('.')[1]).ToArray();
        Assert.Equal(actual.OrderBy(x => x, StringComparer.Ordinal),
            samples.Keys.Concat(processRelations.Keys).Concat(reserved).OrderBy(x => x, StringComparer.Ordinal));
        foreach (var relation in processRelations)
        {
            string source = "process A = Main\nprocess B = Main\n" + relation.Value + " : t_uint64\n" +
                "module (name:\"pipes\",version:\"0.1\",author:\"Ubytec\")\n{\nfunc Main() -> t_uint64 => 0UL;\n}";
            var batch = PortableTypedProcessSource.Compile(source);
            Assert.Single(batch.Source.Relations);
            Assert.Equal(relation.Key == "pipe" ? 2 : 1, batch.Pipes.Count);
        }
        foreach (var sample in samples)
        {
            string body = sample.Key == "inline-return" ?
                $"func Main() -> t_int64 => {sample.Value};" :
                $"func Main() -> t_int64\n{{\nlocal t_int64 x 2\nreturn {sample.Value};\n}}";
            string source = $"module (name:\"lexical\", version:\"0.1\", author:\"Ubytec\")\n{{\n{body}\n}}";
            _ = SourceCompiler.CompileSemantic(source);
        }
    }
}
