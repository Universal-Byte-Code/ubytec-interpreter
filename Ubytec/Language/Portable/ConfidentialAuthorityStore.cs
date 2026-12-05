using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Trusted, artifact-scoped current digest register. Read and CAS must
/// be linearizable; initialization is explicit and must never reset an existing
/// register. Strong freshness requires independent anti-rollback protection.</summary>
public interface IConfidentialAuthorityAnchor
{
    /// <summary>Read the current anchored digest for the artifact.</summary>
    byte[] ReadCurrent(ReadOnlySpan<byte> artifact);
    /// <summary>Initialize an absent register without resetting an existing one.</summary>
    bool TryInitialize(ReadOnlySpan<byte> artifact, ReadOnlySpan<byte> genesis);
    /// <summary>Publish the successor only when the expected digest is still current.</summary>
    bool TryCompareExchange(ReadOnlySpan<byte> artifact, ReadOnlySpan<byte> expected,
        ReadOnlySpan<byte> successor);
}

/// <summary>Immutable checkpoint files with an externally anchored current
/// digest. Candidates are flushed before publication; losing candidates remain
/// unreachable. Trusted directories only; no automatic recovery to older state.</summary>
public sealed class ConfidentialFileAuthorityStore : IConfidentialAuthorityStore
{
    private const int MaxCheckpointBytes = 84 + 4096 * 17;
    private readonly string root;
    private readonly byte[] artifact;
    private readonly IConfidentialAuthorityAnchor anchor;

    /// <summary>Bind the checkpoint directory to the exact artifact and trusted anchor.</summary>
    public ConfidentialFileAuthorityStore(string directory, ReadOnlySpan<byte> artifactDigest,
        IConfidentialAuthorityAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        if (artifactDigest.Length != 32) throw new ArgumentException("Expected artifact digest.");
        root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        artifact = artifactDigest.ToArray();
        this.anchor = anchor;
    }

    /// <summary>Explicit first-time provisioning, never implicit on read.
    /// Only an authorized deployment operator may provision an authority.</summary>
    public bool ProvisionGenesis()
    {
        var genesis = ConfidentialAuthorityCheckpoint.Create(artifact);
        Stage(genesis);
        return anchor.TryInitialize(artifact, genesis.ExportDigest());
    }

    /// <summary>Load and verify the checkpoint selected by the current anchor.</summary>
    public ConfidentialAuthorityCheckpoint ReadCurrent()
    {
        byte[] digest = anchor.ReadCurrent(artifact);
        return Read(digest);
    }

    /// <summary>Atomically publish a single monotonic revocation if the expected
    /// digest is still current. An already effective request is a no-op CAS.
    /// Caller validates declaration membership in the authenticated catalog.</summary>
    public bool TryRevoke(ReadOnlySpan<byte> expectedDigest, Guid declarationId,
        ConfidentialRevocationKind kind)
    {
        if (expectedDigest.Length != 32 || declarationId == Guid.Empty ||
            !ConfidentialRevocationSchedule.ValidKind(kind))
            throw new ArgumentException("Invalid revocation request.");
        byte[] expected = expectedDigest.ToArray();
        byte[] currentDigest = anchor.ReadCurrent(artifact);
        if (currentDigest.Length != 32) throw new CryptographicException("Invalid authority anchor.");
        if (!CryptographicOperations.FixedTimeEquals(expected, currentDigest)) return false;
        var current = Read(currentDigest);
        var next = current.Revoke(declarationId, kind);
        if (!ReferenceEquals(next, current)) Stage(next);
        return anchor.TryCompareExchange(artifact, expected, next.ExportDigest());
    }

    private string BlobPath(ReadOnlySpan<byte> digest)
    {
        if (digest.Length != 32) throw new CryptographicException("Invalid authority digest.");
        return Path.Combine(root, Convert.ToHexString(digest) + ".ubca");
    }

