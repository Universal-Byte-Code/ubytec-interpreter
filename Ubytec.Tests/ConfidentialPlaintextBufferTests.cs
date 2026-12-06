using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class ConfidentialPlaintextBufferTests
{
    [Theory]
    [InlineData(0, 0, 0, 0, "restore,erase,unlock,release")]
    [InlineData(5, 0, 0, 0, "restore,release")]
    [InlineData(0, 6, 0, 0, "restore,erase,unlock,release")]
    [InlineData(0, 0, 7, 0, "restore,erase,unlock,release,quarantine")]
    [InlineData(5, 6, 7, 8, "restore,release,quarantine")]
    [InlineData(0, 6, 7, 8, "restore,erase,unlock,release,quarantine")]
    public void NativeRetirementPolicyPreservesOrderAndReportsEveryAttemptedFailure(
        int restore, int unlock, int release, int quarantine, string expected)
    {
        var calls = new List<string>();
        int Call(string name, int result) { calls.Add(name); return result; }
        var result = ConfidentialPageRetirement.Run(writable: true, readOnly: true, locked: true,
            restore: () => Call("restore", restore), erase: () => calls.Add("erase"),
            unlock: () => Call("unlock", unlock), release: () => Call("release", release),
            quarantine: () => Call("quarantine", quarantine));
        Assert.Equal(expected, string.Join(",", calls));
        Assert.Equal(restore, result.RestoreError);
        Assert.Equal(restore == 0, result.Erased);
        Assert.Equal(restore == 0, result.UnlockAttempted);
        Assert.Equal(restore == 0 ? unlock : 0, result.UnlockError);
        Assert.Equal(release, result.ReleaseError);
        Assert.Equal(release != 0, result.QuarantineAttempted);
        Assert.Equal(release != 0 ? quarantine : 0, result.QuarantineError);
        Assert.Equal(restore == 0 && unlock == 0 && release == 0, result.Success);
    }

    [Theory]
    [InlineData(false, false, "release")]
    [InlineData(true, false, "erase,release")]
    [InlineData(true, true, "erase,unlock,release")]
    public void UnsealedOrPartiallyAdmittedPagesDoNotRestoreUnnecessaryPermissions(
        bool writable, bool locked, string expected)
    {
        var calls = new List<string>();
        int Call(string name) { calls.Add(name); return 0; }
        var result = ConfidentialPageRetirement.Run(writable, false, locked,
            () => Call("restore"), () => calls.Add("erase"), () => Call("unlock"),
            () => Call("release"), () => Call("quarantine"));
        Assert.Equal(expected, string.Join(",", calls));
        Assert.True(result.Success);
        Assert.Equal(writable, result.Erased);
    }

    [Fact]
    public void RetirementAttemptsEveryOwnerAndPreservesPrimaryFailure()
    {
        var primary = new InvalidDataException("admission");
        var first = new IOException("first mapping");
        var second = new IOException("second mapping");
        var retirement = new ConfidentialRetirement();
        int cleaned = 0;
        retirement.Attempt(() => throw first);
        retirement.Attempt(() => cleaned++);
        retirement.Attempt(() => throw second);
        retirement.Attempt(() => cleaned++);
        Assert.Equal(2, cleaned);
        Assert.True(retirement.Failed);
        var error = Assert.Throws<AggregateException>(() => retirement.ThrowIfFailed(primary));
        Assert.Equal(new Exception[] { primary, first, second }, error.InnerExceptions);
    }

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

    [Fact]
    public void ProtectedTypeMetadataDistinguishesAbsentResultOnlyAndExplicitEmptyContracts()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        PrimitiveType[] bindings = [PrimitiveType.Int64, PrimitiveType.UInt16];
        PrimitiveType[] input = [PrimitiveType.Int64, PrimitiveType.UInt64];
        using var storage = new ConfidentialTypeStorage(bindings,
            [null, new(null, PrimitiveType.Int16, false), new([], PrimitiveType.Void, true), new(input, PrimitiveType.UInt16, true)],
            [new(input, PrimitiveType.Int16, true), null, null, null], ConfidentialPlaintextMemory.Guarded);
        Array.Clear(bindings);
        Array.Clear(input);
        Assert.Equal(new[] { PrimitiveType.Int64, PrimitiveType.UInt16 }, storage.Bindings.ToArray());
        Assert.Null(storage.Contract(0, false));
        Assert.Null(storage.Contract(1, false)!.Inputs);
        Assert.Empty(storage.Contract(2, false)!.Inputs!);
        Assert.True(storage.Contract(2, false)!.Checked);
        var contract = storage.Contract(3, false)!;
        Assert.Equal(PrimitiveType.UInt16, contract.Result);
        Assert.Equal(new[] { PrimitiveType.Int64, PrimitiveType.UInt64 }, contract.Inputs!.ToArray());
        Assert.Equal(PrimitiveType.Int16, storage.Contract(0, true)!.Result);
        Assert.Throws<ArgumentOutOfRangeException>(() => storage.Contract(4, false));
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = storage.Bindings[0]; });
        Assert.Throws<ObjectDisposedException>(() => storage.Contract(0, false));
        Assert.Throws<ObjectDisposedException>(() => { _ = contract.Inputs![0]; });
    }

    [Fact]
    public void GuardedLoweredSitesPreserveOperationsAndOrderedSelectionWithoutRetainingSource()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        string digest = new string('A', 64);
        RuntimeInstructionSite<PortableInstructionOccurrence>[] source =
        [
            new(new(CoreInstructionKind.Initialize, 2), new(digest, 3, 0)),
            new(new(CoreInstructionKind.Select), new(digest, 3, 13), new RuntimeSelection(9, [(0UL, 3), (0UL, 6)])),
            new(null, new(digest, 3, 14)),
            new(new(CoreInstructionKind.Stack, 2, 0x1D), new(digest, 3, 20))
        ];
        using var storage = new ConfidentialInstructionStorage<PortableInstructionOccurrence>(source,
            static x => x, static x => x, ConfidentialPlaintextMemory.Guarded);
        for (int i = 0; i < source.Length; i++)
        {
            Assert.Equal(source[i].Operation, storage.Sites[i].Operation);
            Assert.Equal(source[i].Payload, storage.Sites[i].Payload);
        }
        var cases = storage.Sites[1].Selection!.Cases;
        Assert.Equal(9, storage.Sites[1].Selection!.Fallback);
        Assert.Equal(new[] { (0UL, 3), (0UL, 6) }, cases.ToArray());
        Assert.Null(storage.Sites[2].Operation);
        Array.Clear(source);
        Assert.Equal(2, storage.Sites[0].Operation!.Value.Argument);
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = storage.Sites[0]; });
        Assert.Throws<ObjectDisposedException>(() => { _ = cases[0]; });
    }
}
