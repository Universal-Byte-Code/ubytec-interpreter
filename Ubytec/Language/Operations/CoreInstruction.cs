namespace Ubytec.Language.Operations;

/// <summary>Internal execution vocabulary, not a wire encoding. Frontends
/// resolve their own operands and control targets before applying these
/// transitions. The kernel never inspects or encodes an operand's identity.</summary>
internal enum CoreInstructionKind { Nop, Push, Load, Store, Initialize, Discard, BranchFalse, Select, Jump, Stack, Scalar, Return, Trap }

// Optional representation-level cell movement. The kernel owns all opcode
// semantics, stack limits and depth checks; the backing only moves a cell.
internal interface IRuntimeStackMoves
{
    void CopyCellToTop(int index);
    void MoveCellToTop(int index);
}

internal readonly record struct CoreInstruction(CoreInstructionKind Kind, int Argument = 0, byte Opcode = 0)
{
    internal static bool IsStack(byte opcode) => opcode is 0x0D or >= 0x12 and <= 0x1E;

    internal static T Pop<T>(IList<T> stack)
    {
        if (stack.Count == 0) throw new InvalidOperationException("Evaluation stack underflow.");
        T value = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return value;
    }

    // Return extraction shares validation and pop order for all value and
    // reference representations. A void return does not call this method.
    internal static T TakeReturn<T>(IList<T> stack, Func<T>? input = null, Func<T, T>? normalize = null)
    {
        if (input is null && stack.Count == 0)
            throw new InvalidOperationException("Evaluation stack underflow.");
        T value = input is null ? stack[^1] : input();
        if (normalize is not null) value = normalize(value);
        if (input is null) stack.RemoveAt(stack.Count - 1);
        return value;
    }

    internal static void Reserve<T>(IList<T> stack, int count, int limit)
    {
        if (count < 0 || count > limit - stack.Count)
            throw new InvalidOperationException("Evaluation stack limit.");
    }

    // The same transition operates on ordinary cells, typed operands or
    // semantic stack types. All memory/authority policy belongs to the adapter.
    internal int Apply<T>(IList<T> stack, int nextPc, int limit = int.MaxValue,
        Func<T>? input = null, Func<T>? read = null, Action<T>? write = null,
        Func<T, bool>? truth = null, Func<T, int>? select = null)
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
            case CoreInstructionKind.Store:
                if (stack.Count == 0) throw new InvalidOperationException("Evaluation stack underflow.");
                write!(stack[^1]);
                stack.RemoveAt(stack.Count - 1);
                break;
            case CoreInstructionKind.Discard:
                if (input is not null) _ = input();
                else
                {
                    if (stack.Count == 0) throw new InvalidOperationException("Evaluation stack underflow.");
                    stack.RemoveAt(stack.Count - 1);
                }
                break;
            case CoreInstructionKind.BranchFalse:
                if (input is not null) return truth!(input()) ? nextPc : Argument;
                if (stack.Count == 0) throw new InvalidOperationException("Evaluation stack underflow.");
                bool taken = truth!(stack[^1]);
                stack.RemoveAt(stack.Count - 1);
                return taken ? nextPc : Argument;
            case CoreInstructionKind.Select:
                if (input is not null) return select!(input());
                if (stack.Count == 0) throw new InvalidOperationException("Evaluation stack underflow.");
                int destination = select!(stack[^1]);
                stack.RemoveAt(stack.Count - 1);
                return destination;
            case CoreInstructionKind.Jump: return Argument;
            case CoreInstructionKind.Stack: ApplyStack(stack, Opcode, Argument, limit); break;
            default: throw new InvalidOperationException("Instruction requires an activation boundary.");
        }
        return nextPc;
    }

    private static void ApplyStack<T>(IList<T> stack, byte opcode, int index, int limit)
    {
        void Need(int count)
        {
            if (count > stack.Count || count < 0)
                throw new InvalidOperationException("Evaluation stack underflow.");
        }
        void CopyCell(int position)
        {
            if (stack is IRuntimeStackMoves moves) moves.CopyCellToTop(position);
            else stack.Add(stack[position]);
        }
        void MoveCell(int position)
        {
            if (stack is IRuntimeStackMoves moves) moves.MoveCellToTop(position);
            else
            {
                T value = stack[position];
                stack.RemoveAt(position);
                stack.Add(value);
            }
        }
        void Copy(int depth, int count)
        {
            Need(depth);
            Reserve(stack, count, limit);
            int start = stack.Count - depth;
            for (int i = 0; i < count; i++) CopyCell(start + i);
        }
        void Rotate(int depth, int count)
        {
            Need(depth);
            int start = stack.Count - depth;
            for (int i = 0; i < count; i++) MoveCell(start);
        }
        switch (opcode)
        {
            case 0x0D: stack.Clear(); break;
            case 0x12: Need(1); stack.RemoveAt(stack.Count - 1); break;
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
                if (opcode == 0x1D) { Reserve(stack, 1, limit); CopyCell(position); }
                else if (opcode == 0x1E) MoveCell(position);
                else stack.RemoveAt(position);
                break;
            default: throw new InvalidOperationException("Unsupported stack operation.");
        }
    }
}

