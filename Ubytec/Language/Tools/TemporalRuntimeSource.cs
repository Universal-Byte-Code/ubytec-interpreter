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
}
