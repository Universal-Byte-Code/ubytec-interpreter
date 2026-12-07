using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Single-owner public journal reference writer. A bounded staging
/// segment accepts rows and rotates automatically. Accepted rows are not
/// durable until Flush (or a subsequent rotation) publishes a checkpoint.
/// The caller must retain the current execution/replay state until that
/// boundary; this is not yet a scheduler transaction. Never pass secret
/// rows to this writer. No implicit flush or discard on disposal.</summary>
internal sealed class PublicJournalWriter : IDisposable
{
    private readonly FileJournalHeadStore heads;
    private readonly string stagingDirectory;
    private readonly JournalStorageAccess access;
    private readonly int width, extent;
    private JournalHeadCheckpoint checkpoint;
    private PublicJournalSegment? active;
    private JournalStorageBlock? pending;
    private bool disposed;

    internal PublicJournalWriter(FileJournalHeadStore heads, JournalHeadCheckpoint trustedHead,
        string stagingDirectory, JournalStorageAccess access, int extent)
    {
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(trustedHead);
        width = heads.RowWidth;
        if (extent < 6 + width + 2 || extent > JournalStorageReference.MaximumBytes / 8 ||
            access is not (JournalStorageAccess.Buffered or JournalStorageAccess.Mapped))
            throw new ArgumentException("Invalid journal staging policy.");
        this.heads = heads; this.stagingDirectory = stagingDirectory;
        this.access = access; this.extent = extent;
        checkpoint = heads.OpenCheckpoint(trustedHead.Generation, trustedHead.Digest);
        if (heads.ReadNext(checkpoint) is not null)
            throw new InvalidOperationException("Recover the latest journal checkpoint before opening a writer.");
    }

    internal Guid JournalId => heads.JournalId;
    internal JournalHeadCheckpoint Published => checkpoint;
    internal ulong LastAccepted => active is { Count: > 0 } chunk
        ? chunk.First + ((ulong)chunk.Count - 1) : checkpoint.LastOrdinal;

    // A thrown rotation/publication does not accept the incoming row.
    // Retry the same ordinal after storage is restored.
    internal void Append(ReadOnlySpan<ulong> publicRow)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ulong last = LastAccepted;
        if (publicRow.Length != width || last == ulong.MaxValue || publicRow[4] != last + 1)
            throw new InvalidDataException("Invalid next journal row.");
        if (pending is not null) Flush();
        active ??= new PublicJournalSegment(stagingDirectory, access, width, extent, publicRow[4]);
        if (active.TryAppend(publicRow)) return;
        Flush();
        active = new PublicJournalSegment(stagingDirectory, access, width, extent, publicRow[4]);
        if (!active.TryAppend(publicRow))
            throw new InvalidOperationException("Admitted chunk cannot hold one maximum-width row.");
    }

    internal JournalHeadCheckpoint Flush()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (active is not { Count: > 0 } chunk) return checkpoint;
        // Keep the exact sealed bytes and original ordinal range on every
        // failure, including post-rename uncertainty. No repeated sealing
        // or execution is needed. A competing different successor fails closed.
        pending ??= chunk.Seal();
        var successor = heads.ReadNext(checkpoint);
        if (successor is null)
            successor = heads.Append(checkpoint, chunk.First, (ulong)chunk.Count, pending);
        else
            RequireExactSuccessor(successor, chunk, pending);
        checkpoint = successor;
        active = null;
        pending = null;
        chunk.Dispose();
        return checkpoint;
    }

    private void RequireExactSuccessor(JournalHeadCheckpoint successor, PublicJournalSegment chunk,
        JournalStorageBlock expected)
    {
        ulong last = chunk.First + ((ulong)chunk.Count - 1);
        var range = heads.FindRange(successor, chunk.First);
        if (successor.LastOrdinal != last || range is null || range.First != chunk.First ||
            range.Last != last || range.Block.Kind != expected.Reference.Kind ||
            range.Block.Length != expected.Reference.Length ||
            !string.Equals(range.Block.Digest, expected.Reference.Digest, StringComparison.Ordinal))
            throw new CryptographicException("Published successor differs from the pending journal segment.");
        _ = heads.ReadBlock(range.Block);
    }

    // Live and historical reads preserve the same original full-width row.
    // Only the active chunk and a bounded provider cache need be resident.
    internal bool TryRead(ulong ordinal, Span<ulong> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (destination.Length != width)
            throw new ArgumentException("Wrong destination row width.", nameof(destination));
        if (active is not null && active.TryRead(ordinal, destination)) return true;
        if (ordinal == 0 || ordinal > checkpoint.LastOrdinal) return false;
        var range = heads.FindRange(checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing committed journal range.");
        if (range.Block.Kind != JournalStorageKind.Public)
            throw new UnauthorizedAccessException("Public journal reader cannot open confidential payload.");
        var reader = new PublicJournalSegment.Reader(heads.ReadBlock(range.Block), width,
            range.First, range.Last - range.First + 1);
        return reader.TryRead(ordinal, destination);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (active is { Count: > 0 })
            throw new InvalidOperationException("Flush pending journal rows before disposing the writer.");
        disposed = true;
        active?.Dispose();
        active = null;
    }
}
