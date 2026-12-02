using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class SegmentedCausalPageStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImmutableSegmentsAndMergedLocatorRunsRecoverExactMixedPages(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-segmented-pages-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var loose = new FileJournalBlockStore(Path.Combine(directory, "loose"), access);
            string segments = Path.Combine(directory, "segments");
            var original = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 128; ++i) original = original.Tick(i * 2);
            var first = new PortableCausalBoundary.PublicPageWriter(loose, session).StoreClassifiedPublic(original);
            var store = new SegmentedCausalPageStore(segments, loose, access);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true);
            var boundary = writer.RestoreClassifiedPublic(first);
            var pins = new List<PortableCausalBoundary.PublicPagePin>();
            for (int batch = 0; batch < 8; ++batch)
            {
                var versions = new PortableCausalBoundary[16];
                for (int i = 0; i < versions.Length; ++i)
                    versions[i] = boundary = boundary.Tick(0);
                pins.AddRange(writer.StoreClassifiedPublicBatch(versions));
                store.Flush();
            }
            Assert.Single(Directory.GetFiles(segments, "*.idx"));
            Assert.Equal(8, Directory.GetFiles(segments, "*.seg").Length);
            var cold = new SegmentedCausalPageStore(segments, loose, access);
            for (int i = 0; i < pins.Count; ++i)
            {
                Assert.Equal((ulong)i + 2, PortableCausalBoundary.ReadClassifiedPublicPageCounter(cold, session, pins[i], 0));
                Assert.Equal(1UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(cold, session, pins[i], 254));
            }
            Assert.Equal(CausalRelation.Equal, boundary.Compare(
                PortableCausalBoundary.RestoreClassifiedPublicPages(cold, session, pins[^1])));
            Assert.InRange(cold.ResidentLocators, 1, 2048);
            Assert.Throws<InvalidDataException>(() => cold.Put(JournalStorageBlock.FromPublic(new byte[128])));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CorruptSegmentNeverReturnsUnauthenticatedPage(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-segment-corrupt-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var loose = new FileJournalBlockStore(Path.Combine(directory, "loose"), access);
            string segments = Path.Combine(directory, "segments");
            var store = new SegmentedCausalPageStore(segments, loose, access);
            var pin = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true)
                .StoreClassifiedPublic(PortableCausalBoundary.Empty(session).Tick(1));
            store.Flush();
            Assert.Equal(1UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, pin, 1));
            Assert.Equal(1, store.ResidentLocators);
            using (var file = new FileStream(Directory.GetFiles(segments, "*.seg").Single(), FileMode.Open, FileAccess.Write))
                file.WriteByte(0xff);
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, pin, 1));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
