namespace Ubytec.Language.Portable;

/// <summary>Ephemeral, disk-backed exact set of physical block names.
/// No list proportional to historical event count is held in RAM.
/// Callers mark every live head, its metadata, format-specific auxiliary
/// references and externally retained pins under exclusive provider
/// custody. Sealing only closes construction; it does not attest that
/// the caller's root inventory is complete or authorize deletion.
/// </summary>
internal sealed class JournalLiveReferenceIndex : IDisposable
{
    private readonly string directory;
    private bool sealedIndex, disposed, failed;
    private const int MarkBatchSize = 4096;
    private readonly ulong[]? batchPages;
    private readonly JournalStorageReference[]? batchReferences;
    private int batchCount, inventoryDepth;
    private readonly JournalRetirementCandidateFilter? candidates;
    private readonly Coverage?[] coverage = new Coverage?[4096];
    private readonly record struct TraversalKey(FileJournalHeadStore Heads, bool Medium,
        ulong First, ulong Last, int Level, JournalStorageKind Kind, int Length, string Digest);
    private readonly record struct Coverage(TraversalKey Key, bool Full);
    internal ulong ReusedSubtrees { get; private set; }
    internal ulong SkippedNonCandidates { get; private set; }

    internal JournalLiveReferenceIndex(string stagingDirectory, JournalRetirementCandidateFilter? candidates = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        this.candidates = candidates;
        if (candidates?.NeedsPartitionedBuild == true)
        {
            batchPages = new ulong[MarkBatchSize];
            batchReferences = new JournalStorageReference[MarkBatchSize];
        }
        string parent = Path.GetFullPath(stagingDirectory);
        Directory.CreateDirectory(parent);
        directory = Path.Combine(parent, "live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // Fixed fanout; no directory scan or unbounded in-memory set.
            // Every bucket exists, so missing directories are errors,
            // not negative membership results.
            for (int i = 0; i < 256; ++i)
                Directory.CreateDirectory(Path.Combine(directory, i.ToString("X2",
                    System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    private string Marker(JournalStorageReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return Path.Combine(directory, reference.Digest[..2], reference.Digest);
    }

    // Identity is physical digest rather than (kind,length,digest):
    // the file provider stores both classifications under the same name.
    // Marking a different classification of the same bytes must retain it.
    internal void Mark(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedIndex || failed) throw new InvalidOperationException("Live reference index is closed or failed.");
        try
        {
            ArgumentNullException.ThrowIfNull(reference);
            if (batchReferences is null)
            {
                MarkCandidate(reference);
                return;
            }
            batchPages![batchCount] = candidates!.GetPageOrdinal(reference);
            batchReferences[batchCount++] = reference;
            if (batchCount == batchReferences.Length) FlushMarks();
        }
        catch { failed = true; throw; }
    }

    // Sort only a bounded working set. A traversal's marks remain pending
    // until the final seal; no absence query is allowed before that point.
    private void FlushMarks()
    {
        if (batchCount == 0) return;
        Array.Sort(batchPages!, batchReferences!, 0, batchCount);
        for (int i = 0; i < batchCount; ++i)
            MarkCandidate(batchReferences![i]);
        Array.Clear(batchReferences!, 0, batchCount);
        batchCount = 0;
    }

    private void MarkCandidate(JournalStorageReference reference)
    {
        if (candidates is not null && !candidates.MayContain(reference))
        {
            SkippedNonCandidates = checked(SkippedNonCandidates + 1);
            return;
        }
        using var stream = new FileStream(Marker(reference), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        if (stream.Length != 0)
            throw new InvalidDataException("Invalid live-reference marker.");
    }

    // General directory inventory. A format-aware caller MUST enumerate
    // all auxiliary objects referenced by each live leaf. Retained
    // metadata outside the tree (including older authenticated heads and
    // pruned confidential descriptors) must be marked separately.
    internal void MarkHead(FileJournalHeadStore heads, JournalHeadCheckpoint pin, ulong after,
        Action<JournalRangeReference, Action<JournalStorageReference>> markAuxiliary)
    {
        Inventory(() =>
        {
            ArgumentNullException.ThrowIfNull(heads);
            ArgumentNullException.ThrowIfNull(markAuxiliary);
            heads.VisitLiveReferences(pin, after, Mark, range =>
            {
                Mark(range.Block);
                markAuxiliary(range, Mark);
            });
        });
    }

    // Typed policies are memoized only in this fresh scratch inventory.
    // Generic host callbacks must always be visited.
    internal void MarkMediumHead(FileJournalHeadStore heads, JournalHeadCheckpoint pin, ulong after)
    {
        Inventory(() =>
        {
            ArgumentNullException.ThrowIfNull(heads);
            if (heads.RowWidth != PublicMediumJournalBridge.Width)
                throw new InvalidDataException("Expected medium journal inventory.");
            MarkTypedHead(heads, pin, after, true);
        });
    }

    internal void MarkSelfContainedHead(FileJournalHeadStore heads, JournalHeadCheckpoint pin)
    {
        Inventory(() =>
        {
            ArgumentNullException.ThrowIfNull(heads);
            if (heads.RowWidth == PublicMediumJournalBridge.Width)
                throw new InvalidDataException("Medium journal requires format-aware inventory.");
            MarkTypedHead(heads, pin, 0, false);
        });
    }

    private void MarkTypedHead(FileJournalHeadStore heads, JournalHeadCheckpoint pin, ulong after, bool medium)
    {
        // Bounded direct-mapped memo. A collision or eviction can
        // only trigger another traversal, never establish coverage.
        TraversalKey Key(JournalRangeReference range) => new(heads, medium,
            range.First, range.Last, range.Level, range.Block.Kind, range.Block.Length, range.Block.Digest);
        int Slot(TraversalKey key) => (int)((uint)key.GetHashCode() & (uint)(coverage.Length - 1));

        bool AlreadyComplete(JournalRangeReference range, bool full)
        {
            var key = Key(range);
            var entry = coverage[Slot(key)];
            bool found = entry is { } hit && hit.Key == key && (hit.Full || !full);
            if (found) ReusedSubtrees = checked(ReusedSubtrees + 1);
            return found;
        }

        void Complete(JournalRangeReference range, bool full)
        {
            var key = Key(range);
            int slot = Slot(key);
            if (coverage[slot] is { } hit && hit.Key == key && hit.Full) return;
            coverage[slot] = new Coverage(key, full);
        }

        void Leaf(JournalRangeReference range)
        {
            Mark(range.Block);
            if (!medium) return;
            var block = heads.ReadBlock(range.Block);
            if (!ConfidentialJournalRange.IsDescriptor(block)) return;
            var descriptor = ConfidentialJournalRange.Decode(block, heads.JournalId, heads.RowWidth,
                range.First, range.Last - range.First + 1);
            Mark(descriptor.Projection);
            Mark(descriptor.Ciphertext);
        }

        void Retired(JournalRangeReference range)
        {
            // Retain descriptors for future candidate reconstruction,
            // not their retired projection or ciphertext.
            if (medium && range.Block.Length == 164) Mark(range.Block);
        }

        heads.VisitLiveReferences(pin, after, Mark, Leaf, Retired, AlreadyComplete, Complete);
    }

    // Bracket an entire root enumeration, including trusted host callbacks.
    // Nested typed inventories are allowed; publishing partial coverage is not.
    internal void Inventory(Action enumerate)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedIndex || failed)
            throw new InvalidOperationException("Live reference inventory is closed or failed.");
        try
        {
            ArgumentNullException.ThrowIfNull(enumerate);
            inventoryDepth = checked(inventoryDepth + 1);
            try { enumerate(); }
            finally { --inventoryDepth; }
        }
        catch { failed = true; throw; }
    }

    internal void Seal()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (failed || inventoryDepth != 0)
            throw new InvalidOperationException("Live reference inventory is active or failed.");
        try
        {
            FlushMarks();
            sealedIndex = true;
        }
        catch { failed = true; throw; }
    }

    // In a candidate-projected inventory only candidate membership is
    // guaranteed; noncandidate marks may intentionally be omitted.
    internal bool Contains(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!sealedIndex || failed) throw new InvalidOperationException("Live reference inventory is incomplete.");
        string path = Marker(reference);
        // File.Exists suppresses access and I/O errors; do not treat these
        // as proof of absence. Only a genuinely absent marker is negative.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != 0)
                throw new InvalidDataException("Invalid live-reference marker.");
            return true;
        }
        catch (FileNotFoundException failure) when (
            string.Equals(failure.FileName, path, StringComparison.Ordinal))
        {
            return false;
        }
    }

    // Scratch data only. Rebuild after interruption; never recover this
    // index as a durable deletion authorization.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Array.Clear(coverage);
        if (batchReferences is not null) Array.Clear(batchReferences);
        Directory.Delete(directory, recursive: true);
    }
}
