using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

internal enum JournalStorageAccess { Buffered, Mapped }
internal enum JournalStorageKind { Public = 1, Confidential = 2 }

/// <summary>Trusted manifest reference. Digest and kind must be admitted by
/// the caller, never inferred from untrusted file contents. No pointers.</summary>
// Reference identity is the exact admitted (kind, extent, digest) tuple,
// not the address of the managed wrapper. Reopening storage reconstructs it.
internal sealed record JournalStorageReference
{
    internal const int MaximumBytes = PortableConfidentialEnvelope.MaxPayloadBytes +
        PortableConfidentialEnvelope.HeaderBytes + 64;

    internal JournalStorageReference(JournalStorageKind kind, int length, string digest)
    {
        if (kind is not (JournalStorageKind.Public or JournalStorageKind.Confidential) ||
            length <= 0 || length > MaximumBytes || digest is null || digest.Length != 64 ||
            !digest.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            throw new InvalidDataException("Invalid journal storage reference.");
        Kind = kind; Length = length; Digest = digest;
    }

    internal JournalStorageKind Kind { get; }
    internal int Length { get; }
    internal string Digest { get; }
}

/// <summary>Owned immutable bytes admitted to the storage boundary.
/// Only trusted classification can admit public content. Confidential
/// creation always seals through the journal protection facade first.</summary>
internal sealed class JournalStorageBlock
{
    private readonly byte[] bytes;

    private JournalStorageBlock(JournalStorageKind kind, byte[] owned)
    {
        bytes = owned;
        Reference = new(kind, owned.Length, Convert.ToHexString(SHA256.HashData(owned)));
    }

    internal JournalStorageReference Reference { get; }
    internal ReadOnlySpan<byte> Bytes => bytes;

    internal static JournalStorageBlock FromPublic(ReadOnlySpan<byte> classifiedPublic)
    {
        if (classifiedPublic.IsEmpty || classifiedPublic.Length > JournalStorageReference.MaximumBytes)
            throw new InvalidDataException("Invalid public journal block extent.");
        return new(JournalStorageKind.Public, classifiedPublic.ToArray());
    }

    internal static JournalStorageBlock SealSecret(ReadOnlySpan<byte> privatePayload, Guid journal,
        Guid domain, ulong first, ulong count, int width, int blockBytes, ReadOnlySpan<byte> publicOrderDigest,
        ConfidentialProtectionContext policy, IConfidentialKemEncapsulator encapsulator,
        ConfidentialPlaintextMemory memory) =>
        new(JournalStorageKind.Confidential, ConfidentialJournalProtection.Seal(privatePayload,
            journal, domain, first, count, width, blockBytes, publicOrderDigest, policy, encapsulator, memory));

    internal static JournalStorageBlock AdmitStored(JournalStorageReference expected, byte[] owned)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (owned.Length != expected.Length ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(owned), Convert.FromHexString(expected.Digest)))
            throw new CryptographicException("Journal storage block identity mismatch.");
        // This is an authenticated ciphertext pin, not decryption authority.
        // Validate the full envelope and domain at the protection boundary.
        return new(expected.Kind, owned);
    }
}

/// <summary>Backend-independent sealed-object storage. No plaintext lease,
/// key or decryption authority crosses this boundary. Implementations must
/// not overwrite published content or derive trusted references on reads.</summary>
internal delegate T JournalPublicBlockReader<T>(ReadOnlySpan<byte> bytes);

internal interface IJournalBlockStore
{
    void Put(JournalStorageBlock block);
    JournalStorageBlock Read(JournalStorageReference expected);

    // Synchronously borrow immutable classified-public spans. A backend
    // must not retain them or silently allocate a full concatenated block.
    JournalStorageReference PutPublicParts(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload) =>
        throw new PlatformNotSupportedException("Journal provider has no borrowed public publication.");

    // Borrow public bytes synchronously; callback must not retain pointers,
    // reenter the provider or commit external effects. Legacy providers
    // retain their explicit owned-read path.
    T ReadPublic<T>(JournalStorageReference expected, JournalPublicBlockReader<T> read)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(read);
        if (expected.Kind != JournalStorageKind.Public)
            throw new InvalidDataException("Expected public journal block.");
        var block = Read(expected);
        if (block.Reference.Kind != expected.Kind || block.Bytes.Length != expected.Length ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(block.Bytes), Convert.FromHexString(expected.Digest)))
            throw new CryptographicException("Public block identity mismatch.");
        return read(block.Bytes);
    }

    // A strict head publisher must not assume durability from an unknown
    // provider. Existing process-only adapters may omit this capability.
    void SynchronizePublished(IJournalDirectoryBarrier barrier) =>
        throw new PlatformNotSupportedException("Journal provider has no publication barrier.");

    // Trusted offline maintenance only. Callers must hold exclusive custody
    // and prove the exact block is not reachable from any surviving pin.
    // Missing files are already retired; all other errors propagate.
    void RetireUnreferenced(JournalStorageReference expected, IJournalDirectoryBarrier barrier) =>
        throw new PlatformNotSupportedException("Journal provider has no physical retirement support.");
}

/// <summary>Reference host provider: one immutable content-addressed file
/// per sealed block. Mapped mode maps at most one block during a read;
/// buffered mode uses ordinary file I/O and needs no mmap support.
/// No automatic downgrade from the requested access mode.</summary>
internal sealed class FileJournalBlockStore : IJournalBlockStore
{
    private readonly string directory;
    private readonly JournalStorageAccess access;