/// <summary>Result of one core operation in a private turn workspace.</summary>
internal readonly record struct RuntimeInstructionResult<T>(int NextPc, bool Returning = false, T? Result = null, bool Faulted = false)
    where T : class;

// A frame owns its monotonically increasing workspace generation. Carry the
// exact token by value instead of allocating a closure for each instruction.
internal interface IRuntimeWorkspaceGeneration
{
    bool IsCurrent(ulong generation);
}

/// <summary>One private operand stack per turn, independent of the instruction count.
/// Adapters resolve reads and writes against their own admitted workspace.
/// Source execution uses this inside its authorized commit; wire preparation
/// uses only its forked binding bank. A sealed workspace cannot be reused.</summary>
internal sealed class RuntimeInstructionWorkspace<T> : RuntimePreparedFrame<T>, IList<T> where T : class
{
    private readonly bool leaseStack;

    internal RuntimeInstructionWorkspace(IReadOnlyList<T> stack, object owner, int startPc)
        : base(owner, startPc, new List<T>(stack), null, 0) { }

    internal RuntimeInstructionWorkspace(IList<T> scratch, object owner, int startPc, Func<bool> current)
        : base(owner, startPc, scratch, current, 0) { }

    internal RuntimeInstructionWorkspace(IList<T> scratch, IRuntimeWorkspaceGeneration owner, int startPc, ulong generation,
        bool leaseStack = false)
        : base(owner, startPc, scratch, null, generation)
    {
        if (generation == 0) throw new ArgumentOutOfRangeException(nameof(generation));
        this.leaseStack = leaseStack;
    }

    internal IList<T> Stack
    {
        get
        {
            var values = CheckedValues;
            return leaseStack ? this : values;
        }
    }

    // For reusable storage, return the workspace itself as the list lease.
    // Even an IList captured before Seal cannot write into a later turn.
    T IList<T>.this[int index] { get => CheckedValues[index]; set => CheckedValues[index] = value; }
    int ICollection<T>.Count => CheckedValues.Count;
    bool ICollection<T>.IsReadOnly => CheckedValues.IsReadOnly;
    void ICollection<T>.Add(T item) => CheckedValues.Add(item);
    void ICollection<T>.Clear() => CheckedValues.Clear();
    bool ICollection<T>.Contains(T item) => CheckedValues.Contains(item);
    void ICollection<T>.CopyTo(T[] array, int index) => CheckedValues.CopyTo(array, index);
    bool ICollection<T>.Remove(T item) => CheckedValues.Remove(item);
    int IList<T>.IndexOf(T item) => CheckedValues.IndexOf(item);
    void IList<T>.Insert(int index, T item) => CheckedValues.Insert(index, item);
    void IList<T>.RemoveAt(int index) => CheckedValues.RemoveAt(index);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => Enumerate().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => Enumerate().GetEnumerator();

