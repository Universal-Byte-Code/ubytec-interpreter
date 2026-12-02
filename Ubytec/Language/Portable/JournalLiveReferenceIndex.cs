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
    private bool sealedIndex, disposed;

    internal JournalLiveReferenceIndex(string stagingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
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
        if (sealedIndex) throw new InvalidOperationException("Live reference index is sealed.");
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
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sealedIndex) throw new InvalidOperationException("Live reference index is sealed.");
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(markAuxiliary);
        heads.VisitLiveReferences(pin, after, Mark, range =>
        {
            Mark(range.Block);
            markAuxiliary(range, Mark);
        });
    }

    internal void Seal()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        sealedIndex = true;
    }

    internal bool Contains(JournalStorageReference reference)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!sealedIndex) throw new InvalidOperationException("Live reference inventory is incomplete.");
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
        Directory.Delete(directory, recursive: true);
    }
}