    private ConfidentialAuthorityCheckpoint Read(ReadOnlySpan<byte> digest)
    {
        byte[] bytes = AuthorityFile.ReadBounded(BlobPath(digest), MaxCheckpointBytes);
        return ConfidentialAuthorityCheckpoint.Import(bytes, artifact, digest);
    }

    private void Stage(ConfidentialAuthorityCheckpoint checkpoint)
    {
        byte[] digest = checkpoint.ExportDigest();
        string path = BlobPath(digest);
        if (!File.Exists(path))
        {
            try { AuthorityFile.Publish(path, checkpoint.ExportCanonical(), overwrite: false); }
            catch (IOException) when (File.Exists(path)) { /* another writer staged this digest */ }
        }
        // Never trust preexisting content merely because its filename matches.
        _ = Read(digest);
    }
}

/// <summary>Cooperative local-filesystem reference anchor. Uses a stable
/// exclusive lock file and atomic same-directory rename. Does not resist
/// rollback of its directory, hostile writers, or prove power-loss durability.
/// Keep the directory under trusted OS access control; never delete lock files.
/// For strong freshness supply a separately protected anchor implementation.</summary>
public sealed class ConfidentialLocalFileAuthorityAnchor : IConfidentialAuthorityAnchor
{
    private static readonly object ProcessGate = new();
    private readonly string root;

    /// <summary>Bind the trusted local directory used by the cooperative reference anchor.</summary>
    public ConfidentialLocalFileAuthorityAnchor(string directory)
    {
        root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
    }

    private string RegisterPath(ReadOnlySpan<byte> artifact)
    {
        if (artifact.Length != 32) throw new ArgumentException("Expected artifact digest.");
        return Path.Combine(root, Convert.ToHexString(artifact) + ".current");
    }

    private static void RequireDigest(ReadOnlySpan<byte> digest)
    {
        if (digest.Length != 32) throw new ArgumentException("Expected checkpoint digest.");
    }

    private static FileStream Lock(string path) =>
        new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static byte[] ReadRegister(string path)
    {
        byte[] value = AuthorityFile.ReadBounded(path, 32);
        if (value.Length != 32) throw new CryptographicException("Invalid current digest register.");
        return value;
    }

    /// <summary>Read the current digest under the cooperative local locking protocol.</summary>
    public byte[] ReadCurrent(ReadOnlySpan<byte> artifact)
    {
        string path = RegisterPath(artifact);
        lock (ProcessGate)
        {
            using var lease = Lock(path);
            return ReadRegister(path);
        }
    }

    /// <summary>Initialize the local register only if it does not exist.</summary>
    public bool TryInitialize(ReadOnlySpan<byte> artifact, ReadOnlySpan<byte> genesis)
    {
        RequireDigest(genesis);
        string path = RegisterPath(artifact);
        lock (ProcessGate)
        {
            using var lease = Lock(path);
            if (File.Exists(path)) return false;
            AuthorityFile.Publish(path, genesis, overwrite: false);
            return true;
        }
    }

    /// <summary>Compare and exchange the local current digest under the cooperative lock.</summary>
    public bool TryCompareExchange(ReadOnlySpan<byte> artifact, ReadOnlySpan<byte> expected,
        ReadOnlySpan<byte> successor)
    {
        RequireDigest(expected); RequireDigest(successor);
        string path = RegisterPath(artifact);
        lock (ProcessGate)
        {
            using var lease = Lock(path);
            if (!CryptographicOperations.FixedTimeEquals(ReadRegister(path), expected)) return false;
            if (!CryptographicOperations.FixedTimeEquals(expected, successor))
                AuthorityFile.Publish(path, successor, overwrite: true);
            return true;
        }
    }
}

internal static class AuthorityFile
{
    internal static byte[] ReadBounded(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length <= 0 || length > maxBytes) throw new InvalidDataException("Invalid authority file length.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Authority file changed while reading.");
        return bytes;
    }

    internal static void Publish(string path, ReadOnlySpan<byte> bytes, bool overwrite)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            // Remove only our candidate temporary file, not a committed blob.
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
