using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Xunit;

namespace Ubytec.Tests;

public class ExtensionOpcodeLinkTests
{
    private const string Registry = """
    {"authority":"test","registryVersion":1,"extensionGroups":{
      "1:0xF0":{"status":"reserved"},
      "1:0x10":{"status":"assigned","authority":"vendor","package":"fixed","packageVersion":"1",
        "opcodes":{"0x01":{"name":"ADD","status":"assigned"}}}
    }}
    """;

    private static string Manifest(string name, string binding = "relocatable", int depth = 1, int group = 16) =>
        $$"""
        {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"{{name}}",
         "version":"1","binding":"{{binding}}","groups":[{"escapeDepth":{{depth}},"group":{{group}},
         "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
        """;

    [Fact]
    public void HomonymousLocalAddressesRelocateDeterministically()
    {
        var a = Manifest("physics");
        var b = Manifest("graphics");
        var fixedPackage = Manifest("fixed", "canonical");
        var link = ExtensionOpcodeLinker.Link(Registry, [a, b, fixedPackage]);
        var reversed = ExtensionOpcodeLinker.Link(Registry, [fixedPackage, b, a]);
        Assert.Equal(link.Entries.ToArray(), reversed.Entries.ToArray());
        var graphics = link.Resolve("graphics", "add");
        var physics = link.Resolve("physics", "ADD");
        Assert.Equal(graphics.Local, physics.Local);
        Assert.Equal(new byte[] { 0xFF, 0xF1, 1 }, graphics.Effective.Encode());
        Assert.Equal(new byte[] { 0xFF, 0xF2, 1 }, physics.Effective.Encode());
        Assert.Equal(new byte[] { 0xFF, 0x10, 1 }, link.Resolve("fixed", "ADD").Effective.Encode());
        Assert.Equal(physics, link.ResolveLocal(physics.Package, physics.Local));
        Assert.Equal(graphics, link.ResolveEffective(graphics.Effective));
        Assert.Equal(physics, link.ResolveVisible("ADD", ["physics"]));
        Assert.Throws<InvalidOperationException>(() => link.ResolveVisible("ADD", ["physics", "graphics"]));
        Assert.Throws<KeyNotFoundException>(() => link.Resolve("missing", "ADD"));
    }

    [Fact]
    public void AllocationCrossesEscapeDepthWithoutReusingGroup()
    {
        var packages = Enumerable.Range(0, 16).Select(i => Manifest($"p{i:D2}"));
        var link = ExtensionOpcodeLinker.Link(Registry, packages);
        Assert.Equal(16, link.Entries.Select(x => x.Effective).Distinct().Count());
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xF0, 1 }, link.Resolve("p14", "ADD").Effective.Encode());
    }

    [Fact]
    public void APackageCanOwnMultipleLocalGroups()
    {
        var manifest = Manifest("multi").Replace(
            """{"mnemonic":"ADD","opcode":1}]}]}""",
            """{"mnemonic":"ADD","opcode":1}]},{"escapeDepth":2,"group":16,"opcodes":[{"mnemonic":"SUB","opcode":1}]}]}""");
        var link = ExtensionOpcodeLinker.Link(Registry, [manifest]);
        Assert.Equal(2, link.Entries.Count);
        Assert.Equal(2, link.Resolve("multi", "SUB").Local.EscapeDepth);
        Assert.NotEqual(link.Resolve("multi", "ADD").Effective, link.Resolve("multi", "SUB").Effective);
    }

    [Fact]
    public void NoManifestCanClaimForeignCanonicalAllocation()
    {
        Assert.Throws<InvalidOperationException>(() => ExtensionOpcodeLinker.Link(Registry, [Manifest("impostor", "canonical")]));
        Assert.Throws<InvalidOperationException>(() => ExtensionOpcodeLinker.Link(Registry, [Manifest("fixed", "canonical", 1, 32)]));
        Assert.Throws<InvalidOperationException>(() => ExtensionOpcodeLinker.Link(Registry, [Manifest("same"), Manifest("same")]));
    }

    [Fact]
    public void RejectsDuplicatePropertiesAndReservedEscapeByte()
    {
        var duplicate = Manifest("test").Replace("\"version\":\"1\"", "\"version\":\"1\",\"version\":\"2\"");
        Assert.Throws<FormatException>(() => ExtensionOpcodeLinker.Link(Registry, [duplicate]));
        Assert.Throws<FormatException>(() => ExtensionOpcodeLinker.Link(Registry, [Manifest("test", group: 255)]));
    }

    [Fact]
    public void ExhaustionIsExplicit()
    {
        var packages = Enumerable.Range(0, ExtendedOpcodeFactory.MAX_SUPPORTED_ESCAPE_DEPTH * 15)
            .Select(i => Manifest($"p{i:D3}"));
        Assert.Throws<NotSupportedException>(() => ExtensionOpcodeLinker.Link(Registry, packages));
    }

    [Fact]
    public void BuiltInSourceBindingComesFromCanonicalManifest()
    {
        var link = ExtensionOpcodeLinker.BuiltInLink();
        foreach (var entry in link.Entries)
        {
            Assert.Equal(entry.Local, entry.Effective);
            Assert.True(OpcodeFactory.TryResolveMnemonic(entry.Package.Namespace, entry.Mnemonic, out var id));
            Assert.Equal(entry.Effective, id);
        }
    }
}
