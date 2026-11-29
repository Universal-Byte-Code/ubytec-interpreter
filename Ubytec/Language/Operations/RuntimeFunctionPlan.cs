namespace Ubytec.Language.Operations;

/// <summary>Representation-independent admitted instruction and function plan.
/// Payloads carry frontend-specific operands and provenance, not another
/// implementation of lexical binding ownership or core operations.</summary>
internal sealed record RuntimeInstructionSite<TPayload>(CoreInstruction? Operation, TPayload Payload);

internal sealed record RuntimeFunctionPlan<TPayload, TBinding, TResult>(
    uint FunctionIndex, RuntimeInstructionSite<TPayload>[] Instructions,
    TBinding[] Bindings, int ArgumentCount, TResult Result, RuntimeLexicalPlan Lexical);

internal sealed class RuntimeLexicalPlan(int[][] regions, int[] declarations, int[] targets, int?[] reentries)
{
    internal readonly int[][] Regions = regions;
    internal readonly int[] DeclarationSites = declarations;
    internal readonly int[] Targets = targets;
    internal readonly int?[] Reentries = reentries;

    internal IReadOnlyList<int> Owner(int binding) =>
        DeclarationSites[binding] < 0 ? new[] { -1 } : Regions[DeclarationSites[binding]];

    internal bool IsVisible(int binding, int pc)
    {
        var owner = Owner(binding);
        return DeclarationSites[binding] < pc &&
            RuntimeScopePath.CommonDepth(owner, Regions[pc]) == owner.Count;
    }

    internal RuntimeScopeStep[] Transfer(int from, int to) =>
        RuntimeScopePath.Plan(Regions[from], to == Regions.Length ? Array.Empty<int>() : Regions[to],
            to == Targets[from] ? Reentries[from] : null);
}
