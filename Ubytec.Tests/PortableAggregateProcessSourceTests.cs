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
                [t_int64:2]&[M] d = create_M_int64_2(pack(12, 42));
                @d = pack(12, 99);
                call send_B(@d);
                return 0;
            }
            func Consumer() -> t_int64
            {
                [t_int64:2]&[M] d = receive_A();
                t_int64 result = project(@@d, 1);
                call retire_M_int64_2(@d);
                return @result;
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
                    M.Pair[1] = 123;
                    call send_B(M.Pair);
                    return @N.Pair[1];
                }
                func Consumer() -> t_int64
                {
                    [t_int64:2]&[M] d = receive_A();
                    return @(@d)[1];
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

    [Fact]
    public void StaticComponentGrantsDoNotAuthorizeParentOrSibling()
    {
        const string source = """
            process A = Writer
            process B = Reader
            medium M
            shared M.Pair : [t_int64:2] = pack(12, 42)
            grant A M.Pair[1] write
            grant B M.Pair[1] read
            A >-> B : [t_int64:2]&[M]
            module (name:"component-authority",version:"0.1",author:"Ubytec")
            {
                func Writer() -> t_int64
                {
                    M.Pair[1] = 123;
                    call send_B(M.Pair);
                    return 0;
                }
                func Reader() -> t_int64
                {
                    [t_int64:2]&[M] d = receive_A();
                    return @(@d)[1];
                }
            }
            """;
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        var medium = Assert.Single(plan.Topology!.AllAggregateMedia());
        Assert.All(medium.Slots!, slot => Assert.Equal(0, (int)slot.Rights));
        Assert.All(medium.Slots!, slot => Assert.Equal(1, Assert.Single(slot.Leaves!).Leaf));
        var serial = PortableTypedProcessSource.Run(batch);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedProcessSource.Run(batch, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, x => Assert.Null(x.Fault));
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(123L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var write = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateWrite);
        Assert.Null(write.Effect!.Aggregate!.Before);
        foreach (string forbidden in new[] { "return @(@d)[0]", "return project(@@d, 1)" })
        {
            var denied = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(
                source.Replace("return @(@d)[1]", forbidden)));
            using var snapshot = denied.Snapshot;
            Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
            Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
        }
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            source.Replace("M.Pair[1] write", "M.Pair[2] write")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            source.Replace("M.Pair[1] write", "M.Pair[1] retire")));
    }

    [Fact]
    public void DynamicComponentPoliciesRemainIndependentAcrossDelivery()
    {
        string source = DynamicSource
            .Replace("create 1 write : [t_int64:2]", "create 1 identity : [t_int64:2] leaves 1:write")
            .Replace("resolve read+retire : [t_int64:2]", "resolve identity : [t_int64:2] leaves 1:read")
            .Replace("@d = pack(12, 99)", "(@d)[1] = 99")
            .Replace("t_int64 result = project(@@d, 1)", "t_int64 result = @(@d)[1]")
            .Replace("call retire_M_int64_2(@d);", "");
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        var medium = Assert.Single(plan.Topology!.AllAggregateMedia());
        var creator = Assert.Single(medium.Creators);
        var receiver = Assert.Single(medium.Receivers);
        Assert.Equal(0, (int)creator.Rights);
        Assert.Equal(0, (int)receiver.Rights);
        Assert.Equal(1, Assert.Single(creator.Leaves!).Leaf);
        Assert.Equal(1, Assert.Single(receiver.Leaves!).Leaf);
        var serial = PortableTypedProcessSource.Run(batch);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedProcessSource.Run(batch, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, x => Assert.Null(x.Fault));
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(99L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var write = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateWrite);
        Assert.Null(write.Effect!.Aggregate!.Before);
        foreach (string forbidden in new[] { "@(@d)[0]", "project(@@d, 1)" })
        {
            var denied = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(
                source.Replace("t_int64 result = @(@d)[1]", "t_int64 result = " + forbidden)));
            using var snapshot = denied.Snapshot;
            Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
            Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
        }
        var deniedWrite = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(
            source.Replace("(@d)[1] = 99", "(@d)[0] = 99")));
        using var deniedWriteSnapshot = deniedWrite.Snapshot;
        Assert.IsType<InvalidDataException>(deniedWrite.Results[0].Fault);
        Assert.DoesNotContain(deniedWrite.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateWrite);
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            source.Replace("leaves 1:write", "leaves 1:write,1:read")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            source.Replace("leaves 1:write", "leaves 2:write")));
    }

    [Fact]
    public void DynamicComponentPipeTransmitsOnlySelectedIdentity()
    {
        string source = DynamicSource
            .Replace("create 1 write : [t_int64:2]", "create 1 identity : [t_int64:2] leaves 1:write")
            .Replace("resolve read+retire : [t_int64:2]", "resolve identity : [t_int64:2] leaves 1:read")
            .Replace("[t_int64:2]&[M] dynamic", "[t_int64:2]&[M] dynamic component")
            .Replace("@d = pack(12, 99)", "(@d)[1] = 99")
            .Replace("call send_B(@d)", "call send_B((@d)[1])")
            .Replace("[t_int64:2]&[M] d = receive_A()", "t_int64&[M] d = receive_A()")
            .Replace("t_int64 result = project(@@d, 1)", "t_int64 result = @@d")
            .Replace("call retire_M_int64_2(@d);", "");
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.True(Assert.Single(Assert.Single(plan.Topology!.AllAggregateMedia()).Edges).Component);
        var serial = PortableTypedProcessSource.Run(batch);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedProcessSource.Run(batch, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, x => Assert.Null(x.Fault));
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(99L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var send = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receive = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(1, send.Effect!.AggregateMessage!.Leaf);
        Assert.Equal(send.Effect.AggregateMessage.Location, receive.Effect!.AggregateMessage!.Location);
        Assert.Equal(1, receive.Effect.AggregateMessage.Leaf);
        Assert.Contains(send.Id, receive.Effect.Dependencies);
        var denied = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(
            source.Replace("leaves 1:read", "leaves 0:read")));
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
        Assert.DoesNotContain(denied.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
    }

    [Fact]
    public void StaticComponentPipePreservesMultiDigitPathAndIndependentAuthority()
    {
        const string source = """
            process A = Writer
            process B = Reader
            medium M
            shared M.Pair : [t_int64:12] = pack(0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11)
            grant A M.Pair[10] write
            grant B M.Pair[10] read
            A >-> B : [t_int64:12]&[M] component
            module (name:"static-component",version:"0.1",author:"Ubytec")
            {
                func Writer() -> t_int64
                {
                    M.Pair[10] = 123;
                    call send_B(M.Pair[10]);
                    return 0;
                }
                func Reader() -> t_int64
                {
                    t_int64&[M] d = receive_A();
                    return @@d;
                }
            }
            """;
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        var medium = Assert.Single(plan.Topology!.AllAggregateMedia());
        var edge = Assert.Single(medium.Edges);
        Assert.True(edge.Component);
        Assert.False(edge.AllowCreated);
        Assert.All(medium.Slots!, slot =>
        {
            Assert.Equal(0, (int)slot.Rights);
            Assert.Equal(10, Assert.Single(slot.Leaves!).Leaf);
        });
        var serial = PortableTypedProcessSource.Run(batch);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedProcessSource.Run(batch, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, x => Assert.Null(x.Fault));
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(123L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var send = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receive = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(10, send.Effect!.AggregateMessage!.Leaf);
        Assert.Equal(10, receive.Effect!.AggregateMessage!.Leaf);
        Assert.Equal(send.Effect.AggregateMessage.Location, receive.Effect.AggregateMessage.Location);
        Assert.Contains(send.Id, receive.Effect.Dependencies);

        // A component channel transports identity, not the sender's write grant.
        var deniedWrite = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(
            source.Replace("return @@d", "(@d) = 456;\n                    return 0")));
        using var deniedWriteSnapshot = deniedWrite.Snapshot;
        Assert.IsType<InvalidDataException>(deniedWrite.Results[1].Fault);
        Assert.Single(deniedWrite.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateWrite);

        // A static endpoint's identity-only parent grant does not authorize sibling reads.
        var deniedSibling = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(
            source.Replace("return @@d", "return @M.Pair[11]")));
        using var deniedSiblingSnapshot = deniedSibling.Snapshot;
        Assert.IsType<InvalidDataException>(deniedSibling.Results[1].Fault);
        Assert.DoesNotContain(deniedSibling.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead);
    }

    [Theory]
    [InlineData("A >-> B")]
    [InlineData("B <-< A")]
    public void OrdinaryAggregateRelationCompilesAndExecutesWithoutMedium(string relation)
    {
        string source = """
            process A = Producer
            process B = Consumer
            RELATION : [t_int64:2]
            module (name:"value-pipe",version:"0.1",author:"Ubytec")
            {
                func Producer() -> t_int64
                {
                    [t_int64:2] value = pack(12, 42);
                    call send_B(@value);
                    value[1] = 99;
                    return @value[1];
                }
                func Consumer() -> t_int64
                {
                    [t_int64:2] value = receive_A();
                    return @value[1];
                }
            }
            """.Replace("RELATION", relation);
        var batch = PortableTypedProcessSource.Compile(source);
        PortableBinaryVerifier.Verify(batch.Image);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.Empty(plan.Topology!.AllAggregateMedia());
        Assert.Empty(plan.Topology.Media!);
        Assert.Empty(plan.Topology.Pipes);
        var edge = Assert.Single(plan.Topology.AggregateValuePipes!);
        Assert.Equal(0, edge.Source);
        Assert.Equal(1, edge.Destination);
        Assert.Contains(plan.Functions.SelectMany(f => f.Code), i => i.Operation == PortableTypedOperation.SendAggregateValue);
        Assert.Contains(plan.Functions.SelectMany(f => f.Code), i => i.Operation == PortableTypedOperation.ReceiveAggregateValue);
        var serial = PortableTypedTemporal.RunProcessModule(batch.Image);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.RunProcessModule(batch.Image, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.All(serial.Results, x => Assert.Null(x.Fault));
        Assert.All(parallel.Results, x => Assert.Null(x.Fault));
        Assert.Equal(99L, parallel.Results[0].Value!.Value.Bits);
        Assert.Equal(42L, parallel.Results[1].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        var send = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receive = Assert.Single(parallel.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(send.Effect!.AggregateValueMessage, receive.Effect!.AggregateValueMessage);
        Assert.Contains(send.Id, receive.Effect!.Dependencies);
        Assert.Null(receive.Effect.AggregateMessage);
        foreach (string invalid in new[] { " dynamic", " component", "\nA >-> B : t_int64" })
            Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
                source.Replace(relation + " : [t_int64:2]", relation + " : [t_int64:2]" + invalid)));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() => PortableTypedProcessSource.Compile(
            source.Replace("send_B(@value)", "send_B(value)")));
    }
}
