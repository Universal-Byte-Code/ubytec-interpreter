using System.Collections.Immutable;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableOpcodeRelocationTests
{
    private const string Registry = """{"authority":"test","registryVersion":1,"extensionGroups":{}}""";
    private static string Manifest(string name) => $$"""
        {"registryAuthority":"test","registryVersion":1,"authority":"vendor","namespace":"{{name}}",
         "version":"1","binding":"relocatable","groups":[{"escapeDepth":1,"group":16,
         "opcodes":[{"mnemonic":"ADD","opcode":1}]}]}
        """;

    private static ExtensionOpcodeLink Before() => ExtensionOpcodeLinker.Link(Registry, [Manifest("z")]);
    private static ExtensionOpcodeLink After() => ExtensionOpcodeLinker.Link(Registry,
        Enumerable.Range(0, 15).Select(i => Manifest($"a{i:D2}")).Append(Manifest("z")));

    [Fact]
    public void GrowingPrefixRebuildsFunctionAndInstructionRangesWithoutTouchingOperands()
    {
        var before = Before();
        var after = After();
        var id = before.Resolve("z", "ADD").Effective;
        Assert.Equal(new byte[] { 0xFF, 0xF0, 1 }, id.Encode());
        IReadOnlyList<RelocatableInstruction>[] functions =
        [
            [new FixedRelocatableInstruction(new PortablePushInstruction([0xFF, 0xF0, 1])),
             new EffectiveRelocatableInstruction(id, [0xFF, 0xF0, 1]),
             new FixedRelocatableInstruction(new PortableReturnInstruction(null))],
            [new FixedRelocatableInstruction(new PortableReturnInstruction(null))]
        ];
        var result = PortableOpcodeRelocator.Relocate(functions, after, before);
        Assert.Equal(new byte[] { 0x11, 3, 0xFF, 0xF0, 1, 0xFF, 0xFF, 0xF0, 1, 0xFF, 0xF0, 1, 9, 0, 9, 0 }, result.Code.ToArray());
        Assert.Equal(new RelocatedInstructionSite(0, 1, 5, 6, 5, 7), result.Translate(0, 5));
        Assert.Equal(new RelocatedInstructionSite(0, 2, 11, 2, 12, 2), result.Translate(0, 11));
        Assert.Equal(new RelocatedFunctionRange(1, 13, 2, 14, 2), result.Functions[1]);
        Assert.Throws<InvalidDataException>(() => result.Translate(0, 6));
        Assert.Throws<InvalidDataException>(() => result.Translate(0, 13));
    }

    [Fact]
    public void LocalReferencesAndPreviousEffectiveReferencesConverge()
    {
        var before = Before();
        var after = After();
        var entry = before.Resolve("z", "ADD");
        var local = PortableOpcodeRelocator.Relocate(
            [[new LocalRelocatableInstruction(entry.Package, entry.Local, [7])]], after);
        var linked = PortableOpcodeRelocator.Relocate(
            [[new EffectiveRelocatableInstruction(entry.Effective, [7])]], after, before);
        Assert.Equal(local.Code.ToArray(), linked.Code.ToArray());
        var shrunk = PortableOpcodeRelocator.Relocate(
            [[new EffectiveRelocatableInstruction(after.Resolve("z", "ADD").Effective, [7])]], before, after);
        Assert.Equal(new byte[] { 0xFF, 0xF0, 1, 7 }, shrunk.Code.ToArray());
        Assert.Equal(5u, shrunk.Sites[0].PreviousLength);
        Assert.Equal(4u, shrunk.Sites[0].Length);
    }

    [Fact]
    public void AbsoluteAddressesCannotSilentlyChangeIdentity()
    {
        var before = Before();
        var entry = before.Resolve("z", "ADD");
        IReadOnlyList<RelocatableInstruction>[] functions =
            [[new EffectiveRelocatableInstruction(entry.Effective, [], Absolute: true)]];
        Assert.Throws<InvalidDataException>(() => PortableOpcodeRelocator.Relocate(functions, After(), before));
        Assert.Equal(entry.Effective.Encode(), PortableOpcodeRelocator.Relocate(functions, before, before).Code.ToArray());
        Assert.Throws<InvalidDataException>(() => PortableOpcodeRelocator.Relocate(functions, before));
    }

    [Fact]
    public void ManifestSubstitutionAndRegistryChangesAreRejected()
    {
        var before = Before();
        var entry = before.Resolve("z", "ADD");
        IReadOnlyList<RelocatableInstruction>[] functions = [[new EffectiveRelocatableInstruction(entry.Effective, [])]];
        var changed = ExtensionOpcodeLinker.Link(Registry, [Manifest("z") + "\n"]);
        Assert.Throws<InvalidDataException>(() => PortableOpcodeRelocator.Relocate(functions, changed, before));
        var registryChanged = ExtensionOpcodeLinker.Link(Registry + "\n", [Manifest("z")]);
        Assert.Throws<InvalidDataException>(() => PortableOpcodeRelocator.Relocate(functions, registryChanged, before));
    }

    [Fact]
    public void RejectsMixedCoordinatesAndUnframedOperands()
    {
        var before = Before();
        var entry = before.Resolve("z", "ADD");
        Assert.Throws<InvalidDataException>(() => PortableOpcodeRelocator.Relocate(
            [[new LocalRelocatableInstruction(entry.Package, entry.Local, []),
              new EffectiveRelocatableInstruction(entry.Effective, [])]], before, before));
        Assert.Throws<InvalidDataException>(() => PortableOpcodeRelocator.Relocate(
            [[new LocalRelocatableInstruction(entry.Package, entry.Local, default)]], before));
        Assert.Throws<InvalidDataException>(() => PortableOpcodeRelocator.Relocate(
            [[new FixedRelocatableInstruction(new PortableOperandFreeInstruction(0xFF))]], before));
    }
}
