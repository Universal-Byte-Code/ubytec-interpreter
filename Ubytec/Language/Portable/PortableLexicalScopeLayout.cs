using static Ubytec.Language.Operations.CoreOperations;

namespace Ubytec.Language.Portable;

/// <summary>Static lexical topology of verified structured wire code.
/// Native lowering and temporal execution share this analysis; it does not
/// allocate runtime identities or prescribe a scheduling policy.</summary>
internal sealed class PortableLexicalScopeLayout
{
    internal int[][] Before { get; }
    internal int[][] After { get; }
    internal int?[] Reentries { get; }

    internal PortableLexicalScopeLayout(IReadOnlyList<PortableInstruction> code)
    {
        Before = new int[code.Count][];
        After = new int[code.Count][];
        Reentries = new int?[code.Count];
        var scopes = new Stack<(int Start, int Region)>();
        int[] Path() => [-1, .. scopes.Reverse().Select(scope => scope.Region)];

        for (int pc = 0; pc < code.Count; pc++)
        {
            Before[pc] = Path();
            var instruction = code[pc];
            switch (instruction.OpCode)
            {
                case IF.OP: case WHILE.OP: case LOOP.OP: case BLOCK.OP:
                case SWITCH.OP: case BRANCH.OP:
                    scopes.Push((pc, pc));
                    break;
                case ELSE.OP:
                case DEFAULT.OP when scopes.TryPeek(out var selection) && code[selection.Start].OpCode == SWITCH.OP:
                {
                    var scope = scopes.Pop();
                    scopes.Push((scope.Start, pc));
                    break;
                }
                case END.OP:
                {
                    var scope = scopes.Pop();
                    if (code[scope.Start].OpCode == LOOP.OP)
                        Reentries[pc] = scope.Region;
                    break;
                }
                case CONTINUE.OP:
                {
                    var transfer = (PortableControlTransferInstruction)instruction;
                    var owner = scopes.Where(scope => code[scope.Start].OpCode is LOOP.OP or WHILE.OP)
                        .ElementAt(checked((int)transfer.TargetOrdinal));
                    if (code[owner.Start].OpCode == LOOP.OP)
                        Reentries[pc] = owner.Region;
                    break;
                }
            }
            After[pc] = Path();
        }
        if (scopes.Count != 0)
            throw new InvalidDataException("Unclosed verified lexical scope.");
    }
}
