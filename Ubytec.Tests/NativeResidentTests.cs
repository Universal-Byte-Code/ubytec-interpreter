using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class NativeResidentTests
{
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
