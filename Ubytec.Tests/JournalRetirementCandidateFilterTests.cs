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
            Assert.InRange(filter.EstimatedFalsePositiveRate(9_999_999), 0.0009, 0.0011);
            Assert.InRange(filter.BitCount / 8, 17_900_000UL, 18_100_000UL);
            var inserted = Enumerable.Range(0, 256).Select(i =>
                JournalStorageBlock.FromPublic(BitConverter.GetBytes(i)).Reference).ToArray();
            Assert.Throws<InvalidOperationException>(() => filter.MayContain(inserted[0]));
            foreach (var reference in inserted) filter.Add(reference);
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
