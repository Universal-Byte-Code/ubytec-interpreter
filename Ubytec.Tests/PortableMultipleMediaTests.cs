using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableMultipleMediaTests
{
    private const string Source = """
        process A = Producer
        process B = Consumer
        medium M
        medium N
        shared M.X : t_uint64 = 73UL
        shared N.X : t_uint64 = 11UL
        grant A M.X identity
        grant A N.X read
        grant B M.X read
        grant B N.X read
        A >-> B : t_uint64&[M]
        module (name:"media",version:"0.1",author:"Ubytec")
        {
            func Producer() -> t_uint64
            {
                call send_B(M.X);
                return @N.X;
            }
            func Consumer() -> t_uint64
            {
                t_uint64&[M] d receive_A();
                return @@d + @N.X;
            }
        }
        """;

    [Fact]
    public void SeparateNamespacesAndSharedTemporalCoordinator()
    {
        var batch = PortableTypedProcessSource.Compile(Source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.Equal(new[] { "M", "N" }, plan.Topology!.Media!.Select(m => m.Name));
        var payload = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(payload)));
        Assert.Equal(batch.Image, PortableTypedProcessSource.Compile(Source).Image);
        var run = PortableTypedTemporal.RunProcessModule(batch.Image, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, x => Assert.Null(x.Fault));
        Assert.Equal(11L, run.Results[0].Value!.Value.Bits);
        Assert.Equal(84L, run.Results[1].Value!.Value.Bits);
        var serial = PortableTypedTemporal.RunProcessModule(batch.Image);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
        var m = EntityDomain.SourceBinder("M");
        var n = EntityDomain.SourceBinder("N");
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        {
            Topology = plan.Topology with { Pipes = [new(0, 1, m, n)] }
        }));
        var media = plan.Topology.Media!;
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        {
            Topology = plan.Topology with { Media = [media[0], media[1] with
            {
                Grants = media[1].Grants.Select(g => g with { DomainBinder = m }).ToArray()
            }] }
        }));
    }

    [Fact]
    public void SameCoordinatorDoesNotAdmitCrossMediumChannel()
    {
        var a = EntityDomain.SourceBinder("A");
        var b = EntityDomain.SourceBinder("B");
        var u = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
        var f = new PortableTypedFunction([], 0, u, [new(Op.Push, LiteralType: u, LiteralBits: 0), new(Op.Return)]);
        var one = new PortableTypedCommonMedium([7UL], [new(0, 0, 0, 0, a)]);
        var two = new PortableTypedCommonMedium([7UL], [new(1, 0, 0, 0, b)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([f], [0, 0],
            pipes: [new(0, 1, a, b)], media: [one, two]));
        var collision = new PortableTypedCommonMedium([7UL], [new(0, 1, 0, 0, a)]);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([f], [0], media: [one, collision]));
    }

    [Fact]
    public void DomainMismatchAndMissingResolutionAreRejected()
    {
        Assert.ThrowsAny<Exception>(() => PortableTypedProcessSource.Compile(Source.Replace("send_B(M.X)", "send_B(N.X)")));
        Assert.ThrowsAny<Exception>(() => PortableTypedProcessSource.Compile(Source.Replace("grant A N.X read", "")));
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(Source.Replace("medium N", "medium M")));
    }
}
