using Ubytec.Language.Operations;
using Xunit;

namespace Ubytec.Tests;

public sealed class RuntimeActivationsTests
{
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
