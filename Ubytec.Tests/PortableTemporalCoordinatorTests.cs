using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableTemporalCoordinatorTests
{
    private static PortableTurnProposal Turn(PortableTurnKey key, PortableTurnKind kind, ulong value = 0) =>
        new(key, kind, value);

    [Fact]
    public void ExclusiveRegionBudgetIsBoundedByFuelQuantumCapacityAndNextAdmission()
    {
        using var c = new PortableTemporalCoordinator(maxEvents: 600);
        var context = c.CreateContext();
        Assert.Equal(0, c.GetExclusiveTypedRegionBudget(context, 0, 100));
        Assert.Equal(0, c.GetExclusiveTypedRegionBudget(context, 100, 0));
        Assert.Equal(17, c.GetExclusiveTypedRegionBudget(context, 50, 17));
        Assert.Equal(256, c.GetExclusiveTypedRegionBudget(context, 500, 500));
        Assert.Throws<ArgumentOutOfRangeException>(() => c.GetExclusiveTypedRegionBudget(context, -1, 1));
        c.QueueAdmission(new(1, 4, PortableAdmissionKind.CancelContext, context.Ordinal));
        Assert.Equal(3, c.GetExclusiveTypedRegionBudget(context, 100, 100));
        Assert.Equal(0UL, c.Round);
        Assert.Single(c.Events);
        Assert.Empty(c.Journal);
        c.RunRound(k => Turn(k, PortableTurnKind.Yield));
        Assert.Equal(2, c.GetExclusiveTypedRegionBudget(context, 100, 100));
        c.RunRound(k => Turn(k, PortableTurnKind.Yield));
        c.RunRound(k => Turn(k, PortableTurnKind.Yield));
        Assert.Equal(0, c.GetExclusiveTypedRegionBudget(context, 100, 100));
        c.RunRound(k => Turn(k, PortableTurnKind.Yield));
        Assert.Equal(0, c.GetExclusiveTypedRegionBudget(context, 100, 100));

        using var limited = new PortableTemporalCoordinator(maxEvents: 4);
        var other = limited.CreateContext();
        Assert.Equal(3, limited.GetExclusiveTypedRegionBudget(other, 50, 50));
        Assert.Equal(0, limited.GetExclusiveTypedRegionBudget(context, 50, 50));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ExclusiveRegionBudgetRejectsClockAndTimerAuthority(bool clock, bool timer)
    {
        using var c = new PortableTemporalCoordinator();
        var context = c.CreateContext(clock, timer);
        Assert.Equal(0, c.GetExclusiveTypedRegionBudget(context, 100, 100));
    }

    [Fact]
    public void ExclusiveRegionBudgetRejectsMultipleParticipantsAndInRoundQueries()
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext();
        c.RunRound(k =>
        {
            Assert.Throws<InvalidOperationException>(() => c.GetExclusiveTypedRegionBudget(a, 100, 100));
            return Turn(k, PortableTurnKind.Yield);
        });
        Assert.Equal(100, c.GetExclusiveTypedRegionBudget(a, 100, 100));

        using var multi = new PortableTemporalCoordinator();
        var b = multi.CreateContext();
        multi.CreateContext();
        Assert.Equal(0, multi.GetExclusiveTypedRegionBudget(b, 100, 100));
        using var liveClock = new PortableTemporalCoordinator(source: () => 0UL);
        var d = liveClock.CreateContext();
        Assert.Equal(0, liveClock.GetExclusiveTypedRegionBudget(d, 100, 100));
        using var replay = new PortableTemporalCoordinator(replay: []);
        var e = replay.CreateContext();
        Assert.Equal(0, replay.GetExclusiveTypedRegionBudget(e, 100, 100));
    }

    [Fact]
    public void CoordinatorPublishesCanonicalEmptyDependenciesAndRetainsCreationEdge()
    {
        using var c = new PortableTemporalCoordinator();
        c.EnableCausalVerification();
        var context = c.CreateContext();
        c.RunRound(k => Turn(k, PortableTurnKind.Yield));
        c.RunRound(k => Turn(k, PortableTurnKind.Yield));
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));

        var creation = Assert.Single(c.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.ContextCreated);
        var yields = c.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.Yield).ToArray();
        Assert.Equal(2, yields.Length);
        Assert.Equal(context, yields[0].Id.Context);
        Assert.Equal(creation.Id, Assert.Single(yields[0].Effect!.Dependencies));
        Assert.Same(Array.Empty<PortableRuntimeEventId>(), yields[1].Effect!.Dependencies);
        Assert.Same(Array.Empty<PortableRuntimeEventId>(), creation.Effect!.Dependencies);
        Assert.Equal(CausalRelation.Before, c.Publication.CompareCausal(creation.Id, yields[1].Id));
        Assert.Equal(CausalRelation.Before, c.Publication.CompareCausal(yields[0].Id, yields[1].Id));
        Assert.Equal(c.Events.Count, c.Publication.VerifiedCausalCount);
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Sparse)]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    public void LiveCausalVerificationFollowsActualCoordinatorPipeAndLocalOrder(int mode)
    {
        using var c = new PortableTemporalCoordinator();
        c.EnableCausalIndex((PortableLiveCausalMode)mode);
        var a = c.CreateContext();
        var b = c.CreateContext();
        c.GrantChannel(a, b);
        c.RunRound(k => k.Context == a
            ? new(k, PortableTurnKind.Send, Message: new(b, 11))
            : Turn(k, PortableTurnKind.Yield));
        c.RunRound(k => k.Context == b
            ? new(k, PortableTurnKind.Receive, Message: new(a))
            : Turn(k, PortableTurnKind.Yield));
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));
        var send = Assert.Single(c.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend);
        var receive = Assert.Single(c.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(c.Events.Count, c.Publication.VerifiedCausalCount);
        Assert.Equal(CausalRelation.Before, c.Publication.CompareCausal(send.Id, receive.Id));
        Assert.Equal(CausalRelation.After, c.Publication.CompareCausal(receive.Id, send.Id));
        Assert.Equal(CausalRelation.Equal, c.Publication.CompareCausal(send.Id, send.Id));
        // Independent graph traversal (including implicit local order)
        // checks every pair and maximal frontier, not just selected sends.
        var orders = c.ProjectPublicTimeline();
        var ancestors = new Dictionary<PortableRuntimeEventId, HashSet<PortableRuntimeEventId>>();
        var previous = new Dictionary<PortableRuntimeContextId, PortableRuntimeEventId>();
        foreach (var order in orders)
        {
            var past = new HashSet<PortableRuntimeEventId>();
            void Include(PortableRuntimeEventId parent)
            {
                past.Add(parent);
                past.UnionWith(ancestors[parent]);
            }
            if (previous.TryGetValue(order.Id.Context, out var local)) Include(local);
            foreach (var parent in order.Dependencies) Include(parent);
            ancestors.Add(order.Id, past);
            previous[order.Id.Context] = order.Id;
        }
        foreach (var left in orders)
            foreach (var right in orders)
                Assert.Equal(left.Id == right.Id ? CausalRelation.Equal :
                    ancestors[right.Id].Contains(left.Id) ? CausalRelation.Before :
                    ancestors[left.Id].Contains(right.Id) ? CausalRelation.After : CausalRelation.Concurrent,
                    c.Publication.CompareCausal(left.Id, right.Id));
        Assert.Equal(orders.Select(o => o.Id).Where(id => !ancestors.Values.Any(past => past.Contains(id)))
            .OrderBy(id => id.Context.Ordinal).ThenBy(id => id.Sequence).ToArray(), c.Publication.CausalFrontier());
        Assert.Throws<InvalidOperationException>(c.EnableCausalVerification);
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Sparse)]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    public void LiveCausalVerificationIncludesCreationAndEncryptedStructuralEdges(int mode)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex((PortableLiveCausalMode)mode);
        var a = new PortableRuntimeContextId(session, 1);
        var b = new PortableRuntimeContextId(session, ulong.MaxValue);
        var root = new PortableRuntimeEventId(a, 1);
        var child = new PortableRuntimeEventId(b, 1);
        var next = new PortableRuntimeEventId(a, 2);
        ledger.Publish(new PortableTemporalEffect(root, PortableTemporalEffectKind.Yield, 1, 123, []),
            PortableEventVisibility.Secret);
        ledger.RegisterCreation(b, root);
        ledger.Publish(new PortableTemporalEffect(child, PortableTemporalEffectKind.Yield, 2, 456, []),
            PortableEventVisibility.Secret);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(root, child));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(next,
            PortableTemporalEffectKind.Yield, 2, 0, [new(b, 2)])));
        Assert.Equal(2, ledger.VerifiedCausalCount);
        ledger.Publish(new PortableTemporalEffect(next, PortableTemporalEffectKind.Yield, 2, 0, [child, child]));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(child, next));
        Assert.Equal(next, Assert.Single(ledger.CausalFrontier()));
        Assert.Null(ledger.ProjectPublicTimeline()[0].PublicEvent);
        Assert.Null(ledger.ProjectPublicTimeline()[1].PublicEvent);
        ledger.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ledger.CompareCausal(root, child));
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Sparse)]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    public void LiveCausalCommittedCountIsIndependentOfParentCount(int mode)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex((PortableLiveCausalMode)mode);
        var a = new PortableRuntimeContextId(session, 1);
        var b = new PortableRuntimeContextId(session, 2);
        var first = new PortableRuntimeEventId(a, 1);
        var second = new PortableRuntimeEventId(a, 2);
        var third = new PortableRuntimeEventId(b, 1);
        var fourth = new PortableRuntimeEventId(b, 2);
        var fifth = new PortableRuntimeEventId(b, 3);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        Emit(first);
        Assert.Equal(1, ledger.VerifiedCausalCount);
        Emit(second);
        Assert.Equal(2, ledger.VerifiedCausalCount);
        Emit(third);
        Assert.Equal(3, ledger.VerifiedCausalCount);
        Emit(fourth, first, second);
        Assert.Equal(4, ledger.VerifiedCausalCount);
        Assert.Throws<InvalidDataException>(() => Emit(fifth, new PortableRuntimeEventId(a, 3)));
        Assert.Equal(4, ledger.VerifiedCausalCount);
        Emit(fifth);
        Assert.Equal(5, ledger.VerifiedCausalCount);
        Assert.Equal(5, ledger.EventCount);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(second, fifth));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(second, third));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveCausalBaseHistoryStoresOnlyExternalKnowledgeChanges(bool verify)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 10000, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive);
        var a = new PortableRuntimeContextId(session, 0);
        var b = new PortableRuntimeContextId(session, ulong.MaxValue);
        PortableRuntimeEventId A(ulong seq) => new(a, seq);
        PortableRuntimeEventId B(ulong seq) => new(b, seq);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        for (ulong i = 1; i <= 512; i++) Emit(A(i));
        Assert.Equal(0, ledger.StoredCausalBases);
        Emit(B(1));
        Emit(B(2), A(100));
        for (ulong i = 3; i <= 512; i++) Emit(B(i), A(100));
        Assert.Equal(1, ledger.StoredCausalBases);
        Emit(B(513), A(400));
        Emit(B(514), A(512));
        Emit(A(513), B(513));
        for (ulong i = 515; i <= 1024; i++) Emit(B(i));
        Assert.Equal(4, ledger.StoredCausalBases);
        Assert.Equal(1537, ledger.VerifiedCausalCount);
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(A(100), B(1)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(A(100), B(2)));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(A(101), B(512)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(A(400), B(513)));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(A(401), B(513)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(A(512), B(514)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(B(513), A(513)));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(B(514), A(513)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(A(512), B(1024)));
        Assert.Throws<InvalidDataException>(() => ledger.CompareCausal(A(514), B(1)));
    }

    [Theory]
    [InlineData(false, 1UL)]
    [InlineData(false, 8UL)]
    [InlineData(true, 1UL)]
    [InlineData(true, 8UL)]
    public void LiveCausalAffineChainsRetainExactHistoricalPrefixes(bool verify, ulong stride)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 10000, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive);
        const int length = 256;
        ulong first = ulong.MaxValue - (length - 1UL) * stride;
        PortableRuntimeEventId At(int i, ulong seq = 1) => new(new(session, first + (ulong)i * stride), seq);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        Emit(At(0));
        for (int i = 1; i < length; ++i)
            Emit(At(i), At(i - 1), At(0));
        Assert.Equal(1, ledger.StoredCausalAffineRuns);
        Assert.Equal(0, ledger.StoredCausalBases);
        for (int a = 0; a < length; a += 7)
            for (int b = 0; b < length; b += 11)
                Assert.Equal(a == b ? CausalRelation.Equal : a < b ? CausalRelation.Before : CausalRelation.After,
                    ledger.CompareCausal(At(a), At(b)));
        // A later local event must preserve exactly the inherited prefix,
        // not the final chain or only its own coordinate.
        Emit(At(100, 2));
        Assert.Equal(1, ledger.StoredCausalBases);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(99), At(100, 2)));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(At(101), At(100, 2)));
        // An independent incoming edge defeats the affine proof. Preserve
        // both branches via the general representation instead.
        var independent = new PortableRuntimeEventId(new(session, 1), 1);
        var independent2 = new PortableRuntimeEventId(new(session, 2), 1);
        Emit(independent);
        Emit(independent2, independent, At(length - 1));
        Assert.Equal(1, ledger.StoredCausalAffineRuns);
        Assert.Equal(2, ledger.StoredCausalBases);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(length - 1), independent2));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(At(100, 2), independent2));
        Assert.Equal(length + 3, ledger.VerifiedCausalCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveCausalAffineFamiliesSurviveInterleavedAndIrregularCommitOrder(bool verify)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 10000, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive);
        const int length = 128;
        PortableRuntimeEventId A(int i) => new(new(session, 1000UL + 8UL * (ulong)i), 1);
        PortableRuntimeEventId B(int i) => new(new(session, 1001UL + 8UL * (ulong)i), 1);
        PortableRuntimeEventId C(int i) => new(new(session, 10000UL + 3UL * (ulong)i), 1);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        Emit(A(0)); Emit(B(0)); Emit(C(0));
        for (int i = 1; i < length; ++i)
        {
            if (i % 3 == 0)
            {
                Emit(C(i), C(i - 1));
                Emit(B(i), B(i - 1));
                Emit(A(i), A(i - 1), A(0));
            }
            else
            {
                Emit(A(i), A(i - 1));
                Emit(B(i), B(i - 1));
                Emit(C(i), C(i - 1));
            }
        }
        Assert.Equal(3, ledger.StoredCausalAffineRuns);
        Assert.Equal(0, ledger.StoredCausalBases);
        for (int i = 0; i < length; i += 5)
            for (int j = 0; j < length; j += 7)
            {
                Assert.Equal(i == j ? CausalRelation.Equal : i < j ? CausalRelation.Before : CausalRelation.After,
                    ledger.CompareCausal(A(i), A(j)));
                Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(A(i), B(j)));
                Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(B(i), C(j)));
            }
        // A real join cannot be mistaken for an interleaved chain.
        var join = new PortableRuntimeEventId(new(session, 20000), 1);
        Emit(join, A(length - 1), B(length - 1));
        Assert.Equal(3, ledger.StoredCausalAffineRuns);
        Assert.Equal(1, ledger.StoredCausalBases);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(A(90), join));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(B(90), join));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(C(90), join));
    }

    [Fact]
    public void LiveCausalHierarchyRetainsIndependentFamiliesThroughFanIn()
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 4096, PortableEventDomain.Semantic);
        ledger.EnableCausalVerification();
        const int families = 20, length = 32;
        PortableRuntimeEventId At(int family, int i) => new(new(session, 257UL * (ulong)i + (ulong)family), 1);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        for (int i = 0; i < length; ++i)
            for (int family = 0; family < families; ++family)
            {
                if (i == 0) Emit(At(family, i));
                else Emit(At(family, i), At(family, i - 1));
            }
        var a = new PortableRuntimeEventId(new(session, 100000), 1);
        var b = new PortableRuntimeEventId(new(session, 100001), 1);
        var join = new PortableRuntimeEventId(new(session, 100002), 1);
        Emit(a, Enumerable.Range(0, 12).Select(f => At(f, length - 1)).ToArray());
        Emit(b, Enumerable.Range(8, 12).Select(f => At(f, length - 1)).ToArray());
        Emit(join, a, b);
        Assert.Equal(families * length + 3, ledger.VerifiedCausalCount);
        for (int f = 0; f < families; ++f)
        {
            Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(f, 15), join));
            Assert.Equal(f < 12 ? CausalRelation.Before : CausalRelation.Concurrent, ledger.CompareCausal(At(f, 15), a));
            Assert.Equal(f >= 8 ? CausalRelation.Before : CausalRelation.Concurrent, ledger.CompareCausal(At(f, 15), b));
        }
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(a, b));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveCausalLatestSeedDoesNotConfuseCommitOrderWithCausalCoverage(bool verify)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 128, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive);
        PortableRuntimeEventId At(ulong lane, ulong seq = 1) => new(new(session, lane), seq);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        Emit(At(1)); Emit(At(2), At(1)); Emit(At(3), At(2));
        Emit(At(10)); // later commit, independent causal history
        Emit(At(20), At(1), At(2), At(3), At(10));
        Emit(At(20, 2), At(2), At(10), At(3));
        Assert.Equal(4, ledger.ProjectPublicTimeline()[4].Dependencies.Count);
        Assert.Equal(3, ledger.ProjectPublicTimeline()[5].Dependencies.Count);
        foreach (ulong lane in new ulong[] { 1, 2, 3, 10 })
            Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(lane), At(20, 2)));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(At(3), At(10)));
        Assert.Equal(new[] { At(20, 2) }, ledger.CausalFrontier());
        Assert.Equal(1, ledger.StoredCausalBases);
        Assert.Equal(1, ledger.StoredCausalAffineRuns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveCausalCompletionCacheIsExactAcrossFanoutEvictionAndHistoricalReads(bool verify)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 4096, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(verify ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive);
        PortableRuntimeEventId At(ulong lane, ulong seq = 1) => new(new(session, lane), seq);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        Emit(At(1)); Emit(At(2)); Emit(At(1, 2), At(2));
        // Sequence two cannot enter the fresh affine specialization.
        for (ulong lane = 100; lane < 228; ++lane) Emit(At(lane), At(1, 2));
        Assert.Equal(127L, ledger.CausalCompletionCache.Hits);
        Assert.Equal(2L, ledger.CausalCompletionCache.Misses); // includes the initial cross-context join
        // More distinct sources than cache slots. Each old completion
        // must remain exact after eviction, including historical reads.
        for (ulong lane = 100; lane < 228; ++lane)
            Emit(At(lane, 2));
        for (ulong lane = 100; lane < 228; ++lane)
            Emit(At(lane + 1000), At(lane, 2));
        Emit(At(1, 3), At(100, 2));
        Emit(At(3000), At(1, 2));
        Emit(At(3001), At(1, 3));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(2), At(3000)));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(At(100, 2), At(3000)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(100, 2), At(3001)));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(At(227, 2), At(3001)));
        Assert.True(ledger.CausalCompletionCache.Misses > 64);
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Sparse)]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    public void LiveCausalAdmittedSeedIncludesCreationDuplicatesAndSecretEdges(int mode)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex((PortableLiveCausalMode)mode);
        PortableRuntimeEventId At(ulong lane, ulong seq = 1) => new(new(session, lane), seq);
        void Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents),
                PortableEventVisibility.Secret);
        Emit(At(1)); Emit(At(2)); Emit(At(1, 2), At(2));
        // Creation edge is injected by publication, after the caller
        // supplies a duplicate older explicit dependency.
        ledger.RegisterCreation(At(3).Context, At(1, 2));
        Emit(At(3), At(1), At(1));
        Assert.Equal(new[] { At(1), At(1, 2) }, ledger.ProjectPublicTimeline()[3].Dependencies.ToArray());
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(2), At(3)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(1, 2), At(3)));
        Assert.Equal(new[] { At(3) }, ledger.CausalFrontier());
        Assert.All(ledger.ProjectPublicTimeline(), order => Assert.Null(order.PublicEvent));
        Assert.Throws<InvalidDataException>(() => Emit(At(3, 2), At(1, 3)));
        Assert.Equal(4, ledger.VerifiedCausalCount);
        Emit(At(3, 2), At(2));
        Assert.Equal(5, ledger.VerifiedCausalCount);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(2), At(3, 2)));
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CompactOrderIsLazyAndMatchesEagerProjection(bool eager, bool verify)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        if (eager) ledger.EnableEagerOrderProjection();
        if (verify) ledger.EnableCausalVerification();
        PortableRuntimeEventId At(ulong lane, ulong seq = 1) => new(new(session, lane), seq);
        PortablePublishedEvent Emit(PortableRuntimeEventId id, PortableEventVisibility visibility,
            params PortableRuntimeEventId[] edges) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, edges), visibility);

        var root = Emit(At(1), PortableEventVisibility.Public);
        var other = Emit(At(2), PortableEventVisibility.Public);
        var parents = new[] { root.Id, other.Id };
        var join = Emit(At(3), PortableEventVisibility.Public, parents);
        parents[0] = At(999);
        var duplicate = Emit(At(3, 2), PortableEventVisibility.Public, other.Id, other.Id);
        var secret = Emit(At(4), PortableEventVisibility.Secret, join.Id);
        var child = Emit(At(5), PortableEventVisibility.Public, secret.Id);
        Assert.Equal(child.Id, ledger.LastEventId);
        Assert.Same(join, ledger.ReadCommitted(join.Id));
        Assert.Equal(join.Id, Assert.Single(ledger.ReadCommitted(secret.Id).Effect!.Dependencies));
        Assert.Equal(eager, ledger.IsOrderMaterialized(0));
        Assert.Equal(eager, ledger.IsOrderMaterialized(2));
        Assert.True(ledger.IsOrderMaterialized(3)); // distinct public projection differs from effect
        Assert.True(ledger.IsOrderMaterialized(4)); // secret always has independent order
        Assert.Equal(eager, ledger.IsOrderMaterialized(5));
        if (verify)
        {
            Assert.Equal(6, ledger.VerifiedCausalCount);
            Assert.Equal(CausalRelation.Before, ledger.CompareCausal(root.Id, child.Id));
            Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(duplicate.Id, child.Id));
            Assert.Equal(eager, ledger.IsOrderMaterialized(2));
        }
        var projected = ledger.ProjectPublicTimeline();
        var again = ledger.ProjectPublicTimeline();
        Assert.Equal(6, projected.Count);
        for (int i = 0; i < projected.Count; i++)
        {
            Assert.Same(projected[i], again[i]);
            Assert.True(ledger.IsOrderMaterialized(i));
            var expected = ledger.Events[i].ProjectPublic();
            Assert.Equal(expected.Id, projected[i].Id);
            Assert.Equal(expected.LogicalTime, projected[i].LogicalTime);
            Assert.Equal(expected.CommitSequence, projected[i].CommitSequence);
            Assert.Equal(expected.Visibility, projected[i].Visibility);
            Assert.Equal(expected.Dependencies.ToArray(), projected[i].Dependencies.ToArray());
        }
        Assert.Same(join.Effect!.Dependencies, projected[2].Dependencies);
        Assert.Equal(new[] { root.Id, other.Id }, projected[2].Dependencies.ToArray());
        Assert.Null(projected[4].PublicEvent);
        Assert.Same(child, projected[5].PublicEvent);
        ledger.Dispose();
        Assert.Null(ledger.ProjectPublicTimeline()[4].PublicEvent);
        Assert.Throws<ObjectDisposedException>(() => ledger.ReadCommitted(secret.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdmittedDistinctDependenciesShareFrozenProjectionWithoutAliasingCaller(bool secret)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 128, PortableEventDomain.Semantic);
        ledger.EnableCausalVerification();
        PortableRuntimeEventId At(ulong lane, ulong seq = 1) => new(new(session, lane), seq);
        PortablePublishedEvent Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents),
                secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public);
        Emit(At(1)); Emit(At(2)); Emit(At(3));
        var input = new[] { At(3), At(1), At(2) };
        var first = Emit(At(4), input);
        var order = ledger.LastOrder;
        Assert.Same(first.Effect!.Dependencies, order.Dependencies);
        input[0] = At(999);
        Assert.Equal(new[] { At(3), At(1), At(2) }, order.Dependencies.ToArray());
        var duplicate = Emit(At(4, 2), At(2), At(1), At(2), At(3));
        Assert.Equal(4, duplicate.Effect!.Dependencies.Count);
        Assert.Equal(new[] { At(2), At(1), At(3) }, ledger.LastOrder.Dependencies.ToArray());
        Assert.NotSame(duplicate.Effect.Dependencies, ledger.LastOrder.Dependencies);
        Assert.Throws<InvalidDataException>(() => Emit(At(4, 3), At(1), At(999)));
        var retry = Emit(At(4, 3), At(1), At(2));
        Assert.Same(retry.Effect!.Dependencies, ledger.LastOrder.Dependencies);
        Assert.Equal(new[] { At(1), At(2) }, ledger.LastOrder.Dependencies.ToArray());
        Assert.Equal(6, ledger.VerifiedCausalCount);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(3), At(4, 3)));
        Assert.Equal(secret, ledger.LastOrder.PublicEvent is null);
        // The separately callable public projection must continue to
        // defensively copy arbitrary external records.
        var externalEdges = new[] { At(1), At(2) };
        var external = retry with { Effect = retry.Effect with { Dependencies = externalEdges } };
        var projection = external.ProjectPublic();
        externalEdges[0] = At(999);
        Assert.Equal(At(1), projection.Dependencies[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreationNormalizationAndTwoEdgeAdmissionPreserveExactStructuralOrder(bool secret)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalVerification();
        var visibility = secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public;
        PortableRuntimeEventId At(ulong lane, ulong seq = 1) => new(new(session, lane), seq);
        PortablePublishedEvent Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents), visibility);
        Emit(At(1)); Emit(At(2));
        ledger.RegisterCreation(At(3).Context, At(1));
        Assert.Throws<InvalidDataException>(() => Emit(At(3), At(999), At(2)));
        var supplied = new[] { At(2), At(1), At(2) };
        var created = Emit(At(3), supplied);
        supplied[0] = At(999);
        Assert.Equal(new[] { At(2), At(1) }, created.Effect!.Dependencies.ToArray());
        Assert.Same(created.Effect.Dependencies, ledger.LastOrder.Dependencies);
        Assert.Equal(3UL, created.CommitSequence);
        var distinct = Emit(At(3, 2), At(1), At(2));
        Assert.Same(distinct.Effect!.Dependencies, ledger.LastOrder.Dependencies);
        var duplicate = Emit(At(3, 3), At(2), At(2));
        Assert.Equal(2, duplicate.Effect!.Dependencies.Count);
        Assert.Equal(At(2), Assert.Single(ledger.LastOrder.Dependencies));
        Assert.NotSame(duplicate.Effect.Dependencies, ledger.LastOrder.Dependencies);
        ledger.RegisterCreation(At(4).Context, At(3, 3));
        var empty = Emit(At(4));
        Assert.Equal(At(3, 3), Assert.Single(empty.Effect!.Dependencies));
        Assert.Same(empty.Effect.Dependencies, ledger.LastOrder.Dependencies);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(1), At(4)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(2), At(4)));
        Assert.Equal(6, ledger.VerifiedCausalCount);
        Assert.Equal(secret, ledger.LastOrder.PublicEvent is null);
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Sparse)]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    public void CreationReceiptsArePendingOnlyAndExplicitLocalEdgesRemainExact(int mode)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex((PortableLiveCausalMode)mode);
        PortableRuntimeEventId At(ulong lane, ulong seq = 1) => new(new(session, lane), seq);
        PortablePublishedEvent Emit(PortableRuntimeEventId id, params PortableRuntimeEventId[] parents) =>
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, parents));
        Emit(At(1)); Emit(At(2));
        ledger.RegisterCreation(At(3).Context, At(1));
        ledger.RegisterCreation(At(4).Context, At(2));
        Assert.Equal(2, ledger.PendingCreationCount);
        Assert.Throws<InvalidDataException>(() => Emit(At(3), At(999)));
        Assert.Equal(2, ledger.PendingCreationCount);
        var created = Emit(At(3));
        Assert.Equal(At(1), Assert.Single(created.Effect!.Dependencies));
        Assert.Equal(1, ledger.PendingCreationCount);
        Assert.Throws<InvalidDataException>(() => ledger.RegisterCreation(At(3).Context, At(2)));
        var next = Emit(At(3, 2), At(3), At(2), At(3));
        Assert.Equal(new[] { At(3), At(2) }, ledger.LastOrder.Dependencies.ToArray());
        Assert.Equal(3UL, next.LogicalTime);
        Emit(At(3, 3), At(3), At(3, 2));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(1), At(3, 3)));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(At(2), At(3, 3)));
        Emit(At(4));
        Assert.Equal(0, ledger.PendingCreationCount);
        Assert.Equal(At(2), Assert.Single(ledger.LastOrder.Dependencies));
        Assert.Equal(CausalRelation.Concurrent, ledger.CompareCausal(At(3, 3), At(4)));
        Assert.Equal(6, ledger.VerifiedCausalCount);
        Assert.Equal(At(1), Assert.Single(ledger.Events[2].Effect!.Dependencies));
    }

    [Fact]
    public void LiveCausalImplicitLocalAdvancesPreserveOldCrossContextKnowledge()
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        ledger.EnableCausalVerification();
        ulong[] lanes = [0, 1, 2, 17, ulong.MaxValue];
        ulong[] sequences = new ulong[lanes.Length];
        var random = new Random(173);
        var ids = new List<PortableRuntimeEventId>();
        var ancestors = new Dictionary<PortableRuntimeEventId, HashSet<PortableRuntimeEventId>>();
        var last = new Dictionary<PortableRuntimeContextId, PortableRuntimeEventId>();
        for (int i = 0; i < 300; ++i)
        {
            int lane = (i / 12) % lanes.Length;
            var id = new PortableRuntimeEventId(new(session, lanes[lane]), ++sequences[lane]);
            PortableRuntimeEventId[] edges = i == 0 || i % 12 != 0 ? [] :
                [ids[random.Next(ids.Count)], ids[random.Next(ids.Count)]];
            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0, edges));
            var past = new HashSet<PortableRuntimeEventId>();
            void Include(PortableRuntimeEventId parent)
            {
                past.Add(parent);
                past.UnionWith(ancestors[parent]);
            }
            if (last.TryGetValue(id.Context, out var previous)) Include(previous);
            foreach (var edge in edges) Include(edge);
            ancestors.Add(id, past);
            ids.Add(id);
            last[id.Context] = id;
        }
        foreach (var left in ids)
            foreach (var right in ids)
                Assert.Equal(left == right ? CausalRelation.Equal :
                    ancestors[right].Contains(left) ? CausalRelation.Before :
                    ancestors[left].Contains(right) ? CausalRelation.After : CausalRelation.Concurrent,
                    ledger.CompareCausal(left, right));
    }

    [Fact]
    public void ClosingDestinationReclaimsBudgetWithoutDiscardingRetiredSenderMessages()
    {
        using var c = new PortableTemporalCoordinator(maxMessages: 1);
        var a = c.CreateContext();
        var b = c.CreateContext();
        var d = c.CreateContext();
        c.GrantChannel(a, b);
        c.GrantChannel(d, a);
        c.RunRound(k => k.Context == a
            ? new(k, PortableTurnKind.Send, Message: new(b, 11))
            : k.Context == b ? Turn(k, PortableTurnKind.Terminate)
            : new(k, PortableTurnKind.Send, Message: new(a, 22)));
        Assert.Equal(1, c.QueuedMessageCount); // b's abandoned message released
        c.RunRound(k => k.Context == d ? Turn(k, PortableTurnKind.Terminate) : Turn(k, PortableTurnKind.Yield));
        Assert.Equal(1, c.QueuedMessageCount); // d's outbound message survives
        c.RunRound(k => new(k, PortableTurnKind.Receive, Message: new(d)));
        Assert.Equal(0, c.QueuedMessageCount);
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));
        var send = Assert.Single(c.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageSend && e.Id.Context == d);
        var received = Assert.Single(c.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.MessageReceive);
        Assert.Equal(22UL, received.Effect!.Message!.Payload);
        Assert.Contains(send.Id, received.Effect.Dependencies);
    }

    [Fact]
    public void ConfidentialAdmissionHistorySeparatesPendingAndCommittedPrefixes()
    {
        using var c = new PortableTemporalCoordinator();
        Guid declaration = Guid.NewGuid();
        var schedule = new ConfidentialRevocationSchedule([], new Dictionary<Guid, uint> { [declaration] = 7 },
            new HashSet<uint> { 7 });
        c.ConfigureConfidentialRevocations(schedule, new HashSet<uint> { 7 });
        c.CreateContext();
        var first = new PortableJournalEntry(1, 1, PortableAdmissionKind.RevokeConfidential,
            ConfidentialRevocationSchedule.Encode(7, ConfidentialRevocationKind.NewResidences));
        var second = new PortableJournalEntry(2, 2, PortableAdmissionKind.RevokeConfidential,
            ConfidentialRevocationSchedule.Encode(7, ConfidentialRevocationKind.AbortActive));
        c.QueueAdmission(first);
        c.QueueAdmission(second);
        var live = c.Journal;
        using var queued = c.Capture();
        Assert.Empty(live);
        Assert.Empty(queued.Journal);
        Assert.IsType<PortableProtectedSequence<PortableJournalEntry>>(queued.Pending);
        Assert.Equal(new[] { first, second }, queued.Pending.ToArray());
        c.RunRound(k => Turn(k, PortableTurnKind.Yield));
        Assert.Equal(first, Assert.Single(live));
        using var middle = c.Capture();
        Assert.Equal(first, Assert.Single(middle.Journal));
        Assert.Equal(second, Assert.Single(middle.Pending));
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));
        using var complete = c.Capture();
        Assert.Empty(complete.Pending);
        Assert.Equal(new[] { first, second }, complete.Journal.ToArray());
        using var receipt = new ConfidentialReplayReceipt(new byte[32], complete,
            new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 42));
        c.Dispose();
        Assert.Equal(new[] { first, second }, queued.Pending.ToArray());
        complete.Dispose();
        Assert.Equal(new[] { first, second }, receipt.Journal.ToArray());
        var journal = receipt.Journal;
        receipt.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = journal[0]; });
        Assert.Throws<ObjectDisposedException>(() => { _ = complete.Journal[0]; });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicInterpreterBoundariesRejectConfidentialContextBeforePublication(bool parallel)
    {
        using var coordinator = new PortableTemporalCoordinator();
        var context = coordinator.CreateContext();
        int before = coordinator.Events.Count;
        bool attempted = false;
        Assert.Throws<UnauthorizedAccessException>(() =>
            coordinator.RunScalarRound(key => key, (key, prepared) =>
            {
                Assert.Equal(context, prepared.Context);
                Assert.Equal(PortableEventVisibility.Secret,
                    coordinator.ClassifyScalarTurn(key, PortableEventVisibility.Secret));
                attempted = true;
                // Deliberately invalid identity/slot: confidentiality must
                // be checked before accessing the public typed identity bank.
                Assert.Throws<UnauthorizedAccessException>(() => coordinator.EnterTyped(key, default, 0));
                Assert.Throws<UnauthorizedAccessException>(() => coordinator.EnterSource(key, default, 0));
                Assert.Throws<UnauthorizedAccessException>(() => coordinator.AdmitTypedInstruction(key, default, 0));
                Assert.Throws<UnauthorizedAccessException>(() => coordinator.CommitTypedPipe(key, default, 0, context, false, 0, true));
                Assert.Throws<UnauthorizedAccessException>(() => coordinator.CommitCapabilityQuery(key, default, 0, 0,
                    () => throw new InvalidOperationException("Capability callback must not execute.")));
                Assert.Equal(before, coordinator.Events.Count);
                coordinator.RecordTypedFault(key);
            }, parallel));
        Assert.True(attempted);
        Assert.Equal(before, coordinator.ProjectPublicTimeline().Count);
    }

    [Fact]
    public void DenseContextIndexResolvesContiguousAndInterleavedEventsWithoutIdentityAliases()
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        ulong[] ordinals = [0, 1, 9000000, ulong.MaxValue];
        var sequences = new ulong[ordinals.Length];
        var expected = new List<PortablePublishedEvent>();
        var random = new Random(7921);

        void Append(int context, bool secret)
        {
            var id = new PortableRuntimeEventId(new(session, ordinals[context]), ++sequences[context]);
            PortableRuntimeEventId[] edges = expected.Count == 0 ? [] : [expected[random.Next(expected.Count)].Id];
            var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, (ulong)expected.Count, edges);
            var entry = ledger.Publish(effect, secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public);
            if (edges.Length != 0)
                Assert.True(entry.LogicalTime > ledger.ReadCommitted(edges[0]).LogicalTime);
            expected.Add(entry);
        }

        for (int i = 0; i < 128; i++) Append(1, i % 17 == 0);
        for (int i = 0; i < 512; i++) Append(random.Next(ordinals.Length), i % 19 == 0);
        for (int i = 0; i < 128; i++) Append(1, i % 13 == 0);
        foreach (var value in expected)
        {
            var actual = ledger.ReadCommitted(value.Id);
            Assert.Equal(value.CommitSequence, actual.CommitSequence);
            Assert.Equal(value.LogicalTime, actual.LogicalTime);
            Assert.Equal(value.Id, actual.Id);
            Assert.Equal(value.Effect!.Value, actual.Effect!.Value);
            Assert.Equal(value.Visibility, actual.Visibility);
            Assert.Equal(value.Effect.Dependencies.ToArray(), actual.Effect.Dependencies.ToArray());
        }
        var contextId = new PortableRuntimeContextId(session, ordinals[1]);
        var first = new PortableRuntimeEventId(contextId, 1);
        var foreign = new PortableRuntimeEventId(new(Guid.NewGuid(), ordinals[1]), 1);
        var next = new PortableRuntimeEventId(contextId, sequences[1] + 1);
        Assert.Throws<UnauthorizedAccessException>(() => ledger.ReadCommitted(foreign));
        Assert.Throws<UnauthorizedAccessException>(() => ledger.ReadCommitted(new(contextId, 0)));
        Assert.Throws<UnauthorizedAccessException>(() => ledger.ReadCommitted(next));
        Assert.Throws<UnauthorizedAccessException>(() => ledger.ReadCommitted(new(contextId, ulong.MaxValue)));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(first, PortableTemporalEffectKind.Yield, 1, 0, [])));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(next with { Sequence = next.Sequence + 1 }, PortableTemporalEffectKind.Yield, 1, 0, [])));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(next, PortableTemporalEffectKind.Yield, 1, 0, [foreign])));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(next, PortableTemporalEffectKind.Yield, 1, 0, [next])));
        Assert.Equal(expected.Count, ledger.EventCount);
        Append(1, false);
        var orders = ledger.ProjectPublicTimeline();
        Assert.Equal(expected.Select(e => e.Id).ToArray(), orders.Select(e => e.Id).ToArray());
        Assert.All(orders.Where(o => o.Visibility == PortableEventVisibility.Secret), o => Assert.Null(o.PublicEvent));
        ledger.Dispose();
        Assert.Equal(expected.Count, ledger.ProjectPublicTimeline().Count);
        Assert.Throws<ObjectDisposedException>(() => ledger.ReadCommitted(first));
    }

    [Fact]
    public void PublicationEncryptsSecretPayloadsAndOrdersDependenciesWithoutDisclosure()
    {
        var session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 10, PortableEventDomain.Semantic);
        var a = new PortableRuntimeContextId(session, 1);
        var b = new PortableRuntimeContextId(session, 2);
        var first = new PortableRuntimeEventId(a, 1);
        var second = new PortableRuntimeEventId(b, 1);
        var third = new PortableRuntimeEventId(a, 2);
        var dependencies = new List<PortableRuntimeEventId> { first };
        var view = ledger.Events;
        ledger.Publish(new PortableTemporalEffect(first, PortableTemporalEffectKind.Yield, 1, 42, []),
            PortableEventVisibility.Secret);
        ledger.Publish(new PortableTemporalEffect(second, PortableTemporalEffectKind.Yield, 1, 7, dependencies));
        dependencies.Clear();
        ledger.Publish(new PortableTemporalEffect(third, PortableTemporalEffectKind.Yield, 2, 99, [second]),
            PortableEventVisibility.Secret);
        var order = ledger.ProjectPublicTimeline();
        Assert.Equal(new ulong[] { 1, 2, 3 }, order.Select(x => x.CommitSequence).ToArray());
        Assert.Equal(new ulong[] { 1, 2, 3 }, order.Select(x => x.LogicalTime).ToArray());
        Assert.Null(order[0].PublicEvent);
        Assert.Null(order[2].PublicEvent);
        Assert.Equal(first, Assert.Single(order[1].Dependencies));
        Assert.Equal(second, Assert.Single(order[2].Dependencies));
        Assert.Equal(3, view.Count);
        Assert.Equal(42UL, view[0].Effect!.Value);
        Assert.Equal(99UL, view[2].Effect!.Value);
        Assert.NotSame(view[0], view[0]);
        using var authority = new PortableEventObservationAuthority(view);
        var grant = authority.Issue([third]);
        Assert.Equal(99UL, grant.Read(third).Effect!.Value);
        Assert.Throws<System.Security.SecurityException>(() => grant.Read(first));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(
            new PortableTemporalEffect(new(a, 4), PortableTemporalEffectKind.Yield, 2, 0, [])));
        Assert.Equal(3, ledger.EventCount);
        ledger.Dispose();
        Assert.Null(ledger.ProjectPublicTimeline()[2].PublicEvent);
        Assert.Throws<ObjectDisposedException>(() => { _ = view[0]; });
        Assert.Throws<ObjectDisposedException>(() => ledger.Publish(
            new PortableTemporalEffect(new(a, 3), PortableTemporalEffectKind.Yield, 2, 0, [])));
        // A snapshot has an independent key and survives ledger retirement.
        Assert.Equal(99UL, grant.Read(third).Effect!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationFastPathPreservesCanonicalProjectionAndFrozenDependencies(bool secret)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 16, PortableEventDomain.Semantic);
        var context = new PortableRuntimeContextId(session, 1);
        var visibility = secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public;
        var first = new PortableRuntimeEventId(context, 1);
        var second = new PortableRuntimeEventId(context, 2);
        var third = new PortableRuntimeEventId(context, 3);
        var fourth = new PortableRuntimeEventId(context, 4);
        ledger.Publish(new PortableTemporalEffect(first, PortableTemporalEffectKind.Yield, 1, 0, []), visibility);
        var single = new List<PortableRuntimeEventId> { first };
        ledger.Publish(new PortableTemporalEffect(second, PortableTemporalEffectKind.Yield, 2, 0, single), visibility);
        single.Clear();
        ledger.Publish(new PortableTemporalEffect(third, PortableTemporalEffectKind.Yield, 3, 0, [first, first]), visibility);
        ledger.Publish(new PortableTemporalEffect(fourth, PortableTemporalEffectKind.Yield, 4, 0, [third, first, third]), visibility);
        var orders = ledger.ProjectPublicTimeline();
        var events = ledger.Events;
        Assert.Empty(orders[0].Dependencies);
        Assert.Equal(first, Assert.Single(orders[1].Dependencies));
        Assert.Equal(new[] { first, first }, events[2].Effect!.Dependencies.ToArray());
        Assert.Equal(first, Assert.Single(orders[2].Dependencies));
        Assert.Equal(new[] { third, first }, orders[3].Dependencies.ToArray());
        for (int i = 0; i < events.Count; ++i)
        {
            var canonical = events[i].ProjectPublic();
            Assert.Equal(canonical.CommitSequence, orders[i].CommitSequence);
            Assert.Equal(canonical.LogicalTime, orders[i].LogicalTime);
            Assert.Equal(canonical.Id, orders[i].Id);
            Assert.Equal(canonical.Visibility, orders[i].Visibility);
            Assert.Equal(canonical.Dependencies.ToArray(), orders[i].Dependencies.ToArray());
            if (secret) Assert.Null(orders[i].PublicEvent);
            else Assert.Same(events[i], orders[i].PublicEvent);
        }
        Assert.Same(events, ledger.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationReusesCanonicalEmptyEffectButSnapshotsMutableEmptyAndCreationEdges(bool secret)
    {
        Guid session = Guid.NewGuid();
        using var ledger = new PortableEventPublication(session, 16, PortableEventDomain.Semantic);
        var parent = new PortableRuntimeContextId(session, 1);
        var child = new PortableRuntimeContextId(session, 2);
        var visibility = secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public;
        var empty = Array.Empty<PortableRuntimeEventId>();
        var root = new PortableTemporalEffect(new(parent, 1), PortableTemporalEffectKind.Yield, 1, 0, empty);
        var first = ledger.Publish(root, visibility);
        Assert.Same(root, first.Effect);
        Assert.Same(empty, first.ProjectPublic().Dependencies);
        Assert.Empty(ledger.Events[0].Effect!.Dependencies);

        var mutable = new List<PortableRuntimeEventId>();
        var original = new PortableTemporalEffect(new(parent, 2), PortableTemporalEffectKind.Yield, 2, 0, mutable);
        var second = ledger.Publish(original, visibility);
        Assert.NotSame(original, second.Effect);
        mutable.Add(root.Id);
        Assert.Empty(second.Effect!.Dependencies);
        Assert.Empty(ledger.Events[1].Effect!.Dependencies);

        ledger.RegisterCreation(child, root.Id);
        var created = new PortableTemporalEffect(new(child, 1), PortableTemporalEffectKind.Yield, 2, 0, empty);
        var third = ledger.Publish(created, visibility);
        Assert.NotSame(created, third.Effect);
        Assert.Equal(root.Id, Assert.Single(third.Effect!.Dependencies));
        Assert.Equal(root.Id, Assert.Single(ledger.Events[2].Effect!.Dependencies));
        Assert.Equal(2UL, third.LogicalTime);
        Assert.Equal(root.Id, Assert.Single(ledger.ProjectPublicTimeline()[2].Dependencies));
        Assert.Empty(created.Dependencies);

        var external = new PortablePublishedEvent(1, 1, root.Id, null, null, null, root.Id, root)
            { Visibility = visibility };
        Assert.Equal(root.Id, Assert.Single(external.ProjectPublic().Dependencies));
        if (secret) Assert.All(ledger.ProjectPublicTimeline(), order => Assert.Null(order.PublicEvent));
    }

    [Fact]
    public void StructuralReplayPreservesLegacyNormalizationAndDependencyMultiplicity()
    {
        PortableSnapshotTrace Make(bool changed = false, bool reverse = false, bool secret = false)
        {
            Guid session = Guid.NewGuid();
            var ctx = new PortableRuntimeContextId(session, 1);
            using var ledger = new PortableEventPublication(session, 16, PortableEventDomain.Semantic);
            var first = ledger.Publish(new PortableTemporalEffect(new(ctx, 1),
                PortableTemporalEffectKind.Yield, 1, 42, []));
            var second = ledger.Publish(new PortableTemporalEffect(new(ctx, 2),
                PortableTemporalEffectKind.Yield, 2, 73, [first.Id]));
            ledger.Publish(new PortableTemporalEffect(new(ctx, 3),
                PortableTemporalEffectKind.Yield, 3, changed ? 100UL : 99UL,
                reverse ? [second.Id, first.Id, first.Id] : [first.Id, second.Id, first.Id],
                Typed: new(new(1, 2, 3, "artifact"), new(new(1, 2, 3, "artifact"), 4, "01"))),
                secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public);
            return new PortableSnapshotTrace(ledger.Events);
        }

        using var baseline = Make();
        using var equal = Make();
        using var changed = Make(changed: true);
        using var reordered = Make(reverse: true);
        using var secret = Make(secret: true);
        using var otherSecret = Make(secret: true);
        foreach (var other in new[] { equal, changed, reordered, secret })
            Assert.Equal(baseline.SequenceEqual(other), PortableSnapshotTrace.ReplayEquals(baseline, other));
        Assert.True(PortableSnapshotTrace.ReplayEquals(baseline, equal));
        Assert.False(PortableSnapshotTrace.ReplayEquals(baseline, changed));
        Assert.False(PortableSnapshotTrace.ReplayEquals(baseline, reordered));
        Assert.False(PortableSnapshotTrace.ReplayEquals(baseline, secret));
        Assert.True(PortableSnapshotTrace.ReplayEquals(secret, otherSecret));
        Assert.True(PortableSnapshotTrace.ReplayEquals(baseline, equal.ToArray()));
        Assert.False(PortableSnapshotTrace.ReplayEquals(baseline, Array.Empty<string>()));
        equal.Dispose();
        Assert.Throws<ObjectDisposedException>(() => PortableSnapshotTrace.ReplayEquals(baseline, equal));
    }

    [Fact]
    public void ClockPolicyIsTypedAndLegacyOverridesCannotBypassReplayComparison()
    {
        using var a = new PortableTemporalCoordinator(clockPolicy: new(Guid.NewGuid(), "test", 42, true));
        using var b = new PortableTemporalCoordinator(clockPolicy: new(Guid.NewGuid(), "test", 42, true));
        using var changed = new PortableTemporalCoordinator(clockPolicy: new(Guid.NewGuid(), "test", 43, true));
        using var first = a.Capture();
        using var second = b.Capture();
        using var other = changed.Capture();
        Assert.Equal(new PortableSnapshotClockPolicy("test", 42, true), first.TypedClockPolicy!.Value);
        Assert.True(first.SameClockPolicy(second));
        Assert.False(first.SameClockPolicy(other));
        Assert.Equal("{\"Source\":\"test\",\"ResolutionNanoseconds\":42,\"ExcludesSuspend\":true}", first.ClockPolicy);
        var legacy = first with { ClockPolicy = first.ClockPolicy };
        var altered = first with { ClockPolicy = other.ClockPolicy };
        Assert.Null(legacy.TypedClockPolicy);
        Assert.True(first.SameClockPolicy(legacy));
        Assert.False(first.SameClockPolicy(altered));
        var result = new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, 1);
        Assert.Equal(ConfidentialReplayReceipt.Digest(first, result), ConfidentialReplayReceipt.Digest(second, result));
        Assert.NotEqual(ConfidentialReplayReceipt.Digest(first, result), ConfidentialReplayReceipt.Digest(other, result));
        Assert.NotEqual(ConfidentialReplayReceipt.Digest(first, result), ConfidentialReplayReceipt.Digest(legacy, result));
    }

    [Fact]
    public void ResourceSnapshotsCompareBinaryRowsAndProjectLegacyDiagnosticShape()
    {
        using var a = new PortableSnapshotResources();
        using var b = new PortableSnapshotResources();
        using var changed = new PortableSnapshotResources();
        var id = Guid.NewGuid();
        foreach (var target in new[] { a, b, changed })
        {
            target.Add(PortableSnapshotResources.Row(
                PortableSnapshotResources.F("Location", 1UL),
                PortableSnapshotResources.F("Writer", new ulong[] { 2, 3 }),
                PortableSnapshotResources.F("Grants", new[] {
                    PortableSnapshotResources.Row(PortableSnapshotResources.F("Context", 2UL),
                        PortableSnapshotResources.F("Rights", 3)) }),
                PortableSnapshotResources.F("Binder", id),
                PortableSnapshotResources.F("Content", PortableSnapshotResources.Hex(new byte[] { 1, 255 }))), false);
            target.Add(PortableSnapshotResources.Row(
                PortableSnapshotResources.F("Release", target == changed ? 8UL : 7UL),
                PortableSnapshotResources.F("Revoked", null)), true);
            target.Seal();
        }
        Assert.True(PortableSnapshotResources.ReplayEquals(a, b));
        Assert.False(PortableSnapshotResources.ReplayEquals(a, changed));
        Assert.True(PortableSnapshotResources.ReplayEquals(a, b.ToArray()));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new
        {
            Location = 1UL, Writer = new ulong[] { 2, 3 },
            Grants = new[] { new { Context = 2UL, Rights = 3 } }, Binder = id, Content = "01FF"
        }), a[0]);
        Assert.Equal("{\"Release\":7,\"Revoked\":null}", a[1]);
        a.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = a[1]; });
    }

    [Fact]
    public void ContextSnapshotAndProtectedJournalUseBinaryRows()
    {
        using var a = new PortableSnapshotContexts();
        using var b = new PortableSnapshotContexts();
        var publicRow = new PortableSnapshotContext(1, "Live", true, false, null, PortableEventVisibility.Public);
        var secretRow = new PortableSnapshotContext(2, "Live", false, true, 73, PortableEventVisibility.Secret);
        a.Add(publicRow);
        a.Add(secretRow);
        b.Add(publicRow);
        b.Add(secretRow);
        a.Seal();
        b.Seal();
        Assert.Equal(publicRow, a.Read(0));
        Assert.Equal(secretRow, a.Read(1));
        Assert.True(PortableSnapshotContexts.ReplayEquals(a, b));
        Assert.True(PortableSnapshotContexts.ReplayEquals(a, b.ToArray()));
        Assert.Equal("{\"Ordinal\":1,\"Status\":\"Live\",\"Clock\":true,\"Timer\":false,\"Deadline\":null}", a[0]);
        Assert.Contains("\"Visibility\":1", a[1]);
        using var journal = new PortableProtectedSequence<PortableJournalEntry>();
        var entry = new PortableJournalEntry(1, 2, PortableAdmissionKind.RevokeConfidential, 3);
        journal.Add(entry, true);
        journal.Seal();
        Assert.Equal(entry, journal[0]);
        using var strings = new PortableProtectedSequence<string>();
        strings.Add("a\uD800b", true);
        strings.Seal();
        Assert.Equal("a\uD800b", strings[0]);
        a.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.Read(1));
    }

    [Fact]
    public void TypedSnapshotTraceOwnsFixedPrefixAndRetiresIndependentSecrets()
    {
        Guid session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        using var ledger = new PortableEventPublication(session, 16, PortableEventDomain.Semantic);
        var first = ledger.Publish(new PortableTemporalEffect(new(context, 1),
            PortableTemporalEffectKind.Yield, 1, 42, []));
        var second = ledger.Publish(new PortableTemporalEffect(new(context, 2),
            PortableTemporalEffectKind.Yield, 2, 73, [first.Id]), PortableEventVisibility.Secret);
        using var trace = new PortableSnapshotTrace(ledger.Events);
        ledger.Publish(new PortableTemporalEffect(new(context, 3),
            PortableTemporalEffectKind.Yield, 3, 99, [second.Id]));
        Assert.Equal(2, trace.Count);
        ledger.Dispose();
        Assert.Equal(PortableSnapshotTrace.Format(first), trace[0]);
        Assert.Equal(PortableSnapshotTrace.Format(second), trace[1]);
        using (var json = System.Text.Json.JsonDocument.Parse(trace[1]))
        {
            Assert.Equal(73UL, json.RootElement.GetProperty("Value").GetUInt64());
            Assert.Equal(2UL, json.RootElement.GetProperty("Sequence").GetUInt64());
            Assert.Equal(1UL, json.RootElement.GetProperty("Dependencies")[0][1].GetUInt64());
        }
        Assert.Equal(trace.ToArray(), trace.ToArray());
        trace.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = trace.Count; });
        Assert.Throws<ObjectDisposedException>(() => { _ = trace[0]; });
        Assert.Throws<ObjectDisposedException>(() => { _ = trace[1]; });
    }

    [Fact]
    public void ConfidentialRevocationsAdmitInJournalOrderBeforePreparation()
    {
        Guid declaration = Guid.NewGuid();
        var c = new PortableTemporalCoordinator();
        var schedule = new ConfidentialRevocationSchedule([], new Dictionary<Guid, uint> { [declaration] = 7 },
            new HashSet<uint> { 7 });
        c.ConfigureConfidentialRevocations(schedule, new HashSet<uint> { 7 });
        c.CreateContext();
        ulong a = ConfidentialRevocationSchedule.Encode(7, ConfidentialRevocationKind.NewResidences);
        ulong b = ConfidentialRevocationSchedule.Encode(7, ConfidentialRevocationKind.AbortActive);
        Assert.Throws<InvalidDataException>(() => c.QueueAdmission(new(1, 1,
            PortableAdmissionKind.RevokeConfidential, ConfidentialRevocationSchedule.Encode(8, ConfidentialRevocationKind.NewResidences))));
        c.QueueAdmission(new(1, 1, PortableAdmissionKind.RevokeConfidential, a));
        c.QueueAdmission(new(2, 2, PortableAdmissionKind.RevokeConfidential, b));
        Assert.False(schedule.BlocksActivation(7, 0, false));
        c.RunRound(k =>
        {
            Assert.True(schedule.BlocksActivation(7, k.Round, false));
            Assert.False(schedule.BlocksActivation(7, k.Round, true));
            Assert.Single(c.Journal);
            return Turn(k, PortableTurnKind.Yield);
        });
        c.RunRound(k =>
        {
            Assert.True(schedule.Aborts(7, k.Round));
            Assert.True(schedule.BlocksActivation(7, k.Round, true));
            return Turn(k, PortableTurnKind.Terminate);
        });
        Assert.Equal(new[] { a, b }, c.Events.Where(e =>
            e.Effect?.Kind == PortableTemporalEffectKind.ConfidentialRevokeAdmission)
            .Select(e => e.Effect!.Value).ToArray());
        Assert.Equal(2, c.Capture().Journal.Count);
    }

    [Fact]
    public void JournalTimersCreationAndClockReplayShareOneSemanticLedger()
    {
        var live = new PortableTemporalCoordinator(source: () => 10);
        Run(live);
        var snapshot = live.Capture();
        var replay = new PortableTemporalCoordinator(replay: snapshot.Observations, clockPolicy: live.ClockDomain);
        Run(replay);
        replay.VerifyReplayComplete(snapshot);
        Assert.NotEqual(live.Session, replay.Session);
        Assert.Throws<InvalidDataException>(() => replay.VerifyReplayComplete(snapshot with { Round = 999 }));
        Assert.Throws<InvalidDataException>(() => replay.VerifyReplayComplete(snapshot with { Trace = snapshot.Trace.Skip(1).ToArray() }));
        Assert.Throws<InvalidDataException>(() => replay.VerifyReplayComplete(snapshot with { Contexts = [] }));
        Assert.Throws<InvalidDataException>(() => replay.VerifyReplayComplete(snapshot with { Journal = [] }));
        Assert.All(live.Events, e => Assert.Equal(PortableEventDomain.Semantic, e.Domain));

        static void Run(PortableTemporalCoordinator c)
        {
            var a = c.CreateContext(clock: true, timer: true);
            var b = c.CreateContext(timer: true);
            c.QueueAdmission(new(1, 5, PortableAdmissionKind.TimerSample, 9));
            c.QueueAdmission(new(2, 7, PortableAdmissionKind.TimerSample, 10));
            c.RunRound(k => Turn(k, PortableTurnKind.SleepUntil, 10));
            Assert.Equal(2, c.SuspendedCount);
            Assert.Equal(c.Events[0].Id, Assert.Single(c.Events[2].Effect!.Dependencies));
            Assert.Equal(c.Events[1].Id, Assert.Single(c.Events[3].Effect!.Dependencies));
            c.RunRound(_ => throw new InvalidOperationException("No runnable context"));
            Assert.Equal(5UL, c.Round);
            Assert.Equal(2, c.SuspendedCount);
            c.RunRound(k => Turn(k, k.Context == a ? PortableTurnKind.SampleClock : PortableTurnKind.Terminate));
            Assert.Equal(7UL, c.Round);
            Assert.Equal(0, c.SuspendedCount);
            var expiry = c.Events.Where(e => e.Effect!.Kind == PortableTemporalEffectKind.TimerExpire).ToArray();
            Assert.Equal(new ulong[] { a.Ordinal, b.Ordinal }, expiry.Select(e => e.Id.Context.Ordinal));
            Assert.Equal(c.Events[2].Id, expiry[0].Effect!.Dependencies[0]);
            Assert.Equal(c.Events[5].Id, expiry[0].Effect!.Dependencies[1]);
            Assert.True(expiry[0].LogicalTime > c.Events[5].LogicalTime);
            Assert.Equal(new ulong[] { 1, 2, 3 }, c.Observations.Select(o => o.RequestOrdinal));
            Assert.Equal(new ulong[] { 9, 10, 10 }, c.Observations.Select(o => o.Nanoseconds));
            Assert.Equal(1UL, PortableTemporalCoordinator.Elapsed(c.Instant(1), c.Instant(3)));
            Assert.Equal(PortableRoundState.Terminated, c.RunRound(k => Turn(k, PortableTurnKind.Terminate)));
            Assert.Equal(0, c.LiveCount);
            Assert.Equal(Enumerable.Range(1, c.Events.Count).Select(x => (ulong)x), c.Events.Select(e => e.CommitSequence));
        }
    }

    [Fact]
    public void InterpreterPublicationRequiresExactCommitTurnNotPreparation()
    {
        var coordinator = new PortableTemporalCoordinator();
        var first = coordinator.CreateContext();
        var second = coordinator.CreateContext();
        int before = coordinator.Events.Count;
        coordinator.RunScalarRound(key =>
        {
            Assert.Throws<InvalidOperationException>(() => coordinator.RecordSourceFault(key));
            Assert.Throws<InvalidOperationException>(() => coordinator.TerminateScalar(key));
            Assert.Equal(before, coordinator.Events.Count);
            return key;
        }, (key, _) =>
        {
            var other = new PortableTurnKey(key.Round, key.Context == first ? second : first);
            Assert.Throws<InvalidOperationException>(() => coordinator.RecordSourceFault(other));
            coordinator.TerminateScalar(key);
        }, false);
        Assert.Equal(0, coordinator.LiveCount);
        Assert.Equal(before + 2, coordinator.Events.Count);
    }

    [Fact]
    public void ParallelProposalsCommitInOrdinalOrderAndRejectWrongKeys()
    {
        static PortableTemporalSnapshot Run(bool parallel)
        {
            var c = new PortableTemporalCoordinator(source: () => 17);
            c.CreateContext(clock: true);
            c.CreateContext(clock: true);
            c.RunRound(k =>
            {
                if (k.Context.Ordinal == 1) Thread.Sleep(10);
                return Turn(k, PortableTurnKind.SampleClock);
            }, parallel);
            c.RunRound(k => Turn(k, PortableTurnKind.Terminate), parallel);
            Assert.Equal(new ulong[] { 1, 2 }, c.Events.Where(e => e.Effect!.Kind == PortableTemporalEffectKind.ClockSample)
                .Select(e => e.Id.Context.Ordinal));
            return c.Capture();
        }
        var serial = Run(false);
        var concurrent = Run(true);
        Assert.Equal(serial.Trace.ToArray(), concurrent.Trace.ToArray());
        Assert.Equal(serial.Contexts.ToArray(), concurrent.Contexts.ToArray());

        var wrong = new PortableTemporalCoordinator();
        wrong.CreateContext();
        Assert.Throws<InvalidDataException>(() => wrong.RunRound(k => Turn(k with { Round = 2 }, PortableTurnKind.Yield)));
        Assert.Single(wrong.Events);
        Assert.Throws<InvalidOperationException>(() => wrong.RunRound(k => Turn(k, PortableTurnKind.Yield)));

        var injected = new PortableTemporalCoordinator();
        injected.CreateContext();
        Assert.Throws<InvalidOperationException>(() => injected.RunRound(k =>
        {
            injected.CreateContext();
            return Turn(k, PortableTurnKind.Yield);
        }));
        Assert.Single(injected.Events);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EntireIndexedFrontierMustPrepareAndValidateBeforeAnyCommit(bool parallel, bool failPrepare)
    {
        using var c = new PortableTemporalCoordinator();
        var first = c.CreateContext();
        var second = c.CreateContext();
        int before = c.Events.Count;
        var error = Record.Exception(() => c.RunRound(k =>
        {
            if (k.Context == second)
            {
                if (failPrepare) throw new IOException("Synthetic worker failure.");
                return Turn(k with { Context = first }, PortableTurnKind.Yield);
            }
            return Turn(k, PortableTurnKind.Yield);
        }, parallel));
        if (failPrepare && parallel) Assert.IsType<AggregateException>(error);
        else if (failPrepare) Assert.IsType<IOException>(error);
        else Assert.IsType<InvalidDataException>(error);
        Assert.Equal(before, c.Events.Count);
        Assert.Throws<InvalidOperationException>(() => c.RunRound(k => Turn(k, PortableTurnKind.Yield)));
    }

    [Fact]
    public void SpawnStartsNextRoundAndFirstEventDependsOnCreation()
    {
        var c = new PortableTemporalCoordinator();
        var root = c.CreateContext(timer: true);
        c.RunRound(k => new(k, PortableTurnKind.Spawn, TimerGrant: true));
        Assert.Equal(2, c.LiveCount);
        var spawn = c.Events[^1];
        Assert.Equal(root, spawn.Id.Context);
        Assert.Equal(2UL, spawn.Effect!.Value);
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));
        Assert.Equal(PortableRoundState.Terminated, c.RunRound(k => Turn(k, PortableTurnKind.Yield)));
        var child = c.Events.Single(e => e.Id.Context.Ordinal == 2);
        Assert.Equal(2UL, child.Effect!.Round);
        Assert.Equal(spawn.Id, Assert.Single(child.Effect.Dependencies));

        var denied = new PortableTemporalCoordinator();
        denied.CreateContext();
        Assert.Throws<UnauthorizedAccessException>(() => denied.RunRound(k => new(k, PortableTurnKind.Spawn, ClockGrant: true)));
        Assert.Single(denied.Events);
    }

    [Theory]
    [InlineData(PortableAdmissionKind.CancelWait, PortableTemporalEffectKind.TimerCancel)]
    [InlineData(PortableAdmissionKind.CancelContext, PortableTemporalEffectKind.ContextCancelled)]
    public void CancellationIsExplicitAndDistinguishesWaitFromContext(PortableAdmissionKind kind, PortableTemporalEffectKind effect)
    {
        var c = new PortableTemporalCoordinator();
        var a = c.CreateContext(timer: true);
        c.RunRound(k => Turn(k, PortableTurnKind.SleepUntil, 100));
        Assert.Equal(PortableRoundState.Quiescent, c.RunRound(_ => throw new InvalidOperationException()));
        c.QueueAdmission(new(1, 4, kind, a.Ordinal));
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));
        var cancellation = c.Events.Single(e => e.Effect!.Kind == effect);
        Assert.Equal(c.Events[1].Id, cancellation.Effect!.Dependencies[0]);
        Assert.Equal(PortableTemporalEffectKind.CancelAdmission, c.Events[2].Effect!.Kind);
        Assert.Equal(c.Events[2].Id, cancellation.Effect.Dependencies[1]);
        Assert.Equal(0, c.LiveCount);
        Assert.Equal(0, c.SuspendedCount);
        Assert.DoesNotContain(c.Events, e => e.Effect!.Kind == PortableTemporalEffectKind.TimerExpire);
    }

    [Fact]
    public void BatchLimitPreflightsBeforePublishingSampleOrExpiry()
    {
        var c = new PortableTemporalCoordinator(maxEvents: 6);
        c.CreateContext(timer: true);
        c.CreateContext(timer: true);
        c.RunRound(k => Turn(k, PortableTurnKind.SleepUntil, 5));
        c.QueueAdmission(new(1, 2, PortableAdmissionKind.TimerSample, 5));
        Assert.Throws<InvalidOperationException>(() => c.RunRound(k => Turn(k, PortableTurnKind.Terminate)));
        Assert.Equal(4, c.Events.Count);
        Assert.Equal(2, c.SuspendedCount);
        Assert.Empty(c.Observations);
        Assert.Empty(c.Journal);
        Assert.Throws<InvalidOperationException>(() => c.QueueAdmission(new(2, 3, PortableAdmissionKind.TimerSample, 6)));
    }

    [Fact]
    public void ReplayRejectsWrongRequestOrdinalRegressionAndMissingInputs()
    {
        var c = new PortableTemporalCoordinator(replay: new[] { new PortableClockObservation(1, 1, 0, 2) });
        c.CreateContext(clock: true);
        Assert.Throws<InvalidDataException>(() => c.RunRound(k => Turn(k, PortableTurnKind.SampleClock)));
        Assert.Single(c.Events);
        var samples = new Queue<ulong>(new ulong[] { 10, 9 });
        var live = new PortableTemporalCoordinator(source: () => samples.Dequeue());
        live.CreateContext(clock: true);
        live.RunRound(k => Turn(k, PortableTurnKind.SampleClock));
        Assert.Throws<InvalidDataException>(() => live.RunRound(k => Turn(k, PortableTurnKind.SampleClock)));
        Assert.Equal(2, live.Events.Count);
        var denied = new PortableTemporalCoordinator(source: () => throw new InvalidOperationException("Must not sample"));
        denied.CreateContext();
        Assert.Throws<UnauthorizedAccessException>(() => denied.RunRound(k => Turn(k, PortableTurnKind.SampleClock)));
    }

    [Fact]
    public void MultipleBoundarySamplesHaveDistinctKeysAndJournalOrderIsChecked()
    {
        var c = new PortableTemporalCoordinator();
        c.CreateContext(timer: true);
        Assert.Throws<InvalidDataException>(() => c.QueueAdmission(new(2, 2, PortableAdmissionKind.TimerSample, 5)));
        c.QueueAdmission(new(1, 2, PortableAdmissionKind.TimerSample, 5));
        Assert.Throws<InvalidDataException>(() => c.QueueAdmission(new(2, 1, PortableAdmissionKind.TimerSample, 5)));
        c.QueueAdmission(new(2, 2, PortableAdmissionKind.TimerSample, 5));
        c.RunRound(k => Turn(k, PortableTurnKind.SleepUntil, 5));
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));
        Assert.Equal(new ulong[] { 2, 2 }, c.Observations.Select(o => o.Round));
        Assert.Equal(new ulong[] { 1, 2 }, c.Observations.Select(o => o.RequestOrdinal));
        Assert.Equal(0UL, PortableTemporalCoordinator.Elapsed(c.Instant(1), c.Instant(2)));
        Assert.Single(c.Events, e => e.Effect!.Kind == PortableTemporalEffectKind.TimerExpire);
    }

    [Fact]
    public void LinuxClockReportsResolutionAndMonotonicSamples()
    {
        if (!OperatingSystem.IsLinux() || IntPtr.Size != 8) return;
        var c = PortableTemporalCoordinator.LiveLinux();
        Assert.True(c.ClockDomain.ResolutionNanoseconds is > 0);
        Assert.True(c.ClockDomain.ExcludesSuspend == true);
        c.CreateContext(clock: true);
        c.RunRound(k => Turn(k, PortableTurnKind.SampleClock));
        c.RunRound(k => Turn(k, PortableTurnKind.SampleClock));
        Assert.True(c.Observations[1].Nanoseconds >= c.Observations[0].Nanoseconds);
        c.RunRound(k => Turn(k, PortableTurnKind.Terminate));
    }

    [Fact]
    public void FixedStepsRetainBacklogAndClockDomainsCannotMix()
    {
        Assert.Equal(new PortableFixedSteps(5, 25), PortableFixedSteps.Advance(0, 105, 16, 5));
        Assert.Equal(new PortableFixedSteps(1, 9), PortableFixedSteps.Advance(25, 0, 16, 5));
        Assert.Equal(new PortableFixedSteps(0, 105), PortableFixedSteps.Advance(0, 105, 16, 0));
        Assert.Throws<OverflowException>(() => PortableFixedSteps.Advance(ulong.MaxValue, 1, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PortableFixedSteps.Advance(0, 0, 0, 0));
        Assert.Throws<InvalidDataException>(() => PortableTemporalCoordinator.Elapsed(new(Guid.NewGuid(), 0), new(Guid.NewGuid(), 1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReusedRoundPlanMatchesGenericFrontierAcrossRetirement(bool parallel)
    {
        static PortableTemporalSnapshot Run(bool reuse, bool parallel)
        {
            using var coordinator = new PortableTemporalCoordinator();
            var first = coordinator.CreateContext();
            var second = coordinator.CreateContext();
            var third = coordinator.CreateContext();
            var plan = reuse ? new PortableTemporalCoordinator.RoundPlan<object>() : null;
            PortableTurnKey[]? original = null;
            for (int i = 0; i < 4; i++)
            {
                coordinator.RunScalarRound(key => (object)key, (key, prepared) =>
                {
                    Assert.Equal(key, Assert.IsType<PortableTurnKey>(prepared));
                    if (key.Round == 1 && key.Context == second ||
                        key.Round == 3 && key.Context == first || key.Round == 4 && key.Context == third)
                        coordinator.TerminateScalar(key);
                    else coordinator.RecordSourceFault(key);
                }, parallel, plan);
                if (plan is not null)
                {
                    original ??= plan.Frontier;
                    Assert.Same(original, plan.Frontier);
                    Assert.All(plan.Proposals, value => Assert.Null(value));
                }
            }
            Assert.Equal(0, coordinator.LiveCount);
            return coordinator.Capture();
        }

        using var generic = Run(false, parallel);
        using var specialized = Run(true, parallel);
        Assert.True(PortableSnapshotTrace.ReplayEquals(generic.Trace, specialized.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(generic.Contexts, specialized.Contexts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReusedRoundPlanClearsProposalsWhenPreparationFails(bool parallel)
    {
        using var coordinator = new PortableTemporalCoordinator();
        coordinator.CreateContext();
        var second = coordinator.CreateContext();
        var plan = new PortableTemporalCoordinator.RoundPlan<object>();
        int before = coordinator.Events.Count;
        var error = Record.Exception(() => coordinator.RunScalarRound(key =>
        {
            if (key.Context == second) throw new IOException("Synthetic worker failure.");
            return new object();
        }, (key, _) => coordinator.TerminateScalar(key), parallel, plan));
        if (parallel) Assert.IsType<AggregateException>(error);
        else Assert.IsType<IOException>(error);
        Assert.Equal(before, coordinator.Events.Count);
        Assert.All(plan.Proposals, value => Assert.Null(value));
    }

    [Fact]
    public void PersistentPairWorkerReusesThreadAndPreservesOrderedCommit()
    {
        using var coordinator = new PortableTemporalCoordinator();
        using var plan = new PortableTemporalCoordinator.RoundPlan<int>(persistentParallel: true);
        var first = coordinator.CreateContext();
        var second = coordinator.CreateContext();
        int owner = Environment.CurrentManagedThreadId;
        int worker = 0;
        for (int i = 0; i < 128; i++)
        {
            int before = coordinator.Events.Count;
            coordinator.RunScalarRound(key => Environment.CurrentManagedThreadId, (key, prepared) =>
            {
                Assert.Equal(owner, Environment.CurrentManagedThreadId);
                if (key.Context == first) Assert.Equal(owner, prepared);
                else
                {
                    Assert.Equal(second, key.Context);
                    Assert.NotEqual(owner, prepared);
                    if (worker == 0) worker = prepared;
                    Assert.Equal(worker, prepared);
                }
                if (key.Round == 128) coordinator.TerminateScalar(key);
                else coordinator.RecordSourceFault(key);
            }, true, plan);
            Assert.Equal(first, coordinator.Events[before].Id.Context);
            Assert.Equal(second, coordinator.Events[before + 1].Id.Context);
            Assert.All(plan.Proposals, value => Assert.Equal(0, value));
        }
        Assert.Equal(0, coordinator.LiveCount);
        Assert.NotEqual(0, worker);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PersistentPairFailureJoinsBothParticipantsBeforeReturning(bool failOwner, bool failWorker)
    {
        using var coordinator = new PortableTemporalCoordinator();
        using var plan = new PortableTemporalCoordinator.RoundPlan<object>(persistentParallel: true);
        var first = coordinator.CreateContext();
        var second = coordinator.CreateContext();
        int completed = 0;
        int before = coordinator.Events.Count;
        var error = Assert.Throws<AggregateException>(() => coordinator.RunScalarRound(key =>
        {
            try
            {
                if (key.Context == first ? failOwner : failWorker)
                    throw new IOException("Synthetic pair failure.");
                return new object();
            }
            finally { Interlocked.Increment(ref completed); }
        }, (key, _) => coordinator.TerminateScalar(key), true, plan));
        Assert.Equal((failOwner ? 1 : 0) + (failWorker ? 1 : 0), error.InnerExceptions.Count);
        Assert.All(error.InnerExceptions, e => Assert.IsType<IOException>(e));
        Assert.Equal(2, completed);
        Assert.Equal(before, coordinator.Events.Count);
        Assert.All(plan.Proposals, value => Assert.Null(value));
    }

    [Fact]
    public void SingleContextFrontierMatchesParallelAndRejectsStaleProposal()
    {
        using var serial = new PortableTemporalCoordinator();
        using var parallel = new PortableTemporalCoordinator();
        serial.CreateContext();
        parallel.CreateContext();
        for (int i = 0; i < 128; ++i)
        {
            Assert.Equal(PortableRoundState.Progressed,
                serial.RunRound(key => Turn(key, PortableTurnKind.Yield)));
            Assert.Equal(PortableRoundState.Progressed,
                parallel.RunRound(key => Turn(key, PortableTurnKind.Yield), parallel: true));
        }
        Assert.Equal(PortableRoundState.Terminated,
            serial.RunRound(key => Turn(key, PortableTurnKind.Terminate)));
        Assert.Equal(PortableRoundState.Terminated,
            parallel.RunRound(key => Turn(key, PortableTurnKind.Terminate), parallel: true));
        using var left = serial.Capture();
        using var right = parallel.Capture();
        Assert.True(PortableSnapshotTrace.ReplayEquals(left.Trace, right.Trace));

        using var stale = new PortableTemporalCoordinator();
        stale.CreateContext();
        int before = stale.Events.Count;
        Assert.Throws<InvalidDataException>(() => stale.RunRound(key =>
            Turn(key with { Round = key.Round + 1 }, PortableTurnKind.Yield)));
        Assert.Equal(before, stale.Events.Count);
    }
}
