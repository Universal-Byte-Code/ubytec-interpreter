using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

// Candidate normalized lowering metadata, not a serialized or executable
// profile. Root is -1; every nested region is identified by its entry PC.
// Iteration regions retire/reenter on edges returning to their entry.
internal sealed record PortableTypedLexicalLayout(
    IReadOnlyList<IReadOnlyList<int>> Paths,
    IReadOnlyList<int> BindingOwners,
    IReadOnlyList<int> IterationRegions);

internal sealed class PortableTypedLexicalTopology
{
    private const int Root = -1;
    private const int MaxDepth = 128;
    private static readonly int[] RootPath = [Root];
    private readonly int[][]? paths;
    private readonly int[]? owners;
    private readonly HashSet<int> iterations = [];
    internal bool HasNestedRegions => paths is not null;

    internal PortableTypedLexicalTopology(PortableTypedFunction function)
    {
        if (function.Lexical is not { } lexical)
        {
            if (function.Code.Any(i => i.Block is not null || i.CompleteBlock is not null))
                throw new InvalidDataException("BLOCK contract requires lexical topology.");
            return;
        }
        if (lexical.Paths.Count != function.Code.Count ||
            lexical.BindingOwners.Count != function.Bindings.Count ||
            lexical.IterationRegions.Count > function.Code.Count)
            throw new InvalidDataException("Invalid typed lexical extent.");

        paths = new int[lexical.Paths.Count][];
        owners = lexical.BindingOwners.ToArray();
        var last = new Dictionary<int, int>();
        int budget = PortableTypedFlow.MaxEvidenceCells;
        for (int pc = 0; pc < paths.Length; pc++)
        {
            var source = lexical.Paths[pc];
            if (source.Count is < 1 or > MaxDepth || source[0] != Root || source.Count > budget)
                throw new InvalidDataException("Invalid typed lexical path.");
            budget -= source.Count;
            var path = paths[pc] = source.ToArray();
            for (int depth = 1; depth < path.Length; depth++)
            {
                int region = path[depth];
                // Each region has one contiguous extent, fixed ancestry,
                // and exactly one canonical entry instruction.
                if (region <= path[depth - 1] || region > pc || region == 0)
                    throw new InvalidDataException("Invalid typed lexical region identity.");
                if (region == pc)
                {
                    if (depth != path.Length - 1 || !last.TryAdd(region, pc))
                        throw new InvalidDataException("Invalid typed lexical entry.");
                }
                else
                {
                    if (!last.TryGetValue(region, out int previous) || previous != pc - 1 ||
                        paths[region].Length != depth + 1 ||
                        !paths[region].SequenceEqual(path.Take(depth + 1)))
                        throw new InvalidDataException("Discontinuous or inconsistent typed lexical region.");
                    last[region] = pc;
                }
            }
        }
        if (paths[0].Length != 1)
            throw new InvalidDataException("Typed function must enter its activation root.");
        for (int i = 0; i < owners.Length; i++)
            if (owners[i] != Root && (i < function.ArgumentCount || !last.ContainsKey(owners[i])))
                throw new InvalidDataException("Invalid typed binding owner.");
        foreach (int region in lexical.IterationRegions)
            if (!last.ContainsKey(region) || !iterations.Add(region))
                throw new InvalidDataException("Invalid typed iteration region.");

        var blocks = new Dictionary<int, int>();
        for (int pc = 0; pc < function.Code.Count; pc++)
            if (function.Code[pc].Block is not null)
            {
                int region = pc + 1;
                if (region >= paths.Length || !last.TryGetValue(region, out int end) ||
                    !paths[region].SequenceEqual(paths[pc].Append(region)) ||
                    iterations.Contains(region))
                    throw new InvalidDataException("BLOCK header must admit its canonical lexical body.");
                blocks.Add(region, end + 1);
            }

        void ValidateEdge(int from, int to)
        {
            int retained = RetainedDepth(from, to);
            var before = Path(from);
            var after = Path(to);
            for (int i = retained; i < after.Count; i++)
                if (blocks.ContainsKey(after[i]) && from != after[i] - 1)
                    throw new InvalidDataException("Control transfer bypasses BLOCK input contract.");
            for (int i = retained; i < before.Count; i++)
                if (blocks.TryGetValue(before[i], out int end) && to == end &&
                    function.Code[from].CompleteBlock != before[i] - 1)
                    throw new InvalidDataException("Control transfer bypasses BLOCK result contract.");
        }

        // Validate entry edges even in unreachable code. Only the normal
        // canonical entry may admit a new region; arbitrary jumps into its
        // middle would bypass initialization and individuation.
        for (int pc = 0; pc < function.Code.Count; pc++)
        {
            var ins = function.Code[pc];
            if (ins.CompleteBlock is int header &&
                (header < 0 || header >= pc || !blocks.TryGetValue(header + 1, out int end) ||
                 !Path(pc).Contains(header + 1) || end != ins.Argument || end >= paths.Length))
                throw new InvalidDataException("Invalid BLOCK completion destination.");
            if (ins.Operation is PortableTypedOperation.BranchFalse or PortableTypedOperation.Jump)
                ValidateEdge(pc, ins.Argument);
            if (ins.Operation == PortableTypedOperation.Select)
                foreach (int target in ins.Selection!.Targets) ValidateEdge(pc, target);
            if (ins.Operation is not (PortableTypedOperation.Jump or PortableTypedOperation.Return or PortableTypedOperation.Trap or PortableTypedOperation.Select) &&
                pc + 1 < paths.Length)
                ValidateEdge(pc, pc + 1);
            if (ins.Operation is PortableTypedOperation.Designate or PortableTypedOperation.Initialize &&
                !IsActive(pc, ins.Argument))
                throw new InvalidDataException("Typed binding used outside its lexical region.");
        }
    }

    internal IReadOnlyList<int> Path(int pc) => paths is null ? RootPath : paths[pc];
    internal int Owner(int binding) => owners is null ? Root : owners[binding];
    internal bool IsActive(int pc, int binding) => Path(pc).Contains(Owner(binding));

    internal int? Reentry(int from, int target) =>
        target <= from && iterations.Contains(target) && Path(from).Contains(target) ? target : null;

    private int RetainedDepth(int from, int target)
    {
        var current = Path(from);
        var next = Path(target);
        int? reenter = Reentry(from, target);
        int retained = RuntimeScopePath.RetainedDepth(current, next, reenter);
        for (int i = retained; i < next.Count; i++)
            if (next[i] != target)
                throw new InvalidDataException("Control transfer bypasses typed lexical entry.");
        return retained;
    }

    internal HashSet<int> RetiredRegions(int from, int target)
    {
        int retained = RetainedDepth(from, target);
        return Path(from).Skip(retained).ToHashSet();
    }
}
