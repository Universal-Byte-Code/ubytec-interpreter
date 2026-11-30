using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableAggregateProcessSourceTests
{
    private const string DynamicSource = """
        process A = Producer
        process B = Consumer
        medium M
        shared M.Counter : t_uint64 = 7UL
        grant A M.Counter read
        grant A M create 1 write : [t_int64:2]
        grant B M resolve read+retire : [t_int64:2]
        A >-> B : [t_int64:2]&[M] dynamic
        module (name:"aggregate-process",version:"0.1",author:"Ubytec")
        {
            func Producer() -> t_int64
            {
                [t_int64:2]&[M] d = create_M_int64_2(pack(12, 42))
                @d = pack(12, 99)
                call send_B(@d)
                return 0
            }
            func Consumer() -> t_int64
            {
                [t_int64:2]&[M] d = receive_A()
                t_int64 result = project(@@d, 1)
                call retire_M_int64_2(@d)
                return @result
            }
        }
        """;

    [Fact]
    public void DynamicSourceCompilesClosedMixedMediumAndExecutes()
    {
        var batch = PortableTypedProcessSource.Compile(DynamicSource);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.Single(plan.Topology!.Media!);
        var aggregate = Assert.Single(plan.Topology.AllAggregateMedia());
        Assert.Equal(0, aggregate.ScalarMediumIndex);
        Assert.True(Assert.Single(aggregate.Edges).AllowCreated);
        var serial = PortableTypedProcessSource.Run(batch);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedProcessSource.Run(batch, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, x => Assert.Null(x.Fault));
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(99L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
    }

    [Fact]
    public void StaticSourceUsesQualifiedDesignationAndIndependentMedium()
    {
        const string source = """
            process A = Producer
            process B = Consumer
            medium M
            medium N
            shared M.Pair : [t_int64:2] = pack(-73, 42)
            shared N.Pair : [t_int64:2] = pack(12, 99)
            grant A M.Pair write
            grant B M.Pair read
            grant A N.Pair read
            A >-> B : [t_int64:2]&[M]
            module (name:"static-aggregate",version:"0.1",author:"Ubytec")
            {
                func Producer() -> t_int64
                {
                    M.Pair[1] = 123
                    call send_B(M.Pair)
                    return @N.Pair[1]
                }
                func Consumer() -> t_int64
                {
                    [t_int64:2]&[M] d = receive_A()
                    return @(@d)[1]
                }
            }
            """;
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.Equal(2, plan.Topology!.AllAggregateMedia().Count);
        var execution = PortableTypedProcessSource.Run(batch, parallel: true);
        using var snapshot = execution.Snapshot;
        Assert.All(execution.Results, x => Assert.Null(x.Fault));
        Assert.Equal(99L, execution.Results[0].Value!.Value.Bits);
        Assert.Equal(123L, execution.Results[1].Value!.Value.Bits);
    }

    [Fact]
    public void MissingOrWrongAggregateAuthorityIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            DynamicSource.Replace("grant B M resolve read+retire : [t_int64:2]", "")));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() => PortableTypedProcessSource.Compile(
            DynamicSource.Replace("grant A M create 1 write : [t_int64:2]", "grant A M create 1 write : [t_int64:3]")));
    }
}
