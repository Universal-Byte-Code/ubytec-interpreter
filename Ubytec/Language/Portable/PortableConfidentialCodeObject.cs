using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Authenticated semantic identity and external interface/table contract pins
/// for a protected UBCO. Neither digest establishes the validity of its contract.</summary>
public sealed class ConfidentialCodeIdentity
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] digest;

    /// <summary>Bind confidential code identity to the declaration and supplied digest pins.</summary>
    public ConfidentialCodeIdentity(string authority, string module, string version, Guid declarationId,
        ReadOnlySpan<byte> interfaceDigest, ReadOnlySpan<byte> tableContextDigest)
    {
        string uuid = declarationId.ToString("N");
        if (uuid[12] != '8' || !"89ab".Contains(uuid[16]) ||
            interfaceDigest.Length != 32 || tableContextDigest.Length != 32)
            throw new InvalidDataException("Expected normalized UUIDv8 declaration and contract digests.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-UBCO-SECRET-IDENTITY-V0\0"u8);
        AppendName(hash, authority);
        AppendName(hash, module);
        AppendName(hash, version);
        hash.AppendData(Encoding.ASCII.GetBytes(uuid));
        hash.AppendData(interfaceDigest);
        hash.AppendData(tableContextDigest);
        digest = hash.GetHashAndReset();
    }

    /// <summary>Return a defensive copy of the code identity digest.</summary>
    public byte[] ExportDigest() => digest.ToArray();

    private static void AppendName(IncrementalHash hash, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 1024 || !name.IsNormalized(NormalizationForm.FormC))
            throw new InvalidDataException("Expected bounded NFC identity component.");
        byte[] bytes = StrictUtf8.GetBytes(name);
        if (bytes.Length > 4096) throw new InvalidDataException("Identity component exceeds byte limit.");
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}

/// <summary>Protected UBCO operations. Return encrypted artifacts or validate in memory,
/// never expose a relocated plaintext image. This is not an execution admission API,
/// trusted enclave, source extraction, or a guarantee of managed-memory erasure.</summary>
public static class PortableConfidentialCodeObject
{
    /// <summary>Derive the protection context for the code identity and extension link.</summary>
    public static ConfidentialProtectionContext Context(ConfidentialCodeIdentity identity,
        ExtensionOpcodeLink link, ConfidentialProtectionProfile profile,
        ConfidentialRecipient device, ConfidentialRecipient authority)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(link);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-UBCO-SECRET-CONTEXT-V0\0"u8);
        hash.AppendData(identity.ExportDigest());
        hash.AppendData(PortableCodeObject.ContextDigest(link));
        return new(hash.GetHashAndReset(), profile, device, authority);
    }

    /// <summary>Encode and seal relocatable code under the selected recipient policy.</summary>
    public static byte[] Seal(IReadOnlyList<IReadOnlyList<RelocatableInstruction>> functions,
        ConfidentialCodeIdentity identity, ExtensionOpcodeLink link,
        ConfidentialProtectionProfile profile, ConfidentialRecipient device, ConfidentialRecipient authority,
        IConfidentialKemEncapsulator sender)
    {
        var context = Context(identity, link, profile, device, authority);
        byte[] plain = PortableCodeObject.Encode(functions, link);
        try { return PortableConfidentialProtection.Seal(plain, context, sender); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>Authenticate and validate UBCO framing and exact source link only.
    /// No instruction semantics or table contract validation is implied.</summary>
    public static void Validate(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> expectedDigest,
        ConfidentialCodeIdentity identity, ExtensionOpcodeLink link,
        ConfidentialProtectionProfile profile, ConfidentialRecipient device, ConfidentialRecipient authority,
        IConfidentialKemDecapsulator deviceProvider, IConfidentialKemDecapsulator authorityProvider,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize)
    {
        var context = Context(identity, link, profile, device, authority);
        byte[] plain = PortableConfidentialProtection.Open(envelope, expectedDigest, context,
            deviceProvider, authorityProvider, authorize);
        try { _ = PortableCodeObject.Decode(plain, link); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>Rebind only opcode coordinates under a separately authorized target
    /// context; semantic identity, interface/table pins, profile and recipients are
    /// unchanged. Return a freshly sealed UBCO, not an executable or plaintext.</summary>
    public static byte[] Rebind(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> expectedDigest,
        ConfidentialCodeIdentity identity, ExtensionOpcodeLink source, ExtensionOpcodeLink target,
        ConfidentialProtectionProfile profile, ConfidentialRecipient device, ConfidentialRecipient authority,
        IConfidentialKemDecapsulator deviceProvider, IConfidentialKemDecapsulator authorityProvider,
        Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize,
        Func<string, string, string, bool> authorizeRebind, IConfidentialKemEncapsulator sender)
    {
        ArgumentNullException.ThrowIfNull(authorizeRebind);
        ArgumentNullException.ThrowIfNull(sender);
        if (expectedDigest.Length != 32) throw new InvalidDataException("Expected authenticated artifact pin.");
        byte[] pin = expectedDigest.ToArray();
        var from = Context(identity, source, profile, device, authority);
        var to = Context(identity, target, profile, device, authority);
        // Separate trusted-host approval, not an implicit consequence of opening.
        if (!authorizeRebind(Convert.ToHexString(pin), from.Digest, to.Digest))
            throw new CryptographicException("Confidential object rebinding denied.");
        byte[] plain = PortableConfidentialProtection.Open(envelope, pin, from,
            deviceProvider, authorityProvider, authorize);
        byte[]? rebound = null;
        try
        {
            rebound = PortableCodeObject.Rebind(plain, source, target);
            return PortableConfidentialProtection.Seal(rebound, to, sender);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (rebound is not null) CryptographicOperations.ZeroMemory(rebound);
        }
    }
}
