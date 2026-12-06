using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Authenticated, disposable acceleration state for retirement.
/// A cursor commits the exact processed intent; entries are only previously
/// authenticated candidates that remained live. This is not deletion
/// authority: every sweep still checks the active recovery anchor and
/// rebuilds the complete live inventory. Missing cache rebuilds from the
/// retirement log, malformed/authentication-failed cache fails closed.
/// Single-owner trusted directory, no cross-process writer is supported.
/// </summary>
internal sealed class MediumJournalRetirementQueue
{
    private const int HeaderBytes = 92, ReferenceBytes = 40, TagBytes = 32;
    private readonly string directory, path;
    private readonly byte[] key; // borrowed from the owning retirement log

    internal MediumJournalRetirementQueue(string directory, byte[] key)
    {
        this.directory = Path.GetFullPath(directory);
        path = Path.Combine(this.directory, "retirement.pending-index");
        this.key = key;
    }

    private static void WriteHeader(Span<byte> bytes, JournalHeadCheckpoint pin)
    {
        "MRQ0"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[4..], pin.Generation);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[12..], pin.LastOrdinal);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[20..], (int)pin.Root.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[24..], pin.Root.Length);
        Convert.FromHexString(pin.Digest).CopyTo(bytes[28..60]);
        Convert.FromHexString(pin.Root.Digest).CopyTo(bytes[60..92]);
    }

    private static JournalHeadCheckpoint ReadHeader(ReadOnlySpan<byte> bytes)
    {
        if (!bytes[..4].SequenceEqual("MRQ0"u8))
            throw new InvalidDataException("Invalid retirement queue framing.");
        var pin = new JournalHeadCheckpoint(BinaryPrimitives.ReadUInt64LittleEndian(bytes[4..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[12..]),
            new((JournalStorageKind)BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]),
                BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]), Convert.ToHexString(bytes[60..92])),
            Convert.ToHexString(bytes[28..60]));
        if (pin.Generation == 0 || pin.Generation != pin.LastOrdinal || pin.Root.Kind != JournalStorageKind.Public)
            throw new InvalidDataException("Invalid retirement queue cursor.");
        return pin;
    }

    internal static void WriteReference(Stream stream, JournalStorageReference reference)
    {
        Span<byte> bytes = stackalloc byte[ReferenceBytes];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)reference.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], reference.Length);
        Convert.FromHexString(reference.Digest).CopyTo(bytes[8..]);
        stream.Write(bytes);
    }

    private static JournalStorageReference ReadReference(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[ReferenceBytes];
        stream.ReadExactly(bytes);
        return new((JournalStorageKind)BinaryPrimitives.ReadInt32LittleEndian(bytes),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]), Convert.ToHexString(bytes[8..]));
    }

    private byte[] Authenticate(Stream stream, long length)
    {
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        mac.AppendData("UBYTEC-MEDIUM-RETIREMENT-QUEUE-V0\0"u8);
        stream.Position = 0;
        Span<byte> buffer = stackalloc byte[4096];
        while (length != 0)
        {
            int take = (int)Math.Min(length, buffer.Length);
            stream.ReadExactly(buffer[..take]);
            mac.AppendData(buffer[..take]);
            length -= take;
        }
        return mac.GetHashAndReset();
    }

    // Authenticate before importing any reference. Keep the same opened
    // file throughout verification and streaming, never trust filename
    // enumeration as a candidate source.
    internal JournalHeadCheckpoint? Load(Stream staged)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException failure) when (string.Equals(failure.FileName, path, StringComparison.Ordinal))
        { return null; }
        using (stream)
        {
            long length = stream.Length;
            if (length < HeaderBytes + TagBytes || (length - HeaderBytes - TagBytes) % ReferenceBytes != 0)
                throw new InvalidDataException("Invalid retirement queue extent.");
            long body = length - TagBytes;
            byte[] calculated = Authenticate(stream, body);
            Span<byte> stored = stackalloc byte[TagBytes];
            stream.ReadExactly(stored);
            if (stream.Length != length || !CryptographicOperations.FixedTimeEquals(calculated, stored))
                throw new CryptographicException("Retirement queue authentication failed.");
            stream.Position = 0;
            Span<byte> header = stackalloc byte[HeaderBytes];
            stream.ReadExactly(header);
            var cursor = ReadHeader(header);
            while (stream.Position < body)
                WriteReference(staged, ReadReference(stream));
            return cursor;
        }
    }

    internal static JournalRetirementCandidateFilter FilterStage(Stream staged, string scratchDirectory,
        JournalRetirementFilterOptions? options = null)
    {
        if (staged.Length % ReferenceBytes != 0)
            throw new InvalidDataException("Invalid staged candidate extent.");
        var filter = new JournalRetirementCandidateFilter(staged.Length / ReferenceBytes, scratchDirectory, options);
        try
        {
            filter.AddAll(ReadStage(), scratchDirectory);
            filter.Seal();
            return filter;
        }
        catch { filter.Dispose(); throw; }

        IEnumerable<JournalStorageReference> ReadStage()
        {
            staged.Position = 0;
            while (staged.Position < staged.Length) yield return ReadReference(staged);
        }
    }

    // The stage contains only authenticated old pending entries and newly
    // verified candidates. A failure during retirement or file publication
    // leaves the preceding cache sufficient for an idempotent retry.
    internal void Commit(JournalHeadCheckpoint cursor, Stream staged, JournalLiveReferenceIndex live,
        Action<JournalStorageReference> retire, IJournalDirectoryBarrier barrier)
    {
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".queue-pending");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Span<byte> header = stackalloc byte[HeaderBytes];
                WriteHeader(header, cursor);
                stream.Write(header);
                staged.Position = 0;
                while (staged.Position < staged.Length)
                {
                    var candidate = ReadReference(staged);
                    if (live.Contains(candidate)) WriteReference(stream, candidate);
                    else retire(candidate);
                }
                byte[] tag = Authenticate(stream, stream.Length);
                stream.Write(tag);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            barrier.Synchronize(directory);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