    internal FileJournalBlockStore(string directory, JournalStorageAccess access)
    {
        if (access is not (JournalStorageAccess.Buffered or JournalStorageAccess.Mapped))
            throw new ArgumentOutOfRangeException(nameof(access));
        this.directory = Path.GetFullPath(directory);
        this.access = access;
        Directory.CreateDirectory(this.directory);
    }

    private string PathFor(JournalStorageReference reference) =>
        Path.Combine(directory, reference.Digest + ".block");

    public void Put(JournalStorageBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        string destination = PathFor(block.Reference);
        if (File.Exists(destination))
        {
            _ = Read(block.Reference);
            return;
        }
        // Never expose partial bytes under the published content key.
        // Flush the file before same-directory, no-overwrite publication.
        // Directory persistence is batched by SynchronizePublished.
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(block.Bytes);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, destination, overwrite: false); }
            catch (IOException) when (File.Exists(destination))
            {
                _ = Read(block.Reference); // concurrent identical publication only
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    // Hash and write the two spans in wire order. Verify the actual
    // temporary file before publication; even a bad caller mutation must
    // not publish different bytes under the admitted content identity.
    public JournalStorageReference PutPublicParts(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        long length = (long)prefix.Length + payload.Length;
        if (length <= 0 || length > JournalStorageReference.MaximumBytes)
            throw new InvalidDataException("Invalid borrowed public block extent.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(prefix);
        hash.AppendData(payload);
        var reference = new JournalStorageReference(JournalStorageKind.Public, (int)length,
            Convert.ToHexString(hash.GetHashAndReset()));
        string destination = PathFor(reference);
        if (File.Exists(destination))
        {
            VerifyFile(destination, reference);
            return reference;
        }
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                stream.Write(prefix);
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
                VerifyStream(stream, reference);
            }
            try { File.Move(temporary, destination, overwrite: false); }
            catch (IOException) when (File.Exists(destination))
            {
                VerifyFile(destination, reference);
            }
            return reference;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void VerifyFile(string path, JournalStorageReference expected)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        VerifyStream(stream, expected);
    }

    private static void VerifyStream(FileStream stream, JournalStorageReference expected)
    {
        if (stream.Length != expected.Length)
            throw new InvalidDataException("Borrowed journal block extent mismatch.");
        stream.Position = 0;
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), Convert.FromHexString(expected.Digest)) ||
            stream.Length != expected.Length)
            throw new CryptographicException("Borrowed journal block identity mismatch.");
    }

    public void RetireUnreferenced(JournalStorageReference expected, IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(barrier);
        string path = PathFor(expected);
        // Verify existing bytes before unlinking, including ciphertext.
        // No concurrent access or mapped borrow is allowed during sweep.
        try { VerifyFile(path, expected); }
        catch (FileNotFoundException failure) when (
            string.Equals(failure.FileName, path, StringComparison.Ordinal))
        {
            // Previous unlink may have succeeded before its barrier.
            barrier.Synchronize(directory);
            return;
        }
        File.Delete(path);
        barrier.Synchronize(directory);
    }

    public void SynchronizePublished(IJournalDirectoryBarrier barrier)
    {
        ArgumentNullException.ThrowIfNull(barrier);
        // Put flushes each file before publishing its immutable name.
        barrier.Synchronize(directory);
    }

    // Published files are immutable under trusted provider custody.
    // A read-only mapping is not protection against external writers
    // truncating or modifying the backing file. Use buffered snapshots
    // if that custody cannot be guaranteed.
    public unsafe T ReadPublic<T>(JournalStorageReference expected, JournalPublicBlockReader<T> read)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(read);
        if (expected.Kind != JournalStorageKind.Public)
            throw new InvalidDataException("Expected public journal block.");
        using var stream = new FileStream(PathFor(expected), FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.RandomAccess);
        if (stream.Length != expected.Length)
            throw new InvalidDataException("Journal storage block extent mismatch.");
        byte[] digest = Convert.FromHexString(expected.Digest);
        if (access == JournalStorageAccess.Buffered)
        {
            byte[] snapshot = new byte[expected.Length];
            stream.ReadExactly(snapshot);
            if (stream.Length != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(snapshot), digest))
                throw new CryptographicException("Public block identity mismatch.");
            return read(snapshot);
        }
        using var map = MemoryMappedFile.CreateFromFile(stream, null, 0,
            MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var view = map.CreateViewAccessor(0, expected.Length, MemoryMappedFileAccess.Read);
        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            var bytes = new ReadOnlySpan<byte>(ptr + view.PointerOffset, expected.Length);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), digest))
                throw new CryptographicException("Public mapped block identity mismatch.");
            T result = read(bytes);
            if (stream.Length != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), digest))
                throw new CryptographicException("Public mapped block changed during borrow.");
            return result;
        }
        finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
    }

    public JournalStorageBlock Read(JournalStorageReference expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using var stream = new FileStream(PathFor(expected), FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.RandomAccess);
        if (stream.Length != expected.Length)
            throw new InvalidDataException("Journal storage block extent mismatch.");
        byte[] bytes = new byte[expected.Length];
        if (access == JournalStorageAccess.Buffered)
        {
            stream.ReadExactly(bytes);
        }
        else
        {
            using var map = MemoryMappedFile.CreateFromFile(stream, null, 0,
                MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            using var view = map.CreateViewStream(0, expected.Length, MemoryMappedFileAccess.Read);
            view.ReadExactly(bytes);
        }
        if (stream.Length != expected.Length)
            throw new InvalidDataException("Journal storage block changed extent.");
        return JournalStorageBlock.AdmitStored(expected, bytes);
    }
}
