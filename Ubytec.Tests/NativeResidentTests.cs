using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class NativeResidentTests
{
    [Fact]
    public void PrivateCacheReusesExactArtifactAndRebuildsCorruptOrDifferentEntries()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-cache-test-").FullName;
        try
        {
            var compiled = new PortableX64Compilation("bits 64\nsection .text\nanswer:\nmov rax, 42\nret\n", ["answer"], [], []);
            var artifact = new NativeRuntimeTestCache.Artifact(["answer"], NativeStack.Resident.Assemble(compiled));
            string key = new string('A', 64);
            var cache = new NativeRuntimeTestCache(directory, key, "unused");
            int builds = 0;
            NativeRuntimeTestCache.Artifact Build()
            {
                ++builds;
                return artifact;
            }
            Assert.Equal(artifact.Code, cache.GetOrBuild(Build).Code);
            var hit = cache.GetOrBuild(() => throw new InvalidOperationException("Unexpected rebuild."));
            Assert.Equal(artifact.FunctionNames, hit.FunctionNames);
            Assert.Equal(artifact.Code, hit.Code);
            using (var image = new NativeStack.Resident(hit.Code, hit.FunctionNames.Length))
                Assert.Equal(42UL, image.Invoke(0, ReadOnlySpan<ulong>.Empty));
            Assert.Equal(1, builds);

            string file = Path.Combine(directory, key + ".image");
            byte[] corrupt = File.ReadAllBytes(file);
            corrupt[^1] ^= 0x80;
            File.WriteAllBytes(file, corrupt);
            Assert.Throws<InvalidOperationException>(() => cache.GetOrBuild(
                () => throw new InvalidOperationException("Build failed.")));
            Assert.Equal(artifact.Code, cache.GetOrBuild(Build).Code);
            Assert.Equal(2, builds);

            string otherKey = new string('B', 64);
            var other = new NativeRuntimeTestCache(directory, otherKey, "unused");
            File.Copy(file, Path.Combine(directory, otherKey + ".image"));
            Assert.Equal(artifact.Code, other.GetOrBuild(Build).Code);
            Assert.Equal(3, builds);
            var invalid = new NativeRuntimeTestCache(directory, new string('C', 64), "unused");
            Assert.Throws<InvalidDataException>(() => invalid.GetOrBuild(
                () => new NativeRuntimeTestCache.Artifact(["answer"], new byte[24])));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void SameImageSupportsIndependentConcurrentCallsAndExactStackAbi()
    {
        // Source-order pushes: last argument is closest to the return address.
        const string assembly = """
            bits 64
            default rel
            section .text
            zero:
                mov rax, 42
                ret
            difference:
                mov rax, [rsp + 16]
                sub rax, [rsp + 8]
                ret
            """;
        var compiled = new PortableX64Compilation(assembly, ["zero", "difference"], [], []);
        using var image = new NativeStack.Resident(compiled);
        Assert.Equal(42UL, image.Invoke(0, ReadOnlySpan<ulong>.Empty));
        Assert.Equal(7UL, image.Invoke(1, new ulong[] { 19, 12 }.AsSpan()));
        Assert.Equal(ulong.MaxValue, image.Invoke(1, new string[] { "0", "1" }));
        Assert.Equal(ulong.MaxValue, image.Invoke(1, new long[] { -1, 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Invoke(2, ReadOnlySpan<ulong>.Empty));
        Parallel.For(0, 128, i =>
        {
            Assert.Equal((ulong)i, image.Invoke(1, new ulong[] { (ulong)i + 7, 7 }.AsSpan()));
        });
        image.Dispose();
        Assert.Throws<ObjectDisposedException>(() => image.Invoke(0, ReadOnlySpan<ulong>.Empty));
    }
}
