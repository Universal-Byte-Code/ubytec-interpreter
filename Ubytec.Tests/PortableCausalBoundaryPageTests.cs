using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryPageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PagesPackIrregularRegionsAndReuseUnchangedSubtrees(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-pages-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var store = new FileJournalBlockStore(directory, access);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session);
            var boundary = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 128; ++i) boundary = boundary.Tick(i * 2);
            Assert.Equal(255L, boundary.RegionCount);
            var first = writer.StoreClassifiedPublic(boundary);
            Assert.Equal(7, Directory.GetFiles(directory, "*.block").Length);
            var repeated = writer.StoreClassifiedPublic(boundary);
            Assert.Equal(first.Page.Digest, repeated.Page.Digest);
            Assert.Equal(first.Slot, repeated.Slot);
            Assert.Equal(7, Directory.GetFiles(directory, "*.block").Length);
            var changed = boundary.Tick(0);
            var second = writer.StoreClassifiedPublic(changed);
            Assert.Equal(8, Directory.GetFiles(directory, "*.block").Length);
            var cold = new CachedJournalBlockStore(new FileJournalBlockStore(directory, access), 0);
            Assert.Equal(CausalRelation.Equal, boundary.Compare(
                PortableCausalBoundary.RestoreClassifiedPublicPages(cold, session, first)));
            Assert.Equal(CausalRelation.Equal, changed.Compare(
                PortableCausalBoundary.RestoreClassifiedPublicPages(cold, session, second)));
            foreach (ulong lane in new ulong[] { 0, 1, 2, 80, 254, 255, ulong.MaxValue })
            {
                Assert.Equal(boundary.Counter(lane),
                    PortableCausalBoundary.ReadClassifiedPublicPageCounter(cold, session, first, lane));
                Assert.Equal(changed.Counter(lane),
                    PortableCausalBoundary.ReadClassifiedPublicPageCounter(cold, session, second, lane));
            }
            Assert.Equal(0, cold.ResidentCount);
            Assert.Throws<InvalidDataException>(() =>
                PortableCausalBoundary.RestoreClassifiedPublicPages(cold, Guid.NewGuid(), second));
            string file = Path.Combine(directory, second.Page.Digest + ".block");
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write)) stream.WriteByte(255);
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                PortableCausalBoundary.ReadClassifiedPublicPageCounter(cold, session, second, 0));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void InvalidLocalForwardReferenceFailsClosed()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-page-invalid-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var store = new FileJournalBlockStore(directory, JournalStorageAccess.Buffered);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session);
            var boundary = PortableCausalBoundary.Empty(session).Tick(0).Tick(ulong.MaxValue);
            var pin = writer.StoreClassifiedPublic(boundary);
            Assert.Equal(2, pin.Slot);
            byte[] bytes = store.Read(pin.Page).Bytes.ToArray();
            // The root's left local reference must not refer to itself.
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24 + 2 * 100 + 24), 2);
            var malformed = JournalStorageBlock.FromPublic(bytes);
            store.Put(malformed);
            Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.RestoreClassifiedPublicPages(
                store, session, new(malformed.Reference, pin.Slot)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
