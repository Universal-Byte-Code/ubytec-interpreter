using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Conservative lexical provenance admission for the normalized typed
/// instruction model. Local origins are templates valid only within the
/// current instance of their owning region. Loan origins are not permissions.
/// The executor must independently check dynamic identities and rights.
/// </summary>
[Flags]
internal enum PortableLoanAccess : byte { None = 0, Read = 1, Write = 2 }

// These are inferred requirements and possible return origins, never grants.
internal sealed record PortableLoanSummary(
    IReadOnlyList<PortableLoanAccess> Access, IReadOnlyList<int> ReturnArguments,
    IReadOnlyList<int>? DerivedReturnArguments = null)
{
    internal IReadOnlyList<int> DerivedReturns => DerivedReturnArguments ?? [];
}

internal static class PortableDesignationProvenance
{
    private enum Kind { Value, Local, Loan, Unproven, Medium }
    private readonly record struct Origin(Kind Kind, int Index = 0, bool Component = false, bool Confined = false);
    // Immutable, bounded may-origin sets. A union never confers permission.
    private sealed class OriginSet
    {
        internal const int Limit = 64;
        internal static readonly OriginSet Value = new(new Origin(Kind.Value));
        internal static readonly OriginSet Unproven = new(new Origin(Kind.Unproven));
        internal Origin[] Items { get; }
        internal OriginSet(Origin origin) => Items = [origin];
        private OriginSet(Origin[] items) => Items = items;
        internal bool HasComponent => Items.Any(x => x.Component);
        internal bool HasConfined => Items.Any(x => x.Confined);
        internal OriginSet Component(bool confined = false) => new(Items.Select(x =>
            x with { Component = true, Confined = x.Confined || confined }).Distinct().ToArray());
        internal bool IsValue => Items.Length == 1 && Items[0].Kind == Kind.Value;
        internal OriginSet Union(OriginSet other)
        {
            if (ReferenceEquals(this, other) || other.Items.All(x => Items.Contains(x))) return this;
            var items = Items.Concat(other.Items).Distinct().OrderBy(x => x.Kind).ThenBy(x => x.Index).ThenBy(x => x.Component).ThenBy(x => x.Confined).ToArray();
            if (items.Length > Limit) throw new InvalidDataException("Designation origin set limit.");
            return new(items);
        }
    }
    private sealed record State(OriginSet[] Stack, OriginSet?[] Bindings);

    // Check every function, including unused functions and recursive callees.
    // A designation return forwards an exact loan or a verified descendant
    // of an aggregate loan; neither creates authority in the caller.
    internal static void VerifyModule(IReadOnlyList<PortableTypedFunction> functions, int maxStack = 4096) =>
        _ = InferModule(functions, maxStack);

    // Memoization is local to one synchronous inference, never shared
    // between mutable producer inputs, decoded artifacts or authority domains.
    internal const int MaxFlowMemoCells = 16_384;

