using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class JournalLiveReferenceIndexTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedInventoryCannotAuthorizeAbsence(bool batched)
    {
        string path = Path.Combine(Path.GetTempPath(), "ubytec-inventory-interrupted-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var reference = JournalStorageBlock.FromPublic("live"u8).Reference;
            using var filter = new JournalRetirementCandidateFilter(batched ? 40_000 : 10,
                path, new(0.001, 4096, JournalStorageAccess.Buffered));
            filter.Add(reference);
            filter.Seal();
            using var index = new JournalLiveReferenceIndex(path, filter);
            Assert.Throws<IOException>(() => index.Inventory(() =>
            {
                index.Mark(reference);
                throw new IOException("Synthetic interrupted root enumeration.");
            }));
            Assert.Throws<InvalidOperationException>(() => index.Seal());
            Assert.Throws<InvalidOperationException>(() => index.Contains(reference));
            Assert.Throws<InvalidOperationException>(() => index.Mark(reference));
            Assert.Throws<InvalidOperationException>(() => index.Inventory(() => { }));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void ActiveNestedEnumerationCannotSealButSuccessfulCompletionCan()
    {
        string path = Path.Combine(Path.GetTempPath(), "ubytec-inventory-active-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var reference = JournalStorageBlock.FromPublic("nested"u8).Reference;
            using var index = new JournalLiveReferenceIndex(path);
            index.Inventory(() =>
            {
                Assert.Throws<InvalidOperationException>(() => index.Seal());
                index.Inventory(() =>
                {
                    index.Mark(reference);
                    Assert.Throws<InvalidOperationException>(() => index.Seal());
                    Assert.Throws<InvalidOperationException>(() => index.Contains(reference));
                });
                Assert.Throws<InvalidOperationException>(() => index.Seal());
            });
            index.Seal();
            Assert.True(index.Contains(reference));
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void CaughtNestedFailureStillInvalidatesOuterInventory()
    {
        string path = Path.Combine(Path.GetTempPath(), "ubytec-inventory-caught-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var index = new JournalLiveReferenceIndex(path);
            index.Inventory(() =>
            {
                Assert.Throws<IOException>(() => index.Inventory(() => throw new IOException("Root unavailable.")));
            });
            Assert.Throws<InvalidOperationException>(() => index.Seal());
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void FailedTypedAdmissionCannotBeSilentlyIgnored()
    {
        string path = Path.Combine(Path.GetTempPath(), "ubytec-inventory-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var blocks = new FileJournalBlockStore(Path.Combine(path, "blocks"), JournalStorageAccess.Buffered);
            using var heads = new FileJournalHeadStore(Path.Combine(path, "heads"), blocks,
                Guid.NewGuid(), PublicMediumJournalBridge.Width, new byte[32]);
            var pin = heads.Create();
            using var index = new JournalLiveReferenceIndex(path);
            Assert.Throws<InvalidDataException>(() => index.MarkSelfContainedHead(heads, pin));
            Assert.Throws<InvalidOperationException>(() => index.Seal());
        }
        finally { Directory.Delete(path, recursive: true); }
    }
}
