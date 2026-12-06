using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryHierarchyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HierarchyFactorsClusterBasesWithoutExpandingRoots(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-hierarchy-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var common = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 128; ++i) common = common.Tick(i * 2);
            var bases = new[] { common.Tick(4096), common.Tick(8192), common.Tick(16384) };
            var roots = new PortableCausalBoundary[24];
            var membership = new byte[roots.Length];
            var payloads = new byte[roots.Length][];
            for (int i = 0; i < roots.Length; ++i)
            {
                int cluster = i % bases.Length;
                membership[i] = (byte)cluster;
                roots[i] = bases[cluster].Tick(32768UL + (ulong)i);
                payloads[i] = PortableCausalBoundary.EncodeRegionDelta(roots[i].TryRegionDelta(bases[cluster])!);
            }
            var store = new FileJournalBlockStore(directory, mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true);
            int bytes = 45 + bases.Length * 36 + roots.Length * 5 + payloads.Sum(p => p.Length);
            var flat = new MediumJournalBoundaryArchive.ClusterRootPlan(bases, membership, payloads, bytes,
                writer.EstimateUnstoredRegions(bases)!.Value);
            var plan = MediumJournalBoundaryArchive.PlanHierarchy(flat, writer.EstimateUnstoredRegions);
            Assert.NotNull(plan);
            Assert.Equal(CausalRelation.Equal, common.Compare(plan!.Basis));
            Assert.True(plan.TableBytes < flat.TableBytes);
            var pin = writer.StoreClassifiedPublic(plan.Basis);
            var table = MediumJournalBoundaryArchive.EncodeHierarchyTable(new byte[44], pin, plan);
            for (int i = 0; i < roots.Length; ++i)
            {
                Assert.Equal(roots[i].ToVector().Encode(), MediumJournalBoundaryArchive.RestoreHierarchyRoot(
                    store, session, table, (ulong)roots.Length, (ulong)i).ToVector().Encode());
                foreach (ulong lane in new[] { 0UL, 1UL, 4096UL, 8192UL, 16384UL, 32768UL + (ulong)i, ulong.MaxValue })
                    Assert.Equal(roots[i].Counter(lane), MediumJournalBoundaryArchive.ReadHierarchyCounter(
                        store, session, table, (ulong)roots.Length, (ulong)i, lane));
            }
            table[81] = 1; // corrupt initial cluster offset
            Assert.Throws<InvalidDataException>(() => MediumJournalBoundaryArchive.RestoreHierarchyRoot(
                store, session, table, (ulong)roots.Length, 0));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
