using Ubytec.Language.Portable;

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

    internal static RuntimeScopeStep Next(IReadOnlyList<int> current, IReadOnlyList<int> target, int? reenter = null)
    {
        int common = RetainedDepth(current, target, reenter);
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

/// <summary>One activation's live lexical frontier. Scope identity and region
/// are paired, never independently mutated by adapters. Planning is read-only;
/// only commit invokes the identity publisher and storage lifetime callbacks.</summary>
internal sealed class RuntimeScopeStack : IReadOnlyList<int>
{
    private readonly List<(int Region, PortableScopeInstanceId Identity)> live = [];
    internal int Count => live.Count;

    // The existing scope stack is its own read-only regional projection.
    // The common path algorithms index it synchronously; no snapshot array,
    // LINQ iterator or boxing is needed for a normal instruction turn.
    int IReadOnlyCollection<int>.Count => live.Count;
    int IReadOnlyList<int>.this[int index] => live[index].Region;
    IEnumerator<int> IEnumerable<int>.GetEnumerator()
    {
        foreach (var scope in live) yield return scope.Region;
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() =>
        ((IEnumerable<int>)this).GetEnumerator();

    internal RuntimeScopeStep Next(IReadOnlyList<int> target, int? reenter = null) =>
        RuntimeScopePath.Next(this, target, reenter);

    internal RuntimeScopeStep[] Plan(IReadOnlyList<int> target, int? reenter = null) =>
        RuntimeScopePath.Plan(this, target, reenter);

    internal void Commit(RuntimeScopeStep step, Func<int, PortableScopeInstanceId> admit,
        Action<int, PortableScopeInstanceId> retire, Action<int, PortableScopeInstanceId>? declared = null) =>
        Commit(step, (Admit: admit, Retire: retire, Declared: declared),
            static (state, region) => state.Admit(region),
            static (state, region, identity) => state.Retire(region, identity),
            static (state, region, identity) => state.Declared?.Invoke(region, identity));

    // The state is carried by value, not captured by per-transition delegates.
    internal void Commit<TState>(RuntimeScopeStep step, TState state,
        Func<TState, int, PortableScopeInstanceId> admit,
        Action<TState, int, PortableScopeInstanceId> retire,
        Action<TState, int, PortableScopeInstanceId> declared)
    {
        if (step.Change == RuntimeScopeChange.None) return;
        if (step.Change == RuntimeScopeChange.Leave)
        {
            if (live.Count == 0 || live[^1].Region != step.Region)
                throw new InvalidOperationException("Non-LIFO lexical retirement.");
            var scope = live[^1];
            retire(state, scope.Region, scope.Identity);
            live.RemoveAt(live.Count - 1);
            return;
        }
        if (step.Change != RuntimeScopeChange.Enter)
            throw new InvalidOperationException("Invalid lexical admission.");
        foreach (var scope in live)
            if (scope.Region == step.Region)
                throw new InvalidOperationException("Invalid lexical admission.");
        var identity = admit(state, step.Region);
        live.Add((step.Region, identity));
        declared(state, step.Region, identity);
    }
}
