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

    [Fact]
    public void ResidentInstructionBoundaryIndexPreservesReadsAndRejectsInvalidExtents()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        byte[] code = [0x11, 1, 42, 0x10, 0, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0];
        string digest = new string('A', 64);
        PortableInstructionOccurrence[] sites = [new(digest, 0, 0), new(digest, 0, 3)];
        using var resident = new ConfidentialResidentInstructions(code, sites, ConfidentialPlaintextMemory.Guarded);
        Array.Clear(code);
        Assert.Equal(42UL, resident.ReadPush(0));
        Assert.Equal(7UL, resident.ReadInitializer(1));
        Assert.Throws<InvalidDataException>(() => resident.ReadPush(-1));
        Assert.Throws<InvalidDataException>(() => resident.ReadPush(2));
        Assert.Throws<InvalidDataException>(() => resident.ReadPush(1));
        Assert.Throws<InvalidDataException>(() => new ConfidentialResidentInstructions(
            new byte[16], [new(digest, 0, 0), new(digest, 0, 0)], ConfidentialPlaintextMemory.Guarded));
        Assert.Throws<InvalidDataException>(() => new ConfidentialResidentInstructions(
            new byte[16], [new(digest, 0, 0), new(digest, 0, 16)], ConfidentialPlaintextMemory.Guarded));
        resident.Dispose();
        Assert.Throws<ObjectDisposedException>(() => resident.ReadPush(0));
    }
}