    private IEnumerable<T> Enumerate()
    {
        using var iterator = CheckedValues.GetEnumerator();
        while (true)
        {
            _ = CheckedValues;
            if (!iterator.MoveNext()) yield break;
            yield return iterator.Current;
        }
    }

    internal RuntimeInstructionResult<T> Execute(CoreInstruction operation, int nextPc,
        int limit = int.MaxValue, Func<T>? input = null, Func<T>? read = null,
        Action<T>? write = null, Func<T, bool>? truth = null,
        bool returnsValue = true, Func<T, T>? normalizeReturn = null,
        Func<IList<T>, byte, bool>? scalar = null, Func<T, int>? select = null)
    {
        var values = Stack;
        if (operation.Kind == CoreInstructionKind.Trap)
            return new(nextPc, Faulted: true);
        if (operation.Kind == CoreInstructionKind.Scalar)
            return new(nextPc, Faulted: !(scalar ?? throw new InvalidOperationException("Missing scalar policy."))(values, operation.Opcode));
        if (operation.Kind != CoreInstructionKind.Return)
            return new(operation.Apply(values, nextPc, limit, input, write: write, read: read, truth: truth, select: select));
        return new(nextPc, true, returnsValue ? CoreInstruction.TakeReturn(values, input, normalizeReturn) : null);
    }

    internal RuntimePreparedFrame<T> Seal(int nextPc)
    {
        SealForTransfer(nextPc);
        return this;
    }
}

/// <summary>Single-use transfer of a prepared operand stack to its originating frame.
/// Open workspaces transition into this receipt without allocating another object.
/// The original PC and generation guard against stale or foreign commits.</summary>
internal class RuntimePreparedFrame<T> where T : class
{
    private readonly object owner;
    private readonly int startPc;
    private readonly Func<bool>? current;
    private readonly ulong generation;
    private IList<T>? working;
    private int nextPc;
    private bool sealedForTransfer;

    private protected RuntimePreparedFrame(object owner, int startPc, IList<T> stack,
        Func<bool>? current, ulong generation)
    {
        this.owner = owner;
        this.startPc = startPc;
        working = stack;
        this.current = current;
        this.generation = generation;
    }

    // Preserve the standalone already-sealed receipt constructor.
    internal RuntimePreparedFrame(object owner, int startPc, int nextPc, IList<T> stack,
        Func<bool>? current = null, ulong generation = 0)
        : this(owner, startPc, stack, current, generation)
    {
        this.nextPc = nextPc;
        sealedForTransfer = true;
    }

    private bool IsCurrent() =>
        (generation == 0 || ((IRuntimeWorkspaceGeneration)owner).IsCurrent(generation)) &&
        current?.Invoke() != false;

    private protected IList<T> CheckedValues =>
        !sealedForTransfer && IsCurrent() && working is { } values ? values
        : throw new InvalidOperationException("Workspace already sealed or superseded.");

    private protected void SealForTransfer(int targetPc)
    {
        _ = CheckedValues;
        nextPc = targetPc;
        sealedForTransfer = true;
    }

    internal int NextPc => sealedForTransfer ? nextPc :
        throw new InvalidOperationException("Workspace has not been sealed.");

    internal IList<T> Take(object target, int currentPc)
    {
        if (!sealedForTransfer || !ReferenceEquals(owner, target) || currentPc != startPc || !IsCurrent())
            throw new InvalidOperationException("Prepared frame is unsealed, stale or foreign.");
        var values = working ?? throw new InvalidOperationException("Prepared frame already committed.");
        working = null;
        return values;
    }
}
