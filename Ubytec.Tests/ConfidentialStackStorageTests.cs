using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Tests;

public class ConfidentialStackStorageTests
{
    private sealed class Frame() : RuntimeFrame<int, Operand>(0, Array.Empty<Operand>());

    [Fact]
    public void CommittedStackPreservesTypesAndSnapshotIndependence()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var storage = new ConfidentialStackStorage(3, ConfidentialPlaintextMemory.Guarded);
        var raw = RuntimeCellOperand.Raw(ulong.MaxValue);
        var typed = RuntimeCellOperand.Typed(PrimitiveType.Int16, 42);
        storage.Append(raw);
        storage.Append(typed);
        var snapshot = storage.Snapshot();
        Assert.Equal(new[] { raw, typed }, snapshot.ToArray());
        snapshot.RemoveAt(0);
        Assert.Equal(2, storage.Count);
        storage.Replace(snapshot);
        Assert.Equal(new[] { typed }, storage.Snapshot().ToArray());
        snapshot.Clear();
        Assert.Equal(1, storage.Count);
        storage.Append(raw);
        storage.Append(typed);
        Assert.Throws<InvalidOperationException>(() => storage.Append(raw));
        Assert.Throws<InvalidOperationException>(() => storage.Replace(new[] { raw, raw, raw, raw }));
        Assert.Equal(new[] { typed, raw, typed }, storage.Snapshot().ToArray());
        storage.Replace(Array.Empty<Operand>());
        Assert.Empty(storage.Snapshot());
        storage.Dispose();
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => storage.Snapshot());
    }

    [Fact]
    public void FrameReturnDeliveryUsesAttachedBackingWithoutManagedLiveStack()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var storage = new ConfidentialStackStorage(2, ConfidentialPlaintextMemory.Guarded);
        var frame = new Frame();
        frame.AttachStackBacking(storage);
        frame.ReserveStack(1, 2);
        frame.AppendStack(RuntimeCellOperand.Raw(42));
        Assert.Empty(frame.Stack);
        Assert.Equal(42UL, RuntimeCellOperand.Bits(Assert.Single(storage.Snapshot())));
        frame.ReserveStack(1, 2);
        frame.AppendStack(RuntimeCellOperand.Raw(7));
        Assert.Throws<InvalidOperationException>(() => frame.ReserveStack(1, 2));
        Assert.Throws<InvalidOperationException>(() => frame.AttachStackBacking(storage));
    }

    [Fact]
    public void NativeScratchUsesSameCoreAndRejectsSupersededProposal()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var live = new ConfidentialStackStorage(8, ConfidentialPlaintextMemory.Guarded);
        using var scratch = new ConfidentialStackStorage(8, ConfidentialPlaintextMemory.Guarded);
        var owner = new object();
        ulong generation = 1;
        live.Append(RuntimeCellOperand.Raw(1));
        live.Append(RuntimeCellOperand.Raw(2));
        live.Append(RuntimeCellOperand.Raw(3));
        scratch.CopyFrom(live);
        var old = new RuntimeInstructionWorkspace<Operand>(scratch, owner, 0, () => generation == 1);
        old.Execute(new CoreInstruction(CoreInstructionKind.Stack, Opcode: 0x15), 1);
        var stale = old.Seal(1);
        Assert.Equal(new ulong[] { 2, 3, 1 }, scratch.Select(RuntimeCellOperand.Bits).ToArray());
        Assert.Equal(new ulong[] { 1, 2, 3 }, live.Select(RuntimeCellOperand.Bits).ToArray());
        generation++;
        scratch.Clear();
        scratch.CopyFrom(live);
        var fresh = new RuntimeInstructionWorkspace<Operand>(scratch, owner, 0, () => generation == 2);
        fresh.Execute(new CoreInstruction(CoreInstructionKind.Stack, Opcode: 0x13), 1);
        Assert.Throws<InvalidOperationException>(() => stale.Take(owner, 0));
        Assert.Equal(new ulong[] { 1, 2, 3, 3 }, fresh.Stack.Select(RuntimeCellOperand.Bits).ToArray());
        Assert.Same(scratch, fresh.Seal(1).Take(owner, 0));
        live.CopyFrom(scratch);
        scratch.Clear();
        Assert.Empty(scratch);
        Assert.Equal(new ulong[] { 1, 2, 3, 3 }, live.Select(RuntimeCellOperand.Bits).ToArray());
    }
}
