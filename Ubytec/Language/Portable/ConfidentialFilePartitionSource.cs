using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Authenticated file-backed UBCP v0. Opening scans the complete
/// ciphertext once with bounded scratch space, but retains only the manifest,
/// source pin, digest and frame offsets/hashes. Each subsequent frame read
/// independently verifies the pinned ciphertext. The caller owns disposal.</summary>
[CLSCompliant(false)]
public sealed class ConfidentialFilePartitionSource : ConfidentialPartitionSource, IDisposable
{
    private sealed record Frame(long Offset, int Length, byte[] Digest);
    private readonly FileStream stream;
    private readonly object gate = new();
    private readonly byte[] sourcePin, manifest, digest;
    private readonly Frame directory;
    private readonly SortedDictionary<uint, Frame> bodies;
    private readonly long fileLength;
    private bool disposed;

    private ConfidentialFilePartitionSource(FileStream stream, byte[] sourcePin, byte[] manifest,
        byte[] digest, Frame directory, SortedDictionary<uint, Frame> bodies, long fileLength)
    {
        this.stream = stream; this.sourcePin = sourcePin; this.manifest = manifest;
        this.digest = digest; this.directory = directory; this.bodies = bodies; this.fileLength = fileLength;
        ProtectedSlots = Array.AsReadOnly(bodies.Keys.ToArray());
    }

    internal static ConfidentialFilePartitionSource Open(string path, ReadOnlySpan<byte> expectedDigest)
    {
        if (expectedDigest.Length != 32) throw new InvalidDataException("Invalid partition pin.");
        byte[] expected = expectedDigest.ToArray();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.RandomAccess);
        try
        {
            long length = stream.Length;
            if (length < 52 || length > ConfidentialPartitionCodec.MaxPackageBytes)
                throw new InvalidDataException("Invalid file-backed partition size.");
            byte[] prefix = ReadExact(stream, 40, length);
            if (!prefix.AsSpan(0, 4).SequenceEqual("UBCP"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(4)) != 0)
                throw new InvalidDataException("Unsupported partition format.");
            byte[] pin = prefix.AsSpan(8, 32).ToArray();
            int manifestLength = ReadLength(stream, ConfidentialPartitionCodec.MaxManifestBytes, length);
            byte[] manifest = ReadExact(stream, manifestLength, length);
            var parsed = ConfidentialPartitionCodec.ReadManifest(manifest);
            var authorities = new HashSet<string>(StringComparer.Ordinal);
            var devices = new HashSet<string>(StringComparer.Ordinal);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("UBYTEC-PARTITIONED-ARTIFACT-V0\0"u8);
            hash.AppendData(pin); hash.AppendData(SHA256.HashData(manifest));
            Frame directory = ScanEnvelope(stream, length, authorities, devices);
            hash.AppendData(directory.Digest);
            byte[] count = ReadExact(stream, 4, length);
            if (BinaryPrimitives.ReadUInt32LittleEndian(count) != (uint)parsed.ProtectedSlots.Length)
                throw new InvalidDataException("Partition body count mismatch.");
            hash.AppendData(count);
            var bodies = new SortedDictionary<uint, Frame>();
            foreach (uint slot in parsed.ProtectedSlots)
            {
                byte[] word = ReadExact(stream, 4, length);
                if (BinaryPrimitives.ReadUInt32LittleEndian(word) != slot)
                    throw new InvalidDataException("Noncanonical partition slot order.");
                Frame body = ScanEnvelope(stream, length, authorities, devices);
                bodies.Add(slot, body);
                hash.AppendData(word); hash.AppendData(body.Digest);
            }
            if (stream.Position != length || stream.Length != length || authorities.Overlaps(devices))
                throw new InvalidDataException("Trailing partition bytes or overlapping recipient roles.");
            byte[] digest = hash.GetHashAndReset();
            if (!CryptographicOperations.FixedTimeEquals(expected, digest))
                throw new CryptographicException("Partition artifact digest mismatch.");
            return new(stream, pin, manifest, digest, directory, bodies, length);
        }
        catch { stream.Dispose(); throw; }
    }

    private static byte[] ReadExact(FileStream stream, int count, long limit)
    {
        if (count < 0 || count > limit - stream.Position)
            throw new InvalidDataException("Truncated partition file.");
        byte[] bytes = new byte[count];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static int ReadLength(FileStream stream, int maximum, long limit)
    {
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(ReadExact(stream, 4, limit));
        if (length == 0 || length > (uint)maximum || length > limit - stream.Position)
            throw new InvalidDataException("Invalid partition file frame length.");
        return (int)length;
    }

    private static Frame ScanEnvelope(FileStream stream, long limit,
        HashSet<string> authorities, HashSet<string> devices)
    {
        int length = ReadLength(stream, ConfidentialPartitionCodec.MaxEnvelopeBytes, limit);
        long start = stream.Position;
        int headerSize = PortableConfidentialEnvelope.HeaderBytes;
        if (length < headerSize) throw new InvalidDataException("Truncated envelope header.");
        byte[] header = ReadExact(stream, headerSize, limit);
        ConfidentialPartitionCodec.CheckEnvelopeHeader(header, length, authorities, devices);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int remaining = length - headerSize;
            while (remaining != 0)
            {
                int count = Math.Min(remaining, 64 * 1024);
                stream.ReadExactly(buffer.AsSpan(0, count));
                hash.AppendData(buffer.AsSpan(0, count));
                remaining -= count;
            }
            return new(start, length, hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    /// <summary>Opaque protected slots indexed by the authenticated package.</summary>
    public override IReadOnlyList<uint> ProtectedSlots { get; }
    /// <summary>Return a copy of the source artifact pin.</summary>
    public override byte[] ExportSourcePin() => Copy(sourcePin);
    /// <summary>Return a copy of the public manifest.</summary>
    public override byte[] ExportManifest() => Copy(manifest);
    /// <summary>Return a copy of the authenticated partition digest.</summary>
    public override byte[] ExportDigest() => Copy(digest);
    /// <summary>Read the encrypted directory frame.</summary>
    public override byte[] ExportDirectory() => ReadFrame(directory);
    /// <summary>Read the encrypted entity frame for the requested slot.</summary>
    public override byte[] ExportEntity(uint slot) => bodies.TryGetValue(slot, out var body)
        ? ReadFrame(body) : throw new InvalidDataException("Unknown protected slot.");

    private byte[] Copy(byte[] value)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return value.ToArray();
        }
    }

    private byte[] ReadFrame(Frame frame)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stream.Length != fileLength) throw new CryptographicException("Partition file length changed.");
            stream.Position = frame.Offset;
            byte[] bytes = ReadExact(stream, frame.Length, fileLength);
            if (!CryptographicOperations.FixedTimeEquals(frame.Digest, SHA256.HashData(bytes)))
                throw new CryptographicException("Partition frame changed after verification.");
            return bytes;
        }
    }

    /// <summary>Release the file backing the partition source.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            stream.Dispose();
        }
    }
}
