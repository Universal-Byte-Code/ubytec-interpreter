using Ubytec.Language.Exceptions;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableSourceDesignationPipeTests
{
    private const string Source = """
        process A = Producer
        process B = Consumer
        medium M
        shared M.X : t_uint64 = 73UL
        grant A M.X identity
        grant B M.X read
        A >-> B : t_uint64&[M]
        module (name:"domainpipes",version:"0.1",author:"Ubytec")
        {
            func Producer() -> t_uint64
            {
                t_uint64&[M] d M.X;
                call send_B(@d);
                return 0UL;
            }
            func Consumer() -> t_uint64
            {
                t_uint64&[M] d receive_A();
                return @@d;
            }
        }
        """;

    [Theory]
    [InlineData("A >-> B", 1)]
    [InlineData("B <-< A", 1)]
    [InlineData("A <-> B", 2)]
    public void SourceRelationTransmitsDesignationWithoutAReadLoan(string relation, int edges)
    {
        var batch = PortableTypedProcessSource.Compile(Source.Replace("A >-> B", relation));
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.Equal(edges, plan.Topology!.Pipes.Count);
        var binder = EntityDomain.SourceBinder("M");
        Assert.All(plan.Topology.Pipes, e =>
        {
            Assert.Equal(binder, e.SourceBinder);
            Assert.Equal(binder, e.DestinationBinder);
        });
        Assert.Contains(plan.Functions[batch.Entries[0]].Code, i => i.Operation == Op.SendDesignation);
        Assert.Contains(plan.Functions[batch.Entries[1]].Code, i => i.Operation == Op.ReceiveDesignation);
        Assert.Empty(plan.Imports!);
        var run = PortableTypedTemporal.RunProcessModule(batch.Image, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, x => Assert.Null(x.Fault));
        Assert.Equal(73L, run.Results[1].Value!.Value.Bits);
        var send = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receive = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(send.Effect!.DesignationMessage, receive.Effect!.DesignationMessage);
        Assert.Contains(send.Id, receive.Effect.Dependencies);
        var serial = PortableTypedTemporal.RunProcessModule(batch.Image);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void QualifiedDesignatorCanBeSentWithoutIntermediateBinding()
    {
        var source = Source.Replace("t_uint64&[M] d M.X", "nop")
            .Replace("call send_B(@d)", "call send_B(M.X)");
        var run = PortableTypedProcessSource.Run(PortableTypedProcessSource.Compile(source));
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, x => Assert.Null(x.Fault));
        Assert.Equal(73L, run.Results[1].Value!.Value.Bits);
    }

    [Fact]
    public void ReceiverDoesNotInheritAuthorityAndLocalDesignationCannotEscape()
    {
        var batch = PortableTypedProcessSource.Compile(Source.Replace("grant B M.X read", "grant B M.X identity"));
        var run = PortableTypedTemporal.RunProcessModule(batch.Image);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.IsType<InvalidDataException>(run.Results[1].Fault);
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            Source.Replace("A >-> B : t_uint64&[M]", "A >-> B : t_uint64&[N]")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            Source.Replace("A >-> B : t_uint64&[M]", "A >-> B : t_uint64&")));
        Assert.Throws<SyntaxException>(() => PortableTypedProcessSource.Compile(
            Source.Replace("call send_B(@d)", "call send_B(d)")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            Source.Replace("grant B M.X read", "")));
    }
}
