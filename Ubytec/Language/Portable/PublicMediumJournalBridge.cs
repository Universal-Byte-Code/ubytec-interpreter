using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Trusted public-only bridge for the autonomous 39-cell medium
/// scheduler's status-4/status-5 handshake. The host must independently
/// admit the entire run as public before creating this adapter. This
/// class never classifies arbitrary guest data or acknowledges a native
/// continuation itself. Single owner; the caller retains the exact private
/// continuation and native window until publication succeeds.</summary>
internal sealed class PublicMediumJournalBridge
{
    internal const int Width = 39;
    private readonly PublicJournalWriter writer;

    internal PublicMediumJournalBridge(PublicJournalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        this.writer = writer;
    }

    internal Guid JournalId => writer.JournalId;
    internal ulong PublishedOrdinal => writer.Published.LastOrdinal;
    internal JournalHeadCheckpoint CleanCheckpoint => writer.LastAccepted == PublishedOrdinal
        ? writer.Published : throw new InvalidOperationException("Publication bridge has pending rows.");

    // Dependency evidence must come from the published frontier, not a
    // pending row. Zero denotes no causal edge and requires no read.
    internal bool TryReadDependency(ulong ordinal, Span<ulong> destination)
    {
        if (destination.Length != Width)
            throw new ArgumentException("Wrong medium dependency width.", nameof(destination));
        if (ordinal == 0 || ordinal > PublishedOrdinal) return false;
        if (!writer.TryRead(ordinal, destination) || destination[4] != ordinal ||
            destination[3] == 0 || destination[3] == ulong.MaxValue)
            throw new InvalidDataException("Invalid published medium dependency.");
        return true;
    }

    /// <summary>Publish the exact status-5 batch. Normally one row, or
    /// the initial root batch. On retry, compare any already accepted
    /// prefix including published rows before appending anything new.
    /// A returned checkpoint is the only permission to acknowledge.
    /// Storage failures propagate to the host without consuming a
    /// subsequent native turn. No implicit relaxation of durability.</summary>
    internal JournalHeadCheckpoint Publish(ReadOnlySpan<ulong> rows, ulong expectedLast)
    {
        if (rows.IsEmpty || rows.Length % Width != 0 || rows.Length / Width > 128)
            throw new InvalidDataException("Invalid medium publication window.");
        int count = rows.Length / Width;
        ulong first = rows[4];
        if (first == 0 || (ulong)(count - 1) > ulong.MaxValue - first ||
            first + (ulong)(count - 1) != expectedLast)
            throw new InvalidDataException("Invalid medium publication range.");
        ulong accepted = writer.LastAccepted;
        if (accepted > expectedLast || (first > accepted && first - accepted != 1))
            throw new InvalidDataException("Medium publication frontier mismatch.");

        Span<ulong> prior = stackalloc ulong[Width];
        // Validate the entire incoming window and already accepted rows
        // before any further mutation, including a retry after rotation.
        for (int i = 0; i < count; i++)
        {
            var row = rows.Slice(i * Width, Width);
            ulong ordinal = first + (ulong)i;
            if (row[4] != ordinal || row[3] == 0)
                throw new InvalidDataException("Invalid medium publication row.");
            if (ordinal <= accepted &&
                (!writer.TryRead(ordinal, prior) || !prior.SequenceEqual(row)))
                throw new CryptographicException("Retried medium row differs from accepted history.");
        }
        for (int i = 0; i < count; i++)
        {
            ulong ordinal = first + (ulong)i;
            if (ordinal > accepted) writer.Append(rows.Slice(i * Width, Width));
        }
        var checkpoint = writer.Flush();
        if (checkpoint.LastOrdinal != expectedLast)
            throw new InvalidDataException("Medium checkpoint frontier mismatch.");
        return checkpoint;
    }
}
