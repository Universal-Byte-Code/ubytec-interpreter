namespace Ubytec.Language.Portable;

/// <summary>Value or ordered frame effect represented in a linear scalar region.</summary>
public enum PortableScalarValueKind
{
    /// <summary>Immediate cell, retaining its exact wire bytes.</summary>
    Constant,
    /// <summary>Ordered read of a named frame binding.</summary>
    FrameRead,
    /// <summary>Ordered write of a named frame binding.</summary>
    FrameWrite,
    /// <summary>Unary or binary scalar cell operation.</summary>
    Scalar
}

/// <summary>One instruction in a verified linear region. Result IDs are single assignment,
/// but ordered effects must not be discarded or reordered by this analysis.</summary>
public sealed record PortableScalarValueNode(
    int InstructionIndex, byte Opcode, PortableScalarValueKind Kind,
    IReadOnlyList<int> Inputs, int? Result, int? BindingIndex,
    IReadOnlyList<byte> Immediate);

/// <summary>Relative stack window, bottom to top. Untouched stack prefixes are implicit.
/// Live-in IDs are local to the region; no cross-edge equivalence is asserted.</summary>
public sealed record PortableScalarValueRegion(
    int FunctionIndex, int StartInstruction, int InstructionCount,
    IReadOnlyList<int> LiveIns, IReadOnlyList<int> LiveOuts,
    IReadOnlyList<PortableScalarValueNode> Nodes);

/// <summary>
/// First-stage Native-OPT-02 value IR for verified UBCM. This is a conservative
/// analysis only, not a whole-function SSA or a lowering permission. Control,
/// raw memory, calls, unknown instructions and unsupported stack operations
/// terminate regions. It preserves frame effects in instruction order; alias,
/// type, trap and liveness proofs are required before transformations.
/// </summary>
public static class PortableScalarValueGraph
{
    /// <summary>Analyze an immutable snapshot of verified indexed module bytes.
    /// No source objects or caller-supplied decoded instruction identities are trusted.</summary>
    public static IReadOnlyList<PortableScalarValueRegion> Analyze(ReadOnlySpan<byte> bytes)
    {
        byte[] snapshot = bytes.ToArray();
        PortableBinaryVerifier.Verify(snapshot);
        var executable = PortableBinaryCodec.Decode(snapshot).Executable
            ?? throw new NotSupportedException("Scalar value analysis requires indexed UBCM.");
        var regions = new List<PortableScalarValueRegion>();
        for (int functionIndex = 0; functionIndex < executable.Functions.Count; functionIndex++)
            regions.AddRange(AnalyzeFunction(executable.Functions[functionIndex], functionIndex));
        return regions.AsReadOnly();
    }

    internal static IReadOnlyList<PortableScalarValueRegion> AnalyzeFunction(
        PortableExecutableFunction function, int functionIndex)
    {
        var regions = new List<PortableScalarValueRegion>();
        var code = function.Instructions;
        RegionBuilder? region = null;
        for (int index = 0; index < code.Count; index++)
        {
            if (!TryDescribe(code[index], out var kind, out int arity,
                out bool produces, out int? binding, out byte[] immediate))
            {
                if (region is not null) regions.Add(region.Finish());
                region = null;
                continue;
            }

            region ??= new RegionBuilder(functionIndex, index);
            region.Append(index, code[index].OpCode, kind, arity, produces, binding, immediate);
        }
        if (region is not null) regions.Add(region.Finish());
        return regions.AsReadOnly();
    }

    private static bool TryDescribe(PortableInstruction instruction,
        out PortableScalarValueKind kind, out int arity, out bool produces,
        out int? binding, out byte[] immediate)
    {
        kind = PortableScalarValueKind.Scalar;
        arity = 0;
        produces = true;
        binding = null;
        immediate = [];
        switch (instruction)
        {
            case PortablePushInstruction push:
                kind = PortableScalarValueKind.Constant;
                immediate = push.Immediate.ToArray();
                return true;
            case PortableMemoryInstruction { Mode: PortableMemoryAccessMode.Binding,
                BindingIndex: uint index } memory:
                binding = checked((int)index);
                if (memory.MemoryOpCode == 0x50)
                {
                    kind = PortableScalarValueKind.FrameRead;
                    return true;
                }
                if (memory.MemoryOpCode == 0x51)
                {
                    kind = PortableScalarValueKind.FrameWrite;
                    arity = 1;
                    produces = false;
                    return true;
                }
                return false;
            case PortableOperandFreeInstruction scalar:
                // Wire registry: only the verifier's scalar-cell arithmetic,
                // bitwise and comparison stack-effect families. No control.
                // Division/trap ordering is retained; no motion is authorized.
                if (scalar.OpCode is >= 0x20 and <= 0x24 or 0x29 or 0x2A
                    or >= 0x30 and <= 0x32 or >= 0x34 and <= 0x36
                    or >= 0x40 and <= 0x49)
                {
                    arity = 2;
                    return true;
                }
                if (scalar.OpCode is >= 0x25 and <= 0x28 or 0x33)
                {
                    arity = 1;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private sealed class RegionBuilder(int function, int start)
    {
        private readonly List<int> stack = [];
        // Live-ins are discovered top first; reverse once at finalization.
        private readonly List<int> liveIns = [];
        private readonly List<PortableScalarValueNode> nodes = [];
        private int nextValue;

        private int Pop()
        {
            if (stack.Count == 0)
            {
                int input = nextValue++;
                liveIns.Add(input);
                return input;
            }
            int result = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return result;
        }

        internal void Append(int index, byte opcode, PortableScalarValueKind kind,
            int arity, bool produces, int? binding, byte[] immediate)
        {
            var inputs = new int[arity];
            // Preserve operand order, particularly SUB/DIV/comparisons.
            for (int i = arity - 1; i >= 0; i--) inputs[i] = Pop();
            int? result = produces ? nextValue++ : null;
            if (result is int value) stack.Add(value);
            nodes.Add(new(index, opcode, kind, Array.AsReadOnly(inputs), result,
                binding, Array.AsReadOnly(immediate)));
        }

        internal PortableScalarValueRegion Finish()
        {
            liveIns.Reverse();
            return new(function, start, nodes.Count, liveIns.AsReadOnly(),
                stack.AsReadOnly(), nodes.AsReadOnly());
        }
    }
}
