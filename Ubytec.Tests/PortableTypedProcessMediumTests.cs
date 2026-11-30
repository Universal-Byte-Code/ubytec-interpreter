using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableTypedProcessMediumTests
{
    private const string Source = """
        process A = First
        process B = Second
        medium M
        shared M.Counter : t_uint64 = 10UL
        grant A M.Counter atomic
        grant B M.Counter atomic
        module (name:"medium",version:"0.1",author:"Ubytec")
        {
            func First() -> t_uint64 => add_M_Counter(2UL);
            func Second() -> t_uint64 => add_M_Counter(3UL);
        }
        """;

    [Fact]
    public void SourceMediumSurvivesBinaryRoundtripAndOrderedExecution()
    {
        var batch = PortableTypedProcessSource.Compile(Source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        var medium = Assert.Single(plan.Topology!.Media!);
        Assert.Equal("M", medium.Name);
        Assert.Equal(new PortableTypedProcessResource("Counter", 10UL), Assert.Single(medium.Resources));
        Assert.Equal(2, medium.Grants.Count);
        Assert.Equal(medium.Grants[0].DomainBinder, medium.Grants[1].DomainBinder);
        var payload = PortableTypedBinary.EncodePayload(plan);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(payload)));
        Assert.Equal(batch.Image, PortableTypedProcessSource.Compile(Source).Image);
        var run = PortableTypedTemporal.RunProcessModule(batch.Image, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, x => Assert.Null(x.Fault));
        Assert.Equal(12L, run.Results[0].Value!.Value.Bits);
        Assert.Equal(15L, run.Results[1].Value!.Value.Bits);
        var effects = run.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.SharedAdd).ToArray();
        Assert.Equal(2, effects.Length);
        Assert.Contains(effects[0].Id, effects[1].Effect!.Dependencies);
        Assert.Throws<InvalidDataException>(() => PortableTypedProcessSource.Compile(
            Source.Replace("grant B M.Counter atomic", "grant B M.Counter read")));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        {
            Topology = plan.Topology with { Media = [medium with { Grants = [medium.Grants[0]] }] }
        }));
    }

    [Fact]
    public void BinaryTopologyRetainsDesignationContractAndIndependentAuthority()
    {
        var a = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var b = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
        var u = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
        var da = u.Designate(new EntityDomain.CommonMedium(a));
        var db = u.Designate(new EntityDomain.CommonMedium(b));
        var producer = new PortableTypedFunction([], 0, u, [new(Op.SharedDesignate, 7, LiteralType: da),
            new(Op.SendDesignation, 1, LiteralType: da), new(Op.Push, LiteralType: u, LiteralBits: 0), new(Op.Return)]);
        var consumer = new PortableTypedFunction([], 0, u, [new(Op.ReceiveDesignation, 0, LiteralType: db),
            new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedProcessMedium("M", [new("X", 73UL)],
            [new(0, 7, 0, 0, a), new(1, 99, 0, PortableSharedRights.Read, b)]);
        var topology = new PortableTypedProcessTopology([new("A", 0), new("B", 1)], [new(0, 1, a, b)], [medium]);
        var plan = new PortableTypedBinaryPlan(-1, [producer, consumer], Topology: topology);
        byte[] ast = PortableBinaryCodec.Encode(new(0, 0,
            [new((ushort)PortableModuleSectionKind.SemanticAst, PortableModuleSectionFlags.Critical, "{}"u8.ToArray())], null));
        byte[] image = PortableTypedBinary.EncodeModule(ast, plan);
        var run = PortableTypedTemporal.RunProcessModule(image);
        using var snapshot = run.Snapshot;
        Assert.All(run.Results, x => Assert.Null(x.Fault));
        Assert.Equal(73L, run.Results[1].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        {
            Topology = topology with { Pipes = [new(0, 1, b, a)] }
        }));
        var noRead = plan with { Topology = topology with
        {
            Media = [medium with { Grants = [medium.Grants[0], medium.Grants[1] with { Rights = 0 }] }]
        } };
        var denied = PortableTypedTemporal.RunProcessModule(PortableTypedBinary.EncodeModule(ast, noRead));
        using var deniedSnapshot = denied.Snapshot;
        Assert.Null(denied.Results[0].Fault);
        Assert.IsType<InvalidDataException>(denied.Results[1].Fault);
    }
}
