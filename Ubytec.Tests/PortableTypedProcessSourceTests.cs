using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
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
                call send_B(73UL);
                return 0UL;
            }
            func Consumer() -> t_uint64
            {
                return receive_A();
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
        var sent = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var received = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Contains(sent.Id, received.Effect!.Dependencies);
        var decoded = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.Equal(batch.Plan.Topology!.Processes.ToArray(), decoded.Topology!.Processes.ToArray());
        Assert.Equal(batch.Pipes.ToArray(), decoded.Topology.Pipes.ToArray());
        var payload = PortableTypedBinary.EncodePayload(decoded);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(PortableTypedBinary.DecodePayload(payload)));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(batch.Image));
        Assert.Throws<InvalidDataException>(() => PortableTypedModuleLinker.Link([new("batch", batch.Image)], "batch"));
        using var session = new PortableTypedReference.Session(temporalExecution: true);
        Assert.Throws<InvalidDataException>(() => session.Load("batch", batch.Image));
        var serial = PortableTypedTemporal.RunProcessModule(batch.Image);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompiledProcessExecutionIndexesRealPipeEventsWithoutChangingReplay(bool parallel)
    {
        var batch = PortableTypedProcessSource.Compile(Source);
        var baseline = PortableTypedTemporal.RunProcessModule(batch.Image, parallel: parallel);
        using var expected = baseline.Snapshot;
        Assert.Equal(0, baseline.IndexedCausalEvents);
        foreach (var mode in new[] { PortableLiveCausalMode.Sparse, PortableLiveCausalMode.Adaptive, PortableLiveCausalMode.Verify })
        {
            var run = PortableTypedProcessSource.Run(batch, parallel: parallel, causalMode: mode);
            using var snapshot = run.Snapshot;
            Assert.All(run.Results, result => Assert.Null(result.Fault));
            Assert.Equal(73L, run.Results[1].Value!.Value.Bits);
            Assert.Equal(baseline.Events.Count, run.IndexedCausalEvents);
            Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, snapshot.Trace));
            var sent = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
            var received = Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
            Assert.Contains(sent.Id, received.Effect!.Dependencies);
        }
    }

    [Theory]
    [InlineData(false, 128, false)]
    [InlineData(true, 128, false)]
    [InlineData(false, 128, true)]
    [InlineData(true, 128, true)]
    [InlineData(false, 7, true)]
    [InlineData(true, 7, true)]
    public void BinaryProcessClosedReferencePolicyPreservesAdmissionAndReplay(bool parallel, int fuel,
        bool verify)
    {
        var mode = verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Disabled;
        var batch = PortableTypedProcessSource.Compile(Source.Replace("return receive_A();",
            "t_uint64 received = receive_A();\n                return @received;"));
        var baseline = PortableTypedTemporal.RunProcessModule(batch.Image, fuel: fuel, parallel: parallel,
            causalMode: mode);
        using var expected = baseline.Snapshot;
        var optimized = PortableTypedTemporal.RunProcessModule(batch.Image, fuel: fuel, parallel: parallel,
            causalMode: mode, closedReferenceOptimizations: true);
        using var actual = optimized.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.True(PortableSnapshotResources.ReplayEquals(expected.Resources, actual.Resources));
        Assert.Equal(expected.Journal.ToArray(), actual.Journal.ToArray());
        Assert.Equal(expected.Pending.ToArray(), actual.Pending.ToArray());
        Assert.Equal(expected.Round, actual.Round);
        Assert.Equal(baseline.IndexedCausalEvents, optimized.IndexedCausalEvents);
        Assert.Equal(baseline.Events.Count, optimized.Events.Count);
        for (int i = 0; i < baseline.Results.Count; i++)
        {
            Assert.Equal(baseline.Results[i].Value, optimized.Results[i].Value);
            Assert.Equal(baseline.Results[i].RemainingFuel, optimized.Results[i].RemainingFuel);
            Assert.Equal(baseline.Results[i].Fault?.GetType(), optimized.Results[i].Fault?.GetType());
            Assert.Equal(baseline.Results[i].Fault?.Message, optimized.Results[i].Fault?.Message);
            Assert.Equal(0L, baseline.Results[i].OrdinaryTurnReceipts);
        }
        if (fuel == 128)
        {
            Assert.All(optimized.Results, result => Assert.Null(result.Fault));
            Assert.Equal(73L, optimized.Results[1].Value!.Value.Bits);
            Assert.True(optimized.Results[1].OrdinaryTurnReceipts > 0);
            var sent = Assert.Single(optimized.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
            var received = Assert.Single(optimized.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
            Assert.Contains(sent.Id, received.Effect!.Dependencies);
        }
    }

    [Fact]
    public void BinaryTopologyIsVerifiedIndependentlyOfSource()
    {
        var batch = PortableTypedProcessSource.Compile(Source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        var topology = plan.Topology!;
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        {
            Topology = topology with { Pipes = [new(1, 0)] }
        }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        {
            Topology = topology with { Processes = [topology.Processes[0], topology.Processes[0]] }
        }));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with { Entry = batch.Entries[0] }));
        // Locate the topology immediately before the final link binding.
        byte[] payload = PortableTypedBinary.EncodePayload(plan);
        int edge = payload.Length - PortableTypedOpcodeCatalog.LinkBinding.Length - 4 - 10;
        var invalid = (byte[])payload.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(edge), 2);
        Assert.Throws<InvalidDataException>(() => PortableTypedRawVerifier.Verify(invalid));
        var reversed = (byte[])payload.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(reversed.AsSpan(edge), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(reversed.AsSpan(edge + 4), 0);
        PortableTypedRawVerifier.Verify(reversed);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(reversed));
    }

    [Fact]
    public void CliCompilesAndRunsWithoutSourceOrExternalTopology()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ubytec-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string source = Path.Combine(directory, "batch.ubc"), image = Path.Combine(directory, "batch.ubcm");
            File.WriteAllText(source, Source);
            Assert.Equal(0, CommandLineDriver.Run(["--compile-processes", source, "-o", image]));
            File.Delete(source);
            Assert.Equal(0, CommandLineDriver.Run(["--verify-module", image]));
            Assert.Equal(1, CommandLineDriver.Run(["--run-typed", image]));
            Assert.Equal(0, CommandLineDriver.Run(["--run-processes", image, "--parallel"]));
            Assert.Equal(PortableTypedProcessSource.Compile(Source).Image, File.ReadAllBytes(image));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void SignedPayloadPreservesTypeThroughSourceAndBinary()
    {
        string source = Source.Replace("t_uint64", "t_int64").Replace("73UL", "-73L").Replace("0UL", "0L");
        var batch = PortableTypedProcessSource.Compile(source);
        var plan = PortableTypedBinary.DecodeModule(batch.Image);
        Assert.Equal(PrimitiveType.Int64, Assert.Single(plan.Topology!.Pipes).PayloadType);
        var result = PortableTypedTemporal.RunProcessModule(batch.Image, parallel: true);
        using var snapshot = result.Snapshot;
        Assert.All(result.Results, x => Assert.Null(x.Fault));
        Assert.Equal(-73L, result.Results[1].Value!.Value.Bits);
        Assert.Equal(PrimitiveType.Int64, result.Results[1].Value!.Value.Type);
        Assert.All(result.Events.Where(e => e.Effect?.Message is not null),
            e => Assert.Equal(PrimitiveType.Int64, e.Effect!.Message!.PayloadType));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.EncodePayload(plan with
        {
            Topology = plan.Topology with { Pipes = [new(0, 1)] }
        }));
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
