using System.Security.Cryptography;
using Ubytec.Language.Portable;

namespace Ubytec.Crypto.Tpm;

/// <summary>Authenticated NV public area and transport assurances. Name is the
/// initialized index Name (WRITTEN already set). Delete/reset protection is a
/// deployment property verified by the trusted transport, not a single NV bit.</summary>
public sealed record TpmAuthorityNvPublic(byte[] Name, byte[] Policy, bool Sha256Extend,
    bool Written, bool NonOrderly, bool PolicyWriteOnly, bool ResetProtected);

/// <summary>Independent pins for an initialized TPM authority NV index and artifact.</summary>
public sealed class TpmAuthorityEnrollment
{
    private readonly byte[] artifact, name, policy, baseline;
    /// <summary>Validate and snapshot the artifact, NV Name, policy and baseline pins.</summary>
    public TpmAuthorityEnrollment(ReadOnlySpan<byte> artifact, ReadOnlySpan<byte> name,
        ReadOnlySpan<byte> policy, ReadOnlySpan<byte> baseline)
    {
        if (artifact.Length != 32 || name.Length != 34 || name[0] != 0 || name[1] != 0x0b ||
            policy.Length != 32 || baseline.Length != 32 ||
            policy.SequenceEqual(new byte[32]) || baseline.SequenceEqual(new byte[32]))
            throw new ArgumentException("Invalid initialized TPM authority enrollment.");
        this.artifact = artifact.ToArray(); this.name = name.ToArray();
        this.policy = policy.ToArray(); this.baseline = baseline.ToArray();
    }

    /// <summary>Return the enrolled artifact digest.</summary>
    public byte[] ExportArtifact() => artifact.ToArray();
    /// <summary>Return the enrolled initialized NV Name.</summary>
    public byte[] ExportName() => name.ToArray();
    /// <summary>Return the enrolled authorization policy digest.</summary>
    public byte[] ExportPolicy() => policy.ToArray();
    /// <summary>Return the enrolled initial root.</summary>
    public byte[] ExportBaseline() => baseline.ToArray();

    internal void RequireMatch(TpmAuthorityNvPublic area)
    {
        if (area is null || !name.AsSpan().SequenceEqual(area.Name) ||
            !policy.AsSpan().SequenceEqual(area.Policy) || !area.Sha256Extend ||
            !area.Written || !area.NonOrderly || !area.PolicyWriteOnly || !area.ResetProtected)
            throw new CryptographicException("TPM authority NV enrollment mismatch.");
    }
}

/// <summary>Platform transport must authenticate the enrolled physical TPM,
/// its initialized NV index and authorized sessions. The lease serializes
/// READ/EXTEND across all cooperating writers, including other processes.
/// A prior ReadPublic alone cannot authorize a command. Each command pins
/// the Name and policy; the lease is not an atomic TPM compare instruction.
/// No production implementation may silently substitute software state.</summary>
public interface ITpmAuthorityNvTransport
{
    /// <summary>Acquire an authenticated serialized lease for the enrolled index.</summary>
    ITpmAuthorityNvLease Acquire(TpmAuthorityEnrollment enrollment);
}

/// <summary>Serialized authenticated access to an enrolled NV index.</summary>
public interface ITpmAuthorityNvLease : IDisposable
{
    /// <summary>Read authenticated NV public-area evidence.</summary>
    TpmAuthorityNvPublic ReadPublic();
    /// <summary>Read the root through a command pinned to the enrolled index.</summary>
    byte[] ReadRootPinned();
    /// <summary>Extend the enrolled index through an authorized pinned command.</summary>
    void ExtendPinned(ReadOnlyMemory<byte> input);
}

/// <summary>Content-addressed mapping. Each record is staged before the
/// irreversible NV extend. Missing or corrupt mappings must fail closed.</summary>
public interface ITpmAuthorityRecordStore
{
    /// <summary>Read the record selected by the authenticated NV root.</summary>
    byte[] Read(ReadOnlySpan<byte> root);
    /// <summary>Stage a content-addressed record before extending the NV root.</summary>
    void Stage(ReadOnlySpan<byte> root, ReadOnlySpan<byte> record);
}

/// <summary>NV EXTEND-backed current digest register. One independently
/// enrolled initialized index per exact artifact. The authenticated TPM
/// root, not a filesystem pointer, selects the current record.</summary>
public sealed class TpmExtendAuthorityAnchor : IConfidentialAuthorityAnchor
{
    private readonly ITpmAuthorityNvTransport transport;
    private readonly TpmAuthorityEnrollment enrollment;
    private readonly ITpmAuthorityRecordStore records;

