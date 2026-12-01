using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

internal enum MediumJournalRetentionMode { Full = 0, Tail = 1, RecoveryOnly = 2 }

/// <summary>Desired retention, not an execution quota or deletion authority.
/// Full is the default even for a default-initialized policy. RecoveryOnly
/// has no audit-history promise: preserve only crash-recovery state, the
/// replay suffix after that state, and still-needed causal evidence.
/// </summary>
internal readonly record struct MediumJournalRetention
{
    internal MediumJournalRetentionMode Mode { get; }
    internal ulong? TailEvents { get; }

    private MediumJournalRetention(MediumJournalRetentionMode mode, ulong? tail)
    { Mode = mode; TailEvents = tail; }

    internal static MediumJournalRetention Full => default;
    internal static MediumJournalRetention Tail(ulong events) => new(MediumJournalRetentionMode.Tail, events);
    internal static MediumJournalRetention RecoveryOnly => new(MediumJournalRetentionMode.RecoveryOnly, null);

    internal ulong RequestedThrough(ulong last) => Mode switch
    {
        MediumJournalRetentionMode.Full => 0,
        MediumJournalRetentionMode.Tail => last > TailEvents!.Value ? last - TailEvents.Value : 0,
        MediumJournalRetentionMode.RecoveryOnly => last,
        _ => throw new InvalidOperationException("Unknown journal retention policy.")
    };

    // Advisory upper bound only. Both inputs must come from independently
    // validated, durable state: a restorable semantic checkpoint at the
    // specified ordinal and causal coverage sufficient for all surviving
    // references to that prefix. An archive of clocks alone is NOT a
    // recovery checkpoint. Zero means no coverage. Segment/pin reachability
    // and atomic retention publication are additional deletion obligations.
    internal ulong PlanRetireThrough(ulong last, ulong durableStateThrough, ulong causalThrough)
    {
        if (durableStateThrough > last || causalThrough > last)
            throw new ArgumentOutOfRangeException(nameof(last), "Coverage exceeds committed history.");
        return Math.Min(RequestedThrough(last), Math.Min(durableStateThrough, causalThrough));
    }
}

/// <summary>Authenticated clock-only history, independent of full event
/// payloads. A trusted host opens a dedicated width-10 journal under a
/// source-bound key and pins its head independently. This archive preserves
/// causal evidence, NOT enough information to replay or recover a run.
/// No secret envelope is opened. No deletion or retention floor is
/// authorized merely by constructing an archive.
/// </summary>
internal static class MediumJournalCausalArchive
{
    internal const int ArchiveWidth = 10;
    private const int SourceWidth = PublicMediumJournalBridge.Width;

    internal static FileJournalHeadStore OpenBound(string directory, IJournalBlockStore blocks,
        Guid sourceJournal, Guid archiveJournal, ReadOnlySpan<byte> sourceGenesisDigest,
        ReadOnlySpan<byte> masterKey, IJournalDirectoryBarrier? barrier = null)
    {
        if (sourceJournal == Guid.Empty || archiveJournal == Guid.Empty ||
            sourceJournal == archiveJournal || sourceGenesisDigest.Length != 32 || masterKey.Length != 32)
            throw new ArgumentException("Invalid causal archive identity.");
        Span<byte> binding = stackalloc byte[64];
        Span<byte> key = stackalloc byte[32];
        try
        {
            sourceJournal.TryWriteBytes(binding[..16]);
            archiveJournal.TryWriteBytes(binding[16..32]);
            sourceGenesisDigest.CopyTo(binding[32..]);
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
            mac.AppendData("UBYTEC-MEDIUM-CAUSAL-ARCHIVE-KEY-V0\0"u8);
            mac.AppendData(binding);
            if (!mac.TryGetHashAndReset(key, out int written) || written != 32)
                throw new CryptographicException("Cannot derive causal archive key.");
            return new(directory, blocks, archiveJournal, ArchiveWidth, key, barrier);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(binding);
        }
    }

