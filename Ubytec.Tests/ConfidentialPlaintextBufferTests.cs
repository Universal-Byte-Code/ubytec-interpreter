using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialPlaintextBufferTests
{
    [Fact]
    public void GuardedPayloadCanBeSealedAndReadButNotBorrowedForWriting()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var payload = new ConfidentialPlaintextBuffer(17, ConfidentialPlaintextMemory.Guarded);
        payload.Span.Fill(0xA5);
        payload.SealReadOnly();
        payload.SealReadOnly();
        Assert.Equal(Enumerable.Repeat((byte)0xA5, 17).ToArray(), payload.ReadOnlySpan.ToArray());
        Assert.Throws<InvalidOperationException>(() => { _ = payload.Span.Length; });
        payload.Dispose();
        payload.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = payload.ReadOnlySpan.Length; });
        Assert.Throws<ObjectDisposedException>(() => payload.SealReadOnly());
    }

    [Fact]
    public void ManagedPayloadCannotClaimPageSealing()
    {
        using var payload = new ConfidentialPlaintextBuffer(1, ConfidentialPlaintextMemory.Managed);
        Assert.Throws<InvalidOperationException>(() => payload.SealReadOnly());
        payload.Span[0] = 42;
        Assert.Equal((byte)42, payload.ReadOnlySpan[0]);
    }
}
