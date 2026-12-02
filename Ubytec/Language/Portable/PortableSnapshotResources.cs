using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ubytec.Language.Portable;

/// <summary>Owned binary resource rows. Explicitly named, typed fields retain
/// the historical ordered diagnostic shape; no reflection or text encoding
/// is used by capture, structural replay or receipt hashing. Secret rows
/// are authenticated under an independent key, and decrypted bytes erased.
/// This internal schema is not the persistent journal ABI.</summary>
internal sealed class PortableSnapshotResources : IReadOnlyList<string>, IDisposable
{
    internal readonly record struct Field(string Name, object? Value);
    internal sealed record ResourceRow(Field[] Fields);
    internal readonly record struct HexValue(byte[] Bytes);
    internal static ResourceRow Row(params Field[] fields) => new(fields);
    internal static HexValue Hex(ReadOnlySpan<byte> bytes) => new(bytes.ToArray());

    internal static Field F(string name, object? value) => new(name, value switch
    {
        ResourceRow[] or ulong[] => value,
        IEnumerable<ResourceRow> rows => rows.ToArray(),
        IEnumerable<ulong> numbers => numbers.ToArray(),
        PortableTypedInstructionSite site => Row(
            F("Activation", Row(F("InstanceOrdinal", site.Activation.InstanceOrdinal),
                F("ActivationOrdinal", site.Activation.ActivationOrdinal),
                F("FunctionIndex", site.Activation.FunctionIndex),
                F("ArtifactDigest", site.Activation.ArtifactDigest))),
            F("InstructionOrdinal", site.InstructionOrdinal), F("Opcode", site.Opcode)),
        _ => value
    });

    private enum Tag : uint { Null, Bool, Unsigned, Signed, Text, Guid, Object, Array, Hex }
    private readonly PortableProtectedSequence<byte[]> rows = new();
    private readonly List<bool> secrets = new();

