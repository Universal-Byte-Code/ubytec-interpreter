namespace Ubytec.Language.Operations;

/// <summary>A lexical region is a static template, not a dynamic scope identity.
/// The transition describes exactly one retirement or admission. A loop
/// back-edge may invalidate a retained lexical region even when both paths
/// are identical. Callers must publish each transition before changing state.</summary>
internal enum RuntimeScopeChange { None, Leave, Enter }

internal readonly record struct RuntimeScopeStep(RuntimeScopeChange Change, int Region);

internal static class RuntimeScopePath
{
    internal static int CommonDepth(IReadOnlyList<int> current, IReadOnlyList<int> target)
    {
        int common = 0;
        while (common < current.Count && common < target.Count && current[common] == target[common])
            common++;
        return common;
    }

    internal static int RetainedDepth(IReadOnlyList<int> current, IReadOnlyList<int> target, int? reenter = null)
    {
        int common = CommonDepth(current, target);
        if (reenter is int region)
            for (int i = 0; i < common; i++)
                if (current[i] == region) return i;
        return common;
    }

    internal static RuntimeScopeStep Next(IReadOnlyList<int> current, IReadOnlyList<int> target)
    {
        int common = CommonDepth(current, target);
        if (current.Count > common) return new(RuntimeScopeChange.Leave, current[^1]);
        if (target.Count > common) return new(RuntimeScopeChange.Enter, target[common]);
        return default;
    }

    internal static RuntimeScopeStep[] Plan(IReadOnlyList<int> current, IReadOnlyList<int> target, int? reenter = null)
    {
        int retained = RetainedDepth(current, target, reenter);
        var steps = new List<RuntimeScopeStep>();
        for (int i = current.Count - 1; i >= retained; i--)
            steps.Add(new(RuntimeScopeChange.Leave, current[i]));
        for (int i = retained; i < target.Count; i++)
            steps.Add(new(RuntimeScopeChange.Enter, target[i]));
        return steps.ToArray();
    }
}
