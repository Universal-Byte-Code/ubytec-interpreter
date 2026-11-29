namespace Ubytec.Language.Operations;

/// <summary>Internal execution vocabulary, not a wire encoding. Frontends
/// resolve their own operands and control targets before applying these
/// transitions. The kernel never inspects or encodes an operand's identity.</summary>
internal enum CoreInstructionKind { Nop, Push, Load, Store, Initialize, Discard, BranchFalse, Jump, Stack, Return }

internal readonly record struct CoreInstruction(CoreInstructionKind Kind, int Argument = 0, byte Opcode = 0)
{
    internal static bool IsStack(byte opcode) => opcode is 0x0D or >= 0x12 and <= 0x1E;

    internal static T Pop<T>(List<T> stack)
    {
        if (stack.Count == 0) throw new InvalidOperationException("Evaluation stack underflow.");
        T value = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return value;
    }

    internal static void Reserve<T>(List<T> stack, int count, int limit)
    {
        if (count < 0 || count > limit - stack.Count)
            throw new InvalidOperationException("Evaluation stack limit.");
    }

    // Build a private instruction transition from already resolved operands.
    // Reads are observational. A write is captured, never performed here.
    // An adapter may apply the result to a private quantum workspace or to
    // a committed frame, but preparation itself does not mutate either.
    internal RuntimePreparedInstruction<T> Prepare<T>(IReadOnlyList<T> stack, int nextPc,
        int limit = int.MaxValue, Func<T>? input = null, Func<T>? read = null,
        Func<T, bool>? truth = null, bool returnsValue = true, Func<T, T>? normalizeReturn = null)
        where T : class
    {
        var working = new List<T>(stack);
        if (Kind == CoreInstructionKind.Return)
        {
            T? result = returnsValue ? (input is null ? Pop(working) : input()) : null;
            if (result is not null && normalizeReturn is not null) result = normalizeReturn(result);
            return new(nextPc, working, null, true, result);
        }
        T? written = null;
        int target = Apply(working, nextPc, limit, input, read,
            value => written = value, truth);
        return new(target, working, written, false, null);
    }

    // The same transition operates on ordinary cells, typed operands or
    // semantic stack types. All memory/authority policy belongs to the adapter.
    internal int Apply<T>(List<T> stack, int nextPc, int limit = int.MaxValue,
        Func<T>? input = null, Func<T>? read = null, Action<T>? write = null,
        Func<T, bool>? truth = null)
    {
        void Push(T value)
        {
            Reserve(stack, 1, limit);
            stack.Add(value);
        }
        switch (Kind)
        {
            case CoreInstructionKind.Nop: break;
            case CoreInstructionKind.Push: Push(input!()); break;
            case CoreInstructionKind.Load:
                Reserve(stack, 1, limit);
                stack.Add(read!());
                break;
            case CoreInstructionKind.Initialize: write!(input!()); break;
            case CoreInstructionKind.Store: write!(Pop(stack)); break;
            case CoreInstructionKind.Discard:
                if (input is not null) _ = input();
                else _ = Pop(stack);
                break;
            case CoreInstructionKind.BranchFalse:
                return truth!(input is null ? Pop(stack) : input()) ? nextPc : Argument;
            case CoreInstructionKind.Jump: return Argument;
            case CoreInstructionKind.Stack: ApplyStack(stack, Opcode, Argument, limit); break;
            default: throw new InvalidOperationException("Instruction requires an activation boundary.");
        }
        return nextPc;
    }

    private static void ApplyStack<T>(List<T> stack, byte opcode, int index, int limit)
    {
        void Need(int count)
        {
            if (count > stack.Count || count < 0)
                throw new InvalidOperationException("Evaluation stack underflow.");
        }
        void Copy(int depth, int count)
        {
            Need(depth);
            Reserve(stack, count, limit);
            stack.AddRange(stack.GetRange(stack.Count - depth, count));
        }
        void Rotate(int depth, int count)
        {
            Need(depth);
            int start = stack.Count - depth;
            var prefix = stack.GetRange(start, count);
            stack.RemoveRange(start, count);
            stack.AddRange(prefix);
        }
        switch (opcode)
        {
            case 0x0D: stack.Clear(); break;
            case 0x12: _ = Pop(stack); break;
            case 0x13: Copy(1, 1); break;
            case 0x14: Rotate(2, 1); break;
            case 0x15: Rotate(3, 1); break;
            case 0x16: Copy(2, 1); break;
            case 0x17: Need(2); stack.RemoveAt(stack.Count - 2); break;
            case 0x19: Copy(2, 2); break;
            case 0x1A: Rotate(4, 2); break;
            case 0x1B: Rotate(6, 2); break;
            case 0x1C: Copy(4, 2); break;
            case 0x18: case 0x1D: case 0x1E:
                if (index < 0 || index >= stack.Count)
                    throw new InvalidOperationException("Evaluation stack index out of range.");
                int position = stack.Count - 1 - index;
                T value = stack[position];
                if (opcode == 0x1D) { Reserve(stack, 1, limit); stack.Add(value); }
                else
                {
                    stack.RemoveAt(position);
                    if (opcode == 0x1E) stack.Add(value);
                }
                break;
            default: throw new InvalidOperationException("Unsupported stack operation.");
        }
    }
}

/// <summary>A resolved stack/control transition and at most one binding write.
/// The destination and authority policy remain the adapter's responsibility.
/// A failed write cannot publish the replacement operand stack. Void return
/// is distinct from an ordinary transition. A transition is single-use.</summary>
internal sealed class RuntimePreparedInstruction<T>(int nextPc, List<T> stack,
    T? written, bool returning, T? result) where T : class
{
    private bool applied;
    internal int NextPc { get; } = nextPc;
    internal bool Returning { get; } = returning;
    internal T? Result { get; } = result;

    internal List<T> Apply(Action<T>? write = null)
    {
        if (applied) throw new InvalidOperationException("Instruction transition already applied.");
        if (written is not null && write is null)
            throw new InvalidOperationException("Prepared binding write has no destination.");
        applied = true;
        if (written is not null) write!(written);
        return stack;
    }
}
