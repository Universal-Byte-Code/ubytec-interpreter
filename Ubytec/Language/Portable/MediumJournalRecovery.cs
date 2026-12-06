using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Trusted restart boundary for deterministic native medium runs.
/// The host independently admits the exact executable, runtime build and
/// canonical initial configuration (including authority, topology, logical
/// capacities and fuel semantics). No native address belongs in that
/// configuration. Secret configuration bytes are borrowed synchronously,
/// not persisted or exposed as a public unkeyed digest.
/// </summary>
internal static class MediumJournalRecovery
{
    internal static FileJournalHeadStore OpenBound(string directory, IJournalBlockStore blocks,
        Guid journal, ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> artifactDigest,
        ReadOnlySpan<byte> runtimeDigest, ReadOnlySpan<byte> initialConfiguration,
        bool confidential, IJournalDirectoryBarrier? barrier = null)
    {
        if (journal == Guid.Empty || masterKey.Length != 32 || artifactDigest.Length != 32 ||
            runtimeDigest.Length != 32 || initialConfiguration.IsEmpty)
            throw new ArgumentException("Invalid trusted restart identity.");

        // Domain-separated keyed derivation. The configuration is the
        // final variable-length field, with fixed-size preceding fields.
        // Never expose a private configuration digest in a manifest.
        Span<byte> derived = stackalloc byte[32];
        Span<byte> identity = stackalloc byte[16 + 1 + 32 + 32];
        try
        {
            journal.TryWriteBytes(identity[..16]);
            identity[16] = confidential ? (byte)1 : (byte)0;
            artifactDigest.CopyTo(identity[17..49]);
            runtimeDigest.CopyTo(identity[49..]);
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
            mac.AppendData("UBYTEC-MEDIUM-JOURNAL-RESTART-KEY-V0\0"u8);
            mac.AppendData(identity);
            mac.AppendData(initialConfiguration);
            if (!mac.TryGetHashAndReset(derived, out int written) || written != derived.Length)
                throw new CryptographicException("Cannot derive journal restart key.");
            return new FileJournalHeadStore(directory, blocks, journal,
                PublicMediumJournalBridge.Width, derived, barrier);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(identity);
        }
    }

    /// <summary>Recover the latest contiguous authenticated head from an
    /// independently pinned minimum generation. Keep only the current head.
    /// No filesystem scan, replay, execution or new publication occurs here.
    /// The caller must prevent competing writers and supply external
    /// anti-rollback custody; absent successor is not proof of freshness.
    /// </summary>
    internal static JournalHeadCheckpoint RecoverLatest(FileJournalHeadStore heads,
        ulong minimumGeneration, string minimumDigest)
    {
        ArgumentNullException.ThrowIfNull(heads);
        var checkpoint = heads.OpenCheckpoint(minimumGeneration, minimumDigest);
        while (heads.ReadNext(checkpoint) is { } next)
            checkpoint = next;
        return checkpoint;
    }
    /// <summary>Recover a derived vector head independently of execution.
    /// Both minimum pins must be supplied by trusted custody; a derived
    /// head must never choose the source recovery frontier. The caller
    /// admits the selected source pin before recovering its sidecar.
    /// This authenticates metadata, not every derived payload or a
    /// restorable scheduler state; it grants no retention authority.
    /// </summary>
    internal static JournalHeadCheckpoint RecoverDerivedLatest(FileJournalHeadStore source,
        JournalHeadCheckpoint sourcePin, FileJournalHeadStore archive, JournalHeadCheckpoint archiveMinimum)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sourcePin);
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(archiveMinimum);
        if (source.RowWidth != PublicMediumJournalBridge.Width ||
            archive.RowWidth != MediumJournalVectorArchive.ArchiveWidth ||
            source.JournalId == archive.JournalId)
            throw new ArgumentException("Invalid derived recovery binding.");
        var admitted = source.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        var current = archive.OpenCheckpoint(archiveMinimum.Generation, archiveMinimum.Digest);
        while (true)
        {
            if (current.LastOrdinal > admitted.LastOrdinal)
                throw new InvalidDataException("Derived archive exceeds admitted source frontier.");
            var next = archive.ReadNext(current);
            if (next is null) return current;
            current = next;
        }
    }

    /// <summary>Repair a partially committed initial public root window
    /// using the exact regenerated rows from fresh trusted admission.
    /// No guest effect may run until normal recovery has replayed the
    /// repaired complete window. Exclusive writer custody is required.
    /// </summary>
    internal static JournalHeadCheckpoint RepairInitialRoots(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ReadOnlySpan<ulong> roots,
        string stagingDirectory, JournalStorageAccess access)
    {
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(pin);
        const int width = PublicMediumJournalBridge.Width;
        if (heads.RowWidth != width || roots.IsEmpty || roots.Length % width != 0 ||
            roots.Length / width > 128 ||
            access is not (JournalStorageAccess.Mapped or JournalStorageAccess.Buffered))
            throw new InvalidDataException("Invalid admitted root repair window.");
        int count = roots.Length / width;
        var current = heads.OpenCheckpoint(pin.Generation, pin.Digest);
        if (current.LastOrdinal != pin.LastOrdinal || current.LastOrdinal == 0 ||
            current.LastOrdinal > (ulong)count || heads.ReadNext(current) is not null)
            throw new InvalidOperationException("Root repair requires the latest nonempty initial prefix.");

        // Validate every regenerated root before touching storage.
        for (int i = 0; i < count; i++)
        {
            var row = roots.Slice(i * width, width);
            ulong ordinal = (ulong)i + 1;
            if (row[0] != 0 || row[1] != ordinal || row[2] != 1 ||
                row[3] != 1 || row[4] != ordinal || row[5] != 8)
                throw new InvalidDataException("Invalid regenerated public root.");
        }
        // Public replay verifies the exact authenticated ranges and rejects
        // confidential descriptors, rather than trusting a redacted projection.
        var prefix = new PublicMediumJournalReplay(heads, current);
        int existing = checked((int)current.LastOrdinal);
        ulong[] expected = new ulong[existing * width];
        prefix.ReadExpected(expected);
        if (!roots[..expected.Length].SequenceEqual(expected))
            throw new CryptographicException("Regenerated roots differ from committed prefix.");
        if (existing == count) return current;

        // Publish the whole missing suffix in one immutable segment/head
        // transition. The size is bounded by the admitted root window,
        // not total history. A crash before rename leaves no new head;
        // after rename the caller recovers and verifies the new head.
        int missing = count - existing;
        int extent = 6 + missing * (width + 1) + (missing + 15) / 16;
        using var segment = new PublicJournalSegment(stagingDirectory, access,
            width, extent, current.LastOrdinal + 1);
        for (int i = existing; i < count; i++)
            if (!segment.TryAppend(roots.Slice(i * width, width)))
                throw new InvalidOperationException("Admitted root suffix does not fit.");
        return heads.Append(current, current.LastOrdinal + 1, (ulong)missing, segment.Seal());
    }

}
