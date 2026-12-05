using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryPreparationTests
{
    [Fact]
    public void PreparationUsesExactPageBytesAndPublishesOnlyTheWinner()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-preparation-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new FileJournalBlockStore(directory, JournalStorageAccess.Buffered);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true);
            var basis = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 80; ++i) basis = basis.Tick(i * 3);
            writer.StoreClassifiedPublic(basis);
            var roots = Enumerable.Range(0, 12).Select(i => basis.Tick(500 + (ulong)i)).ToArray();
            long Size() => Directory.GetFiles(directory).Sum(f => new FileInfo(f).Length);
            long before = Size();
            var discarded = writer.PrepareClassifiedPublicBatch([roots[0].Tick(ulong.MaxValue)]);
            var selected = writer.PrepareClassifiedPublicBatch(roots);
            Assert.NotNull(discarded);
            Assert.NotNull(selected);
            Assert.Equal(before, Size());
            writer.PublishPrepared(selected!);
            Assert.Equal(selected.EncodedBytes, Size() - before);
            Assert.Throws<InvalidOperationException>(() => writer.PublishPrepared(discarded!));
            for (int i = 0; i < roots.Length; ++i)
                Assert.Equal(roots[i].ToVector().Encode(),
                    PortableCausalBoundary.RestoreClassifiedPublicPages(store, session, selected.Pins[i]).ToVector().Encode());
            var reused = writer.PrepareClassifiedPublicBatch(roots);
            Assert.NotNull(reused);
            Assert.Equal(0L, reused!.EncodedBytes);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
