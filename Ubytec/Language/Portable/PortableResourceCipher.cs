using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Process-local encrypted scalar resource values. One fresh
/// coordinator key, unique nonces, and authenticated resource/domain/version
/// coordinates. Public resources retain their scalar representation.
/// Authorization remains the caller's responsibility.</summary>
internal sealed class PortableResourceCipher : IDisposable
{
    internal sealed record Value(ulong Clear, ulong Nonce, byte[]? Ciphertext, byte[]? Tag);
    private AesGcm? cipher;
    private ulong nonceOrdinal;
    private bool disposed;

    internal static void ValidateVisibility(PortableEventVisibility visibility)
    {
        if (visibility is not (PortableEventVisibility.Public or PortableEventVisibility.Secret))
            throw new ArgumentOutOfRangeException(nameof(visibility));
    }

    private static void Associated(Span<byte> bytes, ulong domain, ulong first, ulong second, ulong version)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, domain);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], first);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], second);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[24..], version);
    }

    private static void Nonce(Span<byte> bytes, ulong ordinal)
    {
        bytes.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[4..], ordinal);
    }

    internal Value Seal(ulong value, PortableEventVisibility visibility,
        ulong domain, ulong first, ulong second, ulong version)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateVisibility(visibility);
        if (visibility == PortableEventVisibility.Public) return new(value, 0, null, null);
        if (cipher is null)
        {
            Span<byte> key = stackalloc byte[32];
            try { RandomNumberGenerator.Fill(key); cipher = new AesGcm(key, 16); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        ulong ordinal = nonceOrdinal = checked(nonceOrdinal + 1);
        Span<byte> nonce = stackalloc byte[12], associated = stackalloc byte[32], plain = stackalloc byte[8];
        Nonce(nonce, ordinal);
        Associated(associated, domain, first, second, version);
        BinaryPrimitives.WriteUInt64LittleEndian(plain, value);
        try
        {
            byte[] encrypted = new byte[8], tag = new byte[16];
            cipher.Encrypt(nonce, plain, encrypted, tag, associated);
            return new(0, ordinal, encrypted, tag);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal ulong Open(Value value, PortableEventVisibility visibility,
        ulong domain, ulong first, ulong second, ulong version)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateVisibility(visibility);
        if (visibility == PortableEventVisibility.Public && value.Ciphertext is null) return value.Clear;
        if (visibility != PortableEventVisibility.Secret || value.Ciphertext is null || cipher is null)
            throw new CryptographicException("Resource confidentiality mismatch.");
        Span<byte> nonce = stackalloc byte[12], associated = stackalloc byte[32], plain = stackalloc byte[8];
        Nonce(nonce, value.Nonce);
        Associated(associated, domain, first, second, version);
        try
        {
            cipher.Decrypt(nonce, value.Ciphertext, value.Tag!, plain, associated);
            return BinaryPrimitives.ReadUInt64LittleEndian(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cipher?.Dispose();
        cipher = null;
    }
}