    internal void Add(ResourceRow row, bool secret)
    {
        var counter = new PortableEventBinaryCodec.Writer(null);
        WriteRow(counter, row);
        byte[] bytes = new byte[counter.Position];
        bool retained = false;
        try
        {
            var writer = new PortableEventBinaryCodec.Writer(bytes);
            WriteRow(writer, row);
            if (writer.Position != bytes.Length) throw new InvalidDataException("Resource row extent changed.");
            rows.Add(bytes, secret);
            secrets.Add(secret);
            retained = !secret;
        }
        finally { if (!retained) CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void WriteRow(PortableEventBinaryCodec.Writer w, ResourceRow row)
    {
        w.I32(row.Fields.Length);
        foreach (var field in row.Fields)
        {
            w.String(field.Name);
            WriteValue(w, field.Value);
        }
    }

    private static void WriteValue(PortableEventBinaryCodec.Writer w, object? value)
    {
        switch (value)
        {
            case null: w.U32((uint)Tag.Null); break;
            case bool flag: w.U32((uint)Tag.Bool); w.Bool(flag); break;
            case ulong number: w.U32((uint)Tag.Unsigned); w.U64(number); break;
            case uint number: w.U32((uint)Tag.Unsigned); w.U64(number); break;
            case ushort number: w.U32((uint)Tag.Unsigned); w.U64(number); break;
            case byte number: w.U32((uint)Tag.Unsigned); w.U64(number); break;
            case long number: w.U32((uint)Tag.Signed); w.U64(unchecked((ulong)number)); break;
            case int number: w.U32((uint)Tag.Signed); w.U64(unchecked((ulong)number)); break;
            case System.Enum number: w.U32((uint)Tag.Signed); w.U64(unchecked((ulong)Convert.ToInt64(number))); break;
            case string text: w.U32((uint)Tag.Text); w.String(text); break;
            case Guid id: w.U32((uint)Tag.Guid); w.Guid(id); break;
            case ResourceRow row: w.U32((uint)Tag.Object); WriteRow(w, row); break;
            case ResourceRow[] objects:
                w.U32((uint)Tag.Array); w.I32(objects.Length);
                foreach (var item in objects) WriteValue(w, item);
                break;
            case ulong[] numbers:
                w.U32((uint)Tag.Array); w.I32(numbers.Length);
                foreach (var item in numbers) { w.U32((uint)Tag.Unsigned); w.U64(item); }
                break;
            case HexValue hex: w.U32((uint)Tag.Hex); w.Bytes(hex.Bytes); break;
            default: throw new NotSupportedException("Unsupported resource snapshot field.");
        }
    }

    internal void Seal() => rows.Seal();
    public int Count => rows.Count;

    private static int CountFields(PortableEventBinaryCodec.Reader r)
    {
        int count = r.I32();
        if (count < 0 || count > r.Remaining / 4) throw new InvalidDataException("Resource row extent.");
        return count;
    }

    private static void ProjectRow(Utf8JsonWriter json, PortableEventBinaryCodec.Reader r)
    {
        json.WriteStartObject();
        int count = CountFields(r);
        for (int i = 0; i < count; ++i)
        {
            json.WritePropertyName(r.String() ?? throw new InvalidDataException("Null resource field name."));
            ProjectValue(json, r);
        }
        json.WriteEndObject();
    }

    private static void ProjectValue(Utf8JsonWriter json, PortableEventBinaryCodec.Reader r)
    {
        switch ((Tag)r.U32())
        {
            case Tag.Null: json.WriteNullValue(); break;
            case Tag.Bool: json.WriteBooleanValue(r.Bool()); break;
            case Tag.Unsigned: json.WriteNumberValue(r.U64()); break;
            case Tag.Signed: json.WriteNumberValue(unchecked((long)r.U64())); break;
            case Tag.Text: json.WriteStringValue(r.String()); break;
            case Tag.Guid: json.WriteStringValue(r.Guid()); break;
            case Tag.Object: ProjectRow(json, r); break;
            case Tag.Array:
                json.WriteStartArray();
                int count = CountFields(r);
                for (int i = 0; i < count; ++i) ProjectValue(json, r);
                json.WriteEndArray();
                break;
            case Tag.Hex: json.WriteStringValue(Convert.ToHexString(r.Bytes())); break;
            default: throw new InvalidDataException("Unknown resource field tag.");
        }
    }

    public string this[int index]
    {
        get
        {
            byte[] bytes = rows[index];
            try
            {
                using var buffer = new MemoryStream();
                try
                {
                    using (var json = new Utf8JsonWriter(buffer))
                    {
                        var reader = new PortableEventBinaryCodec.Reader(bytes);
                        ProjectRow(json, reader);
                        if (reader.Remaining != 0) throw new InvalidDataException("Trailing resource row bytes.");
                    }
                    return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
                }
                finally { if (secrets[index]) CryptographicOperations.ZeroMemory(buffer.GetBuffer()); }
            }
            finally { if (secrets[index]) CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    internal static bool ReplayEquals(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count) return false;
        if (left is not PortableSnapshotResources a || right is not PortableSnapshotResources b)
            return left.SequenceEqual(right, StringComparer.Ordinal);
        for (int i = 0; i < a.Count; ++i)
        {
            byte[] x = a.rows[i];
            try
            {
                byte[] y = b.rows[i];
                try
                {
                    if (a.secrets[i] != b.secrets[i] || !x.AsSpan().SequenceEqual(y)) return false;
                }
                finally { if (b.secrets[i]) CryptographicOperations.ZeroMemory(y); }
            }
            finally { if (a.secrets[i]) CryptographicOperations.ZeroMemory(x); }
        }
        return true;
    }

    internal void WriteCommitment(PortableEventBinaryCodec.Writer writer)
    {
        writer.I32(Count);
        for (int i = 0; i < Count; ++i)
        {
            byte[] bytes = rows[i];
            try { writer.Bool(secrets[i]); writer.Bytes(bytes); }
            finally { if (secrets[i]) CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public IEnumerator<string> GetEnumerator()
    {
        for (int i = 0; i < Count; ++i) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() => rows.Dispose();
}
