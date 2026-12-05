using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Host-selected module identity and its complete verified fixed-ISA UBCM image.</summary>
public sealed record PortableLinkInput(string Module, byte[] Image);

/// <summary>Old index to new index mappings; each import remains an independent authority slot.</summary>
[CLSCompliant(false)]
public sealed record PortableModuleIndexMap(string Module, string SourceDigest,
    IReadOnlyList<uint> Strings, IReadOnlyList<uint> Types, IReadOnlyList<uint> Functions,
    IReadOnlyList<uint> Imports, IReadOnlyList<uint> Constants);

/// <summary>Candidate indexed projection only; not a verified merged semantic AST or admitted executable.</summary>
[CLSCompliant(false)]
public sealed record PortableModuleLinkResult(PortableExecutableModule Executable,
    IReadOnlyList<PortableModuleIndexMap> Maps);

/// <summary>Deterministic fixed-ISA table linker. No authority resolution or execution admission.</summary>
[CLSCompliant(false)]
public static class PortableModuleLinker
{
    private sealed record Input(string Name, string Digest, PortableExecutableModule Code);
    private sealed record ImportRow(int Module, int Index, PortableExecutableImport Value, byte[] Key);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed class Bytes : IComparer<byte[]>
    {
        public static readonly Bytes Instance = new();
        public int Compare(byte[]? a, byte[]? b) => a.AsSpan().SequenceCompareTo(b.AsSpan());
    }

