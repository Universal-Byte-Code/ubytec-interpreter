using Ubytec.Language.Portable;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableTemporalSharedEffectsTests
{
    private const PortableSharedRights All = PortableSharedRights.Read | PortableSharedRights.Write | PortableSharedRights.Atomic;
    private static PortableTurnProposal Mem(PortableTurnKey k, PortableTurnKind kind, PortableSharedLocationId id,
        ulong operand = 0, ulong expected = 0) => new(k, kind, Shared: new(id, operand, expected));
    private static PortableTurnProposal Msg(PortableTurnKey k, PortableTurnKind kind, PortableRuntimeContextId peer,
        ulong payload = 0) => new(k, kind, Message: new(peer, payload));
    private static PortableTurnProposal End(PortableTurnKey k) => new(k, PortableTurnKind.Terminate);

    [Theory]
    [InlineData(PortableTurnKind.SharedWrite)]
    [InlineData(PortableTurnKind.SharedAdd)]
    [InlineData(PortableTurnKind.SharedCompareExchange)]
    [InlineData(PortableTurnKind.SharedRead)]
    [InlineData(PortableTurnKind.Send)]
    [InlineData(PortableTurnKind.Receive)]
    [InlineData(PortableTurnKind.SampleClock)]
    [InlineData(PortableTurnKind.SleepUntil)]
    [InlineData(PortableTurnKind.Spawn)]
    public void SecretResourceInteractionDeniesSubsequentPublicEffects(PortableTurnKind kind)
    {
        using var c = new PortableTemporalCoordinator(source: () => 1);
        var a = c.CreateContext(clock: true, timer: true);
        var b = c.CreateContext();
        var secret = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
        var clear = c.CreateSharedLocation(0);
        c.GrantShared(a, secret, All);
        c.GrantShared(a, clear, All);
        c.GrantChannel(a, b);
        c.GrantChannel(b, a);
        c.RunRound(k => k.Context == a ? Mem(k, PortableTurnKind.SharedRead, secret)
            : new(k, PortableTurnKind.Yield));
        int before = c.Events.Count;
        Assert.Throws<UnauthorizedAccessException>(() => c.RunRound(k =>
        {
            if (k.Context != a) return new(k, PortableTurnKind.Yield);
            return kind switch
            {
                PortableTurnKind.Send => Msg(k, kind, b, 42),
                PortableTurnKind.Receive => Msg(k, kind, b),
                PortableTurnKind.SampleClock or PortableTurnKind.Spawn => new(k, kind),
                PortableTurnKind.SleepUntil => new(k, kind, 42),
                PortableTurnKind.SharedRead => Mem(k, kind, clear),
                _ => Mem(k, kind, clear, 42)
            };
        }, parallel: true));
        Assert.Equal(before, c.Events.Count);
        Assert.Equal(0, c.QueuedMessageCount);
        Assert.Equal(0, c.BlockedReceiveCount);
    }

    [Fact]
    public void TypedReleaseSlotResolvesOnlyHostAdmittedAuthorityAndReplays()
    {
        static PortableTemporalSnapshot Run(PortableTemporalCoordinator c, bool parallel)
        {
            var a = c.CreateContext();
            var x = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
            c.GrantShared(a, x, All);
            c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, x), parallel);
            var source = c.Events[^1];
            var cap = c.GrantDeclassification(a, source.Id, c.Round + 1);
            var u64 = EntityType.Of(PrimitiveType.UInt64);
            var i64 = EntityType.Of(PrimitiveType.Int64);
            Assert.Throws<UnauthorizedAccessException>(() => c.BindReleaseSlot(a,
                new(7, EntityAuthorityOperation.Release, i64, i64), cap));
            Assert.Throws<UnauthorizedAccessException>(() => c.BindReleaseSlot(a,
                new(7, EntityAuthorityOperation.Read, new EntityType.Designation(u64), u64), cap));
            var signature = new EntityAuthoritySignature(7, EntityAuthorityOperation.Release, u64, u64);
            c.BindReleaseSlot(a, signature, cap);
            Assert.Throws<InvalidOperationException>(() => c.BindReleaseSlot(a, signature, cap));
            c.RunRound(k => new(k, PortableTurnKind.Declassify, ReleaseSlot: 7), parallel);
            Assert.Equal(42UL, c.Events[^1].Effect!.Value);
            Assert.Equal(PortableEventVisibility.Public, c.Events[^1].Visibility);
            Assert.Contains(source.Id, c.Events[^1].Effect!.Dependencies);
            c.RunRound(End, parallel);
            return c.Capture();
        }
        using var serial = new PortableTemporalCoordinator();
        using var expected = Run(serial, false);
        using var replay = new PortableTemporalCoordinator(replay: expected.Observations);
        using var actual = Run(replay, true);
        replay.VerifyReplayComplete(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnboundOrRevokedReleaseSlotCannotPublish(bool revoked)
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext();
        var x = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
        c.GrantShared(a, x, All);
        c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, x));
        if (revoked)
        {
            var cap = c.GrantDeclassification(a, c.Events[^1].Id, c.Round + 1);
            var u64 = EntityType.Of(PrimitiveType.UInt64);
            c.BindReleaseSlot(a, new(7, EntityAuthorityOperation.Release, u64, u64), cap);
            c.RevokeDeclassification(cap);
        }
        int prior = c.Events.Count;
        Assert.Throws<UnauthorizedAccessException>(() =>
            c.RunRound(k => new(k, PortableTurnKind.Declassify, ReleaseSlot: 7)));
        Assert.Equal(prior, c.Events.Count);
    }

    [Fact]
    public void DeclassificationReleasesExactObservationWithoutLoweringContext()
    {
        static PortableTemporalSnapshot Run(PortableTemporalCoordinator c, bool parallel)
        {
            var a = c.CreateContext();
            var secret = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
            c.GrantShared(a, secret, All);
            c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, secret), parallel);
            var source = c.Events[^1];
            Assert.Equal(PortableEventVisibility.Secret, source.Visibility);
            var grant = c.GrantDeclassification(a, source.Id, c.Round + 1);
            c.RunRound(k => new(k, PortableTurnKind.Declassify, Release: grant), parallel);
            var release = c.Events[^1];
            Assert.Equal(PortableEventVisibility.Public, release.Visibility);
            Assert.Equal(PortableTemporalEffectKind.Declassify, release.Effect!.Kind);
            Assert.Equal(42UL, release.Effect.Value);
            Assert.Contains(source.Id, release.ProjectPublic().Dependencies);
            Assert.Null(c.ProjectPublicTimeline().Single(x => x.Id == source.Id).PublicEvent);
            c.RunRound(End, parallel);
            Assert.Equal(PortableEventVisibility.Secret, c.Events[^1].Visibility);
            return c.Capture();
        }
        using var a = new PortableTemporalCoordinator();
        using var expected = Run(a, false);
        using var b = new PortableTemporalCoordinator(replay: expected.Observations);
        using var actual = Run(b, true);
        b.VerifyReplayComplete(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleaseSlotPreservesOriginalObservationAfterResourceChanges(bool parallel)
    {
        using var c = new PortableTemporalCoordinator();
        var context = c.CreateContext();
        var secret = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
        c.GrantShared(context, secret, All);
        c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, secret), parallel);
        var original = c.Events[^1];
        var capability = c.GrantDeclassification(context, original.Id, c.Round + 3);
        var u64 = EntityType.Of(PrimitiveType.UInt64);
        c.BindReleaseSlot(context, new(7, EntityAuthorityOperation.Release, u64, u64), capability);
        c.RunRound(k => Mem(k, PortableTurnKind.SharedWrite, secret, 99), parallel);
        Assert.Throws<UnauthorizedAccessException>(() =>
            c.GrantDeclassification(context, c.Events[^1].Id, c.Round + 1));
        c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, secret), parallel);
        var later = c.Events[^1];
        Assert.Equal(99UL, later.Effect!.Value);
        c.RunRound(k => new(k, PortableTurnKind.Declassify, ReleaseSlot: 7), parallel);
        var released = c.Events[^1];
        Assert.Equal(42UL, released.Effect!.Value);
        Assert.Equal(original.Id, Assert.Single(released.Effect.Dependencies));
        Assert.DoesNotContain(later.Id, released.Effect.Dependencies);
        var publicOrder = c.ProjectPublicTimeline();
        Assert.Null(publicOrder.Single(e => e.Id == original.Id).PublicEvent);
        Assert.Null(publicOrder.Single(e => e.Id == later.Id).PublicEvent);
        c.RunRound(End, parallel);
        Assert.Equal(PortableEventVisibility.Secret, c.Events[^1].Visibility);
    }

    [Theory]
    [InlineData("wrong-type")]
    [InlineData("missing-evidence")]
    [InlineData("inconsistent-value")]
    public void ReleaseSlotRejectsNonUInt64OrInvalidResourceEvidence(string scenario)
    {
        using var c = new PortableTemporalCoordinator();
        var context = c.CreateContext();
        // Trusted private test fixture: simulate an admitted observation
        // from a future labelled typed adapter. No guest can mint this row.
        c.RunScalarRound(k => k, (k, _) =>
        {
            c.ClassifyScalarTurn(k, PortableEventVisibility.Secret);
            var id = c.Identity.AllocateEffect(k.Context);
            var primitive = scenario == "wrong-type" ? PrimitiveType.Int64 : PrimitiveType.UInt64;
            PortableSharedEffectData? detail = scenario == "missing-evidence" ? null :
                new(1, 42, 42, 0, 0, 0, 0, false, primitive);
            c.Publication.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.SharedRead,
                k.Round, scenario == "inconsistent-value" ? 99UL : 42UL, [], Shared: detail),
                PortableEventVisibility.Secret);
        }, false);
        var source = c.Events[^1].Id;
        if (scenario == "wrong-type")
        {
            var capability = c.GrantDeclassification(context, source, c.Round + 1);
            var u64 = EntityType.Of(PrimitiveType.UInt64);
            Assert.Throws<UnauthorizedAccessException>(() =>
                c.BindReleaseSlot(context, new(7, EntityAuthorityOperation.Release, u64, u64), capability));
        }
        else
            Assert.Throws<UnauthorizedAccessException>(() => c.GrantDeclassification(context, source, c.Round + 1));
        Assert.DoesNotContain(c.ProjectPublicTimeline(), e => e.PublicEvent?.Effect?.Kind == PortableTemporalEffectKind.Declassify);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReleaseSlotAliasesShareOneConsumptionOrRevocation(bool parallel, bool revoke)
    {
        using var c = new PortableTemporalCoordinator();
        var context = c.CreateContext();
        var secret = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
        c.GrantShared(context, secret, All);
        c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, secret), parallel);
        var cap = c.GrantDeclassification(context, c.Events[^1].Id, c.Round + 2);
        var u64 = EntityType.Of(PrimitiveType.UInt64);
        c.BindReleaseSlot(context, new(7, EntityAuthorityOperation.Release, u64, u64), cap);
        c.BindReleaseSlot(context, new(8, EntityAuthorityOperation.Release, u64, u64), cap);

        if (revoke)
        {
            c.RevokeDeclassification(cap);
            c.RevokeDeclassification(cap); // idempotent
        }
        else
            c.RunRound(k => new(k, PortableTurnKind.Declassify, ReleaseSlot: 7), parallel);

        int prior = c.Events.Count;
        Assert.Throws<UnauthorizedAccessException>(() =>
            c.RunRound(k => new(k, PortableTurnKind.Declassify, ReleaseSlot: 8), parallel));
        Assert.Equal(prior, c.Events.Count);
        Assert.Equal(revoke ? 0 : 1,
            c.ProjectPublicTimeline().Count(e => e.PublicEvent?.Effect?.Kind == PortableTemporalEffectKind.Declassify));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleaseExpiryIsInclusiveForCommitButNotForNewSlotBinding(bool parallel)
    {
        using var c = new PortableTemporalCoordinator();
        var context = c.CreateContext();
        var secret = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
        c.GrantShared(context, secret, All);
        c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, secret), parallel);
        var source = c.Events[^1].Id;
        ulong deadline = c.Round + 1;
        var expired = c.GrantDeclassification(context, source, deadline);
        var usable = c.GrantDeclassification(context, source, deadline);
        var u64 = EntityType.Of(PrimitiveType.UInt64);
        c.BindReleaseSlot(context, new(7, EntityAuthorityOperation.Release, u64, u64), usable);
        c.RunRound(k => new(k, PortableTurnKind.Declassify, ReleaseSlot: 7), parallel);
        Assert.Equal(deadline, c.Round);
        Assert.Equal(42UL, c.Events[^1].Effect!.Value);
        Assert.Throws<UnauthorizedAccessException>(() =>
            c.BindReleaseSlot(context, new(8, EntityAuthorityOperation.Release, u64, u64), expired));
        int prior = c.Events.Count;
        Assert.Throws<UnauthorizedAccessException>(() =>
            c.RunRound(k => new(k, PortableTurnKind.Declassify, Release: expired), parallel));
        Assert.Equal(prior, c.Events.Count);
    }

    [Fact]
    public void ReleaseCapabilityCannotCrossSessionsWithEqualOrdinals()
    {
        using var first = new PortableTemporalCoordinator();
        using var second = new PortableTemporalCoordinator();
        static (PortableRuntimeContextId Context, PortableDeclassificationCapability Capability) Prepare(
            PortableTemporalCoordinator coordinator)
        {
            var context = coordinator.CreateContext();
            var secret = coordinator.CreateSharedLocation(42, PortableEventVisibility.Secret);
            coordinator.GrantShared(context, secret, All);
            coordinator.RunRound(k => Mem(k, PortableTurnKind.SharedRead, secret));
            return (context, coordinator.GrantDeclassification(context, coordinator.Events[^1].Id,
                coordinator.Round + 1));
        }
        var a = Prepare(first);
        var b = Prepare(second);
        Assert.Equal(a.Capability.Ordinal, b.Capability.Ordinal);
        Assert.Equal(a.Context.Ordinal, b.Context.Ordinal);
        Assert.NotEqual(a.Context.Session, b.Context.Session);
        var u64 = EntityType.Of(PrimitiveType.UInt64);
        Assert.Throws<UnauthorizedAccessException>(() =>
            second.BindReleaseSlot(b.Context, new(7, EntityAuthorityOperation.Release, u64, u64), a.Capability));
        Assert.Throws<UnauthorizedAccessException>(() => second.RevokeDeclassification(a.Capability));
        // Rejected foreign authority did not revoke or consume the real grant.
        second.RunRound(k => new(k, PortableTurnKind.Declassify, Release: b.Capability));
        Assert.Equal(42UL, second.Events[^1].Effect!.Value);
    }

    [Theory]
    [InlineData("reused")]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("foreign")]
    [InlineData("wrong-context")]
    [InlineData("raw-value")]
    public void InvalidDeclassificationCannotPublish(string failure)
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext();
        var b = c.CreateContext();
        var secret = c.CreateSharedLocation(42, PortableEventVisibility.Secret);
        c.GrantShared(a, secret, All);
        c.GrantShared(b, secret, All);
        c.RunRound(k => Mem(k, PortableTurnKind.SharedRead, secret));
        var source = c.Events.First(e => e.Id.Context == a && e.Effect?.Kind == PortableTemporalEffectKind.SharedRead);
        var cap = c.GrantDeclassification(a, source.Id, c.Round + (failure == "reused" ? 2UL : 1UL));
        if (failure == "revoked") c.RevokeDeclassification(cap);
        if (failure == "expired") c.RunRound(k => new(k, PortableTurnKind.Yield));
        if (failure == "reused") c.RunRound(k => k.Context == a
            ? new(k, PortableTurnKind.Declassify, Release: cap) : new(k, PortableTurnKind.Yield));
        if (failure == "foreign") cap = new PortableDeclassificationCapability(1);
        int prior = c.Events.Count;
        Action execute = () => c.RunRound(k => (failure == "wrong-context" ? k.Context == b : k.Context == a)
            ? new(k, PortableTurnKind.Declassify, Value: failure == "raw-value" ? 99UL : 0UL, Release: cap)
            : new(k, PortableTurnKind.Yield));
        if (failure == "raw-value") Assert.Throws<InvalidDataException>(execute);
        else Assert.Throws<UnauthorizedAccessException>(execute);
        Assert.DoesNotContain(c.Events.Skip(prior), e => e.Effect?.Kind == PortableTemporalEffectKind.Declassify);
    }

    [Fact]
    public void SecretEmptyReceiveTaintsCancellationAndLaterContextEffects()
    {
        using var c = new PortableTemporalCoordinator();
        var receiver = c.CreateContext();
        var sender = c.CreateContext();
        c.GrantChannel(sender, receiver, PortableEventVisibility.Secret);
        c.RunRound(k => k.Context == receiver ? Msg(k, PortableTurnKind.Receive, sender) : End(k));
        Assert.Equal(1, c.BlockedReceiveCount);
        c.QueueAdmission(new(1, 2, PortableAdmissionKind.CancelWait, receiver.Ordinal));
        c.RunRound(k => new(k, PortableTurnKind.Yield));
        c.RunRound(End);
        var effects = c.Events.Where(e => e.Id.Context == receiver).ToArray();
        Assert.Equal(new[] { PortableTemporalEffectKind.ReceiveCancel, PortableTemporalEffectKind.Yield,
            PortableTemporalEffectKind.ContextTerminated }, effects.Select(e => e.Effect!.Kind));
        Assert.All(effects, e => Assert.Equal(PortableEventVisibility.Secret, e.Visibility));
        using var snapshot = c.Capture();
        Assert.Contains(snapshot.Contexts, row => row.Contains("\"Visibility\":1"));
    }

    [Fact]
    public void SecretResourcesKeepCommitOrderAndReplayWithoutPublicPayloads()
    {
        static PortableTemporalSnapshot Run(bool parallel, PortableTemporalCoordinator c)
        {
            var a = c.CreateContext();
            var b = c.CreateContext();
            var x = c.CreateSharedLocation(40, PortableEventVisibility.Secret);
            c.GrantShared(a, x, All);
            c.GrantShared(b, x, PortableSharedRights.Read);
            c.GrantChannel(a, b, PortableEventVisibility.Secret);
            c.RunRound(k => k.Context == a ? Mem(k, PortableTurnKind.SharedAdd, x, 2)
                : Mem(k, PortableTurnKind.SharedRead, x), parallel);
            c.RunRound(k => k.Context == a ? Msg(k, PortableTurnKind.Send, b, 42)
                : Msg(k, PortableTurnKind.Receive, a), parallel);
            c.RunRound(End, parallel);
            var effects = c.Events.Where(e => e.Effect?.Shared is not null || e.Effect?.Message is not null).ToArray();
            Assert.Equal(4, effects.Length);
            Assert.All(effects, e =>
            {
                Assert.Equal(PortableEventVisibility.Secret, e.Visibility);
                Assert.Equal(42UL, e.Effect!.Value);
                Assert.Null(c.ProjectPublicTimeline().Single(x => x.Id == e.Id).PublicEvent);
            });
            Assert.Contains(effects[0].Id, effects[1].Effect!.Dependencies);
            Assert.Contains(effects[2].Id, effects[3].Effect!.Dependencies);
            return c.Capture();
        }

        using var serialCoordinator = new PortableTemporalCoordinator();
        using var serial = Run(false, serialCoordinator);
        using var replayCoordinator = new PortableTemporalCoordinator(replay: serial.Observations);
        using var replay = Run(true, replayCoordinator);
        replayCoordinator.VerifyReplayComplete(serial);
        Assert.Equal(serial.Resources.ToArray(), replay.Resources.ToArray());
        Assert.IsType<PortableSnapshotResources>(serial.Resources);
        serialCoordinator.Dispose();
        Assert.Contains(serial.Resources, row => row.Contains("\"Value\":42"));
        var retained = serial.Resources;
        serial.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = retained[0]; });
    }

    [Fact]
    public void SecretResourceCipherAuthenticatesVersionAndChannelCoordinates()
    {
        using var cipher = new PortableResourceCipher();
        var secret = cipher.Seal(42, PortableEventVisibility.Secret, 1, 7, 0, 2);
        Assert.Equal(0UL, secret.Clear);
        Assert.Equal(42UL, cipher.Open(secret, PortableEventVisibility.Secret, 1, 7, 0, 2));
        Assert.Throws<System.Security.Cryptography.AuthenticationTagMismatchException>(() =>
            cipher.Open(secret, PortableEventVisibility.Secret, 1, 7, 0, 3));
        Assert.Throws<System.Security.Cryptography.AuthenticationTagMismatchException>(() =>
            cipher.Open(secret, PortableEventVisibility.Secret, 2, 7, 0, 2));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
            cipher.Open(secret, PortableEventVisibility.Public, 1, 7, 0, 2));
        cipher.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cipher.Open(secret, PortableEventVisibility.Secret, 1, 7, 0, 2));
    }

    [Fact]
    public void VersionedReadsAndAtomicOperationsFollowCommitOrder()
    {
        static PortableTemporalSnapshot Run(PortableTemporalCoordinator c, bool parallel)
        {
            var a = c.CreateContext();
            var b = c.CreateContext();
            var d = c.CreateContext();
            var x = c.CreateSharedLocation(0);
            c.GrantShared(a, x, All); c.GrantShared(b, x, All);
            c.GrantShared(d, x, PortableSharedRights.Read);
            c.RunRound(k =>
            {
                if (k.Context == a && parallel) Thread.Sleep(10);
                return k.Context == a ? Mem(k, PortableTurnKind.SharedAdd, x, 1)
                    : k.Context == b ? Mem(k, PortableTurnKind.SharedCompareExchange, x, 10, 1)
                    : Mem(k, PortableTurnKind.SharedRead, x);
            }, parallel);
            var effects = c.Events.Where(e => e.Effect!.Shared is not null).ToArray();
            Assert.Equal(new ulong[] { 1, 10, 10 }, effects.Select(e => e.Effect!.Shared!.After));
            Assert.Equal(new ulong[] { 1, 2, 2 }, effects.Select(e => e.Effect!.Shared!.AfterVersion));
            Assert.Contains(effects[0].Id, effects[1].Effect!.Dependencies);
            Assert.Contains(effects[1].Id, effects[2].Effect!.Dependencies);
            c.RunRound(k => k.Context == a ? Mem(k, PortableTurnKind.SharedCompareExchange, x, 99, 0)
                : k.Context == b ? Mem(k, PortableTurnKind.SharedWrite, x, 7)
                : Mem(k, PortableTurnKind.SharedRead, x), parallel);
            effects = c.Events.Where(e => e.Effect!.Shared is not null).ToArray();
            Assert.False(effects[3].Effect!.Shared!.Written);
            Assert.Equal(2UL, effects[3].Effect!.Shared!.AfterVersion);
            Assert.Equal(effects[1].Id, Assert.Single(effects[4].Effect!.Dependencies));
            Assert.Equal(3UL, effects[4].Effect!.Shared!.AfterVersion);
            Assert.Equal(effects[4].Id, Assert.Single(effects[5].Effect!.Dependencies));
            c.RunRound(End, parallel);
            return c.Capture();
        }

        var serial = Run(new(), false);
        var concurrent = Run(new(), true);
        Assert.Equal(serial.Trace.ToArray(), concurrent.Trace.ToArray());
        Assert.Equal(serial.Resources.ToArray(), concurrent.Resources.ToArray());
        var replay = new PortableTemporalCoordinator(replay: serial.Observations);
        Run(replay, true);
        replay.VerifyReplayComplete(serial);
        Assert.Throws<InvalidDataException>(() => replay.VerifyReplayComplete(serial with { Resources = [] }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReceiveOrderAndFifoAreIndependentOfWorkerTiming(bool receiverFirst)
    {
        var c = new PortableTemporalCoordinator();
        var first = c.CreateContext(); var second = c.CreateContext();
        var receiver = receiverFirst ? first : second;
        var sender = receiverFirst ? second : first;
        c.GrantChannel(sender, receiver);
        c.RunRound(k => k.Context == receiver ? Msg(k, PortableTurnKind.Receive, sender)
            : Msg(k, PortableTurnKind.Send, receiver, 11), parallel: true);
        Assert.Equal(receiverFirst ? 1 : 0, c.BlockedReceiveCount);
        Assert.Equal(receiverFirst ? 1 : 0, c.QueuedMessageCount);
        Assert.Equal(receiverFirst ? 0 : 1, c.Events.Count(e => e.Effect!.Kind == PortableTemporalEffectKind.MessageReceive));
        c.RunRound(k => k.Context == sender ? Msg(k, PortableTurnKind.Send, receiver, 22)
            : receiverFirst ? throw new InvalidOperationException("Retained receive must not invoke worker")
            : Msg(k, PortableTurnKind.Receive, sender), parallel: true);
        if (receiverFirst)
            c.RunRound(k => k.Context == receiver ? Msg(k, PortableTurnKind.Receive, sender) : End(k));
        var sends = c.Events.Where(e => e.Effect!.Kind == PortableTemporalEffectKind.MessageSend).ToArray();
        var receives = c.Events.Where(e => e.Effect!.Kind == PortableTemporalEffectKind.MessageReceive).ToArray();
        Assert.Equal(new ulong[] { 11, 22 }, receives.Select(e => e.Effect!.Message!.Payload));
        Assert.Equal(new ulong[] { receiverFirst ? 2UL : 1UL, receiverFirst ? 3UL : 2UL },
            receives.Select(e => e.Effect!.Round));
        for (int i = 0; i < 2; i++)
        {
            Assert.Contains(sends[i].Id, receives[i].Effect!.Dependencies);
            Assert.True(receives[i].LogicalTime > sends[i].LogicalTime);
        }
        Assert.Equal(0, c.QueuedMessageCount);
        Assert.Equal(0, c.BlockedReceiveCount);
        c.RunRound(End);
    }

    [Fact]
    public void EmptyReceiveConsumesNoEventAndCanBeCancelledAtJournalBoundary()
    {
        var c = new PortableTemporalCoordinator();
        var a = c.CreateContext(); var b = c.CreateContext();
        c.GrantChannel(b, a);
        c.RunRound(k => k.Context == a ? Msg(k, PortableTurnKind.Receive, b) : End(k));
        Assert.Equal(1, c.BlockedReceiveCount);
        Assert.DoesNotContain(c.Events, e => e.Id.Context == a);
        Assert.Equal(PortableRoundState.Quiescent, c.RunRound(_ => throw new InvalidOperationException()));
        c.QueueAdmission(new(1, 10, PortableAdmissionKind.CancelWait, a.Ordinal));
        Assert.Equal(PortableRoundState.Terminated, c.RunRound(End));
        Assert.Equal(10UL, c.Round);
        var cancel = c.Events.Single(e => e.Effect!.Kind == PortableTemporalEffectKind.ReceiveCancel);
        var admission = c.Events.Single(e => e.Effect!.Kind == PortableTemporalEffectKind.CancelAdmission);
        Assert.Contains(admission.Id, cancel.Effect!.Dependencies);
        Assert.Equal(1UL, cancel.Id.Sequence);
        Assert.Equal(0, c.BlockedReceiveCount);
    }

    [Fact]
    public void DeniedAndExhaustedEffectsDoNotCommitOrMutate()
    {
        var c = new PortableTemporalCoordinator();
        var a = c.CreateContext();
        var x = c.CreateSharedLocation(9);
        c.GrantShared(a, x, PortableSharedRights.Read);
        Assert.Throws<UnauthorizedAccessException>(() => c.RunRound(k => Mem(k, PortableTurnKind.SharedAdd, x, 1)));
        Assert.Single(c.Events);

        var foreign = new PortableTemporalCoordinator();
        foreign.CreateContext();
        Assert.Throws<UnauthorizedAccessException>(() => foreign.RunRound(k => Mem(k, PortableTurnKind.SharedRead, x)));
        Assert.Single(foreign.Events);

        var bounded = new PortableTemporalCoordinator(maxMessages: 1);
        var source = bounded.CreateContext(); var destination = bounded.CreateContext();
        bounded.GrantChannel(source, destination);
        bounded.RunRound(k => k.Context == source ? Msg(k, PortableTurnKind.Send, destination, 3)
            : new(k, PortableTurnKind.Yield));
        int count = bounded.Events.Count;
        Assert.Throws<InvalidOperationException>(() => bounded.RunRound(k => k.Context == source
            ? Msg(k, PortableTurnKind.Send, destination, 4) : new(k, PortableTurnKind.Yield)));
        Assert.Equal(count, bounded.Events.Count);
        Assert.Equal(1, bounded.QueuedMessageCount);

        var denied = new PortableTemporalCoordinator();
        var self = denied.CreateContext();
        Assert.Throws<UnauthorizedAccessException>(() => denied.RunRound(k => Msg(k, PortableTurnKind.Send, self, 1)));
        Assert.Single(denied.Events);
    }

    [Fact]
    public void ReplayPreservesUndeliveredQueuesAndBlockedRequests()
    {
        static void Run(PortableTemporalCoordinator c)
        {
            var a = c.CreateContext(); var b = c.CreateContext(); var d = c.CreateContext();
            c.GrantChannel(a, b); c.GrantChannel(d, b);
            c.RunRound(k => k.Context == a ? Msg(k, PortableTurnKind.Send, b, 42)
                : k.Context == b ? Msg(k, PortableTurnKind.Receive, d) : End(k));
            c.RunRound(k => k.Context == a ? End(k) : throw new InvalidOperationException("Blocked request was lost"));
            Assert.Equal(PortableRoundState.Quiescent, c.RunRound(_ => throw new InvalidOperationException()));
            Assert.Equal(1, c.QueuedMessageCount);
            Assert.Equal(1, c.BlockedReceiveCount);
        }
        var live = new PortableTemporalCoordinator();
        Run(live);
        var expected = live.Capture();
        var replay = new PortableTemporalCoordinator(replay: expected.Observations);
        Run(replay);
        replay.VerifyReplayComplete(expected);
    }
}
