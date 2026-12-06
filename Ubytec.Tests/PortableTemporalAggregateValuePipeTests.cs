using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class PortableTemporalAggregateValuePipeTests
{
    private static PortableAggregateContract Contract(PrimitiveType primitive = PrimitiveType.Int32, int extent = 2) =>
        PortableAggregateContract.Bind(StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(primitive), 8), (ulong)extent),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());

    private static PortableAggregateValue Value(PortableAggregateContract contract, long first) =>
        new(contract, [new(PrimitiveType.Int32, first), new(PrimitiveType.Int32, 42)]);

    [Fact]
    public void ValueChannelNeedsNoMediumAndRetainsSendSnapshot()
    {
        static PortableTemporalSnapshot Run(PortableTemporalCoordinator coordinator, bool parallel)
        {
            var a = coordinator.CreateContext();
            var b = coordinator.CreateContext();
            var contract = Contract();
            coordinator.GrantAggregateValueChannel(b, a, contract);
            var original = Value(contract, 7);
            var replaced = original.Replace(0, new(PrimitiveType.Int32, 99));
            coordinator.RunScalarRound(k => k.Context == b, (key, send) =>
            {
                var result = coordinator.CommitAggregateValuePipe(key, send ? a : b, send, contract, send ? original : null);
                Assert.Equal(!send, result.Waiting);
            }, parallel);
            Assert.Equal(1, coordinator.QueuedMessageCount);
            coordinator.RunScalarRound(k => k.Context == b, (key, send) =>
            {
                var result = coordinator.CommitAggregateValuePipe(key, send ? a : b, send, contract, send ? replaced : null);
                if (!send) Assert.Equal(7L, result.Value!.Read(0).Bits);
            }, parallel);
            Assert.Equal(1, coordinator.QueuedMessageCount);
            coordinator.RunScalarRound(k => k.Context == b, (key, sender) =>
            {
                if (sender) coordinator.TerminateScalar(key);
                else Assert.Equal(99L, coordinator.CommitAggregateValuePipe(key, b, false, contract).Value!.Read(0).Bits);
            }, parallel);
            Assert.Equal(0, coordinator.QueuedMessageCount);
            var sends = coordinator.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend).ToArray();
            var receives = coordinator.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive).ToArray();
            var wait = Assert.Single(coordinator.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceiveWait);
            Assert.Equal(2, sends.Length);
            Assert.Equal(2, receives.Length);
            for (int i = 0; i < sends.Length; i++)
            {
                Assert.Equal(sends[i].Effect!.AggregateValueMessage, receives[i].Effect!.AggregateValueMessage);
                Assert.Contains(sends[i].Id, receives[i].Effect!.Dependencies);
                Assert.Null(receives[i].Effect!.AggregateMessage);
                Assert.Null(receives[i].Effect!.DesignationMessage);
            }
            Assert.Contains(wait.Id, receives[0].Effect!.Dependencies);
            Assert.NotEqual(sends[0].Effect!.AggregateValueMessage!.ContentDigest, sends[1].Effect!.AggregateValueMessage!.ContentDigest);
            coordinator.RunRound(k => new(k, PortableTurnKind.Terminate), parallel);
            return coordinator.Capture();
        }

        using var serial = new PortableTemporalCoordinator();
        using var expected = Run(serial, false);
        using var replay = new PortableTemporalCoordinator(replay: expected.Observations);
        using var actual = Run(replay, true);
        replay.VerifyReplayComplete(expected);
    }

    [Fact]
    public void ChannelRejectsCompetingKindsAndWrongContractBeforePublishing()
    {
        using var coordinator = new PortableTemporalCoordinator();
        var a = coordinator.CreateContext();
        var b = coordinator.CreateContext();
        var contract = Contract();
        coordinator.GrantAggregateValueChannel(a, b, contract);
        Assert.Throws<InvalidOperationException>(() => coordinator.GrantChannel(a, b));
        Assert.Throws<InvalidDataException>(() => coordinator.GrantAggregateValueChannel(a, b, contract));
        int before = coordinator.Events.Count;
        var wrong = Contract(PrimitiveType.Int32, 3);
        Assert.Throws<InvalidDataException>(() => coordinator.RunScalarRound(k => k.Context == a,
            (key, send) => { _ = coordinator.CommitAggregateValuePipe(key, b, send, wrong, send ? Value(contract, 1) : null); }, false));
        Assert.Equal(before, coordinator.Events.Count);
        Assert.Equal(0, coordinator.QueuedMessageCount);
    }
}
