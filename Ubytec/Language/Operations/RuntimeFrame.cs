using Ubytec.Language.Portable;

namespace Ubytec.Language.Operations;

/// <summary>State common to every admitted managed activation. Backend-specific
/// storage and continuations are separate from the program counter and operand
/// stack. An unentered frame is a pending call, not a live identity.</summary>
internal abstract class RuntimeFrame<TPlan, TOperand>(TPlan plan)
{
    internal readonly TPlan Plan = plan;
    internal List<TOperand> Stack = [];
    internal int Pc;
    internal PortableActivationId? Activation;
}

/// <summary>Commit-owned activation stack. Prepare may read frames and clone
/// private state, but only commit may add or remove an invocation. The caller
/// must publish and validate identity/lifetime transitions before closing.</summary>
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

    internal void Close(TFrame frame, bool aborted, Action<TFrame>? resume, Action complete)
    {
        if (Count == 0 || !ReferenceEquals(frame, Peek()))
            throw new InvalidOperationException("Activation is not the current frame.");
        frames.Pop();
        if (Count == 0) complete();
        else if (!aborted) resume?.Invoke(Peek());
    }
}
