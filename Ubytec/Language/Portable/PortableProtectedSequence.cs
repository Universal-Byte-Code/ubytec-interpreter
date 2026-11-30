using System.Buffers.Binary;
using System.Collections;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Append-only trusted history, encrypted per secret record. One
/// independent random key per history; ordinal nonces are never reused.
/// Seal before publication. No ciphertext or keys enter replay serialization:
/// enumeration deliberately yields the original authorized logical values.
/// </summary>
internal sealed class PortableProtectedSequence<T> : IReadOnlyList<T>, IDisposable
{
    private sealed record Entry(T Clear, byte[]? Ciphertext, byte[]? Tag, ulong Nonce);
    private readonly List<Entry> entries = new();
    private readonly object gate = new();
    private AesGcm? cipher;
    private ulong nonceOrdinal;
    private bool sealedSequence, disposed;

    // A retired history must not compare equal to an empty live history.
    // Count, enumeration and copying all fail closed after key retirement.
    public int Count
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return entries.Count;
            }
        }
    }

    internal void Add(T value, bool secret)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (sealedSequence) throw new InvalidOperationException("History already sealed.");
            ArgumentNullException.ThrowIfNull(value);
            if (!secret)
            {
                entries.Add(new(value, null, null, 0));
                return;
            }
            if (cipher is null)
            {
                Span<byte> key = stackalloc byte[32];
                try { RandomNumberGenerator.Fill(key); cipher = new AesGcm(key, 16); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            ulong ordinal = nonceOrdinal = checked(nonceOrdinal + 1);
            Span<byte> nonce = stackalloc byte[12];
            nonce.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], ordinal);
            Span<byte> associated = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(associated, (ulong)entries.Count);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(value);
            try
            {
                byte[] encrypted = new byte[plain.Length], tag = new byte[16];
                cipher.Encrypt(nonce, plain, encrypted, tag, associated);
                entries.Add(new(default!, encrypted, tag, ordinal));
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    internal static PortableProtectedSequence<T> Copy(IEnumerable<T> source, Func<T, bool> isSecret)
    {
        var result = new PortableProtectedSequence<T>();
        try
        {
            foreach (var value in source) result.Add(value, isSecret(value));
            result.Seal();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal void Seal()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            sealedSequence = true;
        }
    }

    public T this[int index]
    {
        get
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var e = entries[index];
                if (e.Ciphertext is null) return e.Clear;
                Span<byte> nonce = stackalloc byte[12];
                nonce.Clear();
                BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], e.Nonce);
                Span<byte> associated = stackalloc byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(associated, (ulong)index);
                byte[] plain = new byte[e.Ciphertext!.Length];
                try
                {
                    cipher!.Decrypt(nonce, e.Ciphertext, e.Tag!, plain, associated);
                    var decoded = JsonSerializer.Deserialize<T>(plain);
                    return decoded is null ? throw new CryptographicException("Invalid protected history entry.") : decoded;
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cipher?.Dispose();
            cipher = null;
            entries.Clear();
        }
    }
}
