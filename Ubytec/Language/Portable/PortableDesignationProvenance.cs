using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Conservative root-activation provenance admission for the
/// normalized typed instruction model. No nested lexical lifetime is admitted
/// here. Loan origins describe explicit arguments, not bearer permissions.
/// The executor must independently check dynamic identities and rights.
/// </summary>
internal static class PortableDesignationProvenance
{
    private enum Kind { Value, Local, Loan, Unproven }
    private readonly record struct Origin(Kind Kind, int Index = 0);
    private sealed record State(Origin[] Stack, Origin?[] Bindings);

    // Check every function, including unused functions and recursive callees.
    // A reference return can only forward an explicit same-typed loan.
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
        var states = new Dictionary<int, State>();
        var frontier = new Queue<int>();
        int budget = PortableTypedFlow.MaxEvidenceCells;
        var initial = new Origin?[function.Bindings.Count];
        for (int i = 0; i < function.ArgumentCount; i++)
            initial[i] = function.Bindings[i].IsDesignation ? new Origin(Kind.Loan, i) : default(Origin);

        void Reach(int pc, List<Origin> stack, Origin?[] bindings)
        {
            if (!types.TryGetValue(pc, out var expected) || expected.Count != stack.Count)
                throw new InvalidDataException("Provenance differs from typed control flow.");
            for (int i = 0; i < stack.Count; i++)
                if ((stack[i].Kind != Kind.Value) != (expected[i] is EntityType.Designation))
                    throw new InvalidDataException("Provenance category differs from operand type.");
            if (states.TryGetValue(pc, out var prior))
            {
                // Fail closed on divergent provenance or initialization.
                // Future joins can use bounded sets of possible identities.
                if (!prior.Stack.SequenceEqual(stack) || !prior.Bindings.SequenceEqual(bindings))
                    throw new InvalidDataException("Control-flow join has ambiguous designation provenance or initialization.");
                return;
            }
            int cost = checked(stack.Count + bindings.Length + 1);
            if (cost > budget) throw new InvalidDataException("Provenance evidence limit.");
            budget -= cost;
            states.Add(pc, new(stack.ToArray(), (Origin?[])bindings.Clone()));
            frontier.Enqueue(pc);
        }

        Reach(0, [], initial);
        while (frontier.TryDequeue(out int pc))
        {
            var state = states[pc];
            var stack = state.Stack.ToList();
            var cells = (Origin?[])state.Bindings.Clone();
            var ins = function.Code[pc];
            Origin Pop()
            {
                if (stack.Count == 0) throw new InvalidDataException("Provenance stack underflow.");
                var value = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                return value;
            }
            Origin RequireLocal(int binding) => cells[binding] ??
                throw new InvalidDataException("Binding is not definitely initialized.");
            void RequireDirect(Origin origin)
            {
                if (origin.Kind == Kind.Local) _ = RequireLocal(origin.Index);
                else if (origin.Kind != Kind.Loan)
                    throw new InvalidDataException("Designation has no proven direct authority origin.");
            }
            switch (ins.Operation)
            {
                case PortableTypedOperation.Nop: break;
                case PortableTypedOperation.Push: stack.Add(default); break;
                case PortableTypedOperation.Designate:
                    _ = RequireLocal(ins.Argument);
                    stack.Add(new(Kind.Local, ins.Argument)); break;
                case PortableTypedOperation.Evaluate:
                {
                    var target = Pop();
                    RequireDirect(target);
                    // Reading a reference through a loan does not lend the
                    // referenced individual. It remains usable for identity
                    // comparison, but not further access or delegation.
                    bool designation = ((EntityType.Designation)types[pc][^1]).Content is EntityType.Designation;
                    stack.Add(target.Kind == Kind.Local ? RequireLocal(target.Index) :
                        designation ? new Origin(Kind.Unproven) : default);
                    break;
                }
                case PortableTypedOperation.Initialize:
                {
                    var value = Pop();
                    if (cells[ins.Argument].HasValue)
                        throw new InvalidDataException("Repeated root binding initialization.");
                    if (value.Kind != Kind.Value) RequireDirect(value);
                    cells[ins.Argument] = value;
                    break;
                }
                case PortableTypedOperation.Store:
                {
                    var value = Pop();
                    var target = Pop();
                    RequireDirect(target);
                    if (value.Kind != Kind.Value) RequireDirect(value);
                    if (target.Kind == Kind.Local)
                    {
                        if ((function.Bindings[target.Index].Modifiers &
                            (TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0)
                            throw new InvalidDataException("Cannot store into readonly binding.");
                        cells[target.Index] = value;
                    }
                    else if (value.Kind != Kind.Value)
                        // A borrowed destination may outlive this frame.
                        // Until interprocedural effects are modeled, prohibit
                        // reference writes through any borrowed destination.
                        throw new InvalidDataException("Designation store through loan may escape its activation.");
                    break;
                }
                case PortableTypedOperation.Stack:
                    new CoreInstruction(CoreInstructionKind.Stack, ins.Argument, ins.Opcode)
                        .Apply(stack, 0, maxStack); break;
                case PortableTypedOperation.Scalar:
                    _ = Pop();
                    if (!RuntimeCellOperand.IsUnary(ins.Opcode)) _ = Pop();
                    stack.Add(default); break;
                case PortableTypedOperation.IdentityEqual:
                case PortableTypedOperation.IdentityNotEqual:
                    _ = Pop(); _ = Pop(); stack.Add(default); break;
                case PortableTypedOperation.Call:
                {
                    var callee = functions[ins.Argument];
                    Origin? forwarded = null;
                    bool ambiguous = false;
                    for (int i = callee.ArgumentCount - 1; i >= 0; i--)
                    {
                        var value = Pop();
                        if (!callee.Bindings[i].IsDesignation) continue;
                        RequireDirect(value);
                        if (callee.Result.IsDesignation &&
                            callee.Bindings[i].ToEntityType() == callee.Result.ToEntityType())
                        {
                            if (forwarded.HasValue && forwarded.Value != value) ambiguous = true;
                            forwarded = value;
                        }
                    }
                    if (callee.Result.IsDesignation)
                    {
                        if (!forwarded.HasValue || ambiguous)
                            throw new InvalidDataException("Call has no unique proven reference-return origin.");
                        stack.Add(forwarded.Value);
                    }
                    else if (callee.Result.Primitive != PrimitiveType.Void) stack.Add(default);
                    break;
                }
                case PortableTypedOperation.BranchFalse:
                    _ = Pop(); Reach(ins.Argument, stack, cells); break;
                case PortableTypedOperation.Jump:
                    Reach(ins.Argument, stack, cells); continue;
                case PortableTypedOperation.Return:
                    if (function.Result.IsDesignation && Pop().Kind != Kind.Loan)
                        throw new InvalidDataException("Return cannot escape an activation-owned or unproven designation.");
                    continue;
                case PortableTypedOperation.Trap: continue;
                default: throw new InvalidDataException("Unsupported provenance transition.");
            }
            Reach(pc + 1, stack, cells);
        }
    }
}
