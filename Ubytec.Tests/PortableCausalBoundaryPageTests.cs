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

    private sealed class CountingStore(IJournalBlockStore backing) : IJournalBlockStore
    {
        internal int Borrows { get; private set; }
        private bool borrowed;
        public void Put(JournalStorageBlock block) => backing.Put(block);
        public JournalStorageBlock Read(JournalStorageReference expected) => backing.Read(expected);
        public T ReadPublic<T>(JournalStorageReference expected, JournalPublicBlockReader<T> read)
        {
            if (borrowed) throw new InvalidOperationException("Reentrant provider borrow.");
            ++Borrows;
            borrowed = true;
            try { return backing.ReadPublic(expected, read); }
            finally { borrowed = false; }
        }
        internal void Reset() => Borrows = 0;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointQueryTraversesLocalSlotsWithOneAuthenticatedBorrow(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-local-query-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var store = new CountingStore(new FileJournalBlockStore(directory, access));
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session);
            var original = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 16; ++i) original = original.Tick(i * 2);
            var first = writer.StoreClassifiedPublic(original);
            Assert.Equal(30, first.Slot);
            for (ulong i = 0; i < 32; ++i)
            {
                store.Reset();
                Assert.Equal(original.Counter(i),
                    PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, first, i));
                Assert.Equal(1, store.Borrows);
            }
            var changed = original.Tick(0);
            var second = writer.StoreClassifiedPublic(changed);
            store.Reset();
            Assert.Equal(2UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, second, 0));
            Assert.Equal(1, store.Borrows);
            store.Reset();
            Assert.Equal(1UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, second, 30));
            Assert.Equal(2, store.Borrows);
            // An absent dimension also terminates without materializing a tree.
            store.Reset();
            Assert.Equal(0UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, second, ulong.MaxValue));
            Assert.Equal(1, store.Borrows);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullRestoreSharesAuthenticatedPagesWithoutReentrantReads(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-restore-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var store = new CountingStore(new FileJournalBlockStore(directory, access));
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session);
            var original = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 128; ++i) original = original.Tick(i * 2);
            var first = writer.StoreClassifiedPublic(original);
            store.Reset();
            Assert.Equal(CausalRelation.Equal, original.Compare(
                PortableCausalBoundary.RestoreClassifiedPublicPages(store, session, first)));
            Assert.Equal(7, store.Borrows);
            var changed = original.Tick(0);
            var second = writer.StoreClassifiedPublic(changed);
            store.Reset();
            Assert.Equal(CausalRelation.Equal, changed.Compare(
                PortableCausalBoundary.RestoreClassifiedPublicPages(store, session, second)));
            Assert.InRange(store.Borrows, 1, 8);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopenedWriterReusesVerifiedPersistedSubtrees(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-reuse-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var store = new CountingStore(new FileJournalBlockStore(directory, access));
            var original = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 128; ++i) original = original.Tick(i * 2);
            var first = new PortableCausalBoundary.PublicPageWriter(store, session).StoreClassifiedPublic(original);
            Assert.Equal(7, Directory.GetFiles(directory, "*.block").Length);
            var reopened = new PortableCausalBoundary.PublicPageWriter(store, session);
            store.Reset();
            var restored = reopened.RestoreClassifiedPublic(first);
            Assert.Equal(7, store.Borrows);
            store.Reset();
            var repeated = reopened.RestoreClassifiedPublic(first);
            Assert.Equal(1, store.Borrows);
            Assert.Equal(CausalRelation.Equal, restored.Compare(repeated));
            var same = reopened.StoreClassifiedPublic(restored);
            Assert.Equal(first.Page.Digest, same.Page.Digest);
            Assert.Equal(first.Slot, same.Slot);
            Assert.Equal(7, Directory.GetFiles(directory, "*.block").Length);
            var changed = restored.Tick(0);
            var second = reopened.StoreClassifiedPublic(changed);
            Assert.Equal(8, Directory.GetFiles(directory, "*.block").Length);
            Assert.Equal(CausalRelation.Equal, original.Tick(0).Compare(
                PortableCausalBoundary.RestoreClassifiedPublicPages(store, session, second)));
            Assert.Equal(1UL, restored.Counter(0));
            GC.KeepAlive(restored);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BatchSharesPartiallyFilledPagesAcrossRoots(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-batch-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var store = new CountingStore(new FileJournalBlockStore(directory, access));
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session);
            var versions = new PortableCausalBoundary[41];
            var current = PortableCausalBoundary.Empty(session);
            for (int i = 0; i < versions.Length; ++i)
            {
                current = current.Tick(ulong.MaxValue);
                versions[i] = current;
            }
            Assert.Empty(writer.StoreClassifiedPublicBatch([]));
            Assert.Throws<InvalidOperationException>(() => writer.StoreClassifiedPublicBatch(
                [versions[0], PortableCausalBoundary.Empty(Guid.NewGuid())]));
            Assert.Empty(Directory.GetFiles(directory, "*.block"));
            var pins = writer.StoreClassifiedPublicBatch(versions);
            Assert.Equal(2, Directory.GetFiles(directory, "*.block").Length);
            Assert.Equal(versions.Length, pins.Length);
            for (int i = 0; i < pins.Length; ++i)
            {
                Assert.Equal(i % PortableCausalBoundary.RegionsPerPage, pins[i].Slot);
                Assert.Equal((ulong)i + 1, PortableCausalBoundary.ReadClassifiedPublicPageCounter(
                    store, session, pins[i], ulong.MaxValue));
            }
            Assert.Equal(pins[0].Page.Digest, pins[39].Page.Digest);
            Assert.NotEqual(pins[0].Page.Digest, pins[40].Page.Digest);
            Assert.Equal(pins[40].Page.Digest, writer.StoreClassifiedPublic(versions[40]).Page.Digest);
            Assert.Equal(2, Directory.GetFiles(directory, "*.block").Length);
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
            Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.ReadClassifiedPublicPageCounter(
                store, session, new(malformed.Reference, pin.Slot), 0));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
