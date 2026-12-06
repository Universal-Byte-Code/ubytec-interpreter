using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Operations;

/// <summary>Resolve a lexical source label once, before execution or encoding.
/// Source labels are not portable target ordinals. Both are projections of the
/// same enclosing control path. A branch label denotes its owning SWITCH.</summary>
internal static class RuntimeControlTarget
{
    // Internal control classification, not a wire opcode.
    internal const byte ContractBlock = 0xFE;

    internal static bool Eligible(byte kind, bool continuing) =>
        kind is LOOP.OP or WHILE.OP || (!continuing && kind is SWITCH.OP or ContractBlock);

    internal static int Resolve(IReadOnlyList<(byte Kind, int? Label)> controls, int? label, bool continuing)
    {
        for (int i = controls.Count - 1; i >= 0; i--)
        {
            var (kind, declaredLabel) = controls[i];
            if (!(Eligible(kind, continuing) || !continuing && kind == BRANCH.OP) ||
                label.HasValue && label != declaredLabel) continue;
            if (kind != BRANCH.OP) return i;
            if (i == 0 || controls[i - 1].Kind != SWITCH.OP)
                throw new InvalidDataException("BRANCH has no owning SWITCH.");
            return i - 1;
        }
        throw new InvalidDataException("Control transfer has no enclosing target.");
    }

    internal static uint Ordinal(IReadOnlyList<(byte Kind, int? Label)> controls, int? label, bool continuing)
    {
        int target = Resolve(controls, label, continuing);
        uint ordinal = 0;
        for (int i = controls.Count - 1; i > target; i--)
            if (Eligible(controls[i].Kind, continuing)) ordinal++;
        return ordinal;
    }
}
