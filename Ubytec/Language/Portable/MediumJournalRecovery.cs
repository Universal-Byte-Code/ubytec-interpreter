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
}
