using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class RuntimeParticipantDispatchTests
{
    [Fact]
    public void DenseDispatchUsesExactSessionAndOffsetWithoutOrdinalAliasing()
    {
        var session = Guid.NewGuid();
        PortableRuntimeContextId At(ulong ordinal) => new(session, ordinal);
        var dispatch = new RuntimeParticipantDispatch<int>([At(91), At(92), At(93)], [3, 5, 7]);
        Assert.True(dispatch.IsDense);
        Assert.Equal(3, dispatch.Resolve(At(91)));
        Assert.Equal(7, dispatch.Resolve(At(93)));
        Assert.Throws<KeyNotFoundException>(() => dispatch.Resolve(At(90)));
        Assert.Throws<KeyNotFoundException>(() => dispatch.Resolve(At(94)));
        Assert.Throws<KeyNotFoundException>(() => dispatch.Resolve(At(ulong.MaxValue)));
        Assert.Throws<KeyNotFoundException>(() => dispatch.Resolve(new(Guid.NewGuid(), 91)));
        var end = new RuntimeParticipantDispatch<int>([At(ulong.MaxValue - 1), At(ulong.MaxValue)], [1, 2]);
        Assert.True(end.IsDense);
        Assert.Equal(2, end.Resolve(At(ulong.MaxValue)));
        Assert.Throws<KeyNotFoundException>(() => end.Resolve(At(0)));
    }

    [Fact]
    public void SparseDispatchPreservesExactAdmissionMapping()
    {
        var session = Guid.NewGuid();
        PortableRuntimeContextId At(ulong ordinal) => new(session, ordinal);
        var dispatch = new RuntimeParticipantDispatch<string>([At(10), At(3), At(20)], ["a", "b", "c"]);
        Assert.False(dispatch.IsDense);
        Assert.Equal("b", dispatch.Resolve(At(3)));
        Assert.Equal("a", dispatch.Resolve(At(10)));
        Assert.Equal("c", dispatch.Resolve(At(20)));
        Assert.Throws<KeyNotFoundException>(() => dispatch.Resolve(At(11)));
        Assert.Throws<KeyNotFoundException>(() => dispatch.Resolve(new(Guid.NewGuid(), 10)));
        Assert.Throws<ArgumentException>(() => new RuntimeParticipantDispatch<int>([At(1), At(1)], [1, 2]));
    }
}
