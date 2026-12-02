using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryArchiveTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicRootsShareContentAndSupportColdPointQueries(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-boundary-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var store = new FileJournalBlockStore(directory, access);
            var boundary = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 4096; ++i) boundary = boundary.Tick(i);
            var first = boundary.StoreClassifiedPublic(store);
            Assert.Equal(1, Directory.GetFiles(directory, "*.block").Length);
            var expanded = boundary.Tick(ulong.MaxValue);
            var second = expanded.StoreClassifiedPublic(store);
            Assert.Equal(3, Directory.GetFiles(directory, "*.block").Length);
            Assert.Equal(second.Digest, expanded.StoreClassifiedPublic(store).Digest);
            Assert.Equal(3, Directory.GetFiles(directory, "*.block").Length);
            var cold = new CachedJournalBlockStore(new FileJournalBlockStore(directory, access), 0);
            Assert.Equal(CausalRelation.Equal, expanded.Compare(
                PortableCausalBoundary.RestoreClassifiedPublic(cold, session, second)));
            foreach (ulong lane in new ulong[] { 0, 2048, 4095, 4096, ulong.MaxValue - 1, ulong.MaxValue })
            {
                Assert.Equal(boundary.Counter(lane), PortableCausalBoundary.ReadClassifiedPublicCounter(cold, session, first, lane));
                Assert.Equal(expanded.Counter(lane), PortableCausalBoundary.ReadClassifiedPublicCounter(cold, session, second, lane));
            }
            Assert.Equal(0, cold.ResidentCount);
            Assert.Throws<InvalidDataException>(() =>
                PortableCausalBoundary.RestoreClassifiedPublic(cold, Guid.NewGuid(), second));
            // The common region remains pinned by both roots. Tampering
            // with its file fails both full validation and on-path queries.
            string file = Path.Combine(directory, first.Digest + ".block");
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write)) stream.WriteByte(255);
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                PortableCausalBoundary.RestoreClassifiedPublic(cold, session, second));
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                PortableCausalBoundary.ReadClassifiedPublicCounter(cold, session, second, 0));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void RejectsAuthenticatedButNoncanonicalChildren()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-invalid-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new FileJournalBlockStore(directory, JournalStorageAccess.Buffered);
            var root = PortableCausalBoundary.Empty(session).Tick(0).Tick(ulong.MaxValue).StoreClassifiedPublic(store);
            byte[] bytes = store.Read(root).Bytes.ToArray();
            bytes.AsSpan(30, 36).CopyTo(bytes.AsSpan(66, 36)); // duplicate left into right
            var forged = JournalStorageBlock.FromPublic(bytes);
            store.Put(forged);
            Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.RestoreClassifiedPublic(store, session, forged.Reference));
            Assert.Throws<InvalidDataException>(() =>
                PortableCausalBoundary.ReadClassifiedPublicCounter(store, session, forged.Reference, ulong.MaxValue));
            var empty = PortableCausalBoundary.Empty(session).StoreClassifiedPublic(store);
            Assert.Equal(0UL, PortableCausalBoundary.ReadClassifiedPublicCounter(store, session, empty, ulong.MaxValue));
            Assert.Equal(0L, PortableCausalBoundary.RestoreClassifiedPublic(store, session, empty).RegionCount);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
