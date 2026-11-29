using Ubytec.Language.Operations;
using Xunit;

namespace Ubytec.Tests;

public sealed class RuntimeActivationsTests
{
    [Fact]
    public void CommonOperandSeparatesWireCellsTypedValuesAndDesignations()
    {
        var raw = RuntimeCellOperand.Raw(ulong.MaxValue);
        var typed = RuntimeCellOperand.Typed(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64, ulong.MaxValue);
        Assert.NotEqual(raw, typed);
        Assert.Equal(ulong.MaxValue, RuntimeCellOperand.Bits(raw));
        Assert.Equal(ulong.MaxValue, RuntimeCellOperand.Bits(typed));
        var designation = new EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>.Designation(default);
        Assert.Throws<InvalidOperationException>(() => RuntimeCellOperand.Bits(designation));
        Assert.Throws<InvalidOperationException>(() => RuntimeCellOperand.TryConvert(designation,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte, false, out _));
        Assert.False(RuntimeCellOperand.TryConvert(raw,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte, true, out var unchanged));
        Assert.Same(raw, unchanged);
        Assert.True(RuntimeCellOperand.TryConvert(raw,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte, false, out var converted));
        Assert.Equal(255UL, RuntimeCellOperand.Bits(converted));
        var stack = new List<EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>> { designation };
        _ = new CoreInstruction(CoreInstructionKind.Stack, Opcode: 0x13).Apply(stack, 0);
        Assert.Same(designation, stack[1]);
    }

    [Fact]
    public void BindingSlotsDistinguishEmptyFromZeroAndCanBeCopied()
    {
        var live = new RuntimeBindingSlot<ulong>[1];
        Assert.False(live[0].TryRead(out _));
        live[0].Set(0);
        Assert.True(live[0].TryRead(out var zero));
        Assert.Equal(0UL, zero);
        var prepared = (RuntimeBindingSlot<ulong>[])live.Clone();
        prepared[0].Set(42);
        Assert.True(live[0].TryRead(out var unchanged));
        Assert.Equal(0UL, unchanged);
        Assert.True(prepared[0].TryRead(out var next));
        Assert.Equal(42UL, next);
    }

    [Fact]
    public void CallReturnAndAbortUseOneLifoContract()
    {
        var frames = new RuntimeActivations<object>();
        var outer = new object();
        var inner = new object();
        frames.Enter(outer, 2);
        frames.Enter(inner, 2);
        Assert.Same(outer, frames.Caller);
        Assert.Throws<InvalidOperationException>(() => frames.Enter(new object(), 2));
        Assert.Throws<InvalidOperationException>(() => frames.Close(outer, false, null, () => { }));
        object? resumed = null;
        bool completed = false;
        frames.Close(inner, false, value => resumed = value, () => completed = true);
        Assert.Same(outer, resumed);
        Assert.False(completed);
        frames.Enter(inner, 2);
        resumed = null;
        frames.Close(inner, true, value => resumed = value, () => completed = true);
        Assert.Null(resumed);
        Assert.Same(outer, frames.Peek());
        frames.Close(outer, true, null, () => completed = true);
        Assert.True(completed);
        Assert.Equal(0, frames.Count);
    }
}
