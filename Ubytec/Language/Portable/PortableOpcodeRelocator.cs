using System.Collections.Immutable;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;

namespace Ubytec.Language.Portable;

/// <summary>Structured, already framed input to the symbolic code linker.
/// This is not an admitted executable instruction model.</summary>
public abstract record RelocatableInstruction;

/// <summary>Existing typed fixed-ISA instruction; retains canonical encoding.</summary>
public sealed record FixedRelocatableInstruction(PortableInstruction Instruction) : RelocatableInstruction;

/// <summary>Package-local identity and already framed operand bytes.</summary>
public sealed record LocalRelocatableInstruction(ExtensionPackageKey Package, OpcodeId Local,
    ImmutableArray<byte> Operands) : RelocatableInstruction;

/// <summary>Effective address from an explicitly supplied previous link context.
/// Absolute addresses may not change their meaning or wire address.</summary>
public sealed record EffectiveRelocatableInstruction(OpcodeId Effective,
    ImmutableArray<byte> Operands, bool Absolute = false) : RelocatableInstruction;

/// <summary>Offsets refer to the input structured layout and the new layout, not verified occurrences.</summary>
[CLSCompliant(false)]
public readonly record struct RelocatedInstructionSite(uint FunctionIndex, uint Ordinal,
    uint PreviousOffset, uint PreviousLength, uint Offset, uint Length);

/// <summary>Contiguous function range in the newly assembled code section.</summary>
[CLSCompliant(false)]
public readonly record struct RelocatedFunctionRange(uint FunctionIndex, uint PreviousCodeOffset,
    uint PreviousCodeLength, uint CodeOffset, uint CodeLength);

/// <summary>Unverified code layout and mapping for rebuilding dependent metadata.</summary>
[CLSCompliant(false)]
public sealed record RelocatedCode(ImmutableArray<byte> Code,
    ImmutableArray<RelocatedFunctionRange> Functions, ImmutableArray<RelocatedInstructionSite> Sites)
{
    /// <summary>Translate an input instruction start, never an operand or exclusive end.</summary>
    public RelocatedInstructionSite Translate(uint functionIndex, uint previousOffset)
    {
        foreach (var site in Sites)
            if (site.FunctionIndex == functionIndex && site.PreviousOffset == previousOffset) return site;
        throw new InvalidDataException("Relocation target is not an instruction boundary.");
    }
}

