using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Tests;

public class ConfidentialBindingStorageTests
{
    [Fact]
    public void NativeCommittedBindingsKeepOverlaysPrivateAndEraseRetiredSlots()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var backing = new ConfidentialBindingStorage(2, ConfidentialPlaintextMemory.Guarded);
        var bank = new RuntimeBindingBank<PortableScopedBindingInstanceId, PrimitiveType, Operand>(backing);
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        var first = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 1), 0);
        var next = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 2), 0);
        var other = new PortableScopedBindingInstanceId(new PortableScopeInstanceId(activation, 1), 1);
        Assert.True(bank.TryDeclare(first, PrimitiveType.UInt64));
        Assert.True(bank.TryDeclare(other, PrimitiveType.UInt64));
        Assert.False(bank.Get(first).Slot.Initialized);
        Operand Value(ulong bits) => RuntimeCellOperand.Typed(PrimitiveType.UInt64, bits);
        ulong Read(RuntimeBindingCell<PrimitiveType, Operand> cell)
        {
            Assert.True(cell.Slot.TryRead(out var value));
            return RuntimeCellOperand.Bits(value);
        }
        bank.Set(first, Value(17));
        bank.Set(other, Value(99));
        var update = bank.BeginUpdate();
        var abandoned = bank.BeginUpdate();
        update.Set(first, Value(42));
        abandoned.Set(first, Value(100));
        Assert.Equal(17UL, Read(bank.Get(first)));
        Assert.Equal(17UL, RuntimeCellOperand.Bits(backing.Read(first, PrimitiveType.UInt64)));
        Assert.Equal(42UL, Read(update.Get(first)));
        update.Commit(bank);
        Assert.Equal(42UL, Read(bank.Get(first)));
        Assert.Equal(42UL, RuntimeCellOperand.Bits(backing.Read(first, PrimitiveType.UInt64)));
        Assert.Throws<InvalidOperationException>(() => abandoned.Commit(bank));
        Assert.True(bank.Remove(first));
        Assert.Equal(0UL, RuntimeCellOperand.Bits(backing.Read(first, PrimitiveType.UInt64)));
        Assert.Equal(99UL, Read(bank.Get(other)));
        Assert.True(bank.TryDeclare(next, PrimitiveType.UInt64));
        Assert.False(bank.Get(next).Slot.Initialized);
        Assert.False(bank.TryGet(first, out _));
        bank.Set(next, Value(7));
        Assert.Equal(7UL, Read(bank.Get(next)));
        backing.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bank.Get(next));
    }
}
