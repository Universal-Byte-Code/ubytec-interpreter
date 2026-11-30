using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public class ConfidentialBindingStorageTests
{
    [Fact]
    public void ManagedBindingMigrationPreservesIdentityAndInvalidatesOldOverlay()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var backing = new ConfidentialBindingStorage(2, ConfidentialPlaintextMemory.Guarded);
        var bank = new RuntimeBindingBank<PortableScopedBindingInstanceId, PrimitiveType, RuntimeCellValue>();
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        var scope = new PortableScopeInstanceId(activation, 1);
        var initialized = new PortableScopedBindingInstanceId(scope, 0);
        var empty = new PortableScopedBindingInstanceId(scope, 1);
        Assert.True(bank.TryDeclare(initialized, PrimitiveType.Int64));
        Assert.True(bank.TryDeclare(empty, PrimitiveType.Int64));
        var secret = new RuntimeCellValue(PrimitiveType.Int64, 42, PortableEventVisibility.Secret);
        bank.Set(initialized, secret);
        var stale = bank.BeginUpdate();
        stale.Set(initialized, new(PrimitiveType.Int64, 7));
        bank.MigrateBacking(backing);
        Assert.Throws<InvalidOperationException>(() => stale.Commit(bank));
        stale.Discard();
        Assert.True(bank.Get(initialized).Slot.TryRead(out var actual));
        Assert.Equal(secret, actual);
        Assert.Equal(secret, backing.Read(initialized, PrimitiveType.Int64));
        Assert.False(bank.Get(empty).Slot.Initialized);
        Assert.True(bank.Remove(initialized));
        Assert.Equal(default, backing.Read(initialized, PrimitiveType.Int64).Bits);
    }

    [Fact]
    public void GuardedBindingLabelSurvivesSpeculationCommitAndErasure()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var live = new ConfidentialBindingStorage(1, ConfidentialPlaintextMemory.Guarded);
        using var scratch = new ConfidentialBindingStorage(1, ConfidentialPlaintextMemory.Guarded);
        var bank = new RuntimeBindingBank<PortableScopedBindingInstanceId, PrimitiveType, RuntimeCellValue>(live);
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        var id = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 1), 0);
        Assert.True(bank.TryDeclare(id, PrimitiveType.Int64));
        var clear = new RuntimeCellValue(PrimitiveType.Int64, 1);
        var secret = new RuntimeCellValue(PrimitiveType.Int64, 42, PortableEventVisibility.Secret);
        bank.Set(id, clear);
        var update = bank.BeginUpdate(scratch);
        update.Set(id, secret);
        Assert.Equal(clear, live.Read(id, PrimitiveType.Int64));
        Assert.Equal(secret, scratch.Read(id, PrimitiveType.Int64));
        update.Commit(bank);
        Assert.Equal(secret, live.Read(id, PrimitiveType.Int64));
        Assert.Equal(PortableEventVisibility.Public, scratch.Read(id, PrimitiveType.Int64).Visibility);
        Assert.True(bank.Remove(id));
        Assert.Equal(PortableEventVisibility.Public, live.Read(id, PrimitiveType.Int64).Visibility);
    }

    [Fact]
    public void NativeCommittedBindingsKeepOverlaysPrivateAndEraseRetiredSlots()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var backing = new ConfidentialBindingStorage(2, ConfidentialPlaintextMemory.Guarded);
        var bank = new RuntimeBindingBank<PortableScopedBindingInstanceId, PrimitiveType, RuntimeCellValue>(backing);
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        var first = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 1), 0);
        var next = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 2), 0);
        var other = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 1), 1);
        Assert.True(bank.TryDeclare(first, PrimitiveType.UInt64));
        Assert.True(bank.TryDeclare(other, PrimitiveType.UInt64));
        Assert.False(bank.Get(first).Slot.Initialized);
        RuntimeCellValue Value(ulong bits) => new(PrimitiveType.UInt64, unchecked((long)bits));
        ulong Read(RuntimeBindingCell<PrimitiveType, RuntimeCellValue> cell)
        {
            Assert.True(cell.Slot.TryRead(out var value));
            return value.UnsignedBits;
        }
        bank.Set(first, Value(17));
        bank.Set(other, Value(99));
        var update = bank.BeginUpdate();
        var abandoned = bank.BeginUpdate();
        update.Set(first, Value(42));
        abandoned.Set(first, Value(100));
        Assert.Equal(17UL, Read(bank.Get(first)));
        Assert.Equal(17UL, backing.Read(first, PrimitiveType.UInt64).UnsignedBits);
        Assert.Equal(42UL, Read(update.Get(first)));
        update.Commit(bank);
        Assert.Equal(42UL, Read(bank.Get(first)));
        Assert.Equal(42UL, backing.Read(first, PrimitiveType.UInt64).UnsignedBits);
        Assert.Throws<InvalidOperationException>(() => abandoned.Commit(bank));
        Assert.True(bank.Remove(first));
        Assert.Equal(0UL, backing.Read(first, PrimitiveType.UInt64).UnsignedBits);
        Assert.Equal(99UL, Read(bank.Get(other)));
        Assert.True(bank.TryDeclare(next, PrimitiveType.UInt64));
        Assert.False(bank.Get(next).Slot.Initialized);
        Assert.False(bank.TryGet(first, out _));
        bank.Set(next, Value(7));
        Assert.Equal(7UL, Read(bank.Get(next)));
        backing.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bank.Get(next));
    }

    [Fact]
    public void NativeOverlayErasesOnCommitAndDiscardWithoutAliasingLiveBank()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var live = new ConfidentialBindingStorage(1, ConfidentialPlaintextMemory.Guarded);
        using var scratch = new ConfidentialBindingStorage(1, ConfidentialPlaintextMemory.Guarded);
        var bank = new RuntimeBindingBank<PortableScopedBindingInstanceId, PrimitiveType, RuntimeCellValue>(live);
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        var key = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 1), 0);
        Assert.True(bank.TryDeclare(key, PrimitiveType.UInt64));
        RuntimeCellValue Value(ulong bits) => new(PrimitiveType.UInt64, unchecked((long)bits));
        ulong Native(ConfidentialBindingStorage storage) =>
            storage.Read(key, PrimitiveType.UInt64).UnsignedBits;
        ulong Read(RuntimeBindingCell<PrimitiveType, RuntimeCellValue> cell)
        {
            Assert.True(cell.Slot.TryRead(out var value));
            return value.UnsignedBits;
        }

        Assert.Throws<InvalidOperationException>(() => bank.BeginUpdate(live));
        var initial = bank.BeginUpdate(scratch);
        initial.Set(key, Value(17));
        Assert.False(bank.Get(key).Slot.Initialized);
        Assert.Equal(17UL, Native(scratch));
        initial.Commit(bank);
        Assert.Equal(17UL, Native(live));
        Assert.Equal(0UL, Native(scratch));
        Assert.Equal(0, initial.ChangedCount);

        var abandoned = bank.BeginUpdate(scratch);
        abandoned.Set(key, Value(42));
        abandoned.Set(key, Value(43));
        Assert.Equal(43UL, Read(abandoned.Get(key)));
        Assert.Equal(17UL, Read(bank.Get(key)));
        abandoned.Discard();
        abandoned.Discard();
        Assert.Equal(0UL, Native(scratch));
        Assert.Equal(17UL, Native(live));
        Assert.Throws<InvalidOperationException>(() => abandoned.Get(key));

        var stale = bank.BeginUpdate(scratch);
        stale.Set(key, Value(99));
        bank.Set(key, Value(7));
        Assert.Throws<InvalidOperationException>(() => stale.Commit(bank));
        stale.Discard();
        Assert.Equal(0UL, Native(scratch));
        Assert.Equal(7UL, Native(live));

        var fresh = bank.BeginUpdate(scratch);
        fresh.Set(key, Value(123));
        fresh.Commit(bank);
        Assert.Equal(123UL, Read(bank.Get(key)));
        Assert.Equal(0UL, Native(scratch));
    }
}
