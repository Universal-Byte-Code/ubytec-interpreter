using Ubytec.Language.AST;
using Ubytec.Language.Portable;

namespace Ubytec.Language.Tools;

/// <summary>Composes the trusted temporal runtime source fragments into one source module.
/// This is build-time composition, not a portable module linker or an execution dependency.</summary>
public static class TemporalRuntimeSource
{
    /// <summary>Compose the manifest-listed runtime and library fragments into one source module.</summary>
    public static string Compose(string directory)
    {
        string[] names = File.ReadAllLines(Path.Combine(directory, "sources.txt"))
            .Select(line => line.Trim()).Where(line => line.Length != 0).ToArray();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        var libraries = new HashSet<string>(StringComparer.Ordinal);
        const string prefix = "library:";
        foreach (string entry in names)
        {
            bool library = entry.StartsWith(prefix, StringComparison.Ordinal);
            string name = library ? entry[prefix.Length..] : entry;
            if (name.Contains('/') || name.Contains('\\') || name.Contains(':') || !name.EndsWith(".ubc", StringComparison.Ordinal)
                || !(library ? libraries : declared).Add(name))
                throw new InvalidDataException($"Invalid or duplicate temporal source: {entry}");
        }
        var actual = Directory.EnumerateFiles(directory, "*.ubc")
            .Select(path => Path.GetFileName(path)).ToHashSet(StringComparer.Ordinal);
        if (declared.Count == 0 || !declared.SetEquals(actual))
            throw new InvalidDataException("Temporal source manifest must cover exactly the UBC source files.");

        var source = new System.Text.StringBuilder("module (name:\"temporal_runtime\",version:\"0.1\",author:\"Ubytec\")\n{\n");
        foreach (string entry in names)
        {
            bool library = entry.StartsWith(prefix, StringComparison.Ordinal);
            string name = library ? entry[prefix.Length..] : entry;
            string path = library ? Path.Combine(directory, "..", "libraries", name) : Path.Combine(directory, name);
            if (!File.Exists(path)) throw new InvalidDataException($"Missing temporal source: {entry}");
            string[] lines = File.ReadAllText(path)
                .ReplaceLineEndings("\n").TrimEnd().Split('\n');
            if (lines.Length < 3 || !lines[0].StartsWith("module (name:\"", StringComparison.Ordinal)
                || lines[1] != "{" || lines[^1] != "}")
                throw new InvalidDataException($"Unexpected temporal fragment wrapper: {name}");
            source.AppendLine(string.Join('\n', lines[2..^1]));
        }
        return source.AppendLine("}").ToString().ReplaceLineEndings("\n");
    }

    // Explicit trusted-runtime build path only. Never use for guest PMF:
    // private evaluator calls cannot observe the canonical helper's dead
    // physical evaluation-stack bytes. Match the entire verified canonical
    // function body against an independently compiled arithmetic reference,
    // not the source name alone. All other functions retain normal lowering.
    internal static PortableX64Compilation CompileWithAffineForm(ReadOnlySpan<byte> runtime, int functionIndex)
    {
        const string referenceSource = """
            module (name:"affine_reference",version:"0.1",author:"Ubytec")
            {
                func TemporalTypedAffinePoweredFormNative(t_uint64 a,t_uint64 b,t_uint64 c,t_uint64 x,t_uint64 y) -> t_uint64
                {
                    return @a * @x + @b * @y + @c;
                }
            }
            """;
        var reference = SourceCompiler.CompileSemantic(referenceSource, processImage: false);
        byte[] referenceBytes = PortableModuleFormat.Encode(reference.Module,
            contractManifest: null, includeIndexedExecutable: true, portableContracts: reference.PortableContracts,
            executionProfile: PortableExecutionProfile.UnsafeCells, omitSyntaxTokens: true);
        var expected = PortableX64Backend.Compile(referenceBytes);
        PortableBinaryVerifier.Verify(runtime);
        var executable = PortableBinaryCodec.Decode(runtime).Executable;
        if (executable is null || executable.Contexts.Restricted || executable.Imports.Count != 0 ||
            (uint)functionIndex >= (uint)executable.Functions.Count)
            throw new InvalidDataException("Affine specialization requires a closed unrestricted trusted runtime.");
        var function = executable.Functions[functionIndex];
        if (function.ArgumentTypeIndices.Count != 5 || function.LocalTypeIndices.Count != 0 ||
            function.Instructions.Any(instruction => instruction is not (PortableMemoryInstruction or PortableOperandFreeInstruction or PortableReturnInstruction)) ||
            executable.Exports.Any(export => export.FunctionIndex == (uint)functionIndex))
            throw new InvalidDataException("Invalid private affine helper signature.");
        var candidate = PortableX64Backend.Compile(runtime);
        if (expected.FunctionLabels.Count != 1 || candidate.ImportLabels.Count != 0 ||
            (uint)functionIndex >= (uint)candidate.FunctionLabels.Count)
            throw new InvalidDataException("Invalid trusted affine helper image.");
        static (int Start, int Length, string Normalized) Body(PortableX64Compilation compilation, int index)
        {
            string label = compilation.GetFunctionLabel(index);
            string startMarker = "\n" + label + ":\n";
            string endMarker = label + "__end:\n  mov rsp, rbp\n  pop rbp\n  ret\n";
            int start = compilation.Assembly.IndexOf(startMarker, StringComparison.Ordinal);
            if (start < 0) throw new InvalidDataException("Missing affine helper entry.");
            start += startMarker.Length;
            int end = compilation.Assembly.IndexOf(endMarker, start, StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException("Missing affine helper epilogue.");
            end += endMarker.Length;
            return (start, end - start, compilation.Assembly[start..end].Replace(label, "__affine_form", StringComparison.Ordinal));
        }
        var actual = Body(candidate, functionIndex);
        if (actual.Normalized != Body(expected, 0).Normalized)
            throw new InvalidDataException("Affine helper differs from the verified arithmetic reference.");
        return candidate with
        {
            Assembly = candidate.Assembly[..actual.Start] + PortableAffineX64Kernel.EmitDynamicFormBody()
                + candidate.Assembly[(actual.Start + actual.Length)..]
        };
    }
}
