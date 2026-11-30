using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Conservative lexical provenance admission for the normalized typed
/// instruction model. Local origins are templates valid only within the
/// current instance of their owning region. Loan origins are not permissions.
/// The executor must independently check dynamic identities and rights.
/// </summary>
internal static class PortableDesignationProvenance
{
    private enum Kind { Value, Local, Loan, Unproven }
    private readonly record struct Origin(Kind Kind, int Index = 0);
    // Immutable, bounded may-origin sets. A union never confers permission.
    private sealed class OriginSet
    {
        internal const int Limit = 64;
        internal static readonly OriginSet Value = new(new Origin(Kind.Value));
        internal static readonly OriginSet Unproven = new(new Origin(Kind.Unproven));
        internal Origin[] Items { get; }
        internal OriginSet(Origin origin) => Items = [origin];
        private OriginSet(Origin[] items) => Items = items;
        internal bool IsValue => Items.Length == 1 && Items[0].Kind == Kind.Value;
        internal OriginSet Union(OriginSet other)
        {
            if (ReferenceEquals(this, other) || other.Items.All(x => Items.Contains(x))) return this;
            var items = Items.Concat(other.Items).Distinct().OrderBy(x => x.Kind).ThenBy(x => x.Index).ToArray();
            if (items.Length > Limit) throw new InvalidDataException("Designation origin set limit.");
            return new(items);
        }
    }
    private sealed record State(OriginSet[] Stack, OriginSet?[] Bindings);

    // Check every function, including unused functions and recursive callees.
    // A reference return can only forward explicit same-typed loans.
    internal static void VerifyModule(IReadOnlyList<PortableTypedFunction> functions, int maxStack = 4096)
    {
        if (functions.Count == 0 ||
            functions.Sum(f => (long)f.Code.Count) > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Invalid provenance module extent.");
        foreach (var function in functions)
            if (function.Bindings.Count > 4096)
                throw new InvalidDataException("Provenance binding limit.");
        for (int i = 0; i < functions.Count; i++)
            VerifyFunction(functions, i, PortableTypedFlow.Verify(functions, i, maxStack), maxStack);
    }

    private static void VerifyFunction(IReadOnlyList<PortableTypedFunction> functions, int index,
        IReadOnlyDictionary<int, IReadOnlyList<EntityType>> types, int maxStack)
    {
        var function = functions[index];
        var lexical = new PortableTypedLexicalTopology(function);
        var states = new Dictionary<int, State>();
        var frontier = new Queue<int>();
        int budget = PortableTypedFlow.MaxEvidenceCells;
        var initial = new OriginSet?[function.Bindings.Count];
        for (int i = 0; i < function.ArgumentCount; i++)
            initial[i] = function.Bindings[i].IsDesignation ? new OriginSet(new(Kind.Loan, i)) : OriginSet.Value;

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
                    else if (origin.Kind != Kind.Loan)
                        throw new InvalidDataException("Designation has no proven direct authority origin.");
            }
            bool ReadOnlyLocal(Origin origin) => origin.Kind == Kind.Local &&
                (function.Bindings[origin.Index].Modifiers & (TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0;
            switch (ins.Operation)
            {
                case PortableTypedOperation.Nop: break;
                case PortableTypedOperation.Push: stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Designate:
                    _ = RequireLocal(ins.Argument);
                    stack.Add(new OriginSet(new(Kind.Local, ins.Argument))); break;
                case PortableTypedOperation.Evaluate:
                {
                    var target = Pop();
                    RequireDirect(target);
                    // Reading a reference through a loan does not lend the
                    // referenced individual. It remains usable for identity
                    // comparison, but not further access or delegation.
                    bool designation = ((EntityType.Designation)types[pc][^1]).Content is EntityType.Designation;
                    OriginSet? loaded = null;
                    foreach (var origin in target.Items)
                    {
                        var candidate = origin.Kind == Kind.Local ? RequireLocal(origin.Index) :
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
                {
                    var value = Pop();
                    var target = Pop();
                    RequireDirect(target);
                    if (!value.IsValue) RequireDirect(value);
                    // Check every possible destination before updating any cell.
                    foreach (var origin in target.Items)
                    {
                        if (ReadOnlyLocal(origin))
                            throw new InvalidDataException("Cannot store into readonly binding.");
                        if (origin.Kind == Kind.Loan && !value.IsValue)
                            throw new InvalidDataException("Designation store through loan may escape its activation.");
                    }
                    foreach (var origin in target.Items)
                        if (origin.Kind == Kind.Local)
                            // A singleton permits a strong update. Otherwise
                            // every possible cell may retain its old content.
                            cells[origin.Index] = target.Items.Length == 1 ? value :
                                RequireLocal(origin.Index).Union(value);
                    break;
                }
                case PortableTypedOperation.Stack:
                    new CoreInstruction(CoreInstructionKind.Stack, ins.Argument, ins.Opcode)
                        .Apply(stack, 0, maxStack); break;
                case PortableTypedOperation.Scalar:
                    _ = Pop();
                    if (!RuntimeCellOperand.IsUnary(ins.Opcode)) _ = Pop();
                    stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.IdentityEqual:
                case PortableTypedOperation.IdentityNotEqual:
                    _ = Pop(); _ = Pop(); stack.Add(OriginSet.Value); break;
                case PortableTypedOperation.Call:
                {
                    var callee = functions[ins.Argument];
                    OriginSet? forwarded = null;
                    for (int i = callee.ArgumentCount - 1; i >= 0; i--)
                    {
                        var value = Pop();
                        if (!callee.Bindings[i].IsDesignation) continue;
                        RequireDirect(value);
                        // Until read/write loan effects are modeled, do not
                        // lend readonly locals to an unrestricted callee.
                        if (value.Items.Any(ReadOnlyLocal))
                            throw new InvalidDataException("Cannot lend readonly binding to unrestricted callable.");
                        if (callee.Result.IsDesignation &&
                            callee.Bindings[i].ToEntityType() == callee.Result.ToEntityType())
                        {
                            forwarded = forwarded is null ? value : forwarded.Union(value);
                        }
                    }
                    if (callee.Result.IsDesignation)
                    {
                        if (forwarded is null)
                            throw new InvalidDataException("Call has no proven reference-return origin.");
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
                    if (function.Result.IsDesignation && Pop().Items.Any(x => x.Kind != Kind.Loan))
                        throw new InvalidDataException("Return cannot escape an activation-owned or unproven designation.");
                    continue;
                case PortableTypedOperation.Trap: continue;
                default: throw new InvalidDataException("Unsupported provenance transition.");
            }
            Reach(pc + 1, stack, cells, pc);
        }
    }
}