    /// <summary>Rebase verified library images into a common index space. Imports are deliberately
    /// not lowered to direct calls: the mediated calling ABI and authority are different.</summary>
    public static PortableModuleLinkResult Link(IEnumerable<PortableLinkInput> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        var inputs = modules.Select(Read).OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
        if (inputs.Length == 0 || inputs.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != inputs.Length)
            throw new InvalidDataException("Link requires distinct, nonempty module identities.");
        var profile = inputs[0].Code.Contexts.Profile;
        if (inputs.Any(x => x.Code.Contexts.Profile != profile))
            throw new InvalidDataException("Cannot merge differing execution profiles.");
        // Custom names do not carry a portable nominal identity in v0.
        if (inputs.Any(x => x.Code.Types.Any(t => t.Primitive == PrimitiveType.CustomType)))
            throw new NotSupportedException("Nominal custom type identity needs an explicit linking contract.");

        var strings = inputs.SelectMany(x => x.Code.Strings.Concat(
                x.Code.Exports.Select(e => ExportName(x.Name, x.Code.Strings[(int)e.SymbolStringIndex]))))
            .Distinct(StringComparer.Ordinal).OrderBy(Utf8.GetBytes, Bytes.Instance).ToArray();
        var stringIndices = strings.Select((value, i) => (value, index: (uint)i))
            .ToDictionary(x => x.value, x => x.index, StringComparer.Ordinal);
        var stringMaps = inputs.Select(x => x.Code.Strings.Select(s => stringIndices[s]).ToArray()).ToArray();

        var types = inputs.SelectMany(x => x.Code.Types).Distinct()
            .OrderBy(TypeKey, Bytes.Instance).ToArray();
        var typeIndices = types.Select((value, i) => (value, index: (uint)i))
            .ToDictionary(x => x.value, x => x.index);
        var typeMaps = inputs.Select(x => x.Code.Types.Select(t => typeIndices[t]).ToArray()).ToArray();

        var constants = inputs.SelectMany(x => x.Code.Constants)
            .GroupBy(Convert.ToHexString, StringComparer.Ordinal).Select(g => g.First().ToArray())
            .OrderBy(x => x.Length).ThenBy(x => x, Bytes.Instance).ToArray();
        var constantIndices = constants.Select((value, i) => (key: Convert.ToHexString(value), index: (uint)i))
            .ToDictionary(x => x.key, x => x.index, StringComparer.Ordinal);
        var constantMaps = inputs.Select(x => x.Code.Constants.Select(v => constantIndices[Convert.ToHexString(v)]).ToArray()).ToArray();

        var functionMaps = new uint[inputs.Length][];
        uint next = 0;
        for (int m = 0; m < inputs.Length; m++)
        {
            functionMaps[m] = new uint[inputs[m].Code.Functions.Count];
            for (int f = 0; f < functionMaps[m].Length; f++) functionMaps[m][f] = checked(next++);
        }

        var importMaps = inputs.Select(x => new uint[x.Code.Imports.Count]).ToArray();
        var imports = new List<ImportRow>();
        for (int m = 0; m < inputs.Length; m++)
        {
            uint[] sm = stringMaps[m], tm = typeMaps[m];
            for (int i = 0; i < inputs[m].Code.Imports.Count; i++)
            {
                var old = inputs[m].Code.Imports[i];
                var value = old with {
                    ModuleStringIndex = sm[(int)old.ModuleStringIndex],
                    SymbolStringIndex = sm[(int)old.SymbolStringIndex],
                    ReturnTypeIndex = tm[(int)old.ReturnTypeIndex],
                    Arguments = RebaseBoundary(old.Arguments, tm)
                };
                imports.Add(new(m, i, value, ImportKey(value)));
            }
        }
        var sortedImports = imports.OrderBy(x => x.Key, Bytes.Instance)
            .ThenBy(x => x.Module).ThenBy(x => x.Index).ToArray();
        for (int i = 0; i < sortedImports.Length; i++)
            importMaps[sortedImports[i].Module][sortedImports[i].Index] = (uint)i;

        var functions = new List<PortableExecutableFunction>();
        var parents = new List<uint>();
        var banks = new List<IReadOnlyList<PortableCallableSignature>>();
        var exports = new List<PortableExecutableExport>();
        for (int m = 0; m < inputs.Length; m++)
        {
            var input = inputs[m];
            uint[] fm = functionMaps[m], tm = typeMaps[m], im = importMaps[m];
            foreach (var f in input.Code.Functions)
                functions.Add(f with {
                    ReturnTypeIndex = tm[(int)f.ReturnTypeIndex],
                    ArgumentTypeIndices = Map(f.ArgumentTypeIndices, tm),
                    LocalTypeIndices = Map(f.LocalTypeIndices, tm),
                    Instructions = f.Instructions.Select(i => RebaseInstruction(i, tm, fm, im)).ToArray()
                });
            foreach (uint parent in input.Code.Contexts.ParentFunctionIndices)
                parents.Add(parent == PortableContextTable.NoIndex ? parent : fm[(int)parent]);
            if (input.Code.CallableSlots is { } slots)
                foreach (var bank in slots.Banks)
                    banks.Add(bank.Select(s => new PortableCallableSignature(tm[(int)s.ReturnTypeIndex],
                        Map(s.ArgumentTypeIndices, tm))).ToArray());
            foreach (var e in input.Code.Exports)
                exports.Add(e with {
                    SymbolStringIndex = stringIndices[ExportName(input.Name, input.Code.Strings[(int)e.SymbolStringIndex])],
                    FunctionIndex = fm[(int)e.FunctionIndex],
                    ReturnTypeIndex = tm[(int)e.ReturnTypeIndex],
                    Arguments = RebaseBoundary(e.Arguments, tm)
                });
        }
        var executable = new PortableExecutableModule(strings, types, functions.ToArray(),
            sortedImports.Select(x => x.Value).ToArray(), exports.OrderBy(x => x.SymbolStringIndex).ToArray(),
            constants, new PortableContextTable(profile, parents),
            profile == PortableExecutionProfile.CallableLocal ? new PortableCallableTable(banks) : null)
        { HasExtensionBindings = inputs.Any(x => x.Code.HasExtensionBindings) };
        var maps = inputs.Select((x, m) => new PortableModuleIndexMap(x.Name, x.Digest,
            Array.AsReadOnly(stringMaps[m]), Array.AsReadOnly(typeMaps[m]), Array.AsReadOnly(functionMaps[m]),
            Array.AsReadOnly(importMaps[m]), Array.AsReadOnly(constantMaps[m]))).ToArray();
        return new(executable, Array.AsReadOnly(maps));
    }

