namespace Ubytec.Language.Portable;

internal sealed partial class PortableCausalBoundary
{
    internal sealed partial class PublicPageWriter
    {
        private PublicPageWriter? previewParent;
        private long revision;

        // Collect the exact immutable encoded objects using the ordinary
        // writer, without calling the real provider or mutating its index.
        private sealed class PreparationStore : IJournalBlockStore
        {
            internal readonly List<JournalStorageBlock> Blocks = [];
            public void Put(JournalStorageBlock block) => Blocks.Add(block);
            public JournalStorageBlock Read(JournalStorageReference expected) =>
                throw new InvalidOperationException("Preparation does not read storage.");
        }

        internal sealed class PreparedBatch
        {
            internal readonly PublicPageWriter Owner, Prepared;
            internal readonly long Revision;
            internal readonly JournalStorageBlock[] Blocks;
            internal PublicPagePin[] Pins { get; }
            internal long EncodedBytes { get; }
            internal int EncodedPages { get; }

            internal PreparedBatch(PublicPageWriter owner, PublicPageWriter prepared, long revision,
                JournalStorageBlock[] blocks, PublicPagePin[] pins)
            {
                Owner = owner; Prepared = prepared; Revision = revision; Blocks = blocks; Pins = pins;
                // Deduplicate identical emitted content within this preview.
                // Existing physical content outside the live weak identity
                // index is not queried, so this is not disk growth.
                var distinct = new HashSet<string>(StringComparer.Ordinal);
                foreach (var block in blocks)
                    if (distinct.Add(block.Reference.Digest))
                    { EncodedBytes += block.Reference.Length; ++EncodedPages; }
            }
        }

        internal PreparedBatch? PrepareClassifiedPublicBatch(PortableCausalBoundary[] boundaries)
        {
            if (failed) throw new InvalidOperationException("Archive writer faulted; reopen it.");
            if (previewParent is not null || store is CustodiedJournalBlockStore ||
                boundaries.Length > 128 || EstimateUnstoredRegions(boundaries) is null)
                return null;
            if (pending.Count != 0) throw new InvalidOperationException("Unsealed writer state.");
            var buffer = new PreparationStore();
            var preview = new PublicPageWriter(buffer, session, compact) { previewParent = this };
            var pins = preview.StoreClassifiedPublicBatch(boundaries);
            return new(this, preview, revision, buffer.Blocks.ToArray(), pins);
        }

        internal void PublishPrepared(PreparedBatch plan)
        {
            if (failed) throw new InvalidOperationException("Archive writer faulted; reopen it.");
            if (!ReferenceEquals(plan.Owner, this) || plan.Revision != revision ||
                previewParent is not null || store is CustodiedJournalBlockStore || pending.Count != 0)
                throw new InvalidOperationException("Stale or incompatible causal page preparation.");
            try
            {
                foreach (var block in plan.Blocks) store.Put(block);
                // Install only successfully published locations. The
                // preparation's weak keys may expire; missing mappings
                // affect later deduplication, not the returned pins.
                foreach (var entry in plan.Prepared.known)
                    if (!known.TryGetValue(entry.Key, out _)) known.Add(entry.Key, entry.Value);
                ++revision;
            }
            catch { failed = true; throw; }
        }
    }
}
