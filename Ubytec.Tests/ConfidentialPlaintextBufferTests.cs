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

    [Fact]
    public void GuardedLexicalPlanSharesOrdinaryScopeAlgorithmsAndRetiresViews()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var original = new Ubytec.Language.Operations.RuntimeLexicalPlan(
            new int[][] { [-1], [-1, 1], [-1, 1, 2], [-1, 1], [-1] },
            [-1, 1, 2], [1, 2, 3, 1, 5], [null, null, null, 1, null]);
        using var storage = new ConfidentialLexicalStorage(original, ConfidentialPlaintextMemory.Guarded);
        var plan = storage.Plan;
        for (int i = 0; i < original.Regions.Count; i++)
        {
            Assert.Equal(original.Regions[i].ToArray(), plan.Regions[i].ToArray());
            Assert.Equal(original.Targets[i], plan.Targets[i]);
            Assert.Equal(original.Reentries[i], plan.Reentries[i]);
            for (int b = 0; b < original.DeclarationSites.Count; b++)
                Assert.Equal(original.IsVisible(b, i), plan.IsVisible(b, i));
            for (int to = 0; to <= original.Regions.Count; to++)
                Assert.Equal(original.Transfer(i, to), plan.Transfer(i, to));
        }
        for (int b = 0; b < original.DeclarationSites.Count; b++)
            Assert.Equal(original.Owner(b).ToArray(), plan.Owner(b).ToArray());
        var borrowed = plan.Regions[2];
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = borrowed[0]; });
        Assert.Throws<ObjectDisposedException>(() => { _ = plan.Targets[0]; });
    }
}
