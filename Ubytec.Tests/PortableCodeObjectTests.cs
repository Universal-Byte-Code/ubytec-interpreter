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

    [Fact]
    public void FixedPartitionSpliceMatchesCanonicalReencodingAndRejectsBadFrames()
    {
        var link = Source();
        var source = Ubytec.Language.AST.SourceCompiler.Compile("""
            module (name:"resident-splice", version:"1", author:"Ubytec")
            {
                func A() -> t_int64 { push 1 return }
                func B() -> t_int64 { t_int64 x 42 load x return }
                func C() -> t_int64 { push 3 return }
            }
            """.Replace("push 1 return", "push 1\nreturn")
                .Replace("t_int64 x 42 load x return", "t_int64 x 42\nload x\nreturn")
                .Replace("push 3 return", "push 3\nreturn"), emitProcessEntryPoint: false);
        byte[] image = PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
        var decoded = PortableBinaryCodec.Decode(image);
        var executable = ConfidentialEntityLayout.Normalize(decoded.Executable!);
        byte[] expected = PortableBinaryCodec.Encode(decoded with { Executable = executable });
        for (uint slot = 0; slot < (uint)executable.Functions.Count; slot++)
        {
            var fn = executable.Functions[(int)slot];
            byte[] body = ConfidentialEntityLayout.Encode(fn, link);
            var stubs = executable.Functions.ToArray();
            stubs[(int)slot] = fn with { LocalTypeIndices = [], Instructions =
                [new PortableOperandFreeInstruction(Ubytec.Language.Operations.CoreOperations.TRAP.OP)] };
            byte[] directory = PortableBinaryCodec.Encode(decoded with { Executable = executable with { Functions = stubs } });
            Assert.Equal(expected, ConfidentialResidentImage.Rebuild(directory, slot, body, link, 1));
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                using var guarded = ConfidentialResidentImage.RebuildOwned(directory, slot, body, link, 1,
                    ConfidentialPlaintextMemory.Guarded);
                Assert.True(guarded.ReadOnlySpan.SequenceEqual(expected));
                Assert.Throws<InvalidOperationException>(() => { _ = guarded.Span.Length; });
                Assert.Throws<InvalidOperationException>(() => guarded.DetachManaged());
                var privateFunction = PortableBinaryCodec.DecodeVerifiedResidentFunction(guarded.ReadOnlySpan,
                    slot, stubs[(int)slot], redactLiterals: true);
                Assert.Equal(fn.LocalTypeIndices.ToArray(), privateFunction.LocalTypeIndices.ToArray());
                Assert.Equal(fn.Instructions.Select(x => x.OpCode), privateFunction.Instructions.Select(x => x.OpCode));
                Assert.All(privateFunction.Instructions.OfType<PortablePushInstruction>(), x => Assert.Empty(x.Immediate));
                Assert.All(privateFunction.Instructions.OfType<PortableVariableInstruction>(), x => Assert.Equal(0UL, x.InitialCell));
                guarded.Dispose();
                Assert.Throws<ObjectDisposedException>(() => { _ = guarded.ReadOnlySpan.Length; });
            }
            Assert.Throws<InvalidDataException>(() => ConfidentialResidentImage.Rebuild(directory, slot, body[..^1], link, 1));
            Assert.Throws<InvalidDataException>(() => ConfidentialResidentImage.Rebuild(directory, slot, body, Target(), 1));
        }
    }
}