    /// <summary>Bind the transport, enrollment and content-addressed record store.</summary>
    public TpmExtendAuthorityAnchor(ITpmAuthorityNvTransport transport,
        TpmAuthorityEnrollment enrollment, ITpmAuthorityRecordStore records)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.enrollment = enrollment ?? throw new ArgumentNullException(nameof(enrollment));
        this.records = records ?? throw new ArgumentNullException(nameof(records));
    }

    private void RequireArtifact(ReadOnlySpan<byte> artifact)
    {
        if (!CryptographicOperations.FixedTimeEquals(artifact, enrollment.ExportArtifact()))
            throw new CryptographicException("Wrong TPM authority domain.");
    }

    private byte[] ReadRoot(ITpmAuthorityNvLease lease)
    {
        enrollment.RequireMatch(lease.ReadPublic());
        byte[] root = lease.ReadRootPinned();
        if (root is null || root.Length != 32)
            throw new CryptographicException("Invalid TPM NV root.");
        return root.ToArray();
    }

    private byte[] Input(ReadOnlySpan<byte> record)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-TPM-AUTHORITY-EXTEND-V0\0"u8);
        hash.AppendData(enrollment.ExportArtifact());
        hash.AppendData(record);
        return hash.GetHashAndReset();
    }

    private static byte[] ExtendRoot(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> input)
    {
        Span<byte> pair = stackalloc byte[64];
        previous.CopyTo(pair); input.CopyTo(pair[32..]);
        return SHA256.HashData(pair);
    }

    private byte[] Resolve(byte[] root)
    {
        if (CryptographicOperations.FixedTimeEquals(root, enrollment.ExportBaseline()))
            throw new InvalidOperationException("TPM authority is not provisioned.");
        byte[] record = records.Read(root);
        if (record is null || record.Length != 64 ||
            !CryptographicOperations.FixedTimeEquals(root, ExtendRoot(record.AsSpan(0, 32), Input(record))))
            throw new CryptographicException("TPM authority mapping mismatch.");
        return record.AsSpan(32, 32).ToArray();
    }

    private void Advance(ITpmAuthorityNvLease lease, byte[] previous, ReadOnlySpan<byte> successor)
    {
        if (successor.Length != 32) throw new ArgumentException("Expected checkpoint digest.");
        byte[] record = new byte[64];
        previous.CopyTo(record, 0); successor.CopyTo(record.AsSpan(32));
        byte[] input = Input(record), next = ExtendRoot(previous, input);
        records.Stage(next, record);
        // Verify durable candidate bytes before the irreversible operation.
        if (!records.Read(next).AsSpan().SequenceEqual(record))
            throw new CryptographicException("Staged TPM authority mapping mismatch.");
        lease.ExtendPinned(input);
        if (!CryptographicOperations.FixedTimeEquals(ReadRoot(lease), next))
            throw new CryptographicException("TPM authority extension outcome mismatch.");
    }

    /// <summary>Read the current artifact digest register through the enrolled TPM index.</summary>
    public byte[] ReadCurrent(ReadOnlySpan<byte> artifact)
    {
        RequireArtifact(artifact);
        using var lease = transport.Acquire(enrollment);
        return Resolve(ReadRoot(lease));
    }

    /// <summary>Initialize the register only from the enrolled baseline.</summary>
    public bool TryInitialize(ReadOnlySpan<byte> artifact, ReadOnlySpan<byte> genesis)
    {
        RequireArtifact(artifact);
        if (!CryptographicOperations.FixedTimeEquals(genesis,
            ConfidentialAuthorityCheckpoint.Create(artifact).ExportDigest()))
            throw new CryptographicException("Expected exact genesis checkpoint.");
        using var lease = transport.Acquire(enrollment);
        byte[] root = ReadRoot(lease);
        if (!CryptographicOperations.FixedTimeEquals(root, enrollment.ExportBaseline()))
        {
            _ = Resolve(root);
            return false;
        }
        Advance(lease, root, genesis);
        return true;
    }

    /// <summary>Publish a successor if the current record matches the expected digest under the authenticated lease.</summary>
    public bool TryCompareExchange(ReadOnlySpan<byte> artifact, ReadOnlySpan<byte> expected,
        ReadOnlySpan<byte> successor)
    {
        RequireArtifact(artifact);
        if (expected.Length != 32 || successor.Length != 32)
            throw new ArgumentException("Expected checkpoint digests.");
        using var lease = transport.Acquire(enrollment);
        byte[] root = ReadRoot(lease);
        if (!CryptographicOperations.FixedTimeEquals(Resolve(root), expected)) return false;
        if (!CryptographicOperations.FixedTimeEquals(expected, successor))
            Advance(lease, root, successor);
        return true;
    }
}

/// <summary>Local immutable mapping files. No independent confidentiality or
/// power-loss guarantee; deletion/rollback of mappings cannot select older
/// authority, but can cause denial of service.</summary>
public sealed class TpmAuthorityFileRecordStore : ITpmAuthorityRecordStore
{
    private readonly string directory;
    /// <summary>Bind the filesystem directory used for content-addressed records.</summary>
    public TpmAuthorityFileRecordStore(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
    }

    private string RecordPath(ReadOnlySpan<byte> root)
    {
        if (root.Length != 32) throw new ArgumentException("Expected TPM root.");
        return Path.Combine(directory, Convert.ToHexString(root) + ".nvmap");
    }

    /// <summary>Read the record associated with the supplied root from the trusted directory.</summary>
    public byte[] Read(ReadOnlySpan<byte> root)
    {
        using var stream = new FileStream(RecordPath(root), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != 64) throw new InvalidDataException("Invalid NV mapping length.");
        byte[] record = new byte[64]; stream.ReadExactly(record);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Trailing NV mapping bytes.");
        return record;
    }

    /// <summary>Stage the record for the supplied root before publication.</summary>
    public void Stage(ReadOnlySpan<byte> root, ReadOnlySpan<byte> record)
    {
        if (record.Length != 64) throw new ArgumentException("Expected NV mapping record.");
        string path = RecordPath(root), temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!File.Exists(path))
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(record); stream.Flush(flushToDisk: true);
                }
                try { File.Move(temp, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { }
            }
            if (!Read(root).AsSpan().SequenceEqual(record))
                throw new CryptographicException("Existing NV mapping differs.");
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
