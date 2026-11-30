using Ubytec.Language.Portable;
using Xunit;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedProcessSourceTests
{
    private const string Source = """
        process A = Producer
        process B = Consumer
        A >-> B : t_uint64
        module (name:"processes",version:"0.1",author:"Ubytec")
        {
            func Producer() -> t_uint64
            {
                call send_B(73UL)
                return 0UL
            }
            func Consumer() -> t_uint64
            {
                return receive_A()
            }
        }
        """;

    [Theory]
    [InlineData("A >-> B", 1)]
    [InlineData("B <-< A", 1)]
    [InlineData("A <-> B", 2)]
    public void ProcessOperatorsLowerToExecutableDirectionalRelations(string relation, int edges)
    {
        var batch = PortableTypedProcessSource.Compile(Source.Replace("A >-> B", relation));
        Assert.Equal(edges, batch.Pipes.Count);
        Assert.Contains(new PortableTypedPipeGrant(0, 1), batch.Pipes);
        Assert.Empty(batch.Plan.Imports!);
        Assert.Contains(batch.Plan.Functions[batch.Entries[0]].Code, i => i.Operation == Op.Send && i.Argument == 1);
        Assert.Contains(batch.Plan.Functions[batch.Entries[1]].Code, i => i.Operation == Op.Receive && i.Argument == 0);
        var run = PortableTypedProcessSource.Run(batch, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, x => Assert.Null(x.Fault));
        Assert.Equal(73L, run.Results[1].Value!.Value.Bits);
        var sent = Assert.Single(run.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend));
        var received = Assert.Single(run.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive));
        Assert.Contains(sent.Id, received.Effect!.Dependencies);
        var serial = PortableTypedProcessSource.Run(batch);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void RelationDirectionAndEndpointIdentityAreNotScalarOperations()
    {
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(Source.Replace("A >-> B", "B >-> C")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(Source.Replace("A >-> B", "A <-> A")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(Source.Replace("A >-> B : t_uint64",
            "A >-> B : t_uint64\nB <-< A : t_uint64")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(Source.Replace("A >-> B : t_uint64", "A >-> B : t_uint64&")));
    }

    [Fact]
    public void AHelperCannotBorrowAnotherProcessRelation()
    {
        string source = Source.Replace("process B = Consumer", "process B = Consumer\nprocess C = Producer");
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(source));
    }
}
