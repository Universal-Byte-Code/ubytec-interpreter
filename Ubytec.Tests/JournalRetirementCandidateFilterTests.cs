using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class JournalRetirementCandidateFilterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TenMillionCapacityRemainsConservative(bool mapped)
    {
        var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
        string path = Path.Combine(Path.GetTempPath(), "ubytec-filter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var filter = new JournalRetirementCandidateFilter(9_999_999, path,
                new(0.001, 4096, access));
            Assert.True(filter.IsFileBacked);
            if (access == JournalStorageAccess.Buffered) Assert.False(filter.IsMapped);
            Assert.Equal(10, filter.HashCount);
            Assert.InRange(filter.EstimatedFalsePositiveRate(9_999_999), 0.00075, 0.0011);
            Assert.InRange(filter.BitCount / 8, 18_200_000UL, 18_500_000UL);
            Assert.True(filter.IsBlocked);
            var inserted = Enumerable.Range(0, 256).Select(i =>
                JournalStorageBlock.FromPublic(BitConverter.GetBytes(i)).Reference).ToArray();
            Assert.Throws<InvalidOperationException>(() => filter.MayContain(inserted[0]));
            foreach (var reference in inserted)
            {
                ulong before = filter.PageReads;
                filter.Add(reference);
                Assert.InRange(filter.PageReads - before, 0UL, 1UL);
            }
            filter.Seal();
            foreach (var reference in inserted)
            {
                Assert.True(filter.MayContain(reference));
                Assert.True(filter.MayContain(new(JournalStorageKind.Confidential, reference.Length, reference.Digest)));
            }
            Assert.Throws<InvalidOperationException>(() => filter.Add(inserted[0]));
            int falsePositives = Enumerable.Range(256, 256).Count(i =>
                filter.MayContain(JournalStorageBlock.FromPublic(BitConverter.GetBytes(i)).Reference));
            Assert.InRange(falsePositives, 0, 2);
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PopulatedBlockedFilterHasNoFalseNegativesAndLimitedPageTraffic(bool mapped)
    {
        const int count = 20_000, probes = 40_000;
        string path = Path.Combine(Path.GetTempPath(), "ubytec-filter-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var filter = new JournalRetirementCandidateFilter(count, path,
                new(0.001, 4096, mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered));
            Assert.True(filter.IsBlocked);
            JournalStorageReference At(int i) =>
                JournalStorageBlock.FromPublic(BitConverter.GetBytes(i)).Reference;
            for (int i = 0; i < count; ++i) filter.Add(At(i));
            Assert.InRange(filter.PageReads, 0UL, (ulong)count);
            filter.Seal();
            ulong before = filter.PageReads;
            for (int i = 0; i < count; ++i) Assert.True(filter.MayContain(At(i)));
            Assert.InRange(filter.PageReads - before, 0UL, (ulong)count);
            int positives = 0;
            before = filter.PageReads;
            for (int i = count; i < count + probes; ++i)
                if (filter.MayContain(At(i))) ++positives;
            Assert.InRange(filter.PageReads - before, 0UL, (ulong)probes);
            // Wide statistical tolerance: this is a deterministic workload,
            // not a promise of an exact rate for adversarial digest sets.
            Assert.InRange(positives, 0, 120);
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartitionedBuildMatchesDirectInsertionAndBoundsBufferedLoads(bool mapped)
    {
        const int count = 40_000;
        string path = Path.Combine(Path.GetTempPath(), "ubytec-filter-partition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var options = new JournalRetirementFilterOptions(0.001, 4096,
                mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered);
            using var partitioned = new JournalRetirementCandidateFilter(count, path, options);
            using var direct = new JournalRetirementCandidateFilter(count, path, options);
            Assert.True(partitioned.NeedsPartitionedBuild);
            JournalStorageReference At(int i) =>
                JournalStorageBlock.FromPublic(BitConverter.GetBytes(i)).Reference;
            partitioned.AddAll(Enumerable.Range(0, count).Select(At), path);
            Assert.True(partitioned.PartitionPasses > 0);
            Assert.True(partitioned.PartitionRecords >= (ulong)count);
            Assert.InRange(partitioned.PageReads, 0UL, partitioned.PageCount);
            partitioned.Seal();
            for (int i = 0; i < count; ++i) direct.Add(At(i));
            direct.Seal();
            for (int i = 0; i < count * 2; ++i)
            {
                bool actual = partitioned.MayContain(At(i));
                Assert.Equal(direct.MayContain(At(i)), actual);
                if (i < count) Assert.True(actual);
            }
            Assert.Empty(Directory.EnumerateDirectories(path, "bloom-partitions-*"));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(40_000)]
    public void FailedBulkBuildCannotBeSealed(int count)
    {
        string path = Path.Combine(Path.GetTempPath(), "ubytec-filter-failed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var filter = new JournalRetirementCandidateFilter(count, path,
                new(0.001, 4096, JournalStorageAccess.Buffered));
            IEnumerable<JournalStorageReference> Interrupted()
            {
                yield return JournalStorageBlock.FromPublic("first"u8).Reference;
                throw new IOException("Synthetic interrupted stage.");
            }
            Assert.Throws<IOException>(() => filter.AddAll(Interrupted(), path));
            Assert.Throws<InvalidOperationException>(() => filter.Seal());
            var reference = JournalStorageBlock.FromPublic("first"u8).Reference;
            Assert.Throws<InvalidOperationException>(() => filter.Add(reference));
            Assert.Throws<InvalidOperationException>(() => filter.AddAll(new[] { reference }, path));
            Assert.Throws<InvalidOperationException>(() => filter.MayContain(reference));
            Assert.Empty(Directory.EnumerateDirectories(path, "bloom-partitions-*"));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(40_000)]
    public void ActiveBulkBuildCannotBePublishedOrReentered(int count)
    {
        string path = Path.Combine(Path.GetTempPath(), "ubytec-filter-active-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var filter = new JournalRetirementCandidateFilter(count, path,
                new(0.001, 4096, JournalStorageAccess.Buffered));
            var first = JournalStorageBlock.FromPublic("first"u8).Reference;
            var second = JournalStorageBlock.FromPublic("second"u8).Reference;
            IEnumerable<JournalStorageReference> Entries()
            {
                yield return first;
                Assert.Throws<InvalidOperationException>(() => filter.Seal());
                Assert.Throws<InvalidOperationException>(() => filter.MayContain(first));
                Assert.Throws<InvalidOperationException>(() => filter.Add(second));
                Assert.Throws<InvalidOperationException>(() => filter.AddAll(new[] { second }, path));
                yield return second;
            }
            filter.AddAll(Entries(), path);
            filter.Seal();
            Assert.True(filter.MayContain(first));
            Assert.True(filter.MayContain(second));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void ProjectedInventoryBatchesPageQueriesWithoutLosingPhysicalMarks()
    {
        const int count = 8_193;
        string path = Path.Combine(Path.GetTempPath(), "ubytec-filter-mark-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var filter = new JournalRetirementCandidateFilter(40_000, path,
                new(0.001, 4096, JournalStorageAccess.Buffered));
            JournalStorageReference At(int i) =>
                JournalStorageBlock.FromPublic(BitConverter.GetBytes(i)).Reference;
            for (int i = 0; i < count; i += 32) filter.Add(At(i));
            filter.Seal();
            var expected = new bool[count];
            ulong before = filter.PageReads;
            for (int i = 0; i < count; ++i) expected[i] = filter.MayContain(At(i));
            ulong directReads = filter.PageReads - before;

            using var index = new JournalLiveReferenceIndex(path, filter);
            before = filter.PageReads;
            for (int i = 0; i < count; ++i)
            {
                var reference = At(i);
                if (i % 32 == 0)
                    reference = new(JournalStorageKind.Confidential, reference.Length, reference.Digest);
                index.Mark(reference);
            }
            Assert.Throws<InvalidOperationException>(() => index.Contains(At(0)));
            index.Seal();
            ulong batchedReads = filter.PageReads - before;
            Assert.InRange(batchedReads, 0UL, 3 * filter.PageCount);
            Assert.True(batchedReads < directReads);
            for (int i = 0; i < count; ++i)
            {
                Assert.Equal(expected[i], index.Contains(At(i)));
                if (i % 32 == 0) Assert.True(expected[i]);
            }
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void EmptyAndSmallFiltersRemainConservative()
    {
        string path = Path.GetTempPath();
        using var empty = new JournalRetirementCandidateFilter(0, path);
        var reference = JournalStorageBlock.FromPublic("sample"u8).Reference;
        empty.Seal();
        Assert.False(empty.MayContain(reference));
        using var small = new JournalRetirementCandidateFilter(10, path);
        Assert.False(small.IsFileBacked);
        small.Add(reference);
        small.Seal();
        Assert.True(small.MayContain(reference));
    }
}