    private static Input Read(PortableLinkInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Module) || input.Module.Contains("::", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid module link identity.");
        byte[] image = input.Image.ToArray();
        PortableBinaryVerifier.Verify(image);
        var decoded = PortableBinaryCodec.Decode(image);
        if (decoded.Executable is null)
            throw new InvalidDataException("Module link requires indexed code.");
        if (decoded.ContainerSections.Any(s => s.Kind != (ushort)PortableModuleSectionKind.SemanticAst))
            throw new NotSupportedException("Module link accepts libraries without separate manifests or optional metadata.");
        return new(input.Module, Convert.ToHexString(SHA256.HashData(image)), decoded.Executable);
    }

    private static string ExportName(string module, string symbol)
    {
        if (symbol.Contains("::", StringComparison.Ordinal))
            throw new NotSupportedException("Already qualified exports need an explicit namespace merge policy.");
        return module + "::" + symbol;
    }

    private static uint[] Map(IReadOnlyList<uint> values, uint[] map) =>
        values.Select(x => map[(int)x]).ToArray();

    private static PortableBoundaryDescriptor[] RebaseBoundary(IReadOnlyList<PortableBoundaryDescriptor> values, uint[] types) =>
        values.Select(x => x with { TypeIndex = types[(int)x.TypeIndex] }).ToArray();

    private static PortableInstruction RebaseInstruction(PortableInstruction instruction, uint[] types,
        uint[] functions, uint[] imports) => instruction switch
    {
        PortableReturnInstruction x => x with { TypeIndex = x.TypeIndex is uint t ? types[(int)t] : null },
        PortableBlockInstruction x => x with { ResultTypeIndex = x.ResultTypeIndex is uint t ? types[(int)t] : null },
        PortableContractBlockInstruction x => x with { InputTypeIndices = Map(x.InputTypeIndices, types),
            ResultTypeIndex = types[(int)x.ResultTypeIndex] },
        PortableCallInstruction { TargetKind: PortableCallTargetKind.LocalFunction } x =>
            x with { TargetIndex = functions[(int)x.TargetIndex] },
        PortableCallInstruction { TargetKind: PortableCallTargetKind.Import } x =>
            x with { TargetIndex = imports[(int)x.TargetIndex] },
        PortableFunctionAddressInstruction x => x with { FunctionIndex = functions[(int)x.FunctionIndex] },
        PortableCallableInstruction { Operation: 0 } x =>
            x with { Second = functions[(int)x.Second!.Value] },
        PortableCallableInstruction { Operation: 1 or 2 or 3 } => instruction,
        PortablePushInstruction x => x with { Immediate = x.Immediate.ToArray() },
        PortableOperandFreeInstruction or PortableVariableInstruction or PortableStackIndexInstruction or
        PortableCallIndirectInstruction or PortableExtendedStackInstruction or PortableControlTransferInstruction or
        PortableBranchInstruction or PortableMemoryInstruction => instruction,
        _ => throw new NotSupportedException("Unknown typed relocation contract.")
    };

    private static byte[] TypeKey(PortableExecutableType type)
    {
        byte[] key = new byte[25];
        key[0] = (byte)type.Primitive;
        BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(1), unchecked((uint)type.Modifiers));
        BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(5), type.FixedArraySize);
        BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(13), type.NameStringIndex ?? uint.MaxValue);
        return key;
    }

    private static byte[] ImportKey(PortableExecutableImport import)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(import.ModuleStringIndex);
        writer.Write(import.SymbolStringIndex);
        writer.Write(import.ReturnTypeIndex);
        writer.Write((uint)import.Arguments.Count);
        foreach (var a in import.Arguments)
        {
            writer.Write((byte)a.PassingMode);
            writer.Write(a.TypeIndex);
        }
        writer.Flush();
        return stream.ToArray();
    }
}