/// <summary>Reassemble structured code with resolved recursive opcode prefixes.
/// No byte-pattern scanning, guest execution or operand semantics validation.</summary>
[CLSCompliant(false)]
public static class PortableOpcodeRelocator
{
    /// <summary>Rebuild function ranges and instruction offsets. If effective references occur,
    /// previousLink is required and must use the same exact registry snapshot.
    /// Local input offsets are conceptual local encodings; effective input offsets refer
    /// to the previous linked encoding. A function cannot mix these two coordinate systems.</summary>
    public static RelocatedCode Relocate(
        IReadOnlyList<IReadOnlyList<RelocatableInstruction>> functions,
        ExtensionOpcodeLink targetLink, ExtensionOpcodeLink? previousLink = null)
    {
        ArgumentNullException.ThrowIfNull(functions);
        ArgumentNullException.ThrowIfNull(targetLink);
        if (previousLink is not null &&
            (previousLink.RegistryAuthority != targetLink.RegistryAuthority ||
             previousLink.RegistryVersion != targetLink.RegistryVersion ||
             previousLink.RegistryDigest != targetLink.RegistryDigest))
            throw new InvalidDataException("Relinking across different registry snapshots is unsupported.");

        var targetPackages = targetLink.Packages.ToDictionary(x => x.Key);
        var previousPackages = previousLink?.Packages.ToDictionary(x => x.Key);
        using var code = new MemoryStream();
        var ranges = ImmutableArray.CreateBuilder<RelocatedFunctionRange>();
        var sites = ImmutableArray.CreateBuilder<RelocatedInstructionSite>();
        uint previousCodeOffset = 0;
        for (int f = 0; f < functions.Count; f++)
        {
            var function = functions[f];
            if (function.Count == 0) throw new InvalidDataException("Empty input function.");
            if (function.Any(x => x is LocalRelocatableInstruction) &&
                function.Any(x => x is EffectiveRelocatableInstruction))
                throw new InvalidDataException("Mixed local and previous-effective coordinates in a function.");

            uint functionOffset = checked((uint)code.Length);
            uint oldOffset = 0;
            for (int i = 0; i < function.Count; i++)
            {
                uint offset = checked((uint)code.Length - functionOffset);
                uint oldLength;
                switch (function[i])
                {
                    case FixedRelocatableInstruction fixedInstruction:
                    {
                        if (fixedInstruction.Instruction is PortableOperandFreeInstruction operandFree &&
                            !PortableCoreWireContract.IsOperandFree(operandFree.OpCode))
                            throw new InvalidDataException("Invalid operand-free fixed opcode.");
                        byte[] bytes = PortableBinaryCodec.EncodeInstructions([fixedInstruction.Instruction]);
                        Append(code, bytes);
                        oldLength = checked((uint)bytes.Length);
                        break;
                    }
                    case LocalRelocatableInstruction local:
                    {
                        var destination = targetLink.ResolveLocal(local.Package, local.Local);
                        oldLength = EncodedLength(local.Local, local.Operands);
                        WriteExtension(code, destination.Effective, local.Operands);
                        break;
                    }
                    case EffectiveRelocatableInstruction effective:
                    {
                        if (previousLink is null)
                            throw new InvalidDataException("Effective reference requires its previous link context.");
                        var source = previousLink.ResolveEffective(effective.Effective);
                        if (!targetPackages.TryGetValue(source.Package, out var targetPackage) ||
                            !previousPackages!.TryGetValue(source.Package, out var previousPackage) ||
                            targetPackage != previousPackage)
                            throw new InvalidDataException("Package manifest identity changed during relocation.");
                        var destination = targetLink.ResolveLocal(source.Package, source.Local);
                        if (effective.Absolute && destination.Effective != effective.Effective)
                            throw new InvalidDataException("Absolute opcode address cannot be relocated.");
                        oldLength = EncodedLength(effective.Effective, effective.Operands);
                        WriteExtension(code, destination.Effective, effective.Operands);
                        break;
                    }
                    default:
                        throw new InvalidDataException("Unknown structured relocation input.");
                }

                uint length = checked((uint)code.Length - functionOffset - offset);
                sites.Add(new((uint)f, (uint)i, oldOffset, oldLength, offset, length));
                oldOffset = checked(oldOffset + oldLength);
            }
            ranges.Add(new((uint)f, previousCodeOffset, oldOffset, functionOffset,
                checked((uint)code.Length - functionOffset)));
            previousCodeOffset = checked(previousCodeOffset + oldOffset);
        }
        return new(ImmutableArray.CreateRange(code.ToArray()), ranges.ToImmutable(), sites.ToImmutable());
    }

    private static uint EncodedLength(OpcodeId id, ImmutableArray<byte> operands)
    {
        if (id.IsCore || operands.IsDefault)
            throw new InvalidDataException("Extension identity and explicitly framed operands required.");
        return checked((uint)id.EscapeDepth + 2u + (uint)operands.Length);
    }

    private static void WriteExtension(MemoryStream code, OpcodeId id, ImmutableArray<byte> operands)
    {
        _ = EncodedLength(id, operands);
        Append(code, id.Encode());
        Append(code, operands.AsSpan());
    }

    private static void Append(MemoryStream code, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > PortableModuleFormat.MaxModuleBytes - code.Length)
            throw new InvalidDataException("Relocated code exceeds implementation size limit.");
        code.Write(bytes);
    }
}
