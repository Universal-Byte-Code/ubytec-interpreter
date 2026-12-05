using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryClusterTests
{
    [Fact]
    public void InterleavedCausalFamiliesShareDifferentSyntheticBases()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-cluster-root-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var a = PortableCausalBoundary.Empty(session);
            var b = a;
            for (ulong i = 0; i < 32; ++i)
            {
                a = a.Tick(i * 2);
                b = b.Tick(1024 + i * 2);
            }
            var roots = new PortableCausalBoundary[16];
            for (int i = 0; i < roots.Length; ++i)
            {
                var root = i % 2 == 0 ? a : b;
                for (int j = 0; j < 5; ++j)
                    root = root.Tick(4096UL + (ulong)(i * 16 + j * 2));
                roots[i] = root;
            }
            var store = new FileJournalBlockStore(directory, JournalStorageAccess.Buffered);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true);
            var direct = MediumJournalBoundaryArchive.PlanRootDeltas(roots);
            Assert.Null(MediumJournalBoundaryArchive.PlanMetaRoot(roots, direct, writer.EstimateUnstoredRegions));
            var plan = MediumJournalBoundaryArchive.PlanClusterRoots(roots, direct, writer.EstimateUnstoredRegions);
            Assert.NotNull(plan);
            Assert.Equal(2, plan!.Bases.Length);
            Assert.Equal(CausalRelation.Equal, a.Compare(plan.Bases[0]));
            Assert.Equal(CausalRelation.Equal, b.Compare(plan.Bases[1]));
            Assert.Equal(Enumerable.Range(0, roots.Length).Select(i => (byte)(i % 2)), plan.Membership);
            var pins = writer.StoreClassifiedPublicBatch(plan.Bases);
            var table = MediumJournalBoundaryArchive.EncodeClusterTable(new byte[44], pins, plan);
            for (int i = 0; i < roots.Length; ++i)
                Assert.Equal(roots[i].ToVector().Encode(),
                    MediumJournalBoundaryArchive.RestoreClusterRoot(store, session, table, (ulong)roots.Length, (ulong)i)
                        .ToVector().Encode());
            int first = 45 + 2 * 36 + roots.Length * 4;
            table[first] = 2;
            Assert.Throws<InvalidDataException>(() =>
                MediumJournalBoundaryArchive.RestoreClusterRoot(store, session, table, (ulong)roots.Length, 0));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
