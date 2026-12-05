using System.Text;
using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Canonical symbolic extension link bindings (critical section 0x001A).
/// Verification compares against host-selected manifests, not artifact-selected providers.</summary>
public static class PortableExtensionBindings
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Lazy<ExtensionOpcodeLink> BuiltIn = new(ExtensionOpcodeLinker.BuiltInLink);
    private static readonly Lazy<byte[]> BuiltInPayload = new(() => Encode(BuiltIn.Value));

    /// <summary>Return a new byte array for the exact bundled fixed ISA binding.</summary>
    public static byte[] EncodeBuiltIn() => BuiltInPayload.Value.ToArray();

    /// <summary>Serialize an already linked symbolic context; this does not admit executable code.</summary>
    public static byte[] Encode(ExtensionOpcodeLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.Packages.Count == 0) throw new InvalidDataException("Empty extension binding section.");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true);
        writer.Write(0u);
        WriteString(writer, link.RegistryAuthority);
        writer.Write(checked((uint)link.RegistryVersion));
        writer.Write(Convert.FromHexString(link.RegistryDigest));
        writer.Write(checked((uint)link.Packages.Count));
        var entriesByPackage = link.Entries.ToLookup(x => x.Package);
        foreach (var package in link.Packages)
        {
            WriteString(writer, package.Key.Authority);
            WriteString(writer, package.Key.Namespace);
            WriteString(writer, package.Key.Version);
            writer.Write(Convert.FromHexString(package.ManifestDigest));
            writer.Write(package.Canonical ? (byte)0 : (byte)1);
            var groups = entriesByPackage[package.Key].GroupBy(x => (x.Local.EscapeDepth, x.Local.ExtensionGroup)).ToArray();
            writer.Write(checked((uint)groups.Length));
            foreach (var group in groups)
            {
                var first = group.First();
                writer.Write(checked((uint)group.Key.EscapeDepth));
                writer.Write(group.Key.ExtensionGroup);
                writer.Write(checked((uint)first.Effective.EscapeDepth));
                writer.Write(first.Effective.ExtensionGroup);
                writer.Write(checked((uint)group.Count()));
                foreach (var operation in group)
                {
                    writer.Write(operation.Local.ExtendedOpCode);
                    WriteString(writer, operation.Mnemonic);
                }
            }
        }
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Check an untrusted payload against an independently selected symbolic link.
    /// Exact reconstruction rejects inconsistent assignments, framing and ordering without
    /// allocating using untrusted table counts. No executable admission is implied.</summary>
    public static void Verify(ReadOnlySpan<byte> payload, ExtensionOpcodeLink trustedLink)
    {
        if (!payload.SequenceEqual(Encode(trustedLink)))
            throw new InvalidDataException("Extension bindings do not match the trusted link context.");
    }

    /// <summary>The current executable profile only admits the bundled canonical binding.</summary>
    internal static void VerifyBuiltIn(ReadOnlySpan<byte> payload)
    {
        if (!payload.SequenceEqual(BuiltInPayload.Value))
            throw new InvalidDataException("Unsupported or inconsistent executable extension bindings.");
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = StrictUtf8.GetBytes(value);
        writer.Write(checked((uint)bytes.Length));
        writer.Write(bytes);
    }
}
