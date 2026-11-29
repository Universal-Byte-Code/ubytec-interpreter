using System.Buffers.Binary;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableCodeObjectTests
{
    private const string Registry = """{"authority":"test","registryVersion":1,"extensionGroups":{}}""";
    private static string Manifest(string name) => $$"""
        {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"{{name}}",
         "version":"1","binding":"relocatable","groups":[{"escapeDepth":1,"group":16,
         "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
        """;
    private static ExtensionOpcodeLink Source() => ExtensionOpcodeLinker.Link(Registry, [Manifest("z")]);
    private static ExtensionOpcodeLink Target() => ExtensionOpcodeLinker.Link(Registry,
        Enumerable.Range(0, 15).Select(i => Manifest($"a{i:D2}")).Append(Manifest("z")));

    [Fact]
    public void ObjectRoundTripsAndLinksWithoutSourceText()
    {
        var source = Source();
        var entry = source.Resolve("z", "ADD");
        IReadOnlyList<RelocatableInstruction>[] functions =
        [
            [new FixedRelocatableInstruction(new PortablePushInstruction([0xFF, 0xF0, 1])),
             new LocalRelocatableInstruction(entry.Package, entry.Local, [0xFF, 1]),
             new FixedRelocatableInstruction(new PortableReturnInstruction(null))],
            [new EffectiveRelocatableInstruction(entry.Effective, [7])]
        ];
        byte[] bytes = PortableCodeObject.Encode(functions, source);
        Assert.Equal(bytes, PortableCodeObject.Encode(PortableCodeObject.Decode(bytes, source), source));
        var layout = PortableCodeObject.Link(bytes, source, Target());
        Assert.Equal(new byte[] { 0x11, 3, 0xFF, 0xF0, 1, 0xFF, 0xFF, 0xF0, 1, 0xFF, 1, 9, 0,
            0xFF, 0xFF, 0xF0, 1, 7 }, layout.Code.ToArray());
        Assert.Equal(13u, layout.Functions[1].CodeOffset);
        Assert.Throws<InvalidDataException>(() => PortableModuleFormat.Verify(bytes));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(bytes));
    }

    [Fact]
    public void ExactSourceContextAndPackageManifestAreRequired()
    {
        var source = Source();
        var entry = source.Resolve("z", "ADD");
        byte[] bytes = PortableCodeObject.Encode(
            [[new LocalRelocatableInstruction(entry.Package, entry.Local, [])]], source);
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Decode(bytes, Target()));
        var changed = ExtensionOpcodeLinker.Link(Registry, [Manifest("z") + "\n"]);
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Link(bytes, source, changed));
        byte[] absolute = PortableCodeObject.Encode(
            [[new EffectiveRelocatableInstruction(entry.Effective, [], Absolute: true)]], source);
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Link(absolute, source, Target()));
    }

    [Fact]
    public void RejectsTruncationTrailingBytesAndForgedCounts()
    {
        var source = Source();
        byte[] bytes = PortableCodeObject.Encode(
            [[new FixedRelocatableInstruction(new PortableReturnInstruction(null))]], source);
        for (int length = 0; length < bytes.Length; length++)
            Assert.Throws<InvalidDataException>(() => PortableCodeObject.Decode(bytes.AsSpan(0, length), source));
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Decode(bytes.Concat(new byte[] { 0 }).ToArray(), source));
        byte[] changed = bytes.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(40), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Decode(changed, source));
        changed = bytes.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(44), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Decode(changed, source));
        changed = bytes.ToArray();
        changed[48] = 255;
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Decode(changed, source));
    }

    [Fact]
    public void FixedRecordCannotHideMultipleInstructionsOrUnassignedOpcode()
    {
        var source = Source();
        byte[] bytes = PortableCodeObject.Encode(
            [[new FixedRelocatableInstruction(new PortableReturnInstruction(null))]], source);
        bytes[^2] = 1; // NOP; trailing TRAP is a second instruction.
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Decode(bytes, source));
        Assert.Throws<InvalidDataException>(() => PortableCodeObject.Encode(
            [[new FixedRelocatableInstruction(new PortableOperandFreeInstruction(0xFE))]], source));
    }
}
