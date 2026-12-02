using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableVectorClockTests
{
    [Fact]
    public void ImmutableJoinReusesDominatingInputsAndTicksPreserveEveryPriorLane()
    {
        Guid session = Guid.NewGuid();
        var empty = PortableVectorClock.Empty(session);
        var a = empty.Tick(ulong.MaxValue).Tick(0);
        var b = a.Tick(0).Tick(42);
        Assert.Same(a, empty.Join(a));
        Assert.Same(a, a.Join(empty));
        Assert.Same(a, a.Join(a));
        Assert.Same(b, a.Join(b));
        Assert.Same(b, b.Join(a));
        Assert.Equal(1UL, a.Counter(0));
        Assert.Equal(0UL, a.Counter(42));
        Assert.Equal(2UL, b.Counter(0));
        Assert.Equal(1UL, b.Counter(42));
        Assert.Equal(1UL, b.Counter(ulong.MaxValue));
        var independent = empty.Tick(17).Tick(ulong.MaxValue).Tick(ulong.MaxValue);
        var merged = b.Join(independent);
        Assert.Equal(CausalRelation.Concurrent, b.Compare(independent));
        Assert.Equal(new CausalComponent[] { new(0, 2), new(17, 1), new(42, 1), new(ulong.MaxValue, 2) },
            merged.Components.ToArray());
        Assert.Equal(merged.Encode(), independent.Join(b).Encode());
        Assert.Equal(0UL, b.Counter(17));
        Assert.Equal(1UL, b.Counter(ulong.MaxValue));
        Assert.Throws<InvalidOperationException>(() => empty.Join(PortableVectorClock.Empty(Guid.NewGuid())));
        Assert.Throws<InvalidOperationException>(() => PortableVectorClock.Commit(
            new(new(session, 0), 1), [PortableVectorClock.Empty(Guid.NewGuid())]));
        var max = PortableVectorClock.FromNativePublicCells(session, [0, ulong.MaxValue]);
        Assert.Throws<OverflowException>(() => max.Tick(0));
        Assert.Equal(ulong.MaxValue, max.Counter(0));
    }

    [Fact]
    public void SparseVectorMatchesIndependentDagReachability()
    {
        var session = Guid.NewGuid();
        var random = new Random(617);
        var events = new List<(ulong Context, int[] Parents, PortableVectorClock Clock)>();
        var last = new Dictionary<ulong, int>();
        var sequences = new Dictionary<ulong, ulong>();
        for (int n = 0; n < 180; n++)
        {
            // Context zero and non-contiguous dynamic identity dimensions.
            ulong context = (ulong)random.Next(0, 15) * 131;
            var parents = new HashSet<int>();
            if (last.TryGetValue(context, out int local)) parents.Add(local);
            if (n > 0 && random.Next(3) != 0) parents.Add(random.Next(n));
            if (n > 0 && random.Next(5) == 0) parents.Add(random.Next(n));
            ulong sequence = sequences.GetValueOrDefault(context) + 1;
            var clock = PortableVectorClock.Commit(new(new(session, context), sequence),
                parents.Select(i => events[i].Clock));
            events.Add((context, parents.ToArray(), clock));
            sequences[context] = sequence; last[context] = n;
            Assert.Equal(sequence, clock.Counter(context));
            Assert.Equal(CausalRelation.Equal, clock.Compare(PortableVectorClock.Decode(clock.Encode(), session)));
            Assert.Equal(CausalRelation.Equal, clock.Compare(PortableVectorClock.DecodeAdaptive(clock.EncodeAdaptive(), session)));
        }
        bool Reaches(int from, int to)
        {
            var pending = new Stack<int>(); pending.Push(to);
            var visited = new HashSet<int>();
            while (pending.TryPop(out int current))
            {
                if (current == from) return true;
                if (!visited.Add(current)) continue;
                foreach (int parent in events[current].Parents) pending.Push(parent);
            }
            return false;
        }
        for (int i = 0; i < events.Count; i++)
            for (int j = 0; j < events.Count; j++)
            {
                var expected = i == j ? CausalRelation.Equal : Reaches(i, j) ? CausalRelation.Before
                    : Reaches(j, i) ? CausalRelation.After : CausalRelation.Concurrent;
                Assert.Equal(expected, events[i].Clock.Compare(events[j].Clock));
            }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BorrowedPublicPublicationPreservesExactBlockAndHeadIdentity(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-borrowed-block-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            string blockPath = Path.Combine(directory, "blocks");
            var cache = new CachedJournalBlockStore(new FileJournalBlockStore(blockPath, access), 0);
            using var heads = new FileJournalHeadStore(Path.Combine(directory, "heads"), cache,
                Guid.NewGuid(), MediumJournalVectorArchive.ArchiveWidth,
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var genesis = heads.Create();
            byte[] prefix = [1, 2, 3];
            using var staging = new PublicJournalStagingBuffer(directory, access, 4096);
            for (int i = 0; i < staging.Bytes.Length; i++) staging.Bytes[i] = (byte)(i % 251);
            byte[] exact = [.. prefix, .. staging.Bytes.ToArray()];
            var expected = JournalStorageBlock.FromPublic(exact);
            var published = heads.AppendPublicParts(genesis, 1, 2, prefix, staging.Bytes);
            var range = heads.FindRange(published, 2)!;
            Assert.Equal(expected.Reference.Digest, range.Block.Digest);
            Assert.Equal(exact, heads.ReadBlock(range.Block).Bytes.ToArray());
            Assert.Equal(exact.Length, heads.ReadPublic(range.Block, bytes =>
            {
                Assert.True(bytes.SequenceEqual(exact));
                return bytes.Length;
            }));
            Assert.Throws<InvalidOperationException>(() => heads.ReadPublic<int>(range.Block,
                _ => throw new InvalidOperationException("Injected callback failure.")));
            Assert.Equal(exact.Length, heads.ReadPublic(range.Block, bytes => bytes.Length));
            Assert.Equal(published.Digest, heads.ReadNext(genesis)!.Digest);
            Assert.Equal(expected.Reference.Digest, cache.PutPublicParts(prefix, staging.Bytes).Digest);
            Assert.Throws<InvalidOperationException>(() => heads.AppendPublicParts(genesis, 1, 2, prefix, staging.Bytes));
            // Reusing a corrupted content name must fail, not overwrite it.
            string path = Path.Combine(blockPath, range.Block.Digest + ".block");
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
                file.WriteByte(255);
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() => cache.PutPublicParts(prefix, staging.Bytes));
            bool entered = false;
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                heads.ReadPublic(range.Block, bytes => { entered = true; return bytes.Length; }));
            Assert.False(entered);
            Assert.Null(heads.ReadNext(published));
            Assert.Equal(0, cache.ResidentCount);
            Assert.Empty(Directory.EnumerateFiles(blockPath, "*.pending"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VectorArchiveExtendsPinnedPublicHistoryWithBoundedSegments(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-vector-archive-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var blocks = new CachedJournalBlockStore(new FileJournalBlockStore(Path.Combine(directory, "blocks"), access), 0);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var genesis = source.Create();
            var head = genesis;
            // Two independent roots, then a local tick, followed by a
            // receive that joins both branches, then another local tick.
            ulong[][] rows = [new ulong[39], new ulong[39], new ulong[39], new ulong[39], new ulong[39]];
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i][1] = i is 0 or 2 ? 1UL : 2UL;
                rows[i][2] = i < 2 ? 1UL : i == 4 ? 3UL : 2UL;
                rows[i][3] = i < 2 ? 1UL : (ulong)i;
                rows[i][4] = (ulong)i + 1;
                rows[i][5] = i < 2 ? 8UL : 1UL;
            }
            rows[2][13] = 1; rows[3][13] = 2; rows[3][21] = 3; rows[4][13] = 4;
            JournalHeadCheckpoint? prefix = null;
            for (int i = 0; i < rows.Length; i++)
            {
                using var segment = new PublicJournalSegment(directory, access, 39, 59, (ulong)i + 1);
                Assert.True(segment.TryAppend(rows[i]));
                head = source.Append(head, (ulong)i + 1, 1, segment.Seal());
                if (i == 2) prefix = head;
            }
            Guid archiveId = Guid.NewGuid();
            byte[] master = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string archivePath = Path.Combine(directory, "vectors");
            JournalHeadCheckpoint pin;
            using (var heads = MediumJournalVectorArchive.OpenBound(archivePath, blocks, source, archiveId, genesis.Digest, master))
            {
                var store = new MediumJournalVectorArchive(source, prefix!, heads, heads.Create());
                pin = store.Extend(3, 2, 256);
                Assert.Equal(3UL, pin.LastOrdinal);
                Assert.False(store.TryRead(4, out _));
            }
            using var reopened = MediumJournalVectorArchive.OpenBound(archivePath, blocks, source, archiveId, genesis.Digest, master);
            var resumed = new MediumJournalVectorArchive(source, head, reopened, pin);
            Assert.Equal(5UL, resumed.Extend(5, 2, 256).LastOrdinal);
            var expected = new Dictionary<ulong, PortableVectorClock>();
            foreach (var row in rows)
            {
                var clock = PortableVectorClock.Commit(new(new(source.JournalId, row[1]), row[2]),
                    new[] { row[13], row[12], row[14], row[21], row[22] }.Where(x => x != 0).Select(x => expected[x]));
                expected.Add(row[4], clock);
                Assert.True(resumed.TryRead(row[4], out var actual));
                Assert.Equal(CausalRelation.Equal, clock.Compare(actual!));
            }
            Assert.Equal(CausalRelation.Concurrent, expected[2].Compare(expected[3]));
            Assert.Equal(CausalRelation.Before, expected[3].Compare(expected[4]));
            Assert.Equal(0, blocks.ResidentCount);
            Assert.Throws<InvalidDataException>(() => new MediumJournalVectorArchive(source, prefix!, reopened, resumed.Checkpoint));
            Assert.Throws<InvalidOperationException>(() => new MediumJournalVectorArchive(source, head, reopened, pin).Extend(5, 2, 256));
            Assert.Null(source.ReadNext(head));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void IncrementalSegmentWriterPreservesExactBytesAtCountBoundaryAndRotation()
    {
        Guid session = Guid.NewGuid();
        var zero = PortableVectorClock.Empty(session);
        var dense = zero;
        for (ulong i = 0; i < 128; i++) dense = dense.Tick(i);
        var values = new List<PortableVectorClock> { dense };
        for (int i = 1; i < 130; i++) values.Add(values[^1].Tick(0));
        values.Add(zero.Tick(ulong.MaxValue));
        values.Add(dense);
        byte[] prefix = PortableVectorClock.Segment.Encode(session, 127, values.Take(127).ToArray());
        byte[] next = PortableVectorClock.Segment.Encode(session, 127, values.Take(128).ToArray());
        Assert.True(next.Length > prefix.Length);
        // Crossing 127->128 requires one extra count-header byte.
        var writer = new PortableVectorClock.Segment.Writer(session, 127, next.Length - 1);
        foreach (var value in values.Take(127)) Assert.True(writer.TryAppend(value));
        Assert.False(writer.TryAppend(values[127]));
        Assert.Equal(127, writer.Count);
        Assert.Throws<InvalidDataException>(() => writer.TryAppend(PortableVectorClock.Empty(Guid.NewGuid())));
        Assert.Equal(prefix, writer.Seal());
        Assert.Throws<InvalidOperationException>(() => writer.TryAppend(dense));
        Assert.Throws<InvalidOperationException>(() => writer.Seal());

        var rotated = values.Skip(127).ToArray();
        byte[] suffix = PortableVectorClock.Segment.Encode(session, 254, rotated);
        var second = new PortableVectorClock.Segment.Writer(session, 254, suffix.Length);
        foreach (var value in rotated) Assert.True(second.TryAppend(value));
        Assert.Equal(suffix, second.Seal());

        var final = new PortableVectorClock.Segment.Writer(session, ulong.MaxValue, 4096);
        Assert.True(final.TryAppend(zero));
        Assert.False(final.TryAppend(zero));
        Assert.Equal(PortableVectorClock.Segment.Encode(session, ulong.MaxValue, new[] { zero }), final.Seal());

        var tooSmall = new PortableVectorClock.Segment.Writer(session, 1, 22);
        Assert.False(tooSmall.TryAppend(dense));
        Assert.Equal(0, tooSmall.Count);
        Assert.Throws<InvalidOperationException>(() => tooSmall.Seal());
    }

    [Fact]
    public void IndependentSegmentsAmortizeBaselineAndPreserveConcurrentTransitions()
    {
        var session = Guid.NewGuid();
        var zero = PortableVectorClock.Empty(session);
        var dense = zero;
        for (ulong i = 0; i < 128; i++) dense = dense.Tick(i);
        var values = new List<PortableVectorClock> { dense };
        for (int i = 0; i < 64; i++) values.Add(values[^1].Tick(0));
        values.Add(zero.Tick(5)); // large backwards change: full wins
        values.Add(zero.Tick(7)); // incomparable in global commit order
        values.Add(dense);
        values.Add(dense.Tick(0).Tick(1));
        byte[] segment = PortableVectorClock.Segment.Encode(session, 100, values);
        byte[] digest = System.Security.Cryptography.SHA256.HashData(segment);
        int seen = 0;
        PortableVectorClock.Segment.Read(segment, session, 100, (ulong)values.Count, digest, (ordinal, clock) =>
        {
            Assert.Equal(100UL + (ulong)seen, ordinal);
            Assert.Equal(CausalRelation.Equal, values[seen++].Compare(clock));
        });
        Assert.Equal(values.Count, seen);
        Assert.True(segment.Length < values.Sum(v => v.EncodeAdaptive().Length));
        // A subsequent segment is independently decodable, with no
        // prior segment, baseline map, or whole history resident.
        var suffix = values.Skip(30).ToArray();
        byte[] later = PortableVectorClock.Segment.Encode(session, 130, suffix);
        int second = 0;
        PortableVectorClock.Segment.Read(later, session, 130, (ulong)suffix.Length,
            System.Security.Cryptography.SHA256.HashData(later), (_, clock) =>
                Assert.Equal(CausalRelation.Equal, suffix[second++].Compare(clock)));
        Assert.Equal(suffix.Length, second);
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
            PortableVectorClock.Segment.Read(segment, session, 100, (ulong)values.Count,
                new byte[32], (_, _) => { }));
        Assert.Throws<InvalidDataException>(() =>
            PortableVectorClock.Segment.Read(segment, session, 101, (ulong)values.Count, digest, (_, _) => { }));
        byte[] trailing = [.. segment, 0];
        Assert.Throws<InvalidDataException>(() =>
            PortableVectorClock.Segment.Read(trailing, session, 100, (ulong)values.Count,
                System.Security.Cryptography.SHA256.HashData(trailing), (_, _) => { }));
        byte[] truncated = segment[..^1];
        Assert.Throws<InvalidDataException>(() =>
            PortableVectorClock.Segment.Read(truncated, session, 100, (ulong)values.Count,
                System.Security.Cryptography.SHA256.HashData(truncated), (_, _) => { }));
        Assert.Throws<ArgumentException>(() => PortableVectorClock.Segment.Encode(session, ulong.MaxValue, values));
    }

    [Fact]
    public void DeltaRequiresExactBaselineAndPreservesUnsignedAndSignedExtremes()
    {
        var session = Guid.NewGuid();
        var zero = PortableVectorClock.Empty(session);
        byte[] header = zero.Encode()[..20];
        var max = PortableVectorClock.Decode([.. header, 1, 0,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 1], session);
        var target = max.Tick(ulong.MaxValue);
        foreach (var (before, after, mode) in new[]
        {
            (zero, max, CausalDeltaMode.Monotonic),
            (zero, max, CausalDeltaMode.Signed),
            (max, zero, CausalDeltaMode.Signed),
            (max, target, CausalDeltaMode.Monotonic),
            (target, zero.Tick(2), CausalDeltaMode.Signed),
            (target, target, CausalDeltaMode.Monotonic)
        })
        {
            byte[] delta = after.EncodeDelta(before, 12, 13, mode);
            var recovered = PortableVectorClock.DecodeDelta(delta, before, 12, 13, mode);
            Assert.Equal(CausalRelation.Equal, after.Compare(recovered));
            Assert.Equal(delta, recovered.EncodeDelta(before, 12, 13, mode));
            Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeDelta(delta[..^1], before, 12, 13, mode));
            Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeDelta([.. delta, 0], before, 12, 13, mode));
            Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeDelta(delta, before, 11, 13, mode));
            Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeDelta(delta, before, 12, 14, mode));
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                PortableVectorClock.DecodeDelta(delta, before.Tick(8), 12, 13, mode));
        }
        Assert.Throws<InvalidDataException>(() => zero.EncodeDelta(max, 1, 2, CausalDeltaMode.Monotonic));
        byte[] overflow = zero.Tick(3).EncodeDelta(zero, 1, 2, CausalDeltaMode.Monotonic);
        overflow[^1] = 0;
        Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeDelta(overflow, zero, 1, 2, CausalDeltaMode.Monotonic));

        var beforeDense = zero;
        for (ulong i = 0; i < 128; i++) beforeDense = beforeDense.Join(max.Tick(i == 0 ? 1UL : i));
        var afterDense = beforeDense.Tick(1);
        Assert.True(afterDense.EncodeDelta(beforeDense, 1, 2, CausalDeltaMode.Monotonic).Length <
            afterDense.EncodeAdaptive().Length);
        Assert.Equal(58, afterDense.EncodeDelta(beforeDense, 1, 2, CausalDeltaMode.Monotonic).Length);
        Assert.Equal(56, beforeDense.EncodeDelta(beforeDense, 1, 2, CausalDeltaMode.Monotonic).Length);
        // Positive causal increments do not pay ZigZag's reduced
        // one-byte range. The 64 increment costs one vs two value bytes.
        var sixtyFour = zero;
        for (int i = 0; i < 64; i++) sixtyFour = sixtyFour.Tick(7);
        Assert.Equal(sixtyFour.EncodeDelta(zero, 1, 2, CausalDeltaMode.Monotonic).Length + 1,
            sixtyFour.EncodeDelta(zero, 1, 2, CausalDeltaMode.Signed).Length);
    }

    [Fact]
    public void AdaptiveEncodingSelectsActualSmallestRepresentation()
    {
        var session = Guid.NewGuid();
        var empty = PortableVectorClock.Empty(session);
        var sparse = empty.Tick(0).Tick(ulong.MaxValue);
        var packed = empty;
        for (ulong i = 0; i < 128; i++) packed = packed.Tick(i);
        var bitmap = packed;
        // A single large counter forces the packed lane width up, but
        // does not expand all of the other lanes in bitmap representation.
        for (int i = 0; i < 4096; i++) bitmap = bitmap.Tick(0);
        foreach (var (clock, mode) in new[]
        {
            (empty, CausalVectorEncoding.Sparse), (sparse, CausalVectorEncoding.Sparse),
            (packed, CausalVectorEncoding.Packed), (bitmap, CausalVectorEncoding.Bitmap)
        })
        {
            byte[] bytes = clock.EncodeAdaptive();
            Assert.Equal((byte)mode, bytes[20]);
            Assert.True(bytes.Length <= clock.Encode().Length + 1);
            Assert.Equal(CausalRelation.Equal, clock.Compare(PortableVectorClock.DecodeAdaptive(bytes, session)));
            Assert.Equal(bytes, PortableVectorClock.DecodeAdaptive(bytes, session).EncodeAdaptive());
            Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeAdaptive(bytes[..^1], session));
            Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeAdaptive([.. bytes, 0], session));
        }
        Assert.Equal(41, packed.EncodeAdaptive().Length); // 21 header + base + span(2) + width + 16 bits bytes
        byte[] invalid = packed.EncodeAdaptive();
        invalid[20] = 255;
        Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeAdaptive(invalid, session));
        Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeAdaptive(packed.EncodeAdaptive(), Guid.NewGuid()));
        var untrimmed = empty.Tick(9).Tick(11);
        byte[] noncanonical = [.. untrimmed.EncodeAdaptive()[..20], 2, 8, 4, 1, 10];
        Assert.Throws<InvalidDataException>(() => PortableVectorClock.DecodeAdaptive(noncanonical, session));
    }

    [Fact]
    public void CanonicalEncodingRejectsInvalidLanesAndIndependentOverflow()
    {
        var session = Guid.NewGuid();
        var zero = PortableVectorClock.Empty(session);
        var a = zero.Tick(0).Tick(ulong.MaxValue);
        Assert.Equal(1UL, a.Counter(0));
        Assert.Equal(1UL, a.Counter(ulong.MaxValue));
        Assert.Equal(CausalRelation.Concurrent, zero.Tick(0).Compare(zero.Tick(1)));
        Assert.Throws<InvalidOperationException>(() => a.Join(PortableVectorClock.Empty(Guid.NewGuid())));
        Assert.Throws<InvalidDataException>(() => PortableVectorClock.Commit(new(new(session, 3), 2), []));
        byte[] header = zero.Encode()[..20];
        byte[] Frame(params byte[] body) => [.. header, .. body];
        var max = PortableVectorClock.Decode(Frame(1, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 1), session);
        Assert.Equal(ulong.MaxValue, max.Counter(0));
        Assert.Throws<OverflowException>(() => max.Tick(0));
        Assert.Equal(1UL, max.Tick(1).Counter(1));
        foreach (byte[] bad in new[]
        {
            Frame(128, 0), Frame(1, 0, 0), Frame(2, 0, 1, 0, 2),
            Frame(1, 0, 128, 0), Frame(0, 1), Frame(2, 0, 1),
            Frame(1, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 2)
        }) Assert.Throws<InvalidDataException>(() => PortableVectorClock.Decode(bad, session));
        Assert.Throws<InvalidDataException>(() => PortableVectorClock.Decode(a.Encode(), Guid.NewGuid()));
        Assert.Equal(a.Encode(), PortableVectorClock.Decode(a.Encode(), session).Encode());
    }
}
