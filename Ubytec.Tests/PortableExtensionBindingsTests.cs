using System.Buffers.Binary;
using System.Security.Cryptography;
using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableExtensionBindingsTests
{
    private const string Source = """
        module (name:"extension-bindings", version:"0.1", author:"Ubytec")
        {
            func Main() -> t_int64
            {
                push 42;
                return;
            }
        }
        """;

    private static byte[] Image(bool bindings = true, bool indexed = true)
    {
        var compilation = SourceCompiler.CompileSemantic(Source, processImage: false);
        return PortableModuleFormat.Encode(compilation.Module, includeIndexedExecutable: indexed,
            portableContracts: compilation.PortableContracts, includeExtensionBindings: bindings);
    }

    [Fact]
    public void FixedBindingsRoundTripAndEnterExecutableIdentity()
    {
        byte[] image = Image();
        var section = PortableModuleFormat.Decode(image).GetRequiredSection(PortableModuleSectionKind.IndexedExtensionBindings);
        Assert.Equal(PortableModuleSectionFlags.Critical, section.Flags);
        Assert.Equal(PortableExtensionBindings.EncodeBuiltIn(), section.Payload.ToArray());
        var decoded = PortableBinaryCodec.Decode(image);
        Assert.True(decoded.Executable!.HasExtensionBindings);
        Assert.Equal(image, PortableBinaryCodec.Encode(decoded));
        var original = PortableBinaryVerifier.IdentifyInstruction(Image(false), 0, 0);
        var linked = PortableBinaryVerifier.IdentifyInstruction(image, 0, 0);
        Assert.NotEqual(original.ExecutableDigest, linked.ExecutableDigest);
        using var preimage = new MemoryStream();
        preimage.Write("UBYTEC-EXEC-ID-V2\0"u8);
        preimage.Write(image.AsSpan(4, 4));
        var selected = new List<byte[]>();
        int cursor = 12;
        while (cursor < image.Length)
        {
            ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(cursor));
            int length = checked(12 + (int)BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(cursor + 4)));
            if (kind is 2 or 3 or (>= 16 and <= 26)) selected.Add(image.AsSpan(cursor, length).ToArray());
            cursor += length;
        }
        using var writer = new BinaryWriter(preimage);
        writer.Write((uint)selected.Count);
        foreach (var bytes in selected) writer.Write(bytes);
        writer.Flush();
        Assert.Equal(Convert.ToHexString(SHA256.HashData(preimage.ToArray())), linked.ExecutableDigest);
    }

    [Fact]
    public void CannotForgeBindingsOrMarkThemOptional()
    {
        byte[] changed = Image();
        changed[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => PortableModuleFormat.Verify(changed));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(changed));

        byte[] optional = Image();
        int offset = optional.Length - PortableExtensionBindings.EncodeBuiltIn().Length - 12;
        optional[offset + 2] = 0;
        Assert.Throws<InvalidDataException>(() => PortableModuleFormat.Verify(optional));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(optional));
    }

    [Fact]
    public void BindingSectionRequiresIndexedCode()
    {
        Assert.Throws<InvalidDataException>(() => Image(true, false));
        byte[] ast = Image(false, false);
        byte[] linked = Image();
        int start = linked.Length - PortableExtensionBindings.EncodeBuiltIn().Length - 12;
        byte[] invalid = ast.Concat(linked.Skip(start)).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(8), 2);
        Assert.Throws<InvalidDataException>(() => PortableModuleFormat.Verify(invalid));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(invalid));
    }

    [Fact]
    public void SymbolicRelocatableTablesAreDeterministicButNotExecutable()
    {
        const string registry = """{"authority":"test","registryVersion":1,"extensionGroups":{}}""";
        static string Manifest(string name) => $$"""
            {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"{{name}}",
             "version":"1","binding":"relocatable","groups":[{"escapeDepth":1,"group":16,
             "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
            """;
        var link = ExtensionOpcodeLinker.Link(registry, [Manifest("b"), Manifest("a")]);
        byte[] payload = PortableExtensionBindings.Encode(link);
        var reversed = ExtensionOpcodeLinker.Link(registry, [Manifest("a"), Manifest("b")]);
        Assert.Equal(payload, PortableExtensionBindings.Encode(reversed));
        PortableExtensionBindings.Verify(payload, reversed);
        var changed = ExtensionOpcodeLinker.Link(registry, [Manifest("a") + "\n", Manifest("b")]);
        Assert.Throws<InvalidDataException>(() => PortableExtensionBindings.Verify(payload, changed));
        var module = PortableBinaryCodec.Decode(Image(false));
        var sections = module.ContainerSections.Append(new PortableModuleSection(0x001A,
            PortableModuleSectionFlags.Critical, payload)).ToArray();
        Assert.Throws<InvalidDataException>(() => PortableBinaryCodec.Encode(module with { ContainerSections = sections }));
        // Also reject at the independent raw verifier, without relying on typed codec admission.
        byte[] original = Image(false);
        byte[] invalid = new byte[original.Length + 12 + payload.Length];
        original.CopyTo(invalid, 0);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(invalid.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(8), count + 1);
        BinaryPrimitives.WriteUInt16LittleEndian(invalid.AsSpan(original.Length), 0x001A);
        BinaryPrimitives.WriteUInt16LittleEndian(invalid.AsSpan(original.Length + 2), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(invalid.AsSpan(original.Length + 4), (ulong)payload.Length);
        payload.CopyTo(invalid, original.Length + 12);
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(invalid));
        Assert.Throws<InvalidDataException>(() => PortableModuleFormat.Verify(invalid));
    }
}
