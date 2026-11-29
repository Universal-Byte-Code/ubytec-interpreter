using Ubytec.Language.Portable;

namespace Ubytec.Language.Operations;

/// <summary>State common to every admitted managed activation. Backend-specific
/// storage and continuations are separate from the program counter and operand
/// stack. An unentered frame is a pending call, not a live identity.</summary>
internal abstract class RuntimeFrame<TPlan, TOperand>(TPlan plan) where TOperand : class
{
    internal readonly TPlan Plan = plan;
    internal List<TOperand> Stack = [];
    internal int Pc;
    internal PortableActivationId? Activation;
    internal readonly RuntimeReturnContinuation<TOperand> ReturnContinuation = new();
    internal readonly RuntimeScopeStack ScopeStack = new();
    internal readonly Dictionary<int, PortableScopedBindingInstanceId> Owned = [];
}

/// <summary>One suspended call per activation. The adapter validates the result
/// before retirement and delivers it only after the callee has been retired.
/// Null is a void result, not the absence of a continuation.</summary>
internal sealed class RuntimeReturnContinuation<T> where T : class
{
    private Action<T?>? accept;
    private Action<T?>? validate;
    internal bool IsSuspended => accept is not null;

    internal void RequireAvailable()
    {
        if (IsSuspended) throw new InvalidOperationException("Activation already awaits a call.");
    }

    internal void Suspend(Action<T?> acceptResult, Action<T?>? validateResult = null)
    {
        RequireAvailable();
        ArgumentNullException.ThrowIfNull(acceptResult);
        accept = acceptResult;
        validate = validateResult;
    }

    internal void Validate(T? result)
    {
        if (!IsSuspended) throw new InvalidOperationException("Activation has no suspended call.");
        validate?.Invoke(result);
    }

    // Commit-only delivery after successful validation. Clear before invoking
    // the adapter so even reentrant code cannot deliver this result twice.
    internal void Resume(T? result)
    {
        var deliver = accept ?? throw new InvalidOperationException("Activation has no suspended call.");
        Cancel();
        deliver(result);
    }

    internal void Cancel()
    {
        accept = null;
        validate = null;
    }
}

/// <summary>A resolved invocation with a snapshot of the ordered operands.
/// Resolving a target and preparing arguments does not create an activation.
/// The source and wire adapters decide when to admit the invocation.</summary>
internal sealed class RuntimeCall<TTarget, TOperand>
{
    internal TTarget Target { get; }
    internal IReadOnlyList<TOperand> Arguments { get; }

    internal RuntimeCall(TTarget target, IReadOnlyList<TOperand> arguments)
    {
        Target = target;
        Arguments = Array.AsReadOnly(arguments.ToArray());
    }

    internal static RuntimeCall<TTarget, TOperand> FromStack(TTarget target,
        List<TOperand> stack, int arity)
    {
        if (arity < 0 || arity > stack.Count)
            throw new InvalidOperationException("Invalid invocation argument count.");
        int start = stack.Count - arity;
        var call = new RuntimeCall<TTarget, TOperand>(target, stack.GetRange(start, arity));
        stack.RemoveRange(start, arity);
        return call;
    }
}

/// <summary>Commit-owned activation stack. Prepare may read frames and clone
/// private state, but only commit may add or remove an invocation. The observer
/// publishes and validates identity/lifetime transitions before the frame is removed.</summary>
internal sealed class RuntimeActivations<TFrame> where TFrame : class
{
    private readonly Stack<TFrame> frames = new();
    internal int Count => frames.Count;
    internal TFrame Peek() => frames.Peek();
    internal bool TryPeek(out TFrame frame) => frames.TryPeek(out frame!);
    internal TFrame Caller => frames.Count >= 2 ? frames.Skip(1).First()
        : throw new InvalidOperationException("No suspended caller.");

    internal void RequireSpace(int maxDepth)
    {
        if (maxDepth <= 0 || Count >= maxDepth)
            throw new InvalidOperationException("Activation depth limit.");
    }

    internal void Enter(TFrame frame, int maxDepth)
    {
        RequireSpace(maxDepth);
        frames.Push(frame);
    }

    internal void Close(TFrame frame, bool aborted, Action<TFrame>? resume, Action complete) =>
        CloseObserved(frame, aborted, () => true, resume, complete);

    // Check LIFO before publishing retirement. If observation fails, keep the
    // frame and its suspended caller intact; never deliver an aborted result.
    internal TObservation CloseObserved<TObservation>(TFrame frame, bool aborted,
        Func<TObservation> observe, Action<TFrame>? resume, Action complete, Action<TFrame>? cancel = null)
    {
        if (Count == 0 || !ReferenceEquals(frame, Peek()))
            throw new InvalidOperationException("Activation is not the current frame.");
        TObservation observation = observe();
        frames.Pop();
        if (Count == 0) complete();
        else if (aborted) cancel?.Invoke(Peek());
        else resume?.Invoke(Peek());
        return observation;
    }
}
