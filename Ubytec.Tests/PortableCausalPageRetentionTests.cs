using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalPageRetentionTests
{
    [Fact]
    public void SlotSpecificRootsRetainOnlyTheirReachablePages()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-retain-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var store = new CustodiedJournalBlockStore(new FileJournalBlockStore(directory, JournalStorageAccess.Buffered));
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session);
            var zero = PortableCausalBoundary.Empty(session);
            var a = zero.Tick(0);
            var b = zero.Tick(ulong.MaxValue);
            PortableCausalBoundary.PublicPagePin pa, pb;
            PortableCausalBoundary.PublicPagePin[] roots;
            IDisposable lease;
            using (store.EnterOperation(mutation: true))
            {
                pa = writer.StoreClassifiedPublic(a);
                pb = writer.StoreClassifiedPublic(b);
                roots = writer.StoreClassifiedPublicBatch([a.Tick(1UL << 32), b.Tick(1UL << 63)]);
                Assert.Equal(roots[0].Page.Digest, roots[1].Page.Digest);
                lease = store.RegisterPublicCausalPagePin(session, roots[0]);
            }

            using (lease)
            {
                using var sweep = store.EnterSweep();
                using var live = new JournalLiveReferenceIndex(directory);
                store.MarkRegisteredRoots(live);
                live.Seal();
                Assert.True(live.Contains(roots[0].Page));
                Assert.True(live.Contains(pa.Page));
                Assert.False(live.Contains(pb.Page));
            }

            using (store.EnterOperation(mutation: true))
            {
                // The writer can publish again after a sweep. Physical
                // deletion itself is exercised by the existing retirement
                // provider, not by this inventory-only fixture.
                var restored = writer.StoreClassifiedPublic(b);
                Assert.Equal(1UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(
                    store, session, restored, ulong.MaxValue));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void InvalidRootAbortsTheInventoryBeforeSeal()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-mark-fault-").FullName;
        try
        {
            Guid session = Guid.NewGuid();
            var store = new CustodiedJournalBlockStore(new FileJournalBlockStore(directory, JournalStorageAccess.Buffered));
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session);
            var pin = writer.StoreClassifiedPublic(PortableCausalBoundary.Empty(session).Tick(0));
            using var root = store.RegisterPublicCausalPagePin(session, new(pin.Page, 99));
            using var sweep = store.EnterSweep();
            using var live = new JournalLiveReferenceIndex(directory);
            Assert.Throws<InvalidDataException>(() => store.MarkRegisteredRoots(live));
            Assert.Throws<InvalidOperationException>(() => live.Seal());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
