using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Process-local encrypted event record. Each authority has a fresh
/// AES-256 key, with unique 96-bit nonces assigned by snapshot ordinal.
/// The public order is authenticated associated data, not secret payload.
/// This is an in-memory format, not a persistent or interoperable protocol.</summary>
internal sealed record PortableEncryptedEventPayload(byte[] Nonce, byte[] Ciphertext, byte[] Tag)
{
    private static byte[] Associated(PortableOrderedEvent order)
    {
        if (order.Visibility != PortableEventVisibility.Secret || order.PublicEvent is not null)
            throw new CryptographicException("Expected secret event order.");
        return JsonSerializer.SerializeToUtf8Bytes(order);
    }

    internal static PortableEncryptedEventPayload Seal(AesGcm cipher, PortablePublishedEvent value,
        PortableOrderedEvent order, ulong ordinal)
    {
        if (ordinal == 0 || value.Visibility != PortableEventVisibility.Secret)
            throw new CryptographicException("Invalid secret event record.");
        byte[] nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), ordinal);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            byte[] ciphertext = new byte[plain.Length], tag = new byte[16];
            cipher.Encrypt(nonce, plain, ciphertext, tag, Associated(order));
            return new(nonce, ciphertext, tag);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal PortablePublishedEvent Open(AesGcm cipher, PortableOrderedEvent order)
    {
        byte[] plain = new byte[Ciphertext.Length];
        try
        {
            cipher.Decrypt(Nonce, Ciphertext, Tag, plain, Associated(order));
            var value = JsonSerializer.Deserialize<PortablePublishedEvent>(plain)
                ?? throw new CryptographicException("Invalid encrypted event payload.");
            var projection = value.ProjectPublic();
            if (projection.Id != order.Id || projection.CommitSequence != order.CommitSequence ||
                projection.LogicalTime != order.LogicalTime || projection.Visibility != order.Visibility ||
                !projection.Dependencies.SequenceEqual(order.Dependencies))
                throw new CryptographicException("Encrypted event order mismatch.");
            if (value.Effect is { } effect)
                value = value with { Effect = effect with { Dependencies = Array.AsReadOnly(effect.Dependencies.ToArray()) } };
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
