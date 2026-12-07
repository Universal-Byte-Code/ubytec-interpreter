using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ubytec.Tests;

// Explicitly opt-in, private, local development cache. Never a source of
// fresh-build conformance evidence. The owner of the cache can execute native
// code as the test process; a checksum detects corruption, not hostile writers.
internal sealed class NativeRuntimeTestCache(string directory, string key, string assembler)
{
    internal sealed record Artifact(string[] FunctionNames, byte[] Code);

    private const int MaxCacheBytes = 64 * 1024 * 1024;
    internal string Assembler => assembler;

    internal static NativeRuntimeTestCache? Open(string source)
    {
        string? path = Environment.GetEnvironmentVariable("UBYTEC_NATIVE_TEST_CACHE");
        if (string.IsNullOrEmpty(path) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")) ||
            !OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NASMENV")))
            return null;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Native test cache requires an absolute, private local directory.");
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, privateMode);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetUnixFileMode(path) & ~privateMode) != 0)
            throw new InvalidOperationException("Native test cache directory must be private and not a symlink.");

        string executable = Environment.GetEnvironmentVariable("UBYTEC_NASM") ?? "nasm";
        if (!Path.IsPathFullyQualified(executable))
        {
            if (executable.Contains('/')) return null;
            executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(Path.IsPathFullyQualified).Select(dir => Path.Combine(dir, executable))
                .FirstOrDefault(File.Exists) ?? "";
        }
        if (executable.Length == 0 || !File.Exists(executable)) return null;
        // A shell wrapper can depend on arbitrarily many undeclared inputs.
        using (var stream = File.OpenRead(executable))
        {
            Span<byte> magic = stackalloc byte[4];
            if (stream.Read(magic) != 4 || !magic.SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46 }))
                return null;
        }
        var files = Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".dll", StringComparison.Ordinal) ||
                file.EndsWith(".so", StringComparison.Ordinal) ||
                file.EndsWith(".deps.json", StringComparison.Ordinal) ||
                file.EndsWith(".runtimeconfig.json", StringComparison.Ordinal))
            .OrderBy(file => file, StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        void AddFile(string file)
        {
            Add(file);
            using var stream = File.OpenRead(file);
            hash.AppendData(SHA256.HashData(stream));
        }
        Add("ubytec-native-test-cache-v1:closed-unsafe-cells:affine-specialization:nasm-O1");
        Add(source);
        Add(RuntimeInformation.FrameworkDescription);
        Add(RuntimeInformation.OSDescription);
        Add(RuntimeInformation.RuntimeIdentifier);
        Add(RuntimeInformation.ProcessArchitecture.ToString());
        Add(Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "");
        Add(Environment.GetEnvironmentVariable("LD_PRELOAD") ?? "");
        AddFile(executable);
        AddFile(typeof(object).Assembly.Location);
        foreach (string file in files) AddFile(file);
        return new NativeRuntimeTestCache(path, Convert.ToHexString(hash.GetHashAndReset()), executable);
    }

    internal Artifact GetOrBuild(Func<Artifact> build)
    {
        string file = Path.Combine(directory, key + ".image");
        if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
        {
            try
            {
                if (new FileInfo(file).Length <= MaxCacheBytes)
                {
                    byte[] data = File.ReadAllBytes(file);
                    if (data.Length > 64 &&
                        data.AsSpan(0, 32).SequenceEqual(Convert.FromHexString(key)) &&
                        data.AsSpan(32, 32).SequenceEqual(SHA256.HashData(data.AsSpan(64))))
                    {
                        Artifact? cached = JsonSerializer.Deserialize<Artifact>(data.AsSpan(64));
                        if (cached is not null && Valid(cached))
                        {
                            Console.WriteLine($"native-runtime-cache: hit {key}");
                            return cached;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Console.WriteLine($"native-runtime-cache: unreadable entry ({ex.GetType().Name})");
            }
        }
        Console.WriteLine($"native-runtime-cache: miss {key}");
        Artifact artifact = build(); // Build failures must propagate; never fall back to stale bytes.
        if (!Valid(artifact)) throw new InvalidDataException("Invalid newly built runtime artifact.");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(artifact);
        if (payload.Length > MaxCacheBytes - 64) return artifact; // cache budget only
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None
            };
            if (OperatingSystem.IsLinux())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Convert.FromHexString(key));
                stream.Write(SHA256.HashData(payload));
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
        return artifact;
    }

    private static bool Valid(Artifact artifact)
    {
        if (artifact.FunctionNames is null || artifact.Code is null ||
            artifact.FunctionNames.Length == 0 ||
            artifact.FunctionNames.Any(string.IsNullOrEmpty) ||
            artifact.FunctionNames.Distinct(StringComparer.Ordinal).Count() != artifact.FunctionNames.Length)
            return false;
        long header = (artifact.FunctionNames.LongLength + 1) * 8;
        if (header >= artifact.Code.Length) return false;
        for (int i = 0; i <= artifact.FunctionNames.Length; ++i)
        {
            ulong offset = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(artifact.Code.AsSpan(i * 8, 8));
            if (offset < (ulong)header || offset >= (ulong)artifact.Code.Length) return false;
        }
        return true;
    }
}
