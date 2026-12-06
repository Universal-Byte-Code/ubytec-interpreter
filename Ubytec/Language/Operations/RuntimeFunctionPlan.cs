using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations;

/// <summary>Representation-independent admitted instruction and function plan.
/// Payloads carry frontend-specific operands and provenance, not another
/// implementation of lexical binding ownership or core operations.</summary>
internal sealed record RuntimeInstructionSite<TPayload>(CoreInstruction? Operation, TPayload Payload,
    RuntimeSelection? Selection = null, RuntimeBlockContract? EnterContract = null,
    RuntimeBlockContract? ExitContract = null);

/// <summary>A scalar block boundary independent of its source or wire encoding.
/// Null inputs denote a result-only block, not an explicit zero-input contract.</summary>
internal sealed record RuntimeBlockContract(IReadOnlyList<PrimitiveType>? Inputs, PrimitiveType Result, bool Checked);

/// <summary>Ordered case table with one fallback. Selectors are evaluated
/// before this pure lookup; repeated values retain first-match semantics.</summary>
internal sealed record RuntimeSelection(int Fallback, IReadOnlyList<(ulong Cell, int Target)> Cases)
{
    internal int Resolve(ulong cell)
    {
        foreach (var candidate in Cases)
            if (candidate.Cell == cell) return candidate.Target;
        return Fallback;
    }

    internal IEnumerable<int> Targets => Cases.Select(candidate => candidate.Target).Append(Fallback).Distinct();
}

internal sealed record RuntimeFunctionPlan<TPayload, TBinding, TResult>(
    uint FunctionIndex, IReadOnlyList<RuntimeInstructionSite<TPayload>> Instructions,
    IReadOnlyList<TBinding> Bindings, int ArgumentCount, TResult Result, RuntimeLexicalPlan Lexical);

internal sealed class RuntimeLexicalPlan(IReadOnlyList<IReadOnlyList<int>> regions,
    IReadOnlyList<int> declarations, IReadOnlyList<int> targets, IReadOnlyList<int?> reentries)
{
    internal readonly IReadOnlyList<IReadOnlyList<int>> Regions = regions;
    internal readonly IReadOnlyList<int> DeclarationSites = declarations;
    internal readonly IReadOnlyList<int> Targets = targets;
    internal readonly IReadOnlyList<int?> Reentries = reentries;

    internal IReadOnlyList<int> Owner(int binding) =>
        DeclarationSites[binding] < 0 ? new[] { -1 } : Regions[DeclarationSites[binding]];

    internal bool IsVisible(int binding, int pc)
    {
        var owner = Owner(binding);
        return DeclarationSites[binding] < pc &&
            RuntimeScopePath.CommonDepth(owner, Regions[pc]) == owner.Count;
    }

    internal RuntimeScopeStep[] Transfer(int from, int to) =>
        RuntimeScopePath.Plan(Regions[from], to == Regions.Count ? Array.Empty<int>() : Regions[to],
            to == Targets[from] ? Reentries[from] : null);
}