    internal static IReadOnlyList<PortableLoanSummary> InferModule(
        IReadOnlyList<PortableTypedFunction> functions, int maxStack = 4096,
        IReadOnlyDictionary<int, PortableLoanSummary>? importAssumptions = null,
        IReadOnlySet<(int Function, int Pc)>? confinedSelections = null,
        IReadOnlyList<PortableNominalLoanGrant>? confinedLoans = null,
        IReadOnlyList<PortableNominalReturnGrant>? confinedReturns = null,
        int flowMemoCells = MaxFlowMemoCells)
    {
        if (flowMemoCells is < 0 or > MaxFlowMemoCells)
            throw new ArgumentOutOfRangeException(nameof(flowMemoCells));
        if ((confinedSelections is { Count: > 0 } || confinedLoans is { Count: > 0 } ||
            confinedReturns is { Count: > 0 }) &&
            importAssumptions is { Count: > 0 })
            throw new InvalidDataException("Confined designation admission requires a closed call graph.");
        if (confinedSelections is not null)
            foreach (var (function, pc) in confinedSelections)
                if ((uint)function >= (uint)functions.Count || (uint)pc >= (uint)functions[function].Code.Count ||
                    functions[function].Code[pc].Operation is not (PortableTypedOperation.SelectElement or
                        PortableTypedOperation.SelectElementDynamic or PortableTypedOperation.SelectSubtree))
                    throw new InvalidDataException("Invalid confined selection evidence.");
        if (functions.Count == 0 || functions.Count > PortableTypedFlow.MaxInstructions ||
            functions.Sum(f => (long)f.Code.Count) > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Invalid provenance module extent.");
        foreach (var function in functions)
            if (function.Bindings.Count > 4096 || function.ArgumentCount < 0 ||
                function.ArgumentCount > function.Bindings.Count || function.Code.Count == 0)
                throw new InvalidDataException("Invalid provenance binding or function extent.");

        var returnGrants = new Dictionary<(int Function, int Pc), HashSet<int>>();
        int returnGrantCount = 0;
        foreach (var grant in confinedReturns ?? [])
        {
            if (++returnGrantCount > PortableTypedFlow.MaxInstructions ||
                (uint)grant.Function >= (uint)functions.Count ||
                (uint)grant.Pc >= (uint)functions[grant.Function].Code.Count)
                throw new InvalidDataException("Invalid confined return grant extent.");
            var function = functions[grant.Function];
            if (function.Code[grant.Pc].Operation != PortableTypedOperation.Return ||
                !function.Result.IsDesignation || (uint)grant.Argument >= (uint)function.ArgumentCount ||
                function.Bindings[grant.Argument].ToEntityType() is not EntityType.Designation
                    { Domain: EntityDomain.Contextual, Content: EntityType.Aggregate })
                throw new InvalidDataException("Confined return grant requires a contextual aggregate loan origin.");
            if (!returnGrants.TryGetValue((grant.Function, grant.Pc), out var origins))
                returnGrants.Add((grant.Function, grant.Pc), origins = []);
            if (!origins.Add(grant.Argument))
                throw new InvalidDataException("Duplicate confined return grant.");
        }
        var delegations = new Dictionary<(int Function, int Pc, int Argument), PortableLoanAccess>();
        var confinedParameters = new HashSet<(int Function, int Argument)>();
        foreach (var grant in confinedLoans ?? [])
        {
            if (delegations.Count >= PortableTypedFlow.MaxInstructions ||
                (uint)grant.Function >= (uint)functions.Count ||
                (uint)grant.Pc >= (uint)functions[grant.Function].Code.Count ||
                (grant.Access & ~(PortableLoanAccess.Read | PortableLoanAccess.Write)) != 0)
                throw new InvalidDataException("Invalid confined loan grant.");
            var call = functions[grant.Function].Code[grant.Pc];
            if (call.Operation != PortableTypedOperation.Call || (uint)call.Argument >= (uint)functions.Count)
                throw new InvalidDataException("Confined loan grant must identify an exact call.");
            var callee = functions[call.Argument];
            if ((uint)grant.Argument >= (uint)callee.ArgumentCount ||
                callee.Bindings[grant.Argument].DesignationDepth != 1 ||
                !delegations.TryAdd((grant.Function, grant.Pc, grant.Argument), grant.Access))
                throw new InvalidDataException("Invalid or duplicate confined loan argument.");
            // Conservative: the selected callee parameter is confined in
            // every invocation, so no alternate call can erase its policy.
            confinedParameters.Add((call.Argument, grant.Argument));
        }

        // Every aggregate referenced in a direct in-memory plan must have
        // admitted structural descriptor evidence in the closed module.
        var aggregateTypes = functions.SelectMany(f => f.Bindings.Append(f.Result)
            .Concat(f.Code.Where(i => i.LiteralType is not null).Select(i => i.LiteralType!))).Where(t => t.IsAggregate).Distinct().ToArray();
        if (aggregateTypes.Length != 0)
        {
            var referenced = aggregateTypes.Select(t => t.AggregateFingerprint!).ToHashSet(StringComparer.Ordinal);
            var contracts = new PortableAggregateContractTable(functions.SelectMany(f => f.Code)
                .Where(i => i.AggregateContract is not null).Select(i => i.AggregateContract!)
                .Concat(functions.SelectMany(f => f.Code)
                    .Where(i => i.Operation == PortableTypedOperation.SelectSubtree)
                    .Select(i => i.AggregateContract!.SelectSubtree(i.Argument).Contract!)
                    .Where(c => referenced.Contains(c.Fingerprint)))
                .DistinctBy(c => c.Fingerprint));
            contracts.RequireExactReferences(aggregateTypes);
        }

        // Bound total declaration/type/path/table evidence even for in-memory
        // plans. This prevents large unused tables and high fanout joins from
        // bypassing the instruction-count limit.
        long extent = 0, edges = 0;
        foreach (var function in functions)
        {
            extent += 1L + function.Result.DesignationDepth +
                function.Bindings.Sum(b => 1L + b.DesignationDepth);
            extent += function.Lexical is { } layout
                ? layout.Paths.Sum(path => (long)path.Count) : function.Code.Count;
            foreach (var ins in function.Code)
            {
                extent += (ins.LiteralType?.DesignationDepth ?? 0) + (ins.Block?.Inputs?.Count ?? 0);
                if (ins.Selection is { } table) edges += 1L + table.Cases.Count;
                if (extent > PortableTypedFlow.MaxEvidenceCells || edges > PortableTypedFlow.MaxEvidenceCells)
                    throw new InvalidDataException("Typed aggregate evidence limit.");
            }
        }

        var summaries = functions.Select(f => new PortableLoanSummary(
            Array.AsReadOnly(new PortableLoanAccess[f.ArgumentCount]), Array.Empty<int>())).ToArray();
        // Explicit assumptions are for separate compilation only, never
        // executable admission. The linker verifies providers against them
        // and reruns inference on the closed program without assumptions.
        if (importAssumptions is not null)
            foreach (var (index, summary) in importAssumptions)
            {
                if ((uint)index >= (uint)functions.Count ||
                    functions[index].Code.Count != 1 ||
                    functions[index].Code[0].Operation != PortableTypedOperation.Trap ||
                    summary.Access.Count != functions[index].ArgumentCount || summary.DerivedReturns.Count != 0)
                    throw new InvalidDataException("Invalid typed import assumption.");
                _ = PortableTypedFlow.Verify(functions, index, maxStack);
                summaries[index] = summary;
            }
        var callers = Enumerable.Range(0, functions.Count).Select(_ => new HashSet<int>()).ToArray();
        bool[]? canRevisit = null;
        for (int i = 0; i < functions.Count; i++)
            foreach (var ins in functions[i].Code)
                if (ins.Operation == PortableTypedOperation.Call && (uint)ins.Argument < (uint)functions.Count)
                {
                    callers[ins.Argument].Add(i);
                    if (flowMemoCells != 0)
                        (canRevisit ??= new bool[functions.Count])[i] = true;
                }

        Dictionary<int, IReadOnlyDictionary<int, IReadOnlyList<EntityType>>>? flowMemo = null;
        int memoRemaining = flowMemoCells;

        // Start at bottom and grow only observed effects and return origins.
        // A reference call with no known returning path has no continuation
        // yet. Discovering one requeues its callers, including itself.
        var pending = new Queue<int>(Enumerable.Range(0, functions.Count));
        var queued = Enumerable.Repeat(true, functions.Count).ToArray();
        long budget = 10L * PortableTypedFlow.MaxEvidenceCells;
        while (pending.TryDequeue(out int index))
        {
            queued[index] = false;
            if (importAssumptions?.ContainsKey(index) == true) continue;
            budget -= functions[index].Code.Count + functions[index].Bindings.Count + 1L;
            if (budget < 0) throw new InvalidDataException("Interprocedural provenance analysis limit.");
            // Flow types depend on the exact module and stack bound, not on
            // the evolving loan summaries. Reuse only within this inference.
            // Charge the existing analysis budget on every visit regardless.
            if (flowMemo is null || !flowMemo.TryGetValue(index, out var types))
            {
                types = PortableTypedFlow.Verify(functions, index, maxStack);
                // Only callers can be requeued. Bound retained states as well
                // as their stack cells, including empty states; oversize
                // functions simply follow the original recomputation path.
                if (memoRemaining > 0 && canRevisit?[index] == true)
                {
                    long weight = 1L + types.Count;
                    foreach (var state in types.Values)
                    {
                        weight += state.Count;
                        if (weight > memoRemaining) break;
                    }
                    if (weight <= memoRemaining)
                    {
                        (flowMemo ??= new()).Add(index, types);
                        memoRemaining -= (int)weight;
                    }
                }
            }
            var next = VerifyFunction(functions, index, types,
                summaries, maxStack, ref budget, confinedSelections, delegations, confinedParameters, returnGrants);
            var previous = summaries[index];
            var access = previous.Access.Zip(next.Access, (l, r) => l | r).ToArray();
            var returns = previous.ReturnArguments.Concat(next.ReturnArguments).Distinct().OrderBy(x => x).ToArray();
            var derived = previous.DerivedReturns.Concat(next.DerivedReturns).Distinct().OrderBy(x => x).ToArray();
            if (returns.Length + derived.Length > OriginSet.Limit)
                throw new InvalidDataException("Reference return origin limit.");
            if (previous.Access.SequenceEqual(access) && previous.ReturnArguments.SequenceEqual(returns) &&
                previous.DerivedReturns.SequenceEqual(derived))
                continue;
            summaries[index] = new(Array.AsReadOnly(access), Array.AsReadOnly(returns), Array.AsReadOnly(derived));
            foreach (int caller in callers[index].OrderBy(x => x))
                if (!queued[caller])
                {
                    queued[caller] = true;
                    pending.Enqueue(caller);
                }
        }
        return Array.AsReadOnly(summaries);
    }

    private static PortableLoanSummary VerifyFunction(IReadOnlyList<PortableTypedFunction> functions, int index,
        IReadOnlyDictionary<int, IReadOnlyList<EntityType>> types, IReadOnlyList<PortableLoanSummary> summaries,
        int maxStack, ref long moduleBudget, IReadOnlySet<(int Function, int Pc)>? confinedSelections,
        IReadOnlyDictionary<(int Function, int Pc, int Argument), PortableLoanAccess> delegations,
        IReadOnlySet<(int Function, int Argument)> confinedParameters,
        IReadOnlyDictionary<(int Function, int Pc), HashSet<int>> returnGrants)
    {
        var function = functions[index];
        var lexical = new PortableTypedLexicalTopology(function);
        var states = new Dictionary<int, State>();
        var frontier = new Queue<int>();
        int budget = (int)Math.Min(PortableTypedFlow.MaxEvidenceCells, moduleBudget);
        int initialBudget = budget;
        var access = new PortableLoanAccess[function.ArgumentCount];
        var returned = new HashSet<int>();
        var derivedReturns = new HashSet<int>();
        var initial = new OriginSet?[function.Bindings.Count];
        for (int i = 0; i < function.ArgumentCount; i++)
            initial[i] = PortableTypedFlow.CommonInvocationType(function.Bindings[i])
                ? new OriginSet(new(Kind.Medium, i))
                : function.Bindings[i].IsDesignation
                    ? new OriginSet(new(Kind.Loan, i, Confined: confinedParameters.Contains((index, i))))
                    : OriginSet.Value;

        void Reach(int pc, List<OriginSet> stack, OriginSet?[] bindings, int? predecessor = null)
        {
            if (predecessor is int from && lexical.HasNestedRegions)
            {
                var retired = lexical.RetiredRegions(from, pc);
                if (retired.Count != 0)
                {
                    // Never reinterpret an old template origin as a new
                    // individual on iteration reentry. First remove all
                    // retiring cells, then inspect only surviving operands.
                    bindings = (OriginSet?[])bindings.Clone();
                    bool IsRetired(Origin origin) => origin.Kind == Kind.Local &&
                        retired.Contains(lexical.Owner(origin.Index));
                    for (int i = 0; i < bindings.Length; i++)
                        if (retired.Contains(lexical.Owner(i))) bindings[i] = null;
                    if (stack.Any(x => x.Items.Any(IsRetired)) ||
                        bindings.Any(x => x is not null && x.Items.Any(IsRetired)))
                        throw new InvalidDataException("Designation survives retirement of its lexical individual.");
                }
            }
            if (!types.TryGetValue(pc, out var expected) || expected.Count != stack.Count)
                throw new InvalidDataException("Provenance differs from typed control flow.");
            for (int i = 0; i < stack.Count; i++)
                if ((!stack[i].IsValue) != (expected[i] is EntityType.Designation))
                    throw new InvalidDataException("Provenance category differs from operand type.");
            // Charge every incoming edge, even when a fixed point is already
            // reached; repeated high-fanout edges still compare entire states.
            int comparisonCost = 1 + stack.Count + bindings.Length;
            if (comparisonCost > budget) throw new InvalidDataException("Provenance comparison limit.");
            budget -= comparisonCost;
            if (states.TryGetValue(pc, out var prior))
            {
                // Initialization remains exact; only provenance widens.
                // Revisit successors whenever a possible origin is added.
                stack = stack.ToList();
                bindings = (OriginSet?[])bindings.Clone();
                bool changed = false;
                for (int i = 0; i < stack.Count; i++)
                {
                    var joined = prior.Stack[i].Union(stack[i]);
                    changed |= !ReferenceEquals(joined, prior.Stack[i]);
                    stack[i] = joined;
                }
                for (int i = 0; i < bindings.Length; i++)
                {
                    var previous = prior.Bindings[i];
                    var incoming = bindings[i];
                    if ((previous is null) != (incoming is null))
                        throw new InvalidDataException("Control-flow join has divergent initialization.");
                    if (previous is null) continue;
                    var joined = previous.Union(incoming!);
                    changed |= !ReferenceEquals(joined, previous);
                    bindings[i] = joined;
                }
                if (!changed) return;
            }
            int cost = checked(stack.Count + bindings.Length + 1 +
                stack.Sum(x => x.Items.Length) + bindings.Sum(x => x?.Items.Length ?? 0));
            if (cost > budget) throw new InvalidDataException("Provenance evidence limit.");
            budget -= cost;
            states[pc] = new(stack.ToArray(), (OriginSet?[])bindings.Clone());
            frontier.Enqueue(pc);
        }

        Reach(0, [], initial);
        while (frontier.TryDequeue(out int pc))
        {
            var state = states[pc];
            var stack = state.Stack.ToList();
            var cells = (OriginSet?[])state.Bindings.Clone();
            var ins = function.Code[pc];
            OriginSet Pop()
            {
                if (stack.Count == 0) throw new InvalidDataException("Provenance stack underflow.");
                var value = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                return value;
            }
            OriginSet RequireLocal(int binding) => lexical.IsActive(pc, binding) && cells[binding] is { } content
                ? content : throw new InvalidDataException("Binding is not live and definitely initialized.");
            void RequireDirect(OriginSet origins)
            {
                foreach (var origin in origins.Items)
                    if (origin.Kind == Kind.Local) _ = RequireLocal(origin.Index);
                    else if (origin.Kind is not (Kind.Loan or Kind.Medium))
                        throw new InvalidDataException("Designation has no proven direct authority origin.");
            }
            bool ReadOnlyLocal(Origin origin) => origin.Kind == Kind.Local &&
                (function.Bindings[origin.Index].Modifiers & (TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0;
            void RequireAccess(OriginSet origins, PortableLoanAccess required)
            {
                RequireDirect(origins);
                foreach (var origin in origins.Items)
                {
                    if (origin.Kind == Kind.Loan) access[origin.Index] |= required;
                    else if ((required & PortableLoanAccess.Write) != 0 && ReadOnlyLocal(origin))
                        throw new InvalidDataException("Cannot write readonly binding through designation or call.");
                }
            }
            switch (ins.Operation)
            {
                case PortableTypedOperation.CapabilityActive: stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Surrender:
                case PortableTypedOperation.Nop:
                case PortableTypedOperation.EnterBlock: break;
                case PortableTypedOperation.Pack:
                    for (int i = 0; i < ins.AggregateContract!.CellCount; i++)
                        if (!Pop().IsValue) throw new InvalidDataException("Pack requires ordinary scalar content.");
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.SelectElementDynamic:
                    if (!Pop().IsValue) throw new InvalidDataException("Index requires ordinary content.");
                    goto case PortableTypedOperation.SelectElement;
                case PortableTypedOperation.SelectElement:
                case PortableTypedOperation.SelectSubtree:
                {
                    var parent = Pop();
                    RequireDirect(parent);
                    if (parent.Items.Any(x => x.Kind is not (Kind.Local or Kind.Loan or Kind.Medium) || x.Kind == Kind.Medium && x.Component))
                        throw new InvalidDataException("Element selection requires a direct aggregate origin.");
                    stack.Add(parent.Component(confinedSelections?.Contains((index, pc)) == true)); break;
                }
                case PortableTypedOperation.Project:
                    if (!Pop().IsValue) throw new InvalidDataException("Projection requires ordinary aggregate content.");
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.CreateDesignation:
                    if (!Pop().IsValue) throw new InvalidDataException("Creation requires ordinary initial content.");
                    stack.Add(new OriginSet(new(Kind.Medium, 0))); break;
                case PortableTypedOperation.RetireDesignation:
                case PortableTypedOperation.SendDesignation:
                {
                    var sent = Pop();
                    if (sent.HasConfined || sent.Items.Any(o => o.Kind != Kind.Medium || o.Component))
                        throw new InvalidDataException("Designation effect requires a proven common-medium origin.");
                    break;
                }
                case PortableTypedOperation.SendComponent:
                    {
                    var sent = Pop();
                    if (sent.HasConfined || sent.Items.Any(o => o.Kind != Kind.Medium || !o.Component))
                        throw new InvalidDataException("Component send requires unconfined proven component identity.");
                    break;
                }
                case PortableTypedOperation.ReceiveComponent:
                    stack.Add(new OriginSet(new(Kind.Medium, ins.Argument, true))); break;
                case PortableTypedOperation.ReceiveDesignation:
                    stack.Add(new OriginSet(new(Kind.Medium, ins.Argument))); break;
                case PortableTypedOperation.SharedDesignate:
                    // The origin is a declared slot; actual resolution and
                    // authority remain independent runtime checks.
                    stack.Add(new OriginSet(new(Kind.Medium, ins.Argument))); break;
                case PortableTypedOperation.SharedRead:
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.SharedWrite:
                    if (!Pop().IsValue) throw new InvalidDataException("Common-medium scalar write requires a value.");
                    break;
                case PortableTypedOperation.SharedAdd:
                    if (!Pop().IsValue) throw new InvalidDataException("Common-medium scalar add requires a value.");
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.SharedCompareExchange:
                    if (!Pop().IsValue || !Pop().IsValue)
                        throw new InvalidDataException("Common-medium scalar compare-exchange requires values.");
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.SendAggregateValue:
                case PortableTypedOperation.Send:
                    if (!Pop().IsValue) throw new InvalidDataException("Pipe cannot carry a designation.");
                    break;
                case PortableTypedOperation.ReceiveAggregateValue:
                case PortableTypedOperation.Receive:
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.TryReceive:
                    stack.Add(OriginSet.Value); stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Push: stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Designate:
                    _ = RequireLocal(ins.Argument);
                    stack.Add(new OriginSet(new(Kind.Local, ins.Argument))); break;
                case PortableTypedOperation.Evaluate:
                {
                    var target = Pop();
                    RequireAccess(target, PortableLoanAccess.Read);
                    // Reading a reference through a loan does not lend the
                    // referenced individual. It remains usable for identity
                    // comparison, but not further access or delegation.
                    bool designation = ((EntityType.Designation)types[pc][^1]).Content is EntityType.Designation;
                    OriginSet? loaded = null;
                    foreach (var origin in target.Items)
                    {
                        var candidate = origin.Component ? OriginSet.Value : origin.Kind == Kind.Local ? RequireLocal(origin.Index) :
                            designation ? OriginSet.Unproven : OriginSet.Value;
                        loaded = loaded is null ? candidate : loaded.Union(candidate);
                    }
                    stack.Add(loaded!);
                    break;
                }
                case PortableTypedOperation.Initialize:
                {
                    var value = Pop();
                    if (!lexical.IsActive(pc, ins.Argument) || cells[ins.Argument] is not null)
                        throw new InvalidDataException("Inactive or repeated lexical binding initialization.");
                    if (!value.IsValue) RequireDirect(value);
                    cells[ins.Argument] = value;
                    break;
                }
                case PortableTypedOperation.Store:
                case PortableTypedOperation.StoreResult:
                {
                    var value = Pop();
                    var target = Pop();
                    RequireAccess(target, PortableLoanAccess.Write);
                    if (!value.IsValue) RequireDirect(value);
                    // Check every possible destination before updating any cell.
                    foreach (var origin in target.Items)
                    {
                        if (origin.Kind is (Kind.Loan or Kind.Medium) && !value.IsValue)
                            throw new InvalidDataException("Designation store through loan may escape its activation.");
                    }
                    foreach (var origin in target.Items)
                        if (origin.Kind == Kind.Local && !origin.Component)
                            // A singleton permits a strong update. Otherwise
                            // every possible cell may retain its old content.
                            cells[origin.Index] = target.Items.Length == 1 ? value :
                                RequireLocal(origin.Index).Union(value);
                    if (ins.Operation == PortableTypedOperation.StoreResult) stack.Add(value);
                    break;
                }
                case PortableTypedOperation.Stack:
                    new CoreInstruction(CoreInstructionKind.Stack, ins.Argument, ins.Opcode)
                        .Apply(stack, 0, maxStack); break;
                case PortableTypedOperation.Scalar:
                    _ = Pop();
                    if (!RuntimeCellOperand.IsUnary(ins.Opcode)) _ = Pop();
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Power:
                    _ = Pop(); _ = Pop(); stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Select:
                    _ = Pop();
                    foreach (int target in ins.Selection!.Targets) Reach(target, stack, cells, pc);
                    continue;
                case PortableTypedOperation.IdentityEqual:
                case PortableTypedOperation.IdentityNotEqual:
                    _ = Pop(); _ = Pop(); stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Call:
                {
                    var callee = functions[ins.Argument];
                    var summary = summaries[ins.Argument];
                    var arguments = new OriginSet[callee.ArgumentCount];
                    for (int i = callee.ArgumentCount - 1; i >= 0; i--)
                    {
                        var value = arguments[i] = Pop();
                        // Exact call-site delegation is selected by the host;
                        // its limit is checked against the growing verified
                        // effect summary, including transitive writes.
                        if (delegations.TryGetValue((index, pc, i), out var limit))
                        {
                            if ((summary.Access[i] & ~limit) != 0)
                                throw new InvalidDataException("Loan exceeds the explicitly admitted effect ceiling.");
                        }
                        else if (value.HasConfined)
                            throw new InvalidDataException("Confined member designation cannot cross a call boundary without an adequate grant.");
                        if (value.Items.Any(o => o.Kind == Kind.Medium && o.Component))
                            throw new InvalidDataException("Common-medium component loans are not admitted yet.");
                        if (PortableTypedFlow.CommonInvocationType(callee.Bindings[i]))
                        {
                            if (summary.Access[i] != PortableLoanAccess.None ||
                                value.Items.Any(o => o.Kind != Kind.Medium || o.Component))
                                throw new InvalidDataException("Common invocation requires an admitted medium identity, not a local loan.");
                        }
                        else if (callee.Bindings[i].IsDesignation)
                            RequireAccess(value, summary.Access[i]);
                    }
                    if (PortableTypedFlow.CommonInvocationType(callee.Result))
                        stack.Add(new OriginSet(new(Kind.Medium, 0)));
                    else if (callee.Result.IsDesignation)
                    {
                        OriginSet? forwarded = null;
                        foreach (int argument in summary.ReturnArguments)
                        {
                            var value = arguments[argument];
                            forwarded = forwarded is null ? value : forwarded.Union(value);
                        }
                        foreach (int argument in summary.DerivedReturns)
                        {
                            var value = arguments[argument].Component();
                            forwarded = forwarded is null ? value : forwarded.Union(value);
                        }
                        if (forwarded is null) continue;
                        stack.Add(forwarded);
                    }
                    else if (callee.Result.Primitive != PrimitiveType.Void) stack.Add(OriginSet.Value);
                    break;
                }
                case PortableTypedOperation.BranchFalse:
                    _ = Pop(); Reach(ins.Argument, stack, cells, pc); break;
                case PortableTypedOperation.Jump:
                    Reach(ins.Argument, stack, cells, pc); continue;
                case PortableTypedOperation.Return:
                    if (PortableTypedFlow.CommonInvocationType(function.Result))
                    {
                        var mediumOrigins = Pop();
                        if (mediumOrigins.Items.Any(o => o.Kind != Kind.Medium || o.Component))
                            throw new InvalidDataException("Common return requires an admitted medium identity.");
                    }
                    else if (function.Result.IsDesignation)
                    {
                        var origins = Pop();
                        if (origins.Items.Any(x => x.Kind != Kind.Loan))
                            throw new InvalidDataException("Return cannot escape an activation-owned or unproven designation.");
                        returnGrants.TryGetValue((index, pc), out var allowedOrigins);
                        foreach (var origin in origins.Items)
                        {
                            // Expose only descendants of an explicitly admitted
                            // parent loan. Never release a confined parameter
                            // itself or widen the caller's dynamic rights.
                            if (origin.Confined && (!origin.Component ||
                                allowedOrigins?.Contains(origin.Index) != true))
                                throw new InvalidDataException("Confined designation return requires an explicit origin grant.");
                            if (allowedOrigins is not null && (!origin.Component || !allowedOrigins.Contains(origin.Index)))
                                throw new InvalidDataException("Return exceeds its explicitly admitted origin set.");
                            if (!origin.Component)
                            {
                                returned.Add(origin.Index);
                                continue;
                            }
                            if (function.Bindings[origin.Index].ToEntityType() is not EntityType.Designation
                                { Domain: EntityDomain.Contextual, Content: EntityType.Aggregate } ||
                                function.Result.ToEntityType() is not EntityType.Designation
                                { Domain: EntityDomain.Contextual, Content: not EntityType.Designation })
                                throw new InvalidDataException("Derived return requires a contextual aggregate loan.");
                            derivedReturns.Add(origin.Index);
                        }
                        if (returned.Count + derivedReturns.Count > OriginSet.Limit)
                            throw new InvalidDataException("Reference return origin limit.");
                    }
                    continue;
                case PortableTypedOperation.Trap: continue;
                default: throw new InvalidDataException("Unsupported provenance transition.");
            }
            Reach(pc + 1, stack, cells, pc);
        }
        moduleBudget -= initialBudget - budget;
        return new(Array.AsReadOnly(access), Array.AsReadOnly(returned.OrderBy(x => x).ToArray()),
            Array.AsReadOnly(derivedReturns.OrderBy(x => x).ToArray()));
    }
}
