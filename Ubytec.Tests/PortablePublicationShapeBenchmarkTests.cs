using System.Diagnostics;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortablePublicationShapeBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public void AffineContextIndexHandlesStableAndIrregularTopologyWithoutLosingPositions()
    {
        var index = new PortableContextEventIndex();
        var expected = new List<int>();
        void Add(int position) { index.Append(position); expected.Add(position); }
        for (int i = 0; i < 10_000; i++) Add(7 + i * 3);
        Assert.Equal(10_000, index.AffinePrefixLength);
        Assert.Equal(0, index.TailBlocks);
        int next = expected[^1] + 8;
        int block = PortableContextEventIndex.BlockSize;
        for (int i = 0; i < block; i++) Add(next + i * 2);
        Assert.Equal(1, index.TailBlocks);
        Assert.Equal(0, index.ExplicitBlocks);
        var random = new Random(1234);
        for (int i = 0; i < block * 3 + 9; i++) Add(expected[^1] + random.Next(1, 25));
        Assert.Equal(5, index.TailBlocks);
        Assert.True(index.ExplicitBlocks > 0);
        Assert.Equal(expected.Count, index.Count);
        Assert.Equal(expected[^1], index.Last);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.True(index.TryResolve((ulong)i + 1, out int position));
            Assert.Equal(expected[i], position);
        }
        Assert.False(index.TryResolve(0, out _));
        Assert.False(index.TryResolve((ulong)expected.Count + 1, out _));
        Assert.False(index.TryResolve(ulong.MaxValue, out _));
        Assert.Throws<InvalidDataException>(() => index.Append(index.Last));
        Assert.Equal(expected.Count, index.Count);
    }

    [Fact]
    public void ContiguousContextIntervalsMatchScalarAppendAcrossIrregularHistories()
    {
        var scalar = new PortableContextEventIndex();
        var bulk = new PortableContextEventIndex();
        var random = new Random(55);
        int start = 7;
        for (int batch = 0; batch < 128; batch++)
        {
            int length = batch < 2 ? 1 : random.Next(0, 257);
            if (batch > 20) start += random.Next(0, 4);
            bulk.AppendContiguous(start, length);
            for (int i = 0; i < length; i++) scalar.Append(start + i);
            start += length;
            Assert.Equal(scalar.Count, bulk.Count);
            Assert.Equal(scalar.Last, bulk.Last);
            Assert.Equal(scalar.AffinePrefixLength, bulk.AffinePrefixLength);
            Assert.Equal(scalar.TailBlocks, bulk.TailBlocks);
            Assert.Equal(scalar.ExplicitBlocks, bulk.ExplicitBlocks);
        }
        for (ulong sequence = 1; sequence <= (ulong)scalar.Count; sequence++)
        {
            Assert.True(scalar.TryResolve(sequence, out int expected));
            Assert.True(bulk.TryResolve(sequence, out int actual));
            Assert.Equal(expected, actual);
        }
        Assert.False(bulk.TryResolve(0, out _));
        Assert.False(bulk.TryResolve((ulong)bulk.Count + 1, out _));
    }

    [Fact]
    public void ContiguousContextIntervalsExtendAffineHeadAndPreflightOverflow()
    {
        var index = new PortableContextEventIndex();
        index.Append(5);
        index.AppendContiguous(6, 1_000_000);
        Assert.Equal(1_000_001, index.Count);
        Assert.Equal(index.Count, index.AffinePrefixLength);
        Assert.Equal(0, index.TailBlocks);
        Assert.True(index.TryResolve(999_999, out int position));
        Assert.Equal(1_000_003, position);
        Assert.Equal(1_000_005, index.Last);
        Assert.Throws<OverflowException>(() => index.AppendContiguous(int.MaxValue, 2));
        Assert.Throws<InvalidDataException>(() => index.AppendContiguous(index.Last, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.AppendContiguous(index.Last + 1, -1));
        Assert.Equal(1_000_001, index.Count);
        Assert.Equal(1_000_005, index.Last);
        index.AppendContiguous(int.MaxValue, 0);
        Assert.Equal(1_000_001, index.Count);

        var gap = new PortableContextEventIndex();
        gap.Append(1);
        gap.AppendContiguous(7, 3);
        Assert.Equal(2, gap.AffinePrefixLength);
        Assert.True(gap.TryResolve(4, out int final));
        Assert.Equal(9, final);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(256)]
    public void VirtualNopSegmentMatchesScalarPublicationAtEveryOrdinal(int count)
    {
        Guid session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        using var ledger = new PortableEventPublication(session, 512, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        for (int i = 0; i < 29; i++)
            ledger.Publish(new PortableTemporalEffect(new(context, (ulong)i + 1),
                PortableTemporalEffectKind.Yield, (ulong)i + 1, 0, Array.Empty<PortableRuntimeEventId>()));
        var activation = new PortableTypedActivationSite(1, 1, 0, "test-artifact");
        var first = new PortableRuntimeEventId(context, 30);
        var segment = new PortableDeferredNopSegment(29, count, first, 30, 40, activation, 100);
        string opcode = Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Nop, 0).Encode());
        for (int i = 0; i < count; i++)
        {
            var id = new PortableRuntimeEventId(context, (ulong)(30 + i));
            var site = new PortableTypedInstructionSite(activation, 100 + i, opcode);
            ledger.PublishTypedInstruction(id, (ulong)(40 + i), new(activation, site),
                Array.Empty<PortableRuntimeEventId>());
            var order = PortableAdmittedOrder.FromStorage(segment, 29 + i);
            Assert.True(order.IsDeferredInstruction);
            Assert.False(order.IsEventMaterialized);
            Assert.Equal((ulong)(30 + i), order.CommitSequence);
            order.ReadIdentityAndLogicalTime(out var actual, out ulong logical);
            Assert.Equal(id, actual);
            Assert.Equal((ulong)(30 + i), logical);
            Assert.Empty(order.Dependencies);
        }
        // Querying structural coordinates must not force payload allocation.
        for (int i = count - 1; i >= 0; i--)
        {
            var order = PortableAdmittedOrder.FromStorage(segment, 29 + i);
            Assert.False(order.IsEventMaterialized);
            var expected = ledger.Events[29 + i];
            Assert.Equal(expected, order.PublicEvent);
            Assert.True(order.IsEventMaterialized);
            Assert.Same(order.PublicEvent, segment.Read(i));
            Assert.Equal(PortableSnapshotTrace.Format(expected), PortableSnapshotTrace.Format(segment.Read(i)));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => PortableAdmittedOrder.FromStorage(segment, 28));
        Assert.Throws<ArgumentOutOfRangeException>(() => segment.Read(count));
        Assert.Throws<ArgumentOutOfRangeException>(() => segment.Read(-1));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(85)]
    [InlineData(819)]
    public void PeriodicInstructionSegmentReconstructsEveryScalarOrdinal(int iterations)
    {
        Guid session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 1, 0, "test-artifact");
        using var scalar = new PortableEventPublication(session, 8192, PortableEventDomain.Semantic);
        scalar.EnableCausalIndex(PortableLiveCausalMode.Verify);
        using var regional = new PortableEventPublication(session, 8192, PortableEventDomain.Semantic);
        regional.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
        regional.EnableRegionalNopPublication();
        for (ulong i = 1; i <= 3; i++)
        {
            var effect = new PortableTemporalEffect(new(context, i), PortableTemporalEffectKind.Yield,
                i, 0, Array.Empty<PortableRuntimeEventId>());
            scalar.Publish(effect);
            regional.Publish(effect);
        }
        string[] opcodes = new[] {
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Push),
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Scalar, 0x22),
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Push),
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Scalar, 0x20),
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Jump)
        }.Select(opcode => Convert.ToHexString(opcode.Encode())).ToArray();
        int count = iterations * opcodes.Length;
        Assert.True(regional.TryPublishLocalInterval(new(context, 4), 4, activation, 100, count,
            opcodes, periodic: true));
        for (int i = 0; i < count; ++i)
        {
            int offset = i % opcodes.Length;
            var site = new PortableTypedInstructionSite(activation, 100 + offset, opcodes[offset]);
            scalar.PublishTypedInstruction(new(context, (ulong)i + 4), (ulong)i + 4,
                new(activation, site), Array.Empty<PortableRuntimeEventId>());
        }
        Assert.Equal(scalar.EventCount, regional.EventCount);
        Assert.Equal(scalar.CausalFrontier(), regional.CausalFrontier());
        Assert.Equal(scalar.StoredCausalBases, regional.StoredCausalBases);
        Assert.Equal(scalar.VerifiedCausalCount, regional.VerifiedCausalCount);
        Assert.True(regional.StoredOrderReferences < regional.EventCount);
        for (int i = scalar.EventCount - 1; i >= 0; i--)
            Assert.Equal(scalar.Events[i], regional.Events[i]);
        var oldPrefix = PortableEventPublication.CapturePublicPrefix(regional.Events)!;
        Assert.Equal(count + 3, oldPrefix.Count);
        Assert.Throws<InvalidDataException>(() => new PortableDeferredInstructionSegment(0, count - 1,
            new(context, 1), 1, 1, activation, 100, opcodes, periodic: true));
    }

    [Fact]
    public void RegionalPublicationMatchesScalarOracleAcrossMixedHistoryAndSnapshots()
    {
        Guid session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var other = new PortableRuntimeContextId(session, 2);
        var activation = new PortableTypedActivationSite(1, 1, 0, "test-artifact");
        using var scalar = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        scalar.EnableCausalIndex(PortableLiveCausalMode.Verify);
        using var regional = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        regional.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
        regional.EnableRegionalNopPublication();
        string opcode = Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Nop, 0).Encode());
        ulong sequence = 0, round = 0;
        void Yield(PortableRuntimeContextId lane, ulong ordinal, params PortableRuntimeEventId[] edges)
        {
            var id = new PortableRuntimeEventId(lane, ordinal);
            var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, ++round, 0, edges);
            scalar.Publish(effect);
            regional.Publish(effect);
        }
        void Nops(int pc, int count, bool bulk)
        {
            if (bulk)
                Assert.True(regional.TryPublishNopInterval(new(context, sequence + 1), round + 1, activation, pc, count));
            for (int i = 0; i < count; i++)
            {
                var id = new PortableRuntimeEventId(context, ++sequence);
                var site = new PortableTypedInstructionSite(activation, pc + i, opcode);
                scalar.PublishTypedInstruction(id, ++round, new(activation, site), Array.Empty<PortableRuntimeEventId>());
                if (!bulk)
                    regional.PublishTypedInstruction(id, round, new(activation, site), Array.Empty<PortableRuntimeEventId>());
            }
            Assert.Equal(scalar.EventCount, regional.EventCount);
            Assert.Equal(scalar.LastEventId, regional.LastEventId);
            Assert.Equal(scalar.CausalFrontier(), regional.CausalFrontier());
        }

        Yield(context, ++sequence);
        Yield(other, 1, new PortableRuntimeEventId(context, sequence));
        Yield(context, ++sequence, new PortableRuntimeEventId(other, 1));
        Nops(0, 7, false);
        var oldPrefix = PortableEventPublication.CapturePublicPrefix(regional.Events)!;
        Nops(7, 17, true); // scalar -> virtual -> scalar in one instruction page
        Nops(24, 2, false);
        Nops(26, 256, true); // across order and instruction-page boundaries
        var midPrefix = PortableEventPublication.CapturePublicPrefix(regional.Events)!;
        var interior = new PortableRuntimeEventId(context, sequence - 31);
        Yield(other, 2, interior);
        Yield(context, ++sequence, new PortableRuntimeEventId(other, 2));
        Nops(282, 1, false);
        Nops(283, 64, true);
        Nops(347, 5, false);

        Assert.Equal(3, regional.PublishedNopSegments);
        Assert.Equal(337L, regional.PublishedVirtualNops);
        Assert.Equal(scalar.VerifiedCausalCount, regional.VerifiedCausalCount);
        Assert.Equal(scalar.StoredCausalBases, regional.StoredCausalBases);
        Assert.True(regional.StoredOrderReferences < regional.EventCount / 3);
        Assert.Equal(10, oldPrefix.Count);
        Assert.Equal(285, midPrefix.Count);

        // Query historical identities before materializing any projection.
        var ids = scalar.Events.Select(e => e.Id).ToArray();
        var random = new Random(55);
        for (int i = 0; i < 2048; i++)
        {
            var left = ids[random.Next(ids.Length)];
            var right = ids[random.Next(ids.Length)];
            Assert.Equal(scalar.CompareCausal(left, right), regional.CompareCausal(left, right));
        }
        for (int i = 0; i < scalar.EventCount; i++)
        {
            var expected = scalar.Events[i];
            var actual = regional.ReadCommitted(expected.Id);
            Assert.Equal(PortableSnapshotTrace.Format(expected), PortableSnapshotTrace.Format(actual));
            Assert.Same(actual, regional.Events[i]);
            if (i < oldPrefix.Count) Assert.Same(actual, oldPrefix[i]);
            if (i < midPrefix.Count) Assert.Same(actual, midPrefix[i]);
        }
        var projected = regional.ProjectPublicTimeline();
        var repeated = regional.ProjectPublicTimeline();
        for (int i = 0; i < projected.Count; i++)
            Assert.Same(projected[i], repeated[i]);
        Assert.Same(regional.Events[200], midPrefix[200]);
    }

    [Fact]
    public void RegionalPublicationRejectsUnsupportedModeAndInvalidIntervalWithoutChangingPrefix()
    {
        Guid session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 1, 0, "test-artifact");
        foreach (var mode in new[] { PortableLiveCausalMode.Adaptive, PortableLiveCausalMode.Verify,
            PortableLiveCausalMode.Sparse })
        {
            using var ledger = new PortableEventPublication(session, 12, PortableEventDomain.Semantic);
            ledger.EnableCausalIndex(mode);
            ledger.EnableRegionalNopPublication();
            for (ulong i = 1; i <= 2; i++)
                ledger.Publish(new PortableTemporalEffect(new(context, i), PortableTemporalEffectKind.Yield,
                    i, 0, Array.Empty<PortableRuntimeEventId>()));
            var first = new PortableRuntimeEventId(context, 3);
            if (mode == PortableLiveCausalMode.Adaptive)
            {
                Assert.Throws<InvalidOperationException>(() => ledger.TryPublishNopInterval(first, 3, activation, 0, 11));
                Assert.Throws<InvalidDataException>(() => ledger.TryPublishNopInterval(new(context, 4), 3, activation, 0, 2));
                Assert.Throws<OverflowException>(() => ledger.TryPublishNopInterval(first, ulong.MaxValue, activation, 0, 2));
                Assert.Throws<InvalidDataException>(() => ledger.TryPublishNopInterval(new(new(Guid.NewGuid(), 1), 3), 3, activation, 0, 2));
                Assert.Throws<ArgumentOutOfRangeException>(() => ledger.TryPublishNopInterval(first, 3, activation, 0, 1));
            }
            else Assert.False(ledger.TryPublishNopInterval(first, 3, activation, 0, 2));
            Assert.Equal(2, ledger.EventCount);
            Assert.Equal(2, ledger.VerifiedCausalCount);
            Assert.Equal(0, ledger.PublishedNopSegments);
            Assert.Equal(new PortableRuntimeEventId(context, 2), ledger.LastEventId);
            Assert.Equal(new[] { ledger.LastEventId }, ledger.CausalFrontier());
        }
    }

    [Fact]
    public void VirtualNopSegmentRejectsInvalidExtentBeforeMaterialization()
    {
        var context = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var site = new PortableTypedActivationSite(1, 1, 0, "test-artifact");
        Assert.Throws<InvalidDataException>(() => new PortableDeferredNopSegment(0, 0, new(context, 1), 1, 1, site, 0));
        Assert.Throws<InvalidDataException>(() => new PortableDeferredNopSegment(0, 257, new(context, 1), 1, 1, site, 0));
        Assert.Throws<InvalidDataException>(() => new PortableDeferredNopSegment(0, 1, new(context, 0), 1, 1, site, 0));
        Assert.Throws<OverflowException>(() => new PortableDeferredNopSegment(int.MaxValue, 2, new(context, 1), 1, 1, site, 0));
        Assert.Throws<OverflowException>(() => new PortableDeferredNopSegment(0, 2, new(context, ulong.MaxValue), 1, 1, site, 0));
        Assert.Throws<OverflowException>(() => new PortableDeferredNopSegment(0, 2, new(context, 1), ulong.MaxValue, 1, site, 0));
        Assert.Throws<OverflowException>(() => new PortableDeferredNopSegment(0, 2, new(context, 1), 1, ulong.MaxValue, site, 0));
        Assert.Throws<OverflowException>(() => new PortableDeferredNopSegment(0, 2, new(context, 1), 1, 1, site, int.MaxValue));
    }

    [Fact]
    public void AffineContextIndexDoesNotOverflowAtLargeGlobalPositions()
    {
        var index = new PortableContextEventIndex();
        index.Append(0);
        index.Append(int.MaxValue - 1);
        index.Append(int.MaxValue);
        Assert.True(index.TryResolve(2, out int second));
        Assert.Equal(int.MaxValue - 1, second);
        Assert.True(index.TryResolve(3, out int third));
        Assert.Equal(int.MaxValue, third);
        Assert.Equal(2, index.AffinePrefixLength);
    }

    [Fact]
    public void InterleavedPublicationRetainsExactDependencyAndOrderAcrossTopologyChanges()
    {
        Guid session = Guid.NewGuid();
        var contexts = Enumerable.Range(1, 3).Select(i => new PortableRuntimeContextId(session, (ulong)i)).ToArray();
        var sequences = new ulong[contexts.Length];
        using var ledger = new PortableEventPublication(session, 2048, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        var expected = new List<PortablePublishedEvent>();
        var random = new Random(2026);
        for (int i = 0; i < 1024; i++)
        {
            int participant = i < 384 ? i % 3 : random.Next(3);
            var id = new PortableRuntimeEventId(contexts[participant], ++sequences[participant]);
            PortableRuntimeEventId[] edges = i == 0 ? [] : [expected[random.Next(i)].Id];
            var published = ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                (ulong)i, 0, edges.Length == 0 ? Array.Empty<PortableRuntimeEventId>() : edges));
            expected.Add(published);
            Assert.Equal((ulong)i + 1, published.CommitSequence);
        }
        foreach (var value in expected) Assert.Same(value, ledger.ReadCommitted(value.Id));
        Assert.Equal(expected, ledger.Events);
        Assert.Equal(1024, ledger.VerifiedCausalCount);
        foreach (var value in expected.Skip(1))
            Assert.Equal(CausalRelation.Before, ledger.CompareCausal(value.Effect!.Dependencies[0], value.Id));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ledger.ReadCommitted(new(new(Guid.NewGuid(), contexts[0].Ordinal), 1)));
    }

    [Fact]
    public void CompareAffineContextIndexAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool affine = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                if (affine)
                {
                    var index = new PortableContextEventIndex();
                    for (int i = 0; i < count; i++) index.Append(1 + i * 2);
                    if (index.TailBlocks != 0 || !index.TryResolve(count, out int last) || last != 1 + (count - 1) * 2)
                        throw new InvalidDataException("Affine index mismatch.");
                    GC.KeepAlive(index);
                }
                else
                {
                    var index = new List<int>();
                    for (int i = 0; i < count; i++) index.Add(1 + i * 2);
                    if (index[^1] != 1 + (count - 1) * 2)
                        throw new InvalidDataException("Explicit index mismatch.");
                    GC.KeepAlive(index);
                }
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_context_index_{(affine ? "affine" : "explicit")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void RepeatedJournalIntervalsPreserveMixedPagesAndCapturedPrefixes()
    {
        var pages = new PortableSegmentedJournalPages<object>();
        var scalar = new List<object>();
        void Add(object value, int count)
        {
            pages.AddRepeated(value, count);
            for (int i = 0; i < count; i++) scalar.Add(value);
        }

        for (int i = 0; i < 29; i++)
        {
            var value = new object();
            pages.Add(value);
            scalar.Add(value);
        }
        var initial = pages.CapturePrefix();
        Add(new object(), 256);
        Assert.Equal(31, pages.StoredReferences);
        var first = pages.CapturePrefix();
        Add(new object(), 400);
        var ordinary = new object();
        pages.Add(ordinary);
        scalar.Add(ordinary);
        Add(new object(), 97);
        var second = pages.CapturePrefix();
        Assert.True(pages.StoredReferences < 40);
        for (int i = 0; i < scalar.Count; i++)
        {
            Assert.Same(scalar[i], pages[i]);
            Assert.Same(scalar[i], second[i]);
            if (i < first.Count) Assert.Same(scalar[i], first[i]);
            if (i < initial.Count) Assert.Same(scalar[i], initial[i]);
        }

        foreach (int i in new[] { 0, 29, 255, 256, 284, 512, scalar.Count - 1 })
        {
            var replacement = new object();
            pages[i] = replacement;
            Assert.Same(replacement, pages[i]);
            Assert.Same(scalar[i], second[i]);
            if (i < first.Count) Assert.Same(scalar[i], first[i]);
            if (i < initial.Count) Assert.Same(scalar[i], initial[i]);
            scalar[i] = replacement;
        }
        // Growth after replacing a row in the partial run page.
        Add(new object(), 300);
        for (int i = 0; i < scalar.Count; i++) Assert.Same(scalar[i], pages[i]);
        int previous = pages.Count;
        pages.AddRepeated(new object(), 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages.AddRepeated(new object(), -1));
        Assert.Throws<OverflowException>(() => pages.AddRepeated(new object(), int.MaxValue));
        Assert.Equal(previous, pages.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages[previous]);
        Assert.Throws<ArgumentOutOfRangeException>(() => first[first.Count]);
    }

    [Fact]
    public void OrderJournalStoresVirtualSegmentsWithoutPerEventReferences()
    {
        var journal = new PortableEventPublication.OrderJournal();
        journal.EnableSegments();
        var context = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new PortableTypedActivationSite(1, 1, 0, "test-artifact");
        var expected = new List<PortablePublishedEvent>();
        for (int i = 0; i < 29; i++)
        {
            var id = new PortableRuntimeEventId(context, (ulong)i + 1);
            var row = new PortablePublishedEvent((ulong)i + 1, (ulong)i + 1, id,
                null, null, null, null, new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                    (ulong)i + 1, 0, Array.Empty<PortableRuntimeEventId>()), PortableEventDomain.Semantic);
            journal.Add(PortableAdmittedOrder.FromPublic(row));
            expected.Add(row);
        }
        var segment = new PortableDeferredNopSegment(29, 256, new(context, 30), 30, 30, activation, 100);
        journal.AddSegment(segment);
        Assert.Equal(285, journal.Count);
        Assert.Equal(31, journal.StoredReferences);
        var snapshot = journal.CapturePrefix();
        var next = new PortableDeferredNopSegment(285, 96, new(context, 286), 286, 286, activation, 500);
        journal.AddSegment(next);
        Assert.Equal(381, journal.Count);
        Assert.Equal(32, journal.StoredReferences);
        Assert.Throws<InvalidDataException>(() => journal.AddSegment(segment));
        Assert.Equal(381, journal.Count);

        for (int i = 29; i < journal.Count; i++)
        {
            var row = journal[i];
            Assert.False(row.IsEventMaterialized);
            Assert.Equal((ulong)i + 1, row.CommitSequence);
            Assert.Equal((ulong)i + 1, row.Id.Sequence);
            Assert.Equal((ulong)i + 1, row.LogicalTime);
        }
        for (int i = 0; i < journal.Count; i++)
        {
            var row = journal[i];
            var value = i < 29 ? expected[i] : i < 285 ? segment.Read(i - 29) : next.Read(i - 285);
            Assert.Same(value, row.PublicEvent);
            if (i < snapshot.Count) Assert.Same(value, snapshot[i].PublicEvent);
        }
        var projection = journal[256].Materialize();
        journal[256] = PortableAdmittedOrder.FromProjection(projection);
        Assert.Same(projection, journal[256].Materialize());
        Assert.False(snapshot[256].IsMaterialized);
        Assert.Same(projection.PublicEvent, snapshot[256].PublicEvent);
        Assert.Equal(285, snapshot.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => snapshot[285]);
        Assert.Same(next.Read(95), journal[380].PublicEvent);
    }

    [Fact]
    public void PagedJournalPreservesExactPositionsAcrossGrowthAndReplacement()
    {
        var pages = new PortableJournalPages<object>();
        var expected = new List<object>();
        int count = PortableJournalPages<object>.PageSize * 3 + 1;
        for (int i = 0; i < count; i++)
        {
            var value = new object();
            pages.Add(value);
            expected.Add(value);
            Assert.Equal(i + 1, pages.Count);
            Assert.Same(value, pages[i]);
        }
        foreach (int i in new[] { 0, 3, 4, 255, 256, 511, 512, count - 1 })
            pages[i] = expected[i] = new object();
        for (int i = 0; i < count; i++) Assert.Same(expected[i], pages[i]);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages[count]);
        Assert.Throws<ArgumentOutOfRangeException>(() => pages[count] = new object());
    }

    [Fact]
    public void PagedPublicationRetainsExactIdentityAndProjectionAcrossPageBoundaries()
    {
        const int count = 1025;
        Guid session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        using var ledger = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
        var events = new PortablePublishedEvent[count];
        for (int i = 0; i < count; i++)
            events[i] = ledger.Publish(new PortableTemporalEffect(new(context, (ulong)i + 1),
                PortableTemporalEffectKind.Yield, (ulong)i, 0, Array.Empty<PortableRuntimeEventId>()));
        var order = ledger.ProjectPublicTimeline();
        var repeated = ledger.ProjectPublicTimeline();
        for (int i = 0; i < count; i++)
        {
            Assert.Same(events[i], ledger.ReadCommitted(events[i].Id));
            Assert.Same(events[i], order[i].PublicEvent);
            Assert.Same(order[i], repeated[i]);
        }
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(events[255].Id, events[1024].Id));
        Assert.Throws<InvalidOperationException>(() => ledger.Publish(new PortableTemporalEffect(
            new(context, (ulong)count + 1), PortableTemporalEffectKind.Yield, (ulong)count, 0, [])));
    }

    [Fact]
    public void ConfidentialColumnAllocatesOnlyOccupiedPagesAndPreservesExactReplay()
    {
        int pageSize = PortableJournalPages<PortableAdmittedOrder>.PageSize;
        int count = 4 * pageSize + 1;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        using var ledger = new PortableEventPublication(ctx.Session, count, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        var expected = new PortablePublishedEvent[count];
        for (int i = 0; i < count; i++)
        {
            bool secret = i == pageSize || i == pageSize + 1 || i == 3 * pageSize - 1;
            var id = new PortableRuntimeEventId(ctx, (ulong)i + 1);
            expected[i] = ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                (ulong)i, (ulong)i + 100, i == 0 ? Array.Empty<PortableRuntimeEventId>() : [expected[i - 1].Id]),
                secret ? PortableEventVisibility.Secret : PortableEventVisibility.Public);
            if (i < pageSize) Assert.Equal(0, ledger.SecretStoragePageCount);
        }
        Assert.Equal(2, ledger.SecretStoragePageCount);
        var projected = ledger.ProjectPublicTimeline();
        var repeated = ledger.ProjectPublicTimeline();
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        for (int i = 0; i < count; i++)
        {
            var value = ledger.ReadCommitted(expected[i].Id);
            Assert.True(PortableSnapshotTrace.SamePublicEvent(expected[i], value));
            Assert.Equal(expected[i].Id, value.Id);
            Assert.Same(projected[i], repeated[i]);
            if (expected[i].Visibility == PortableEventVisibility.Secret)
            {
                Assert.Null(projected[i].PublicEvent);
                Assert.NotSame(expected[i], value);
            }
            else Assert.Same(expected[i], value);
        }
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(expected[pageSize].Id, expected[^1].Id));
        ledger.Dispose();
        Assert.Equal(0, ledger.SecretStoragePageCount);
        Assert.Throws<ObjectDisposedException>(() => ledger.ReadCommitted(expected[pageSize].Id));
        Assert.True(PortableSnapshotTrace.SamePublicEvent(expected[pageSize], snapshot.ReadEvent(pageSize)));
        Assert.Null(ledger.ProjectPublicTimeline()[pageSize].PublicEvent);
    }

    [Fact]
    public void SmallDependencyStoragePreservesIdentityMultiplicityAndOwnership()
    {
        var session = Guid.NewGuid();
        var a = new PortableRuntimeContextId(session, 1);
        var b = new PortableRuntimeContextId(session, 2);
        using var ledger = new PortableEventPublication(session, 8, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        var first = ledger.Publish(new PortableTemporalEffect(new(a, 1),
            PortableTemporalEffectKind.Yield, 1, 0, Array.Empty<PortableRuntimeEventId>()));
        var mutable = new[] { first.Id };
        var second = ledger.Publish(new PortableTemporalEffect(new(b, 1),
            PortableTemporalEffectKind.Yield, 2, 0, mutable));
        mutable[0] = second.Id;
        Assert.Equal(first.Id, Assert.Single(second.Effect!.Dependencies));
        Assert.False(second.Effect.Dependencies is IList<PortableRuntimeEventId>);
        Assert.Throws<ArgumentOutOfRangeException>(() => second.Effect.Dependencies[1]);

        var pair = new List<PortableRuntimeEventId> { second.Id, first.Id };
        var third = ledger.Publish(new PortableTemporalEffect(new(a, 2),
            PortableTemporalEffectKind.Yield, 3, 0, pair));
        pair.Clear();
        Assert.Equal(new[] { second.Id, first.Id }, third.Effect!.Dependencies);
        Assert.Throws<ArgumentOutOfRangeException>(() => third.Effect.Dependencies[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => third.Effect.Dependencies[2]);

        var fourth = ledger.Publish(new PortableTemporalEffect(new(a, 3),
            PortableTemporalEffectKind.Yield, 4, 0, [third.Id, third.Id]));
        Assert.Equal(new[] { third.Id, third.Id }, fourth.Effect!.Dependencies);
        Assert.Equal(third.Id, Assert.Single(ledger.ProjectPublicTimeline()[3].Dependencies));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(second.Id, fourth.Id));
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        Assert.True(PortableSnapshotTrace.SamePublicEvent(fourth, snapshot.ReadEvent(3)));
        var foreign = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 1);
        Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(new(a, 4),
            PortableTemporalEffectKind.Yield, 5, 0, [foreign])));
        Assert.Equal(4, ledger.EventCount);
    }

    [Fact]
    public void CompareSmallDependencyStorageAgainstArrayWrapper()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var source = new[] { new PortableRuntimeEventId(ctx, 1), new PortableRuntimeEventId(ctx, 2) };
        var rows = new IReadOnlyList<PortableRuntimeEventId>[count];
        output.WriteLine("publication_dependencies,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (int fanIn in new[] { 1, 2 })
        {
            var edges = source.Take(fanIn).ToArray();
            for (int sample = -2; sample < 7; sample++)
                for (int turn = 0; turn < 2; turn++)
                {
                    bool compact = ((sample + turn) & 1) != 0;
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++)
                        rows[i] = compact ? PortableEventPublication.FreezeDependencies(edges) :
                            Array.AsReadOnly(edges.ToArray());
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(edges, rows[^1]);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"publication_dependencies_{fanIn}_{(compact ? "compact" : "array")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
                }
        }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void SessionRelativeDependenciesAreExactAndIndependentOfLedgerLifetime()
    {
        var session = Guid.NewGuid();
        var token = new PortableEventPublication.DependencySession(session);
        var a = new PortableRuntimeEventId(new(session, 0), ulong.MaxValue);
        var b = new PortableRuntimeEventId(new(session, ulong.MaxValue), ulong.MaxValue - 1);
        var foreign = new PortableRuntimeEventId(new(Guid.NewGuid(), 0), ulong.MaxValue);
        foreach (var source in new[]
        {
            new[] { a }, new[] { a, b }, new[] { a, b, a, b, a },
            new[] { foreign }, new[] { a, foreign }, new[] { a, b, foreign, a }
        })
        {
            var expected = source.ToArray();
            var frozen = PortableEventPublication.FreezeDependencies(source, token);
            Array.Clear(source);
            Assert.Equal(expected, frozen);
            for (int i = 0; i < expected.Length; ++i) Assert.Equal(expected[i], frozen[i]);
            Assert.Throws<ArgumentOutOfRangeException>(() => frozen[-1]);
            Assert.Throws<ArgumentOutOfRangeException>(() => frozen[frozen.Count]);
        }

        var ctx = new PortableRuntimeContextId(session, 1);
        using var ledger = new PortableEventPublication(session, 8, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        var prior = Enumerable.Range(1, 4).Select(i => ledger.Publish(new PortableTemporalEffect(
            new(ctx, (ulong)i), PortableTemporalEffectKind.Yield, (ulong)i, 0,
            Array.Empty<PortableRuntimeEventId>()))).ToArray();
        var edges = new[] { prior[2].Id, prior[0].Id, prior[1].Id, prior[2].Id, prior[3].Id };
        var fifth = ledger.Publish(new PortableTemporalEffect(new(ctx, 5),
            PortableTemporalEffectKind.Yield, 5, 0, edges));
        Assert.Equal(edges, fifth.Effect!.Dependencies);
        Assert.Equal(edges.Distinct(), ledger.ProjectPublicTimeline()[4].Dependencies);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(prior[0].Id, fifth.Id));
        Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(new(ctx, 6),
            PortableTemporalEffectKind.Yield, 6, 0, [prior[0].Id, prior[1].Id, foreign])));
        Assert.Equal(5, ledger.EventCount);
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        ledger.Dispose();
        Assert.Equal(edges, fifth.Effect.Dependencies);
        Assert.True(PortableSnapshotTrace.SamePublicEvent(fifth, snapshot.ReadEvent(4)));
    }

    [Fact]
    public void CompareSessionRelativeDependencyAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var session = Guid.NewGuid();
        var token = new PortableEventPublication.DependencySession(session);
        var rows = new IReadOnlyList<PortableRuntimeEventId>[count];
        output.WriteLine("publication_session_edges,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (int fanIn in new[] { 1, 2, 4, 16 })
        {
            var edges = Enumerable.Range(1, fanIn).Select(i =>
                new PortableRuntimeEventId(new(session, (ulong)i), (ulong)i)).ToArray();
            for (int sample = -2; sample < 7; sample++)
                for (int turn = 0; turn < 2; turn++)
                {
                    bool packed = ((sample + turn) & 1) != 0;
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; ++i)
                        rows[i] = PortableEventPublication.FreezeDependencies(edges, packed ? token : null);
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(edges, rows[^1]);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"publication_session_edges_{fanIn}_{(packed ? "relative" : "full")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
                }
        }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void NarrowCoordinatesPromoteExactlyAtOrdinalBoundaries()
    {
        var session = Guid.NewGuid();
        var token = new PortableEventPublication.DependencySession(session);
        var zero = new PortableRuntimeEventId(new(session, 0), 0);
        var limit = new PortableRuntimeEventId(new(session, uint.MaxValue), uint.MaxValue);
        var wideContext = new PortableRuntimeEventId(new(session, (ulong)uint.MaxValue + 1), 1);
        var wideSequence = new PortableRuntimeEventId(new(session, 1), (ulong)uint.MaxValue + 1);
        var maximum = new PortableRuntimeEventId(new(session, ulong.MaxValue), ulong.MaxValue);
        var foreign = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 1);
        foreach (var source in new[]
        {
            new[] { zero }, new[] { limit }, new[] { wideContext }, new[] { wideSequence },
            new[] { zero, limit }, new[] { limit, wideContext }, new[] { wideSequence, limit },
            new[] { zero, limit, zero, limit }, new[] { wideContext, zero, limit },
            new[] { limit, wideSequence, maximum, zero },
            new[] { zero, limit, maximum }, new[] { limit, wideContext, foreign, zero },
            new[] { zero, limit, foreign }, new[] { foreign, maximum, limit }
        })
        {
            var expected = source.ToArray();
            var compact = PortableEventPublication.FreezeDependencies(source, token);
            var baseline = PortableEventPublication.FreezeDependencies(source, token, narrow: false);
            Array.Clear(source);
            Assert.Equal(expected, compact);
            Assert.Equal(expected, baseline);
            for (int i = 0; i < expected.Length; ++i)
                Assert.Equal(baseline[i], compact[i]);
            Assert.Throws<ArgumentOutOfRangeException>(() => compact[-1]);
            Assert.Throws<ArgumentOutOfRangeException>(() => compact[compact.Count]);
        }
    }

    [Fact]
    public void CompareNarrowCoordinatesAgainstFullWidth()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var session = Guid.NewGuid();
        var token = new PortableEventPublication.DependencySession(session);
        var rows = new IReadOnlyList<PortableRuntimeEventId>[count];
        output.WriteLine("publication_narrow_edges,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (int fanIn in new[] { 1, 2, 4, 16 })
        {
            var edges = Enumerable.Range(1, fanIn).Select(i =>
                new PortableRuntimeEventId(new(session, (ulong)i), uint.MaxValue - (ulong)i)).ToArray();
            for (int sample = -2; sample < 7; sample++)
                for (int turn = 0; turn < 2; turn++)
                {
                    bool narrow = ((sample + turn) & 1) != 0;
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; ++i)
                        rows[i] = PortableEventPublication.FreezeDependencies(edges, token, narrow);
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(edges, rows[^1]);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"publication_narrow_edges_{fanIn}_{(narrow ? "narrow" : "wide")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
                }
        }
        GC.KeepAlive(rows);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(0)]
    public void DeltaDependenciesPreserveRandomAccessAndSignedBoundaries(int width)
    {
        var session = Guid.NewGuid();
        var token = new PortableEventPublication.DependencySession(session);
        var origin = new PortableRuntimeEventId(new(session, 40_000), 40_000);
        var source = Enumerable.Repeat(origin, 16).ToArray();
        long dc = width switch { 1 => 0, 2 => -128, 4 => -32768, _ => -32769 };
        long ds = width switch { 1 => -128, 2 => 127, 4 => 32767, _ => 32768 };
        source[1] = new(new(session, (ulong)(40_000 + dc)), (ulong)(40_000 + ds));
        source[15] = new(new(session, 40_000), 39_999);
        var expected = source.ToArray();
        var compressed = PortableEventPublication.FreezeDependencies(source, token);
        var baseline = PortableEventPublication.FreezeDependencies(source, token, deltas: false);
        Assert.Equal(width, PortableEventPublication.DependencyResidualWidth(compressed));
        Array.Clear(source);
        Assert.Equal(expected, compressed);
        Assert.Equal(expected, baseline);
        for (int i = expected.Length - 1; i >= 0; --i) Assert.Equal(expected[i], compressed[i]);
        Assert.Throws<ArgumentOutOfRangeException>(() => compressed[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => compressed[compressed.Count]);
    }

    [Fact]
    public void DeltaDependenciesRemainExactInCommittedCausalHistory()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        using var ledger = new PortableEventPublication(ctx.Session, 32, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        var prior = Enumerable.Range(1, 16).Select(i => ledger.Publish(new PortableTemporalEffect(
            new(ctx, (ulong)i), PortableTemporalEffectKind.Yield, (ulong)i, 0,
            Array.Empty<PortableRuntimeEventId>()))).ToArray();
        var edges = prior.Reverse().Select(e => e.Id).Append(prior[7].Id).ToArray();
        var entry = ledger.Publish(new PortableTemporalEffect(new(ctx, 17),
            PortableTemporalEffectKind.Yield, 17, 0, edges));
        Assert.Equal(1, PortableEventPublication.DependencyResidualWidth(entry.Effect!.Dependencies));
        Assert.Equal(edges, entry.Effect.Dependencies);
        Assert.Equal(edges.Distinct(), ledger.ProjectPublicTimeline()[16].Dependencies);
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(prior[0].Id, entry.Id));
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        ledger.Dispose();
        Assert.Equal(edges, snapshot.ReadEvent(16).Effect!.Dependencies);
    }

    [Fact]
    public void CompareDeltaDependenciesAgainstAbsoluteCoordinates()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var session = Guid.NewGuid();
        var token = new PortableEventPublication.DependencySession(session);
        var rows = new IReadOnlyList<PortableRuntimeEventId>[count];
        output.WriteLine("publication_delta_edges,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (int fanIn in new[] { 8, 16, 64, 128 })
            foreach (int stride in new[] { 0, 1, 256, 65_536 })
            {
                var edges = Enumerable.Range(0, fanIn).Select(i =>
                    new PortableRuntimeEventId(new(session, (ulong)(1 + stride * i)), (ulong)(1000 + i))).ToArray();
                for (int sample = -2; sample < 7; sample++)
                    for (int turn = 0; turn < 2; turn++)
                    {
                        bool delta = ((sample + turn) & 1) != 0;
                        long bytes = GC.GetAllocatedBytesForCurrentThread();
                        long start = Stopwatch.GetTimestamp();
                        for (int i = 0; i < count; ++i)
                            rows[i] = PortableEventPublication.FreezeDependencies(edges, token, deltas: delta);
                        long elapsed = Stopwatch.GetTimestamp() - start;
                        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                        Assert.Equal(edges, rows[^1]);
                        if (sample >= 0)
                            output.WriteLine(FormattableString.Invariant(
                                $"publication_delta_edges_{fanIn}_{stride}_{(delta ? "delta" : "absolute")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
                    }
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void JournalPagePrefixesSurviveAppendReplacementAndMultipleCaptures()
    {
        var pages = new PortableJournalPages<int>();
        int size = PortableJournalPages<int>.PageSize;
        for (int i = 0; i < size * 2 + 3; ++i) pages.Add(i);
        var first = pages.CapturePrefix();
        pages[0] = -1;
        pages[size + 1] = -2;
        pages[size * 2] = -3;
        for (int i = size * 2 + 3; i < size * 3; ++i) pages.Add(i);
        var second = pages.CapturePrefix();
        pages[0] = -4;
        pages[size * 2] = -5;
        pages.Add(size * 3);
        Assert.Equal(Enumerable.Range(0, size * 2 + 3), first);
        Assert.Equal(size * 3, second.Count);
        Assert.Equal(-1, second[0]);
        Assert.Equal(-2, second[size + 1]);
        Assert.Equal(-3, second[size * 2]);
        Assert.Equal(-4, pages[0]);
        Assert.Equal(-5, pages[size * 2]);
        Assert.Throws<ArgumentOutOfRangeException>(() => first[first.Count]);
        Assert.False(first is IList<int>);
    }

    [Fact]
    public void SharedPublicSnapshotPagesRemainIndependentAcrossMaterializationAndSecrets()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        int size = PortableJournalPages<PortableAdmittedOrder>.PageSize;
        using var ledger = new PortableEventPublication(ctx.Session, size * 3, PortableEventDomain.Semantic);
        for (int i = 1; i <= size * 2 + 1; ++i)
            ledger.Publish(new PortableTemporalEffect(new(ctx, (ulong)i), PortableTemporalEffectKind.Yield,
                (ulong)i, (ulong)i, Array.Empty<PortableRuntimeEventId>()));
        var expected = ledger.Events.ToArray();
        using var first = new PortableSnapshotTrace(ledger.Events);
        Assert.True(first.UsesSharedPages);
        var publicEvents = Assert.IsAssignableFrom<IReadOnlyList<PortablePublishedEvent>>(
            first.SharePublicEvents(expected.Length));
        var projected = ledger.ProjectPublicTimeline();
        var secret = ledger.Publish(new PortableTemporalEffect(new(ctx, (ulong)expected.Length + 1),
            PortableTemporalEffectKind.Yield, 0, 42, Array.Empty<PortableRuntimeEventId>()),
            PortableEventVisibility.Secret);
        using var mixed = new PortableSnapshotTrace(ledger.Events);
        Assert.False(mixed.UsesSharedPages);
        Assert.Null(mixed.SharePublicEvents(ledger.Events.Count));
        ledger.Dispose();
        for (int i = 0; i < expected.Length; ++i)
        {
            Assert.Same(expected[i], first.ReadEvent(i));
            Assert.Same(expected[i], projected[i].PublicEvent);
        }
        first.Dispose();
        Assert.Equal(expected, publicEvents);
        Assert.Equal(42UL, mixed.ReadEvent(expected.Length).Effect!.Value);
        Assert.True(PortableSnapshotTrace.SamePublicEvent(secret, mixed.ReadEvent(expected.Length)));
    }

    [Fact]
    public void CompareSharedPageSnapshotAgainstFlatReferenceCopy()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        using var ledger = new PortableEventPublication(ctx.Session, count, PortableEventDomain.Semantic);
        for (int i = 1; i <= count; ++i)
            ledger.Publish(new PortableTemporalEffect(new(ctx, (ulong)i), PortableTemporalEffectKind.Yield,
                (ulong)i, 0, Array.Empty<PortableRuntimeEventId>()));
        var flat = ledger.Events.ToArray();
        output.WriteLine("publication_snapshot_pages,sample,events,elapsed_ns,thread_allocated_bytes");
        for (int sample = -2; sample < 7; ++sample)
            for (int turn = 0; turn < 2; ++turn)
            {
                bool paged = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                using var snapshot = new PortableSnapshotTrace(paged ? ledger.Events : flat);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(count, snapshot.Count);
                Assert.Same(flat[^1], snapshot.ReadEvent(count - 1));
                Assert.Equal(paged, snapshot.UsesSharedPages);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_snapshot_pages_{(paged ? "shared" : "flat")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void DeferredInstructionsPreserveExactReplayIdentityAndCausalOrder()
    {
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var eager = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var deferred = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        eager.EnableEagerInstructionEvents();
        eager.EnableCausalIndex(PortableLiveCausalMode.Verify);
        deferred.EnableCausalIndex(PortableLiveCausalMode.Verify);
        for (int i = 1; i <= 513; ++i)
        {
            var id = new PortableRuntimeEventId(ctx, (ulong)i);
            eager.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
            deferred.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
            Assert.True(deferred.IsDeferredInstruction(i - 1));
            Assert.False(deferred.IsEventMaterialized(i - 1));
        }
        Assert.Equal(CausalRelation.Before, deferred.CompareCausal(new(ctx, 1), new(ctx, 513)));
        using var actual = new PortableSnapshotTrace(deferred.Events);
        using var expected = new PortableSnapshotTrace(eager.Events);
        Assert.True(actual.UsesSharedPages);
        Assert.False(deferred.IsEventMaterialized(0));
        Assert.False(deferred.IsEventMaterialized(512));
        var views = new PortablePublishedEvent[16];
        System.Threading.Tasks.Parallel.For(0, views.Length, i => views[i] =
            actual.SharePublicEvents(513)![0]);
        Assert.All(views, value => Assert.Same(views[0], value));
        Assert.Same(views[0], deferred.ReadCommitted(new(ctx, 1)));
        Assert.True(deferred.IsEventMaterialized(0));
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Equal(eager.ProjectPublicTimeline().Select(e => e.Id), deferred.ProjectPublicTimeline().Select(e => e.Id));
        deferred.Dispose();
        Assert.Same(views[0], actual.ReadEvent(0));
    }

    [Fact]
    public void DeferredInstructionFallsBackForCreationAndExplicitDependencies()
    {
        var session = Guid.NewGuid();
        var parent = new PortableRuntimeContextId(session, 1);
        var child = new PortableRuntimeContextId(session, 2);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var ledger = new PortableEventPublication(session, 8, PortableEventDomain.Semantic);
        ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        var created = ledger.Publish(new PortableTemporalEffect(new(parent, 1),
            PortableTemporalEffectKind.ContextCreated, 1, child.Ordinal, Array.Empty<PortableRuntimeEventId>()));
        ledger.RegisterCreation(child, created.Id);
        ledger.PublishTypedInstruction(new(child, 1), 2, typed, Array.Empty<PortableRuntimeEventId>());
        Assert.False(ledger.IsDeferredInstruction(1));
        Assert.Equal(created.Id, Assert.Single(ledger.Events[1].Effect!.Dependencies));
        ledger.PublishTypedInstruction(new(child, 2), 3, typed, [created.Id]);
        Assert.False(ledger.IsDeferredInstruction(2));
        Assert.Equal(created.Id, Assert.Single(ledger.Events[2].Effect!.Dependencies));
        ledger.PublishTypedInstruction(new(child, 3), 4, typed, Array.Empty<PortableRuntimeEventId>());
        Assert.True(ledger.IsDeferredInstruction(3));
        Assert.Equal(CausalRelation.Before, ledger.CompareCausal(created.Id, new(child, 3)));
        Assert.Throws<InvalidDataException>(() => ledger.PublishTypedInstruction(new(child, 5), 5, typed,
            Array.Empty<PortableRuntimeEventId>()));
        Assert.Equal(4, ledger.EventCount);
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Disabled)]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    public void FusedPredecessorReadPreservesMixedJournalAndLogicalTime(int causalMode)
    {
        var mode = (PortableLiveCausalMode)causalMode;
        var session = Guid.NewGuid();
        var a = new PortableRuntimeContextId(session, 1);
        var b = new PortableRuntimeContextId(session, 2);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var candidate = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        baseline.DisableFusedPredecessorRead();
        var ids = new List<PortableRuntimeEventId>();
        foreach (var ledger in new[] { baseline, candidate })
        {
            if (mode != PortableLiveCausalMode.Disabled) ledger.EnableCausalIndex(mode);
            ids.Clear();
            var sequences = new ulong[2];
            var previous = default(PortableRuntimeEventId);
            for (int i = 0; i < 513; ++i)
            {
                int lane = i & 1;
                var ctx = lane == 0 ? a : b;
                var id = new PortableRuntimeEventId(ctx, ++sequences[lane]);
                if (i == 160 || i >= 320 && i % 11 == 0)
                    ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                        (ulong)i, 0, [previous]));
                else
                    ledger.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
                ids.Add(id);
                previous = id;
            }
            Assert.Throws<InvalidDataException>(() => ledger.PublishTypedInstruction(
                new(a, sequences[0] + 2), 514, typed, Array.Empty<PortableRuntimeEventId>()));
            Assert.Equal(513, ledger.EventCount);
            Assert.False(ledger.IsEventMaterialized(511));
        }
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(candidate.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        for (int i = 0; i < ids.Count; ++i)
        {
            var left = baseline.Events[i];
            var right = candidate.Events[i];
            Assert.Equal(left.Id, right.Id);
            Assert.Equal(left.LogicalTime, right.LogicalTime);
            Assert.Equal(left.CommitSequence, right.CommitSequence);
        }
        if (mode != PortableLiveCausalMode.Disabled)
            for (int i = 0; i < ids.Count; i += 17)
                for (int j = 0; j < ids.Count; j += 19)
                    Assert.Equal(baseline.CompareCausal(ids[i], ids[j]), candidate.CompareCausal(ids[i], ids[j]));
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Disabled)]
    [InlineData((int)PortableLiveCausalMode.Sparse)]
    [InlineData((int)PortableLiveCausalMode.Adaptive)]
    [InlineData((int)PortableLiveCausalMode.Verify)]
    public void GeneralPredecessorReusePreservesExplicitEdgesAndLogicalClocks(int causalMode) =>
        CompareGeneralPredecessorPaths(causalMode, false, false);

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Disabled, false)]
    [InlineData((int)PortableLiveCausalMode.Sparse, false)]
    [InlineData((int)PortableLiveCausalMode.Adaptive, false)]
    [InlineData((int)PortableLiveCausalMode.Verify, false)]
    [InlineData((int)PortableLiveCausalMode.Adaptive, true)]
    public void GeneralContextHeadPreservesExplicitEdgesAndLogicalClocks(int causalMode, bool disableHead) =>
        CompareGeneralPredecessorPaths(causalMode, true, disableHead);

    private static void CompareGeneralPredecessorPaths(int causalMode, bool generalHead, bool disableHead)
    {
        var mode = (PortableLiveCausalMode)causalMode;
        var session = Guid.NewGuid();
        var contexts = new[] { new PortableRuntimeContextId(session, 1), new PortableRuntimeContextId(session, 2) };
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var candidate = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        if (generalHead) candidate.EnableGeneralContextHead();
        else baseline.DisableGeneralPredecessorReuse();
        if (disableHead)
        {
            baseline.DisableContextHeadCoordinates();
            candidate.DisableContextHeadCoordinates();
        }
        foreach (var ledger in new[] { baseline, candidate })
        {
            if (mode != PortableLiveCausalMode.Disabled) ledger.EnableCausalIndex(mode);
            var sequences = new ulong[2];
            var previous = new PortableRuntimeEventId[2];
            var random = new Random(2026);
            for (int i = 0; i < 513; ++i)
            {
                int lane = i < 128 ? i & 1 : random.Next(2);
                var id = new PortableRuntimeEventId(contexts[lane], ++sequences[lane]);
                if (i < 128 || sequences[1 - lane] == 0 || sequences[lane] == 1 || i % 4 == 0)
                    ledger.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
                else
                {
                    var local = previous[lane];
                    var other = previous[1 - lane];
                    IReadOnlyList<PortableRuntimeEventId> edges = (i % 3) switch
                    {
                        0 => [local],
                        1 => [local, other, local],
                        _ => [other, local]
                    };
                    ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                        (ulong)i, 0, edges));
                }
                previous[lane] = id;
            }
            var next = new PortableRuntimeEventId(contexts[0], sequences[0] + 1);
            Assert.Throws<InvalidDataException>(() => ledger.Publish(new PortableTemporalEffect(next,
                PortableTemporalEffectKind.Yield, 514, 0, [previous[0], next])));
            Assert.Equal(513, ledger.EventCount);
            ledger.Publish(new PortableTemporalEffect(next, PortableTemporalEffectKind.Yield,
                514, 0, [previous[0], previous[1]]));
            Assert.Equal(514, ledger.EventCount);
        }
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(candidate.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        for (int i = 0; i < baseline.EventCount; ++i)
        {
            var left = baseline.Events[i];
            var right = candidate.Events[i];
            Assert.Equal(left.LogicalTime, right.LogicalTime);
            Assert.Equal(left.Effect!.Dependencies.ToArray(), right.Effect!.Dependencies.ToArray());
        }
        if (mode != PortableLiveCausalMode.Disabled)
            for (int i = 0; i < baseline.EventCount; i += 17)
                for (int j = 0; j < baseline.EventCount; j += 19)
                    Assert.Equal(baseline.CompareCausal(baseline.Events[i].Id, baseline.Events[j].Id),
                        candidate.CompareCausal(candidate.Events[i].Id, candidate.Events[j].Id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LastEventIdentityTracksExactCommittedPrefixAcrossStorageShapes(bool individual, bool eager)
    {
        var session = Guid.NewGuid();
        var contexts = new[] { new PortableRuntimeContextId(session, 1), new PortableRuntimeContextId(session, 2) };
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 512, PortableEventDomain.Semantic);
        using var candidate = new PortableEventPublication(session, 512, PortableEventDomain.Semantic);
        baseline.DisableLastEventIdentity();
        foreach (var ledger in new[] { baseline, candidate })
        {
            if (individual) ledger.EnableIndividualInstructionRows();
            if (eager) ledger.EnableEagerInstructionEvents();
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        }
        var empty = Record.Exception(() => { _ = baseline.LastEventId; });
        Assert.NotNull(empty);
        Assert.Equal(empty!.GetType(), Record.Exception(() => { _ = candidate.LastEventId; })!.GetType());
        var sequences = new ulong[2];
        for (int i = 0; i < 257; ++i)
        {
            int lane = i & 1;
            var id = new PortableRuntimeEventId(contexts[lane], ++sequences[lane]);
            foreach (var ledger in new[] { baseline, candidate })
            {
                if (i == 160)
                    ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                        (ulong)i, 123, Array.Empty<PortableRuntimeEventId>()), PortableEventVisibility.Secret);
                else if (i >= 192 && i % 7 == 0)
                    ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                        (ulong)i, 0, Array.Empty<PortableRuntimeEventId>()));
                else
                    ledger.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
                Assert.Equal(id, ledger.LastEventId);
                if (i == 127 && !eager) Assert.False(ledger.IsEventMaterialized(i));
            }
        }
        var last = candidate.LastEventId;
        foreach (var ledger in new[] { baseline, candidate })
        {
            Assert.Throws<InvalidDataException>(() => ledger.PublishTypedInstruction(
                new(contexts[0], sequences[0] + 2), 258, typed, Array.Empty<PortableRuntimeEventId>()));
            Assert.Equal(last, ledger.LastEventId);
            Assert.Equal(257, ledger.EventCount);
            Assert.Throws<InvalidOperationException>(() => ledger.DisableLastEventIdentity());
        }
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(candidate.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        baseline.Dispose();
        candidate.Dispose();
        Assert.Equal(baseline.LastEventId, candidate.LastEventId);
        Assert.Equal(last, candidate.LastEventId);
    }

    [Theory]
    [InlineData((int)PortableLiveCausalMode.Disabled, false)]
    [InlineData((int)PortableLiveCausalMode.Sparse, false)]
    [InlineData((int)PortableLiveCausalMode.Adaptive, false)]
    [InlineData((int)PortableLiveCausalMode.Verify, false)]
    [InlineData((int)PortableLiveCausalMode.Adaptive, true)]
    public void ContextHeadCoordinatesPreserveExactReplayAcrossClockJumps(int causalMode, bool disableLocalAdvance)
    {
        var mode = (PortableLiveCausalMode)causalMode;
        var session = Guid.NewGuid();
        var contexts = new[] { new PortableRuntimeContextId(session, 1), new PortableRuntimeContextId(session, 2) };
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var candidate = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        baseline.DisableContextHeadCoordinates();
        foreach (var ledger in new[] { baseline, candidate })
        {
            if (mode != PortableLiveCausalMode.Disabled) ledger.EnableCausalIndex(mode);
            if (disableLocalAdvance) ledger.DisableLocalCausalAdvance();
            var sequences = new ulong[2];
            var previous = new PortableRuntimeEventId[2];
            for (int i = 0; i < 513; ++i)
            {
                int lane = i < 128 ? 0 : i & 1;
                var id = new PortableRuntimeEventId(contexts[lane], ++sequences[lane]);
                if (i == 129 || i >= 320 && i % 11 == 0)
                    ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                        (ulong)i, 123, [previous[1 - lane]]),
                        i == 129 ? PortableEventVisibility.Secret : PortableEventVisibility.Public);
                else
                    ledger.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
                previous[lane] = id;
                Assert.Equal(id, ledger.LastEventId);
            }
            Assert.Throws<InvalidDataException>(() => ledger.PublishTypedInstruction(
                new(contexts[0], sequences[0] + 2), 514, typed, Array.Empty<PortableRuntimeEventId>()));
            ledger.PublishTypedInstruction(new(contexts[0], sequences[0] + 1), 515, typed,
                Array.Empty<PortableRuntimeEventId>());
            Assert.Equal(514, ledger.EventCount);
            Assert.False(ledger.IsEventMaterialized(513));
        }
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(candidate.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Equal(baseline.LocalCausalAdvanceHits, candidate.LocalCausalAdvanceHits);
        for (int i = 0; i < baseline.EventCount; ++i)
        {
            Assert.Equal(baseline.Events[i].Id, candidate.Events[i].Id);
            Assert.Equal(baseline.Events[i].LogicalTime, candidate.Events[i].LogicalTime);
        }
        if (mode != PortableLiveCausalMode.Disabled)
            for (int i = 0; i < baseline.EventCount; i += 17)
                for (int j = 0; j < baseline.EventCount; j += 19)
                    Assert.Equal(baseline.CompareCausal(baseline.Events[i].Id, baseline.Events[j].Id),
                        candidate.CompareCausal(candidate.Events[i].Id, candidate.Events[j].Id));
    }

    [Fact]
    public void CompareDeferredInstructionPublicationAgainstEager()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        output.WriteLine("publication_deferred_instruction,sample,events,elapsed_ns,thread_allocated_bytes");
        for (int sample = -2; sample < 7; ++sample)
            for (int turn = 0; turn < 2; ++turn)
            {
                bool eager = ((sample + turn) & 1) != 0;
                using var ledger = new PortableEventPublication(ctx.Session, count, PortableEventDomain.Semantic);
                if (eager) ledger.EnableEagerInstructionEvents();
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 1; i <= count; ++i)
                    ledger.PublishTypedInstruction(new(ctx, (ulong)i), (ulong)i, typed,
                        Array.Empty<PortableRuntimeEventId>());
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(count, ledger.EventCount);
                Assert.Equal(eager, ledger.IsEventMaterialized(count - 1));
                Assert.Equal(3UL, ledger.Events[count - 1].Effect!.Value);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_deferred_instruction_{(eager ? "eager" : "deferred")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void PagedInstructionRowsMatchIndividualRowsAcrossMixedHistory()
    {
        var session = Guid.NewGuid();
        var a = new PortableRuntimeContextId(session, 1);
        var b = new PortableRuntimeContextId(session, 2);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var paged = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        baseline.EnableIndividualInstructionRows();
        baseline.EnableCausalIndex(PortableLiveCausalMode.Verify);
        paged.EnableCausalIndex(PortableLiveCausalMode.Verify);
        var sequences = new ulong[2];
        PortableRuntimeEventId previous = default;
        void Append(int from, int to)
        {
            for (int i = from; i < to; ++i)
            {
                int participant = i % 2;
                var id = new PortableRuntimeEventId(participant == 0 ? a : b, ++sequences[participant]);
                foreach (var ledger in new[] { baseline, paged })
                {
                    if (i % 7 == 0)
                        ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                            (ulong)i, (ulong)i, i == 0 ? Array.Empty<PortableRuntimeEventId>() : [previous]));
                    else
                        ledger.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
                }
                previous = id;
            }
        }
        Append(0, 257);
        using var prefix = new PortableSnapshotTrace(paged.Events);
        var shared = prefix.SharePublicEvents(257)!;
        Assert.False(paged.IsEventMaterialized(1));
        var first = shared[1];
        Append(257, 513);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(paged.Events);
        Assert.Equal(17, paged.DeferredInstructionPageCount);
        Assert.Equal(0, baseline.DeferredInstructionPageCount);
        Assert.Equal(257, prefix.Count);
        Assert.Same(first, actual.ReadEvent(1));
        Assert.False(paged.IsEventMaterialized(512));
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        var projection = paged.ProjectPublicTimeline();
        Assert.Same(first, projection[1].PublicEvent);
        Assert.Equal(baseline.ProjectPublicTimeline().Select(e => e.Id), projection.Select(e => e.Id));
        paged.Dispose();
        prefix.Dispose();
        Assert.Same(first, shared[1]);
        Assert.Same(first, actual.ReadEvent(1));
    }

    [Fact]
    public void ComparePagedInstructionRowsAgainstIndividualRows()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        output.WriteLine("publication_instruction_pages,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (int stride in new[] { 1, 4, 32 })
            for (int sample = -2; sample < 7; ++sample)
                for (int turn = 0; turn < 2; ++turn)
                {
                    bool paged = ((sample + turn) & 1) != 0;
                    using var ledger = new PortableEventPublication(ctx.Session, count, PortableEventDomain.Semantic);
                    if (!paged) ledger.EnableIndividualInstructionRows();
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; ++i)
                    {
                        var id = new PortableRuntimeEventId(ctx, (ulong)i + 1);
                        if (i % stride == 0)
                            ledger.PublishTypedInstruction(id, (ulong)i, typed, Array.Empty<PortableRuntimeEventId>());
                        else
                            ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                                (ulong)i, 0, Array.Empty<PortableRuntimeEventId>()));
                    }
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(count, ledger.EventCount);
                    Assert.False(ledger.IsEventMaterialized(0));
                    Assert.Equal(3UL, ledger.Events[0].Effect!.Value);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"publication_instruction_pages_{stride}_{(paged ? "paged" : "individual")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
                }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void AffineInstructionPagesPreserveFullWidthCoordinatesAndExportIdentity(int lanes)
    {
        var session = Guid.NewGuid();
        var page = new PortableDeferredInstructionPage(session, 1024);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var sites = Enumerable.Range(0, 3).Select(i =>
            new PortableTypedEventData(activation, new(activation, i, "00"))).ToArray();
        for (int i = 0; i < PortableDeferredInstructionPage.Size; ++i)
        {
            int lane = i % lanes;
            ulong step = (ulong)(i / lanes);
            page.Write(i, new(new(session, ulong.MaxValue - (ulong)lane), step + 1),
                ulong.MaxValue - step, 100 + step * 3, sites[i % 3]);
            page.MarkCommitted(i);
        }
        var first = page.Read(0);
        Assert.True(page.Seal());
        Assert.True(page.IsAffine);
        Assert.False(page.Seal());
        Assert.Same(first, page.Read(0));
        Assert.False(page.IsMaterialized(31));
        for (int i = 31; i >= 0; --i)
        {
            ulong step = (ulong)(i / lanes);
            var e = page.Read(i);
            Assert.Equal(1025UL + (ulong)i, e.CommitSequence);
            Assert.Equal(ulong.MaxValue - (ulong)(i % lanes), e.Id.Context.Ordinal);
            Assert.Equal(step + 1, e.Id.Sequence);
            Assert.Equal(ulong.MaxValue - step, e.LogicalTime);
            Assert.Equal(100 + step * 3, e.Effect!.Round);
            Assert.Same(sites[i % 3], e.Effect.Typed);
        }
    }

    [Fact]
    public void SparseAndIrregularInstructionPagesKeepExactFallbacks()
    {
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        var sparse = new PortableDeferredInstructionPage(session, 0);
        foreach (int i in new[] { 0, 17, 31 })
        {
            sparse.Write(i, new(ctx, (ulong)i + 1), (ulong)i, (ulong)i, typed);
            sparse.MarkCommitted(i);
        }
        sparse.Write(12, new(ctx, 99), 99, 99, typed); // never committed
        Assert.True(sparse.Seal());
        Assert.False(sparse.IsAffine);
        Assert.Equal(18UL, sparse.Read(17).Id.Sequence);
        Assert.Throws<InvalidDataException>(() => sparse.Id(12));
        var irregular = new PortableDeferredInstructionPage(session, 32);
        for (int i = 0; i < 32; ++i)
        {
            irregular.Write(i, new(ctx, (ulong)i + 1), (ulong)(i * i), (ulong)i, typed);
            irregular.MarkCommitted(i);
        }
        Assert.False(irregular.Seal());
        Assert.Equal(961UL, irregular.LogicalTime(31));
    }

    [Fact]
    public void CompareAffineInstructionPagesAgainstUncompressedPages()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var session = Guid.NewGuid();
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        output.WriteLine("publication_affine_pages,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (int lanes in new[] { 1, 2, 4 })
            for (int sample = -2; sample < 7; ++sample)
                for (int turn = 0; turn < 2; ++turn)
                {
                    bool compact = ((sample + turn) & 1) != 0;
                    using var ledger = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
                    if (!compact) ledger.DisableInstructionPageCompaction();
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; ++i)
                        ledger.PublishTypedInstruction(new(new(session, (ulong)(i % lanes + 1)), (ulong)(i / lanes + 1)),
                            (ulong)(i / lanes + 1), typed, Array.Empty<PortableRuntimeEventId>());
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(compact ? count / 32 : 0, ledger.AffineInstructionPageCount);
                    Assert.Equal(count, ledger.EventCount);
                    Assert.Equal(3UL, ledger.Events[count - 1].Effect!.Value);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"publication_affine_pages_{lanes}_{(compact ? "affine" : "raw")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
                }
    }

    [Fact]
    public void AffinePatternMemoReusesExactShapesAndKeepsEvictedPagesIndependent()
    {
        var session = Guid.NewGuid();
        var memo = new PortableDeferredInstructionPage.PatternMemo();
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var site = new PortableTypedEventData(activation, new(activation, 3, "00"));
        var equalButDistinct = new PortableTypedEventData(activation, new(activation, 3, "00"));
        PortableDeferredInstructionPage Make(int start, ulong stride, PortableTypedEventData metadata)
        {
            var page = new PortableDeferredInstructionPage(session, start);
            for (int i = 0; i < 32; ++i)
            {
                ulong sequence = (ulong)start + (ulong)i + 1;
                page.Write(i, new(new(session, 1), sequence), sequence, (ulong)i * stride, metadata);
                page.MarkCommitted(i);
            }
            Assert.True(page.Seal(memo));
            return page;
        }
        var first = Make(0, 1, site);
        var second = Make(32, 1, site);
        Assert.Equal(1L, memo.Hits);
        Assert.Equal(1L, memo.Misses);
        var distinct = Make(64, 1, equalButDistinct);
        Assert.Equal(2L, memo.Misses);
        Assert.Same(equalButDistinct, distinct.Read(0).Effect!.Typed);
        // More unique shapes than capacity force eviction regardless of hash distribution.
        for (int i = 2; i < 40; ++i) Make((i + 2) * 32, (ulong)i, site);
        Assert.InRange(memo.Occupied, 1, PortableDeferredInstructionPage.PatternMemo.Capacity);
        Assert.Equal(40L, memo.Misses);
        Assert.Equal(32UL, first.Read(31).Id.Sequence);
        Assert.Equal(64UL, second.Read(31).Id.Sequence);
        Assert.Same(site, first.Read(31).Effect!.Typed);
        Assert.Same(site, second.Read(31).Effect!.Typed);
        Assert.Equal(31UL, first.Read(31).Effect!.Round);
        Assert.Same(equalButDistinct, distinct.Read(31).Effect!.Typed);
    }

    [Fact]
    public void AffineJournalGeometrySharesAcrossDistinctActivationsWithoutAliasingEvents()
    {
        var session = Guid.NewGuid();
        var memo = new PortableDeferredInstructionPage.PatternMemo();
        PortableDeferredInstructionPage Make(int start, ulong roundStride, PortableTypedEventData site)
        {
            var page = new PortableDeferredInstructionPage(session, start);
            for (int i = 0; i < 32; ++i)
            {
                ulong seq = (ulong)start + (ulong)i + 1;
                page.Write(i, new(new(session, 1), seq), seq, (ulong)i * roundStride, site);
                page.MarkCommitted(i);
            }
            Assert.True(page.Seal(memo));
            return page;
        }
        var a = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var b = new PortableTypedActivationSite(1, 3, 0, "test-digest");
        var firstSite = new PortableTypedEventData(a, new(a, 3, "00"));
        var secondSite = new PortableTypedEventData(b, new(b, 3, "00"));
        var first = Make(0, 1, firstSite);
        var second = Make(32, 1, secondSite);
        Assert.True(first.SharesAffineGeometryWith(second));
        Assert.False(first.SharesAffineRegionWith(second));
        Assert.Equal(0L, memo.Hits);
        Assert.Equal(2L, memo.Misses);
        Assert.Equal(1L, memo.GeometryHits);
        Assert.Equal(1L, memo.GeometryMisses);
        Assert.False(first.SharesAffineGeometryWith(Make(64, 2, secondSite)));
        for (int i = 3; i < 40; ++i) Make(i * 32, (ulong)i, firstSite);
        Assert.True(first.SharesAffineGeometryWith(second));
        Assert.Same(firstSite, first.Read(31).Effect!.Typed);
        Assert.Same(secondSite, second.Read(31).Effect!.Typed);
        Assert.Equal(64UL, second.Read(31).Id.Sequence);
        Assert.Equal(31UL, second.Read(31).Effect!.Round);
    }

    [Fact]
    public void SharedInstructionGeometryPreservesReplayAcrossRepeatedMetadataChanges()
    {
        var session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        using var baseline = new PortableEventPublication(session, 512, PortableEventDomain.Semantic);
        using var optimized = new PortableEventPublication(session, 512, PortableEventDomain.Semantic);
        baseline.DisableInstructionGeometrySharing();
        foreach (var ledger in new[] { baseline, optimized })
        {
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
            for (int p = 0; p < 16; ++p)
            {
                var activation = new PortableTypedActivationSite(1, (ulong)p + 1, 0, "test-digest");
                var site = new PortableTypedEventData(activation, new(activation, 3, "00"));
                for (int i = 0; i < 32; ++i)
                {
                    ulong seq = (ulong)(p * 32 + i + 1);
                    ledger.PublishTypedInstruction(new(context, seq), seq, site,
                        Array.Empty<PortableRuntimeEventId>());
                }
            }
            Assert.Equal(16, ledger.AffineInstructionPageCount);
        }
        Assert.Equal(0L, baseline.InstructionGeometryHits);
        Assert.Equal(15L, optimized.InstructionGeometryHits);
        Assert.Equal(1L, optimized.InstructionGeometryMisses);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(optimized.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Equal(CausalRelation.Before, optimized.CompareCausal(new(context, 1), new(context, 512)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StructuralCommitQueriesPreserveReplayAndFaultUnwind(bool parallel, bool exhaustFuel)
    {
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var code = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 128)
            .Append(new PortableTypedInstruction(PortableTypedOperation.Push, LiteralType: type, LiteralBits: 42))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Return)).ToArray();
        var root = new PortableTypedFunction([], 0, type, code);
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: exhaustFuel ? 64 : 256,
            parallel: parallel, causalMode: PortableLiveCausalMode.Adaptive);
        using var expected = baseline.Snapshot;
        var candidate = PortableTypedTemporal.Run([root], [0, 0], fuel: exhaustFuel ? 64 : 256,
            parallel: parallel, causalMode: PortableLiveCausalMode.Adaptive, structuralCommitQueries: true);
        using var actual = candidate.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Results.Count, candidate.Results.Count);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = candidate.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(exhaustFuel, b.Fault is not null);
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(a.Activations.Count, b.Activations.Count);
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public void CertifiedRegionAdmissionPreservesExactReplay(bool parallel, bool exhaustFuel, bool joint)
    {
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var code = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 256)
            .Append(new PortableTypedInstruction(PortableTypedOperation.Push, LiteralType: type, LiteralBits: 42))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Return)).ToArray();
        var root = new PortableTypedFunction([], 0, type, code);
        int fuel = exhaustFuel ? 128 : 512;
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Adaptive, jointRegionPlanning: joint);
        using var expected = baseline.Snapshot;
        var candidate = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Adaptive, jointRegionPlanning: joint, certifiedRegionAdmission: true);
        using var actual = candidate.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(joint, candidate.Results.Sum(r => r.JointRegionReuses) > 0);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = candidate.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(a.JointRegionReuses, b.JointRegionReuses);
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void CertifiedRegionContinuationPreservesBoundaryAndReplay(bool parallel, bool exhaustFuel, bool joint)
    {
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        // An explicit adjacent jump terminates the first region. The
        // next PC is numerically consecutive but not in that region.
        var code = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 128)
            .Append(new PortableTypedInstruction(PortableTypedOperation.Jump, Argument: 129))
            .Concat(Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 128))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Push, LiteralType: type, LiteralBits: 42))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Return)).ToArray();
        var root = new PortableTypedFunction([], 0, type, code);
        int fuel = exhaustFuel ? 180 : 512;
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Adaptive, jointRegionPlanning: joint);
        using var expected = baseline.Snapshot;
        var candidate = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Adaptive, jointRegionPlanning: joint,
            certifiedRegionContinuation: true);
        using var actual = candidate.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(joint, candidate.Results.Sum(r => r.JointRegionReuses) > 0);
        Assert.Equal(baseline.Results.Count, candidate.Results.Count);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = candidate.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(a.JointRegionReuses, b.JointRegionReuses);
        }
    }

    [Theory]
    [InlineData(false, false, (int)PortableLiveCausalMode.Adaptive, true)]
    [InlineData(true, false, (int)PortableLiveCausalMode.Adaptive, true)]
    [InlineData(false, true, (int)PortableLiveCausalMode.Adaptive, true)]
    [InlineData(true, true, (int)PortableLiveCausalMode.Adaptive, true)]
    [InlineData(false, false, (int)PortableLiveCausalMode.Verify, true)]
    [InlineData(true, false, (int)PortableLiveCausalMode.Disabled, true)]
    [InlineData(false, false, (int)PortableLiveCausalMode.Adaptive, false)]
    public void DirectRegionEventIdentityPreservesCausalObservation(bool parallel, bool exhaustFuel,
        int causalMode, bool joint)
    {
        var mode = (PortableLiveCausalMode)causalMode;
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var code = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 128)
            .Append(new PortableTypedInstruction(PortableTypedOperation.Jump, Argument: 129))
            .Concat(Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 128))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Push, LiteralType: type, LiteralBits: 42))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Return)).ToArray();
        var root = new PortableTypedFunction([], 0, type, code);
        int fuel = exhaustFuel ? 180 : 512;
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: mode, jointRegionPlanning: joint);
        using var expected = baseline.Snapshot;
        var candidate = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: mode, jointRegionPlanning: joint, directRegionEventIdentity: true);
        using var actual = candidate.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Results.Count, candidate.Results.Count);
        if (mode == PortableLiveCausalMode.Adaptive && !exhaustFuel)
            Assert.True(baseline.Results.Sum(r => r.StableCausalRegionVisits) > 0);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = candidate.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(a.StableCausalRegionVisits, b.StableCausalRegionVisits);
            Assert.Equal(a.CausalRegionMetadataHints, b.CausalRegionMetadataHints);
            Assert.Equal(a.SharedCausalShapeHits, b.SharedCausalShapeHits);
            Assert.Equal(a.JointRegionReuses, b.JointRegionReuses);
            Assert.Equal(a.CausalRegionContinuations, b.CausalRegionContinuations);
            Assert.Equal(a.HotRegionContinuations, b.HotRegionContinuations);
        }
    }

    [Theory]
    [InlineData(false, false, true, true, false, false)]
    [InlineData(true, false, true, true, false, false)]
    [InlineData(false, true, true, true, false, false)]
    [InlineData(true, true, true, true, false, false)]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, false, true, true, true, false)]
    [InlineData(true, true, true, true, true, false)]
    [InlineData(false, false, true, true, false, true)]
    [InlineData(true, false, true, true, false, true)]
    [InlineData(false, true, false, false, false, true)]
    [InlineData(true, true, true, true, true, true)]
    [InlineData(false, false, true, true, true, true)]
    [InlineData(true, false, false, false, false, true)]
    public void PrevalidatedLocalCommitPreservesWorkspaceAndReplay(bool parallel, bool exhaustFuel,
        bool unchanged, bool suffix, bool inline, bool combined)
    {
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        // Keep the live stack nonempty and exercise unchanged, suffix and
        // full scratch receipts with distinct values and a final result.
        var code = new List<PortableTypedInstruction>
        {
            new(PortableTypedOperation.Push, LiteralType: type, LiteralBits: 42)
        };
        for (int i = 0; i < 128; ++i)
        {
            code.Add(new(PortableTypedOperation.Nop));
            code.Add(new(PortableTypedOperation.Push, LiteralType: type, LiteralBits: (ulong)i));
            code.Add(new(PortableTypedOperation.Stack, Opcode: 0x12));
        }
        code.Add(new(PortableTypedOperation.Return));
        var root = new PortableTypedFunction([], 0, type, code.ToArray());
        int fuel = exhaustFuel ? 180 : 512;
        var baseline = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Adaptive, unchangedLocalStack: unchanged,
            localStackSuffix: suffix, extendedStackSuffix: suffix, localStackRotation: suffix,
            indexedStackEdits: suffix, inlineOperandStack: inline);
        using var expected = baseline.Snapshot;
        var candidate = PortableTypedTemporal.Run([root], [0, 0], fuel: fuel, parallel: parallel,
            causalMode: PortableLiveCausalMode.Adaptive, unchangedLocalStack: unchanged,
            localStackSuffix: suffix, extendedStackSuffix: suffix, localStackRotation: suffix,
            indexedStackEdits: suffix, inlineOperandStack: inline, prevalidatedLocalCommit: true,
            certifiedRegionAdmission: combined, certifiedRegionContinuation: combined,
            directRegionEventIdentity: combined, directOrdinaryCommit: combined);
        using var actual = candidate.Snapshot;
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected.Trace, actual.Trace));
        Assert.True(PortableSnapshotContexts.ReplayEquals(expected.Contexts, actual.Contexts));
        Assert.Equal(baseline.Results.Count, candidate.Results.Count);
        for (int i = 0; i < baseline.Results.Count; ++i)
        {
            var a = baseline.Results[i];
            var b = candidate.Results[i];
            Assert.Equal(a.Value, b.Value);
            Assert.Equal(a.RemainingFuel, b.RemainingFuel);
            Assert.Equal(exhaustFuel, b.Fault is not null);
            Assert.Equal(a.Fault?.Message, b.Fault?.Message);
            Assert.Equal(a.JointRegionReuses, b.JointRegionReuses);
            Assert.Equal(a.StableCausalRegionVisits, b.StableCausalRegionVisits);
        }
    }

    [Fact]
    public void CompareJointRegionContinuationAgainstIndependentPlanning()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var code = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 4096)
            .Append(new PortableTypedInstruction(PortableTypedOperation.Push, LiteralType: type, LiteralBits: 42))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Return)).ToArray();
        var root = new PortableTypedFunction([], 0, type, code);
        foreach (int count in new[] { 1, 4, 16 })
            for (int sample = -1; sample < 7; ++sample)
                for (int pass = 0; pass < 2; ++pass)
                {
                    bool joint = ((sample + pass) & 1) == 0;
                    long start = Stopwatch.GetTimestamp();
                    var run = PortableTypedTemporal.Run([root], Enumerable.Repeat(0, count).ToArray(),
                        fuel: 8192, causalMode: PortableLiveCausalMode.Adaptive, jointRegionPlanning: joint);
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    using var snapshot = run.Snapshot;
                    Assert.All(run.Results, r => Assert.Null(r.Fault));
                    Assert.Equal(joint, run.Results.Sum(r => r.JointRegionReuses) > 0);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"joint_region_{(joint ? "joint" : "independent")},{count},{sample},{run.Events.Count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{run.Results.Sum(r => r.JointRegionReuses)}"));
                }
    }

    [Fact]
    public void CompareSharedInstructionGeometryAgainstIndependentLeaves()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int pages = 2048;
        var session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var sites = Enumerable.Range(1, pages).Select(i =>
        {
            var a = new PortableTypedActivationSite(1, (ulong)i, 0, "test-digest");
            return new PortableTypedEventData(a, new(a, 3, "00"));
        }).ToArray();
        for (int sample = -1; sample < 7; ++sample)
            for (int pass = 0; pass < 2; ++pass)
            {
                bool share = ((sample + pass) & 1) == 0;
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                using var ledger = new PortableEventPublication(session, pages * 32, PortableEventDomain.Semantic);
                if (!share) ledger.DisableInstructionGeometrySharing();
                for (int i = 0; i < pages * 32; ++i)
                    ledger.PublishTypedInstruction(new(context, (ulong)i + 1), (ulong)i + 1,
                        sites[i / 32], Array.Empty<PortableRuntimeEventId>());
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(pages, ledger.AffineInstructionPageCount);
                Assert.Equal(share ? pages - 1L : 0L, ledger.InstructionGeometryHits);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_geometry_{(share ? "shared" : "independent")},{sample},{pages * 32},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void LocalCausalAdvanceMatchesIndependentOracleAcrossAffineAndMixedBases()
    {
        var session = Guid.NewGuid();
        var a = new PortableRuntimeContextId(session, 1);
        var b = new PortableRuntimeContextId(session, 2);
        var c = new PortableRuntimeContextId(session, 3);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var site = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 128, PortableEventDomain.Semantic);
        using var optimized = new PortableEventPublication(session, 128, PortableEventDomain.Semantic);
        using var oracle = new PortableEventPublication(session, 128, PortableEventDomain.Semantic);
        baseline.DisableLocalCausalAdvance();
        var ids = new List<PortableRuntimeEventId>();
        foreach (var ledger in new[] { baseline, optimized, oracle })
        {
            ledger.EnableCausalIndex(ReferenceEquals(ledger, oracle)
                ? PortableLiveCausalMode.Verify : PortableLiveCausalMode.Adaptive);
            ids.Clear();
            void Emit(PortableRuntimeContextId ctx, ulong seq, params PortableRuntimeEventId[] edges)
            {
                var id = new PortableRuntimeEventId(ctx, seq);
                ledger.Publish(new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield,
                    (ulong)ids.Count + 1, 0, edges));
                ids.Add(id);
            }
            void Local(PortableRuntimeContextId ctx, ulong seq)
            {
                var id = new PortableRuntimeEventId(ctx, seq);
                ledger.PublishTypedInstruction(id, (ulong)ids.Count + 1, site,
                    Array.Empty<PortableRuntimeEventId>());
                ids.Add(id);
            }
            Emit(a, 1);
            Emit(b, 1, new PortableRuntimeEventId(a, 1)); // fresh affine prefix
            Local(b, 2); // must normalize the affine prefix, not bypass it
            Emit(c, 1);
            Local(a, 2);
            Local(a, 3);
            Local(b, 3);
            Emit(b, 4, new PortableRuntimeEventId(c, 1)); // mixed base
            for (ulong i = 5; i <= 24; ++i) Local(b, i);
            Emit(a, 4, new PortableRuntimeEventId(b, 20)); // cross-context join from a fast row
            Local(a, 5);
            Local(b, 25);
        }
        Assert.Equal(0L, baseline.LocalCausalAdvanceHits);
        Assert.Equal(0L, oracle.LocalCausalAdvanceHits);
        Assert.Equal(24L, optimized.LocalCausalAdvanceHits);
        Assert.Equal(baseline.StoredCausalBases, optimized.StoredCausalBases);
        Assert.Equal(baseline.StoredCausalAffineRuns, optimized.StoredCausalAffineRuns);
        Assert.Equal(oracle.CausalFrontier(), optimized.CausalFrontier());
        using var expected = new PortableSnapshotTrace(oracle.Events);
        using var actual = new PortableSnapshotTrace(optimized.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        foreach (var left in ids)
            foreach (var right in ids)
            {
                var relation = oracle.CompareCausal(left, right);
                Assert.Equal(relation, baseline.CompareCausal(left, right));
                Assert.Equal(relation, optimized.CompareCausal(left, right));
            }
    }

    [Fact]
    public void MemoizedInstructionPagesMatchIndependentPatternsAndReplay()
    {
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var memoized = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        baseline.DisableInstructionPatternMemo();
        foreach (var ledger in new[] { baseline, memoized })
        {
            ledger.DisableInstructionPagePrediction();
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
            for (int i = 1; i <= 512; ++i)
                ledger.PublishTypedInstruction(new(ctx, (ulong)i), (ulong)i, typed,
                    Array.Empty<PortableRuntimeEventId>());
            Assert.Equal(16, ledger.AffineInstructionPageCount);
            Assert.False(ledger.IsEventMaterialized(511));
        }
        Assert.Equal(15L, memoized.InstructionPatternHits);
        Assert.Equal(1L, memoized.InstructionPatternMisses);
        Assert.Equal(0L, baseline.InstructionPatternHits);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(memoized.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Equal(CausalRelation.Before, memoized.CompareCausal(new(ctx, 1), new(ctx, 512)));
    }

    [Fact]
    public void CompareMemoizedInstructionPatternsAgainstIndependentPatterns()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        output.WriteLine("publication_pattern_memo,sample,events,elapsed_ns,thread_allocated_bytes");
        for (int sample = -2; sample < 7; ++sample)
            for (int turn = 0; turn < 2; ++turn)
            {
                bool memo = ((sample + turn) & 1) != 0;
                using var ledger = new PortableEventPublication(ctx.Session, count, PortableEventDomain.Semantic);
                if (!memo) ledger.DisableInstructionPatternMemo();
                ledger.DisableInstructionPagePrediction();
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 1; i <= count; ++i)
                    ledger.PublishTypedInstruction(new(ctx, (ulong)i), (ulong)i, typed,
                        Array.Empty<PortableRuntimeEventId>());
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(memo ? (long)(count / 32 - 1) : 0L, ledger.InstructionPatternHits);
                Assert.Equal(count, ledger.EventCount);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_pattern_memo_{(memo ? "shared" : "independent")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void AffineRegionsExtendOnlyAcrossExactAdjacentPages()
    {
        var session = Guid.NewGuid();
        var memo = new PortableDeferredInstructionPage.PatternMemo();
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var sites = Enumerable.Range(0, 3).Select(i =>
            new PortableTypedEventData(activation, new(activation, i, "00"))).ToArray();
        PortableDeferredInstructionPage Make(int start, ulong offset,
            PortableDeferredInstructionPage? previous = null, Guid? otherSession = null, bool resetPhase = false)
        {
            var ns = otherSession ?? session;
            var page = new PortableDeferredInstructionPage(ns, start);
            for (int i = 0; i < 32; ++i)
            {
                int lane = i % 2;
                ulong step = (ulong)(start + i) / 2;
                ulong sequence = step + 1 + offset;
                page.Write(i, new(new(ns, (ulong)lane + 1), sequence),
                    sequence, 100 + step * 3, sites[(resetPhase ? i : start + i) % 3]);
                page.MarkCommitted(i);
            }
            Assert.True(page.Seal(memo, previous));
            return page;
        }
        var first = Make(0, 0);
        var second = Make(32, 0, first);
        var third = Make(64, 0, second);
        Assert.True(second.ExtendsAffineRegion);
        Assert.True(third.ExtendsAffineRegion);
        Assert.True(first.SharesAffineRegionWith(third));
        Assert.False(Make(32, 0, first, resetPhase: true).ExtendsAffineRegion);
        Assert.False(Make(96, 1, third).ExtendsAffineRegion);
        Assert.False(Make(128, 0, third).ExtendsAffineRegion);
        Assert.False(Make(96, 0, third, Guid.NewGuid()).ExtendsAffineRegion);
        for (int i = 0; i < 32; ++i)
        {
            var e = third.Read(i);
            Assert.Equal(65UL + (ulong)i, e.CommitSequence);
            Assert.Equal(33UL + (ulong)(i / 2), e.Id.Sequence);
            Assert.Equal(100UL + 3UL * (32UL + (ulong)(i / 2)), e.Effect!.Round);
            Assert.Same(sites[(64 + i) % 3], e.Effect.Typed);
        }
    }

    [Theory]
    [InlineData(3, 5, false)]
    [InlineData(5, 7, false)]
    [InlineData(7, 13, false)]
    [InlineData(6, 11, false)]
    [InlineData(3, 5, true)]
    [InlineData(5, 7, true)]
    [InlineData(7, 13, true)]
    [InlineData(6, 11, true)]
    public void AffineRegionPhasesFollowOriginAcrossUnalignedPages(int lanes, int sitePeriod, bool predict)
    {
        var session = Guid.NewGuid();
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var sites = Enumerable.Range(0, sitePeriod).Select(i =>
            new PortableTypedEventData(activation, new(activation, i, "00"))).ToArray();
        var memo = new PortableDeferredInstructionPage.PatternMemo();
        PortableDeferredInstructionPage? first = null, previous = null;
        const int origin = 64;
        for (int p = 0; p < 16; ++p)
        {
            int start = origin + p * 32;
            var page = new PortableDeferredInstructionPage(session, start, predict ? previous : null);
            for (int slot = 0; slot < 32; ++slot)
            {
                int offset = p * 32 + slot;
                int lane = offset % lanes;
                ulong step = (ulong)(offset / lanes);
                page.Write(slot, new(new(session, (ulong)lane + 1), step + 1),
                    step + 10, 100 + step * (ulong)(lane + 1), sites[offset % sitePeriod]);
                page.MarkCommitted(slot);
            }
            Assert.True(page.Seal(memo, previous));
            if (p == 0) first = page;
            else
            {
                Assert.True(page.ExtendsAffineRegion);
                Assert.True(page.SharesAffineRegionWith(first!));
                Assert.Equal(predict, page.CompletedPrediction);
                Assert.False(page.PredictionFallback);
            }
            for (int slot = 0; slot < 32; ++slot)
            {
                int offset = p * 32 + slot;
                var e = page.Read(slot);
                ulong step = (ulong)(offset / lanes);
                Assert.Equal((ulong)(start + slot + 1), e.CommitSequence);
                Assert.Equal((ulong)(offset % lanes) + 1, e.Id.Context.Ordinal);
                Assert.Equal(step + 1, e.Id.Sequence);
                Assert.Equal(step + 10, e.LogicalTime);
                Assert.Equal(100 + step * (ulong)(offset % lanes + 1), e.Effect!.Round);
                Assert.Same(sites[offset % sitePeriod], e.Effect.Typed);
                Assert.Same(e, page.Read(slot));
            }
            previous = page;
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(16)]
    public void PredictiveJournalPreservesNonAlignedSitePeriodsAndExactFallback(int period)
    {
        var session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var sites = Enumerable.Range(0, period).Select(i =>
            new PortableTypedEventData(activation, new(activation, i, "00"))).ToArray();
        using var baseline = new PortableEventPublication(session, 512, PortableEventDomain.Semantic);
        using var optimized = new PortableEventPublication(session, 512, PortableEventDomain.Semantic);
        baseline.DisableInstructionPagePrediction();
        baseline.DisableInstructionRegionExtension();
        foreach (var ledger in new[] { baseline, optimized })
        {
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
            for (int i = 0; i < 512; ++i)
            {
                // A phase shift at an interior position forces one exact
                // prediction fallback; subsequent full pages can relearn.
                var site = sites[(i + (i >= 201 ? 1 : 0)) % period];
                ledger.PublishTypedInstruction(new(context, (ulong)i + 1), (ulong)i + 1,
                    site, Array.Empty<PortableRuntimeEventId>());
            }
        }
        Assert.Equal(0, baseline.PredictedInstructionPageCount);
        Assert.True(optimized.PredictedInstructionPageCount >= 10);
        Assert.True(optimized.InstructionPredictionFallbackCount >= 1);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(optimized.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Equal(CausalRelation.Before, optimized.CompareCausal(new(context, 1), new(context, 512)));
        for (int i = 0; i < 512; ++i)
            Assert.Same(sites[(i + (i >= 201 ? 1 : 0)) % period], optimized.Events[i].Effect!.Typed);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(97)]
    [InlineData(256)]
    public void LongInstructionPeriodLearnsFromCommittedPagesAndPreservesReplay(int period)
    {
        const int count = 2048;
        var session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var sites = Enumerable.Range(0, period).Select(i =>
            new PortableTypedEventData(activation, new(activation, i, "00"))).ToArray();
        using var baseline = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
        using var optimized = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
        baseline.DisableLongInstructionPeriods();
        PortablePublishedEvent? priorExport = null;
        foreach (var ledger in new[] { baseline, optimized })
        {
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
            for (int i = 0; i < count; ++i)
            {
                ledger.PublishTypedInstruction(new(context, (ulong)i + 1), (ulong)i + 1,
                    sites[i % period], Array.Empty<PortableRuntimeEventId>());
                if (ReferenceEquals(ledger, optimized) && i == 98) priorExport = ledger.Events[65];
            }
        }
        Assert.Equal(0, baseline.LearnedLongInstructionPeriods);
        Assert.Equal(1, optimized.LearnedLongInstructionPeriods);
        Assert.Equal(period, optimized.LongestLearnedInstructionPeriod);
        Assert.True(optimized.PredictedInstructionPageCount >= 48);
        Assert.True(optimized.PredictedInstructionPageCount > baseline.PredictedInstructionPageCount);
        Assert.Same(priorExport, optimized.Events[65]);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(optimized.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Equal(CausalRelation.Before, optimized.CompareCausal(new(context, 1), new(context, count)));
        for (int i = 0; i < count; ++i)
            Assert.Same(sites[i % period], optimized.Events[i].Effect!.Typed);
    }

    [Theory]
    [InlineData(97)]
    [InlineData(31)]
    public void OperationalPeriodHintUsesVerifiedSuffixAndRejectsIncorrectSuggestions(int period)
    {
        const int count = 2048;
        var session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var sites = Enumerable.Range(0, period).Select(i =>
            new PortableTypedEventData(activation, new(activation, i, "00"))).ToArray();
        using var baseline = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
        using var optimized = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
        baseline.DisableOperationalPeriodHints();
        foreach (var ledger in new[] { baseline, optimized })
        {
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
            for (int i = 0; i < count; ++i)
            {
                // An initial unrelated prefix must not be folded into
                // the later repeated pattern.
                var site = i < 128 ? new PortableTypedEventData(activation,
                    new(activation, i + period, "00")) : sites[(i - 128) % period];
                ledger.PublishTypedInstruction(new(context, (ulong)i + 1), (ulong)i + 1,
                    site, Array.Empty<PortableRuntimeEventId>());
                if (i == 159) ledger.SuggestOperationalPeriod(period + 1);
                if (i >= 256 && i % period == 0) ledger.SuggestOperationalPeriod(period);
                if (i == 255) Assert.Equal(0, ledger.OperationalPeriodHintHits);
            }
        }
        Assert.Equal(0, baseline.OperationalPeriodHints);
        Assert.Equal(0, baseline.OperationalPeriodHintHits);
        Assert.True(optimized.OperationalPeriodHints > 0);
        Assert.Equal(1, optimized.OperationalPeriodHintHits);
        Assert.Equal(period, optimized.LongestLearnedInstructionPeriod);
        Assert.True(optimized.PredictedInstructionPageCount >= baseline.PredictedInstructionPageCount);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        using var actual = new PortableSnapshotTrace(optimized.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        for (int i = 128; i < count; ++i)
            Assert.Same(sites[(i - 128) % period], optimized.Events[i].Effect!.Typed);
    }

    [Fact]
    public void LongInstructionPeriodRejectsNonRepeatingReferencesAndRecoversAfterDeviation()
    {
        const int count = 2048, period = 97;
        var session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var sites = Enumerable.Range(0, period).Select(i =>
            new PortableTypedEventData(activation, new(activation, i, "00"))).ToArray();
        using var ledger = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
        // Equal metadata values are not interchangeable occurrence references.
        for (int i = 0; i < 512; ++i)
            ledger.PublishTypedInstruction(new(context, (ulong)i + 1), (ulong)i + 1,
                new(activation, new(activation, i % period, "00")), Array.Empty<PortableRuntimeEventId>());
        Assert.Equal(0, ledger.LearnedLongInstructionPeriods);
        for (int i = 512; i < count; ++i)
        {
            var site = sites[(i + (i >= 1153 ? 1 : 0)) % period];
            ledger.PublishTypedInstruction(new(context, (ulong)i + 1), (ulong)i + 1,
                site, Array.Empty<PortableRuntimeEventId>());
        }
        Assert.True(ledger.LearnedLongInstructionPeriods >= 1);
        Assert.True(ledger.PredictedInstructionPageCount > 0);
        Assert.True(ledger.InstructionPredictionFallbackCount > 0);
        for (int i = 512; i < count; ++i)
            Assert.Same(sites[(i + (i >= 1153 ? 1 : 0)) % period], ledger.Events[i].Effect!.Typed);
    }

    [Fact]
    public void ExtendedInstructionRegionsMatchIndependentPagesAcrossPrefixAndGap()
    {
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var extended = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        baseline.DisableInstructionRegionExtension();
        foreach (var ledger in new[] { baseline, extended })
        {
            ledger.DisableInstructionPagePrediction();
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        }
        // Keep this test isolated from predictive admission.
        void Append(int from, int to)
        {
            for (int i = from; i <= to; ++i)
                foreach (var ledger in new[] { baseline, extended })
                    if (i is >= 129 and <= 160)
                        ledger.Publish(new PortableTemporalEffect(new(ctx, (ulong)i),
                            PortableTemporalEffectKind.Yield, (ulong)i, 0, Array.Empty<PortableRuntimeEventId>()));
                    else
                        ledger.PublishTypedInstruction(new(ctx, (ulong)i), (ulong)i, typed,
                            Array.Empty<PortableRuntimeEventId>());
        }
        Append(1, 64);
        using var prefix = new PortableSnapshotTrace(extended.Events);
        var first = prefix.ReadEvent(0);
        Append(65, 256);
        Assert.Equal(7, extended.AffineInstructionPageCount);
        Assert.Equal(5, extended.ExtendedInstructionPageCount);
        Assert.Equal(0, baseline.ExtendedInstructionPageCount);
        Assert.False(extended.IsEventMaterialized(255));
        using var actual = new PortableSnapshotTrace(extended.Events);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Same(first, actual.ReadEvent(0));
        Assert.Equal(CausalRelation.Before, extended.CompareCausal(new(ctx, 1), new(ctx, 256)));
        extended.Dispose();
        Assert.Same(first, prefix.ReadEvent(0));
        Assert.Equal(256UL, actual.ReadEvent(255).Id.Sequence);
    }

    [Fact]
    public void CompareExtendedInstructionRegionsAgainstIndependentPages()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        output.WriteLine("publication_affine_regions,sample,events,elapsed_ns,thread_allocated_bytes");
        for (int sample = -2; sample < 7; ++sample)
            for (int turn = 0; turn < 2; ++turn)
            {
                bool extend = ((sample + turn) & 1) != 0;
                using var ledger = new PortableEventPublication(ctx.Session, count, PortableEventDomain.Semantic);
                if (!extend) ledger.DisableInstructionRegionExtension();
                ledger.DisableInstructionPagePrediction();
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 1; i <= count; ++i)
                    ledger.PublishTypedInstruction(new(ctx, (ulong)i), (ulong)i, typed,
                        Array.Empty<PortableRuntimeEventId>());
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(extend ? count / 32 - 1 : 0, ledger.ExtendedInstructionPageCount);
                Assert.Equal(count, ledger.EventCount);
                Assert.Equal((ulong)count, ledger.Events[count - 1].Id.Sequence);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_affine_regions_{(extend ? "extended" : "independent")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void PredictivePageRestoresCommittedRowsOnMismatchAndKeepsExports()
    {
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        var changed = new PortableTypedEventData(activation, new(activation, 4, "01"));
        var first = new PortableDeferredInstructionPage(session, 0);
        for (int i = 0; i < 32; ++i)
        {
            first.Write(i, new(ctx, (ulong)i + 1), (ulong)i + 1, (ulong)i + 1, typed);
            first.MarkCommitted(i);
        }
        Assert.True(first.Seal());
        var next = new PortableDeferredInstructionPage(session, 32, first);
        Assert.True(next.StartedWithPrediction);
        for (int i = 0; i < 12; ++i)
        {
            next.Write(i, new(ctx, (ulong)i + 33), (ulong)i + 33, (ulong)i + 33, typed);
            next.MarkCommitted(i);
        }
        var exported = next.Read(2);
        // An attempted but uncommitted prediction must not enter recovery.
        next.Write(12, new(ctx, 45), 45, 45, typed);
        next.Write(13, new(ctx, 46), 46, 99, changed);
        next.MarkCommitted(13);
        Assert.True(next.PredictionFallback);
        Assert.Same(exported, next.Read(2));
        Assert.Equal(99UL, next.Read(13).Effect!.Round);
        Assert.Same(changed, next.Read(13).Effect!.Typed);
        Assert.True(next.Seal());
        Assert.Throws<InvalidDataException>(() => next.Id(12));
        Assert.Equal(44UL, next.Id(11).Sequence);
    }

    [Fact]
    public void PredictiveInstructionPagesMatchPostHocCompactionAcrossDiscontinuities()
    {
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        using var baseline = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        using var predicted = new PortableEventPublication(session, 1024, PortableEventDomain.Semantic);
        baseline.DisableInstructionPagePrediction();
        foreach (var ledger in new[] { baseline, predicted })
            ledger.EnableCausalIndex(PortableLiveCausalMode.Verify);
        void Append(int from, int to)
        {
            for (int i = from; i <= to; ++i)
                foreach (var ledger in new[] { baseline, predicted })
                    if (i == 105)
                        ledger.Publish(new PortableTemporalEffect(new(ctx, (ulong)i),
                            PortableTemporalEffectKind.Yield, (ulong)i, 0, Array.Empty<PortableRuntimeEventId>()));
                    else
                        ledger.PublishTypedInstruction(new(ctx, (ulong)i), (ulong)i, typed,
                            Array.Empty<PortableRuntimeEventId>());
        }
        Append(1, 45);
        using var prefix = new PortableSnapshotTrace(predicted.Events);
        var first = prefix.ReadEvent(40);
        Append(46, 256);
        Assert.True(predicted.PredictedInstructionPageCount > 0);
        Assert.Equal(1, predicted.InstructionPredictionFallbackCount);
        Assert.Equal(0, baseline.PredictedInstructionPageCount);
        using var actual = new PortableSnapshotTrace(predicted.Events);
        using var expected = new PortableSnapshotTrace(baseline.Events);
        Assert.True(PortableSnapshotTrace.ReplayEquals(expected, actual));
        Assert.Same(first, actual.ReadEvent(40));
        Assert.Equal(CausalRelation.Before, predicted.CompareCausal(new(ctx, 1), new(ctx, 256)));
        predicted.Dispose();
        Assert.Same(first, prefix.ReadEvent(40));
    }

    [Fact]
    public void ComparePredictedPagesAgainstPostHocRegionCompaction()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        output.WriteLine("publication_predictive_pages,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (int irregularEvery in new[] { 0, 257 })
            for (int sample = -2; sample < 7; ++sample)
                for (int turn = 0; turn < 2; ++turn)
                {
                    bool predict = ((sample + turn) & 1) != 0;
                    using var ledger = new PortableEventPublication(ctx.Session, count, PortableEventDomain.Semantic);
                    if (!predict) ledger.DisableInstructionPagePrediction();
                    long bytes = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    for (int i = 1; i <= count; ++i)
                        ledger.PublishTypedInstruction(new(ctx, (ulong)i),
                            (ulong)i + (irregularEvery != 0 && i % irregularEvery == 0 ? 1UL : 0UL),
                            typed, Array.Empty<PortableRuntimeEventId>());
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                    Assert.Equal(count, ledger.EventCount);
                    if (predict && irregularEvery == 0)
                        Assert.Equal(count / 32 - 1, ledger.PredictedInstructionPageCount);
                    Assert.Equal((ulong)count, ledger.Events[count - 1].Id.Sequence);
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"publication_predictive_pages_{irregularEvery}_{(predict ? "predicted" : "posthoc")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
                }
    }

    [Fact]
    public void LocalCausalFeedbackRejectsCreationAndExplicitEdgesAndDisabledModes()
    {
        var session = Guid.NewGuid();
        var parent = new PortableRuntimeContextId(session, 1);
        var child = new PortableRuntimeContextId(session, 2);
        var activation = new PortableTypedActivationSite(1, 2, 0, "test-digest");
        var typed = new PortableTypedEventData(activation, new(activation, 3, "00"));
        foreach (var mode in new[] { PortableLiveCausalMode.Disabled, PortableLiveCausalMode.Sparse,
            PortableLiveCausalMode.Adaptive, PortableLiveCausalMode.Verify })
        {
            using var ledger = new PortableEventPublication(session, 8, PortableEventDomain.Semantic);
            if (mode != PortableLiveCausalMode.Disabled) ledger.EnableCausalIndex(mode);
            bool surface = mode is PortableLiveCausalMode.Adaptive or PortableLiveCausalMode.Verify;
            var boundary = surface ? PortableCausalContinuation.Boundary : PortableCausalContinuation.Unavailable;
            var stable = surface ? PortableCausalContinuation.StableLocalBase : PortableCausalContinuation.Unavailable;
            Assert.Equal(boundary, ledger.PublishTypedInstruction(new(parent, 1), 1, typed, Array.Empty<PortableRuntimeEventId>()));
            Assert.Equal(stable, ledger.PublishTypedInstruction(new(parent, 2), 2, typed, Array.Empty<PortableRuntimeEventId>()));
            ledger.RegisterCreation(child, new(parent, 2));
            Assert.Equal(boundary, ledger.PublishTypedInstruction(new(child, 1), 3, typed, Array.Empty<PortableRuntimeEventId>()));
            // The first follow-up of an affine creation prefix can also
            // transition its representation, so only assert the stable
            // subsequent local advance after that transition.
            ledger.PublishTypedInstruction(new(child, 2), 4, typed, Array.Empty<PortableRuntimeEventId>());
            Assert.Equal(stable, ledger.PublishTypedInstruction(new(child, 3), 5, typed, Array.Empty<PortableRuntimeEventId>()));
            Assert.Equal(boundary, ledger.PublishTypedInstruction(new(child, 4), 6, typed, [new(parent, 2)]));
            Assert.Equal(6, ledger.EventCount);
        }
    }

    [Fact]
    public void CompareCausalAdaptivePreparationAgainstFixedParallel()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var code = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 1024)
            .Append(new PortableTypedInstruction(PortableTypedOperation.Push, LiteralType: type, LiteralBits: 42))
            .Append(new PortableTypedInstruction(PortableTypedOperation.Return)).ToArray();
        var root = new PortableTypedFunction([], 0, type, code);
        output.WriteLine("causal_adaptive_preparation,participants,sample,events,elapsed_ns,serial_rounds,parallel_rounds");
        foreach (int count in new[] { 2, 4, 8, 16 })
            for (int sample = -1; sample < 5; ++sample)
                for (int turn = 0; turn < 2; ++turn)
                {
                    bool adaptive = ((sample + turn) & 1) == 0;
                    long start = Stopwatch.GetTimestamp();
                    var run = PortableTypedTemporal.Run([root], Enumerable.Repeat(0, count).ToArray(),
                        fuel: 2048, parallel: true, causalMode: PortableLiveCausalMode.Adaptive,
                        causalAdaptivePreparation: adaptive);
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    using var snapshot = run.Snapshot;
                    Assert.All(run.Results, r => Assert.Null(r.Fault));
                    if (sample >= 0)
                        output.WriteLine(FormattableString.Invariant(
                            $"causal_adaptive_preparation_{(adaptive ? "adaptive" : "fixed")},{count},{sample},{run.Events.Count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{run.CausalSerialPreparationRounds},{run.CausalParallelPreparationRounds}"));
                }
    }

    [Fact]
    public void ComparePagedStorageWithGrowingList()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var row = (new object(), new object());
        output.WriteLine("journal_storage,sample,rows,elapsed_ns,allocated_bytes");
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool paged = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                if (paged)
                {
                    var storage = new PortableJournalPages<(object, object)>();
                    for (int i = 0; i < count; i++) storage.Add(row);
                    if (storage[count - 1] != row) throw new InvalidDataException("Paged row mismatch.");
                    GC.KeepAlive(storage);
                }
                else
                {
                    var storage = new List<(object, object)>();
                    for (int i = 0; i < count; i++) storage.Add(row);
                    if (storage[count - 1] != row) throw new InvalidDataException("List row mismatch.");
                    GC.KeepAlive(storage);
                }
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"journal_storage_{(paged ? "paged" : "list")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void MeasureCompactEffectAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var id = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 2);
        var rows = new PortableTemporalEffect[count];
        var site = new PortableTypedActivationSite(1, 2, 3, "artifact");
        var typed = new PortableTypedEventData(site, new(site, 7, "0A"));
        var shared = new PortableSharedEffectData(1, 2, 3, 4, 5, 6, 7, true,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64);
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool resource = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                    rows[i] = new(id, PortableTemporalEffectKind.TypedInstruction, (ulong)i, 0,
                        Array.Empty<PortableRuntimeEventId>(), Shared: resource ? shared : null, Typed: typed);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(typed, rows[^1].Typed);
                Assert.Equal(resource ? shared : null, rows[^1].Shared);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_effect_{(resource ? "resource" : "common")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void CompactSnapshotOwnsMixedHistoryAfterLedgerRetirement()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        using var ledger = new PortableEventPublication(ctx.Session, 8, PortableEventDomain.Semantic);
        var first = ledger.Publish(new PortableTemporalEffect(new(ctx, 1),
            PortableTemporalEffectKind.Yield, 1, 0, Array.Empty<PortableRuntimeEventId>()));
        var second = ledger.Publish(new PortableTemporalEffect(new(ctx, 2),
            PortableTemporalEffectKind.Yield, 2, 42, Array.Empty<PortableRuntimeEventId>()),
            PortableEventVisibility.Secret);
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        var third = ledger.Publish(new PortableTemporalEffect(new(ctx, 3),
            PortableTemporalEffectKind.Yield, 3, 0, Array.Empty<PortableRuntimeEventId>()));
        using var longer = new PortableSnapshotTrace(ledger.Events);
        ledger.Dispose();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(3, longer.Count);
        Assert.Same(first, snapshot.ReadEvent(0));
        Assert.Same(third, longer.ReadEvent(2));
        var secret = snapshot.ReadEvent(1);
        Assert.NotSame(second, secret);
        Assert.Null(secret.ProjectPublic().PublicEvent);
        Assert.Equal(PortableSnapshotTrace.Format(second), snapshot[1]);
        Assert.Equal(42UL, secret.Effect!.Value);
        Assert.False(PortableSnapshotTrace.ReplayEquals(snapshot, longer));
        snapshot.Dispose();
        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadEvent(0));
        Assert.Equal(PortableSnapshotTrace.Format(second), longer[1]);
    }

    [Fact]
    public void PublicSnapshotViewOwnsFixedPrefixIndependentlyOfBothOwners()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        using var ledger = new PortableEventPublication(ctx.Session, 8, PortableEventDomain.Semantic);
        var first = ledger.Publish(new PortableTemporalEffect(new(ctx, 1),
            PortableTemporalEffectKind.Yield, 1, 0, Array.Empty<PortableRuntimeEventId>()));
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        Assert.Null(snapshot.SharePublicEvents(2));
        var events = Assert.IsAssignableFrom<IReadOnlyList<PortablePublishedEvent>>(snapshot.SharePublicEvents(1));
        Assert.False(events is IList<PortablePublishedEvent>);
        var second = ledger.Publish(new PortableTemporalEffect(new(ctx, 2),
            PortableTemporalEffectKind.Yield, 2, 0, Array.Empty<PortableRuntimeEventId>()));
        Assert.Null(snapshot.SharePublicEvents(ledger.Events.Count));
        using var longer = new PortableSnapshotTrace(ledger.Events);
        var longerEvents = Assert.IsAssignableFrom<IReadOnlyList<PortablePublishedEvent>>(longer.SharePublicEvents(2));
        ledger.Dispose();
        snapshot.Dispose();
        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadEvent(0));
        Assert.Same(first, Assert.Single(events));
        longer.Dispose();
        Assert.Same(first, longerEvents[0]);
        Assert.Same(second, longerEvents[1]);
    }

    [Fact]
    public void MixedSnapshotNeverSharesSecretRowsThroughPublicView()
    {
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        using var ledger = new PortableEventPublication(ctx.Session, 8, PortableEventDomain.Semantic);
        ledger.Publish(new PortableTemporalEffect(new(ctx, 1),
            PortableTemporalEffectKind.Yield, 1, 42, Array.Empty<PortableRuntimeEventId>()),
            PortableEventVisibility.Secret);
        using var snapshot = new PortableSnapshotTrace(ledger.Events);
        Assert.Null(snapshot.SharePublicEvents(1));
        Assert.Equal(42UL, snapshot.ReadEvent(0).Effect!.Value);
    }

    [Fact]
    public void CompareSharedPublicSnapshotViewAgainstCopy()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var id = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 1);
        var value = new PortablePublishedEvent(1, 1, id, null, null, null, null,
            new(id, PortableTemporalEffectKind.Yield, 1, 0, Array.Empty<PortableRuntimeEventId>()),
            PortableEventDomain.Semantic);
        var rows = Enumerable.Repeat(value, count).ToArray();
        using var snapshot = new PortableSnapshotTrace(rows);
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool shared = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                IReadOnlyList<PortablePublishedEvent> result = shared
                    ? snapshot.SharePublicEvents(count)! : Array.AsReadOnly(rows.ToArray());
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(count, result.Count);
                Assert.Same(value, result[count - 1]);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_snapshot_view_{(shared ? "shared" : "copy")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
    }

    [Fact]
    public void MeasurePublicSnapshotAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var id = new PortableRuntimeEventId(new(Guid.NewGuid(), 1), 1);
        var value = new PortablePublishedEvent(1, 1, id, null, null, null, null,
            new(id, PortableTemporalEffectKind.Yield, 1, 0, Array.Empty<PortableRuntimeEventId>()),
            PortableEventDomain.Semantic);
        var rows = Enumerable.Repeat(value, count).ToArray();
        for (int sample = -2; sample < 7; sample++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            using var snapshot = new PortableSnapshotTrace(rows);
            long elapsed = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Assert.Equal(count, snapshot.Count);
            Assert.Same(value, snapshot.ReadEvent(count - 1));
            if (sample >= 0)
                output.WriteLine(FormattableString.Invariant(
                    $"publication_snapshot_public,{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
        }
    }

    [Fact]
    public void MeasureOptionalPredecessorAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var predecessor = new PortableRuntimeEventId(ctx, 1);
        var rows = new PortablePublishedEvent[count];
        void Fill(bool present)
        {
            PortableRuntimeEventId? dependency = present ? predecessor : null;
            for (int i = 0; i < rows.Length; i++)
                rows[i] = new PortablePublishedEvent((ulong)i + 1, 2, id,
                    null, null, null, dependency);
        }

        foreach (bool present in new[] { false, true })
            for (int i = 0; i < 3; i++) Fill(present);
        output.WriteLine($"runtime={Environment.Version},assembly={typeof(PortablePublishedEvent).Assembly.Location},mvid={typeof(PortablePublishedEvent).Module.ModuleVersionId}");
        output.WriteLine("publication_predecessor,sample,events,elapsed_ns,thread_allocated_bytes");
        for (int sample = 0; sample < 7; sample++)
            for (int turn = 0; turn < 2; turn++)
            {
                bool present = ((sample + turn) & 1) != 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                Fill(present);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(present ? predecessor : (PortableRuntimeEventId?)null, rows[^1].Dependency);
                Assert.Equal(count, (int)rows[^1].CommitSequence);
                output.WriteLine(FormattableString.Invariant(
                    $"publication_predecessor_{(present ? "present" : "absent")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void MeasureCompactObservationAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var predecessor = new PortableRuntimeEventId(ctx, 1);
        var lifecycle = new PortableLifecycleEvent(id, new(ctx, 1), new(ctx.Session, 1), 0, PortableLifecycleKind.Abort);
        var rows = new PortablePublishedEvent[count];
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 3; turn++)
            {
                int mode = (sample + turn + 3) % 3;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                    rows[i] = new((ulong)i + 1, 2, id, mode == 2 ? lifecycle : null,
                        null, null, mode != 0 ? predecessor : null);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(mode != 0 ? predecessor : (PortableRuntimeEventId?)null, rows[^1].Dependency);
                Assert.Equal(mode == 2 ? lifecycle : (PortableLifecycleEvent?)null, rows[^1].Lifecycle);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_observation_{mode},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void MeasureSharedEffectIdentityAllocation()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var ctx = new PortableRuntimeContextId(Guid.NewGuid(), 1);
        var id = new PortableRuntimeEventId(ctx, 2);
        var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.Yield, 1, 0,
            Array.Empty<PortableRuntimeEventId>());
        var other = new PortableRuntimeEventId(ctx, 3);
        var rows = new PortablePublishedEvent[count];
        for (int sample = -2; sample < 7; sample++)
            for (int turn = 0; turn < 3; turn++)
            {
                int mode = (sample + turn + 3) % 3;
                var identity = mode == 2 ? other : id;
                var payload = mode == 0 ? null : effect;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                    rows[i] = new((ulong)i + 1, 2, identity, null, null, null, null, payload);
                long elapsed = Stopwatch.GetTimestamp() - start;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.Equal(identity, rows[^1].Id);
                Assert.Same(payload, rows[^1].Effect);
                if (sample >= 0)
                    output.WriteLine(FormattableString.Invariant(
                        $"publication_identity_{mode},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
            }
        GC.KeepAlive(rows);
    }

    [Fact]
    public void CompareCompactOrderAgainstEagerPublication()
    {
        if (Environment.GetEnvironmentVariable("UBYTEC_PUBLICATION_SHAPE_BENCH") != "1") return;
        const int count = 53_266;
        var session = Guid.NewGuid();
        var ctx = new PortableRuntimeContextId(session, 1);
        // Prebuild effects outside measurement, to isolate publication.
        var effects = Enumerable.Range(1, count).Select(i =>
            new PortableTemporalEffect(new(ctx, (ulong)i), PortableTemporalEffectKind.Yield,
                (ulong)i, 0, Array.Empty<PortableRuntimeEventId>())).ToArray();
        void Run(bool eager, bool causal, int sample)
        {
            using var ledger = new PortableEventPublication(session, count, PortableEventDomain.Semantic);
            if (eager) ledger.EnableEagerOrderProjection();
            if (causal) ledger.EnableCausalIndex(PortableLiveCausalMode.Adaptive);
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            foreach (var effect in effects) ledger.Publish(effect);
            long elapsed = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Assert.Equal(count, ledger.EventCount);
            Assert.Equal(effects[^1].Id, ledger.LastEventId);
            Assert.Equal(eager, ledger.IsOrderMaterialized(count - 1));
            if (causal)
            {
                Assert.Equal(count, ledger.VerifiedCausalCount);
                Assert.Equal(CausalRelation.Before, ledger.CompareCausal(effects[0].Id, effects[^1].Id));
            }
            if (sample >= 0)
                output.WriteLine(FormattableString.Invariant(
                    $"publication_order_{(causal ? "adaptive" : "disabled")}_{(eager ? "eager" : "compact")},{sample},{count},{elapsed * (1e9 / Stopwatch.Frequency):F0},{allocated}"));
        }
        output.WriteLine($"runtime={Environment.Version},assembly={typeof(PortableEventPublication).Assembly.Location},mvid={typeof(PortableEventPublication).Module.ModuleVersionId}");
        output.WriteLine("publication_order,sample,events,elapsed_ns,thread_allocated_bytes");
        foreach (bool causal in new[] { false, true })
            for (int sample = -2; sample < 7; sample++)
                for (int turn = 0; turn < 2; turn++)
                    Run(((sample + turn) & 1) != 0, causal, sample);
    }
}
