using Ubytec.Language.Operations;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Portable;

// First region specialization: predecode only stack-local, authority-free
// operations in the admitted closed typed profile. Every occurrence still
// uses its private workspace, fuel charge, lexical transition and primary
// journal event. No speculative state or authority is cached.
internal sealed class PortableTypedRegionPlan
{
    private enum Kind : byte { Generic, Nop, Push, Stack, Scalar, Power, BranchFalse, Jump }
    private readonly record struct Step(Kind Kind, int Argument = 0, byte Opcode = 0,
        Operand? Literal = null, int? TakenReentry = null);
    private readonly Step[] steps;
    private readonly Dictionary<int, int[]> bindingsByRegion;

    internal PortableTypedRegionPlan(PortableTypedFunction function, PortableTypedLexicalTopology topology)
    {
        // Binding indices are ordered exactly as in the admitted declaration.
        // Only static ownership is cached, never a dynamic scope or binding ID.
        bindingsByRegion = Enumerable.Range(0, function.Bindings.Count)
            .GroupBy(topology.Owner).ToDictionary(group => group.Key, group => group.ToArray());
        steps = new Step[function.Code.Count];
        for (int pc = 0; pc < steps.Length; pc++)
        {
            var ins = function.Code[pc];
            steps[pc] = ins.Operation switch
            {
                PortableTypedOperation.Nop => new(Kind.Nop),
                // Ordinary immutable public constants carry no entity identity.
                PortableTypedOperation.Push => new(Kind.Push,
                    Literal: RuntimeCellOperand.Typed(ins.LiteralType!.Primitive, ins.LiteralBits)),
                PortableTypedOperation.Stack => new(Kind.Stack, ins.Argument, ins.Opcode),
                PortableTypedOperation.Scalar => new(Kind.Scalar, Opcode: ins.Opcode),
                PortableTypedOperation.Power => new(Kind.Power),
                PortableTypedOperation.BranchFalse => new(Kind.BranchFalse, ins.Argument,
                    TakenReentry: topology.Reentry(pc, ins.Argument)),
                PortableTypedOperation.Jump when ins.CompleteBlock is null =>
                    new(Kind.Jump, ins.Argument, TakenReentry: topology.Reentry(pc, ins.Argument)),
                _ => default
            };
        }
    }

    internal bool Contains(int pc) => steps[pc].Kind != Kind.Generic;

    internal ReadOnlySpan<int> Bindings(int region) =>
        bindingsByRegion.TryGetValue(region, out var indices) ? indices : ReadOnlySpan<int>.Empty;

    internal int Apply(int pc, IList<Operand> stack, int maxStack, out int? reenter)
    {
        var step = steps[pc];
        reenter = null; // fallthrough cannot reenter an iteration
        switch (step.Kind)
        {
            case Kind.Nop: break;
            case Kind.Push: stack.Add(step.Literal!); break;
            case Kind.Stack:
                new CoreInstruction(CoreInstructionKind.Stack, step.Argument, step.Opcode).Apply(stack, 0, maxStack);
                break;
            case Kind.Scalar:
            {
                var right = RuntimeCellOperand.Scalar(stack[^1]);
                var left = RuntimeCellOperand.IsUnary(step.Opcode) ? right : RuntimeCellOperand.Scalar(stack[^2]);
                var type = RuntimeOperandTypes.ScalarResult(step.Opcode, left.Type, right.Type);
                if (!RuntimeCellOperand.TryApplyScalar(stack, step.Opcode, type))
                    throw new InvalidDataException("Typed reference scalar trap.");
                break;
            }
            case Kind.Power:
            {
                var right = CoreInstruction.Pop(stack);
                var left = CoreInstruction.Pop(stack);
                stack.Add(RuntimeCellOperand.Power(left, right, RuntimeCellOperand.Scalar(left).Type));
                break;
            }
            case Kind.BranchFalse:
                if (RuntimeCellOperand.Bits(CoreInstruction.Pop(stack)) != 0) break;
                reenter = step.TakenReentry;
                return step.Argument;
            case Kind.Jump:
                reenter = step.TakenReentry;
                return step.Argument;
            default: throw new InvalidOperationException("Instruction is not in the specialized region.");
        }
        return pc + 1;
    }
}