    /// <summary>Copy authenticated clock/ordinal evidence up to the requested
    /// prefix of a pinned source. Keep at most one source range and one
    /// archive chunk resident. Recover the exact latest archive head after
    /// an interrupted flush before retrying. Both stores must be under
    /// exclusive trusted custody; a pin is never derived from guest data.</summary>
    internal static JournalHeadCheckpoint Extend(FileJournalHeadStore source, JournalHeadCheckpoint sourcePin,
        FileJournalHeadStore archive, JournalHeadCheckpoint archivePin, ulong through,
        string stagingDirectory, JournalStorageAccess access, int extent)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(sourcePin);
        ArgumentNullException.ThrowIfNull(archivePin);
        if (source.RowWidth != SourceWidth || archive.RowWidth != ArchiveWidth ||
            source.JournalId == archive.JournalId || extent < 18 ||
            extent > JournalStorageReference.MaximumBytes / 8 ||
            access is not (JournalStorageAccess.Buffered or JournalStorageAccess.Mapped))
            throw new ArgumentException("Invalid causal archive storage policy.");
        var pinned = source.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        var current = archive.OpenCheckpoint(archivePin.Generation, archivePin.Digest);
        if (through > pinned.LastOrdinal || current.LastOrdinal > through || archive.ReadNext(current) is not null)
            throw new InvalidOperationException("Causal archive requires the latest admitted prefix.");

        // Do not use a writer that flushes in Dispose: each chunk is
        // independently sealed, published and recoverable after failure.
        Span<ulong> sourceRow = stackalloc ulong[SourceWidth];
        Span<ulong> clockRow = stackalloc ulong[ArchiveWidth];
        JournalRangeReference? range = null;
        PublicJournalSegment.Reader? reader = null;
        while (current.LastOrdinal < through)
        {
            ulong first = current.LastOrdinal + 1;
            using var segment = new PublicJournalSegment(stagingDirectory, access, ArchiveWidth, extent, first);
            ulong ordinal = first;
            while (true)
            {
                if (range is null || ordinal > range.Last)
                {
                    range = source.FindRange(pinned, ordinal)
                        ?? throw new InvalidDataException("Missing source causal range.");
                    var block = source.ReadBlock(range.Block);
                    ulong count = range.Last - range.First + 1;
                    if (ConfidentialJournalRange.IsDescriptor(block))
                    {
                        var descriptor = ConfidentialJournalRange.Decode(block, source.JournalId,
                            SourceWidth, range.First, count);
                        block = source.ReadBlock(descriptor.Projection);
                    }
                    reader = new PublicJournalSegment.Reader(block, SourceWidth, range.First, count);
                }
                if (!reader!.TryRead(ordinal, sourceRow) || sourceRow[4] != ordinal ||
                    sourceRow[3] == 0)
                    throw new InvalidDataException("Invalid source causal row.");
                clockRow.Clear();
                clockRow[3] = sourceRow[3];
                clockRow[4] = ordinal;
                if (!segment.TryAppend(clockRow)) break;
                if (ordinal == through) break;
                ++ordinal;
            }
            if (segment.Count == 0) throw new InvalidOperationException("Causal archive chunk cannot hold a row.");
            current = archive.Append(current, first, (ulong)segment.Count, segment.Seal());
        }
        return current;
    }

    /// <summary>Read only the clock and ordinal. Consumers must select the
    /// correct independently admitted archive checkpoint for their source.
    /// No fallback from missing authenticated archive data to fabricated
    /// causal evidence.</summary>
    internal static bool TryReadDependency(FileJournalHeadStore archive, JournalHeadCheckpoint pin,
        ulong ordinal, Span<ulong> destination)
    {
        if (archive.RowWidth != ArchiveWidth || destination.Length != SourceWidth)
            throw new ArgumentException("Invalid causal dependency destination.");
        var admitted = archive.OpenCheckpoint(pin.Generation, pin.Digest);
        if (ordinal == 0 || ordinal > admitted.LastOrdinal) return false;
        var range = archive.FindRange(admitted, ordinal)
            ?? throw new InvalidDataException("Missing archived dependency.");
        Span<ulong> row = stackalloc ulong[ArchiveWidth];
        if (!new PublicJournalSegment.Reader(archive.ReadBlock(range.Block), ArchiveWidth,
            range.First, range.Last - range.First + 1).TryRead(ordinal, row) ||
            row[4] != ordinal || row[3] == 0 || row[3] == ulong.MaxValue)
            throw new InvalidDataException("Invalid archived causal dependency.");
        for (int i = 0; i < row.Length; i++)
            if (i != 3 && i != 4 && row[i] != 0)
                throw new InvalidDataException("Causal archive contains non-causal payload.");
        destination.Clear();
        destination[3] = row[3]; destination[4] = row[4];
        return true;
    }
}
