using Ubytec.Language.Portable;

namespace Ubytec.Language.Operations;

/// <summary>Optional commit-owned evaluation storage. Snapshot produces a
/// private turn workspace, never an alias of live storage.</summary>
internal interface IRuntimeStackBacking<T> : IList<T> where T : class
{
    List<T> Snapshot();
    void Replace(IReadOnlyList<T> values);
    void Append(T value);
    void CopyFrom(IRuntimeStackBacking<T> source);
}

// Only managed experimental backings opt in. Guarded/native backings keep
// their original workspace and confidentiality contracts.
internal interface IRuntimeDifferentialStack<T> : IRuntimeStackBacking<T>, IReadOnlyList<T> where T : class
{
    void EnsureCapacity(int capacity);
    void RemoveSuffix(int count);
    void RotateSuffix(int depth, int count);
    void CopyCellToTop(int index);
    void AppendPublicScalar(RuntimeCellValue value);
}

/// <summary>State common to every admitted managed activation. Backend-specific
/// storage and continuations are separate from the program counter and operand
/// stack. An unentered frame is a pending call, not a live identity.</summary>
internal abstract class RuntimeFrame<TPlan, TOperand> : IRuntimeWorkspaceGeneration where TOperand : class
{
    internal readonly TPlan Plan;
    private TOperand[]? ownedArguments;
    private readonly bool reuseManagedScratch;
    private readonly bool swapLocalScratch;

    protected RuntimeFrame(TPlan plan, IReadOnlyList<TOperand> arguments, bool borrowArguments = false,
        bool reuseManagedScratch = false, bool swapLocalScratch = false)
    {
        Plan = plan;
        this.reuseManagedScratch = reuseManagedScratch;
        this.swapLocalScratch = reuseManagedScratch && swapLocalScratch;
        Arguments = borrowArguments ? arguments : Array.AsReadOnly(ownedArguments = arguments.ToArray());
    }

    private void EraseOwnedArguments()
    {
        if (ownedArguments is not null) Array.Clear(ownedArguments);
        ownedArguments = null;
    }
    internal List<TOperand> Stack = [];
    private IRuntimeStackBacking<TOperand>? stackBacking;
    private IRuntimeStackBacking<TOperand>? stackScratch;
    private IRuntimeDifferentialStack<TOperand>? differentialStack;
    protected IReadOnlyList<TOperand> LocalStack => differentialStack is { } backing ? backing : Stack;
    private int LocalCount => differentialStack is { } backing ? ((IReadOnlyList<TOperand>)backing).Count : Stack.Count;
    private ulong workspaceGeneration;
    bool IRuntimeWorkspaceGeneration.IsCurrent(ulong generation) => workspaceGeneration == generation;
    private List<TOperand>? managedScratch;
    private ulong sealedLocalGeneration;
    private bool sealedLocalUnchanged;
    private bool sealedLocalSuffix;
    private int suffixCount, suffixRemove;
    private int suffixRotateDepth, suffixRotateCount;
    private int suffixIndexedRemoveDepth;
    private int suffixCopyDepth, suffixCopyCount;
    private TOperand? suffixValue;
    private RuntimeCellValue suffixScalar;
    private bool suffixHasScalar;

    private void ClearLocalSuffix()
    {
        sealedLocalSuffix = false;
        suffixCount = suffixRemove = 0;
        suffixRotateDepth = suffixRotateCount = suffixIndexedRemoveDepth = 0;
        suffixCopyDepth = suffixCopyCount = 0;
        suffixValue = null;
        suffixScalar = default;
        suffixHasScalar = false;
    }

    internal readonly record struct LocalWorkspaceReceipt(
        RuntimeFrame<TPlan, TOperand>? Owner, ulong Generation, int StartPc, int NextPc)
    {
        internal bool IsPresent => Owner is not null;
    }

    // Only closed, trusted adapter operations may borrow this scratch.
    // The static callback must not retain it, invoke host code, or expose
    // it to a guest. The caller receives a value receipt, not the list.
    protected (LocalWorkspaceReceipt Receipt, TResult Result) PrepareLocalWorkspace<TState, TResult>(
        TState state, Func<TState, List<TOperand>, (int NextPc, TResult Result)> apply)
    {
        ulong generation;
        int pc;
        using (PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.WorkspaceOpen))
        {
            RequireExecutable();
            if (!reuseManagedScratch || (stackBacking is not null && differentialStack is null))
                throw new InvalidOperationException("Local workspace requires managed reusable scratch.");
            generation = checked(++workspaceGeneration);
            sealedLocalGeneration = 0;
            sealedLocalUnchanged = false;
            ClearLocalSuffix();
            pc = Pc;
            managedScratch ??= new List<TOperand>();
            managedScratch.Clear();
            if (differentialStack is null) managedScratch.AddRange(Stack);
            else managedScratch.AddRange(differentialStack);
        }
        try
        {
            var result = apply(state, managedScratch);
            if (workspaceGeneration != generation || Pc != pc)
                throw new InvalidOperationException("Local preparation changed its frame.");
            sealedLocalGeneration = generation;
            return (new(this, generation, pc, result.NextPc), result.Result);
        }
        catch
        {
            DiscardWorkspace();
            throw;
        }
    }

    // Only the closed adapter's admitted stack-invariant operations may
    // use this receipt. No list or speculative operand escapes preparation.
    protected LocalWorkspaceReceipt PrepareUnchangedLocalWorkspace(int nextPc)
    {
        using var phase = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.WorkspaceOpen);
        RequireExecutable();
        if (!reuseManagedScratch || (stackBacking is not null && differentialStack is null))
            throw new InvalidOperationException("Local workspace requires managed reusable scratch.");
        ulong generation = checked(++workspaceGeneration);
        // Revoke any previously borrowed scratch before clearing it.
        managedScratch?.Clear();
        ClearLocalSuffix();
        sealedLocalUnchanged = true;
        sealedLocalGeneration = generation;
        return new(this, generation, Pc, nextPc);
    }

    // Bounded suffix edit for the closed adapter. Computing the edit
    // does not mutate live operands; reserve capacity before publication.
    protected LocalWorkspaceReceipt PrepareLocalSuffix(int nextPc, int remove, TOperand? append)
    {
        using var phase = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.WorkspaceOpen);
        RequireExecutable();
        if (!reuseManagedScratch || (stackBacking is not null && differentialStack is null) || remove < 0 ||
            remove > 2 || remove > LocalCount)
            throw new InvalidOperationException("Invalid local suffix workspace.");
        ulong generation = checked(++workspaceGeneration);
        sealedLocalGeneration = 0;
        sealedLocalUnchanged = false;
        ClearLocalSuffix();
        managedScratch?.Clear();
        int count = LocalCount;
        if (append is not null)
        {
            int capacity = checked(count - remove + 1);
            if (differentialStack is null) Stack.EnsureCapacity(capacity);
            else differentialStack.EnsureCapacity(capacity);
        }
        suffixCount = count;
        suffixRemove = remove;
        suffixValue = append;
        sealedLocalSuffix = true;
        sealedLocalGeneration = generation;
        return new(this, generation, Pc, nextPc);
    }

    // Scalar result stays by value from speculative calculation to commit.
    // It cannot enter a guarded/native backing or carry a secret label.
    protected LocalWorkspaceReceipt PrepareLocalPublicScalar(int nextPc, int remove, RuntimeCellValue value)
    {
        if (differentialStack is null || value.Visibility != PortableEventVisibility.Public ||
            remove is < 1 or > 2)
            throw new InvalidOperationException("Invalid inline scalar workspace.");
        var receipt = PrepareLocalSuffix(nextPc, remove, null);
        suffixScalar = value;
        suffixHasScalar = true;
        return receipt;
    }

    // A small rotation contains no speculative operand references. Its
    // coordinates belong to this exact sealed stack generation.
    protected LocalWorkspaceReceipt PrepareLocalRotation(int nextPc, int depth, int count)
    {
        if (depth < 2 || depth > 6 || depth > LocalCount ||
            count < 1 || count >= depth)
            throw new InvalidOperationException("Invalid local rotation workspace.");
        var receipt = PrepareLocalSuffix(nextPc, 0, null);
        suffixRotateDepth = depth;
        suffixRotateCount = count;
        return receipt;
    }

    // Indexed edits keep only an exact depth, never a speculative copy
    // of the affected segment. Moving a cell cannot grow the live list.
    protected LocalWorkspaceReceipt PrepareLocalIndexedEdit(int nextPc, int depth, bool move)
    {
        if (depth < 1 || depth > LocalCount)
            throw new InvalidOperationException("Invalid local indexed workspace.");
        var receipt = PrepareLocalSuffix(nextPc, 0, null);
        if (move)
        {
            if (depth > 1)
            {
                suffixRotateDepth = depth;
                suffixRotateCount = 1;
            }
        }
        else suffixIndexedRemoveDepth = depth;
        return receipt;
    }

    // Copy an admitted range of one or two original cells directly in
    // the managed backing. No operand materialization during preparation.
    protected LocalWorkspaceReceipt PrepareLocalInlineCopy(int nextPc, int depth, int count)
    {
        if (differentialStack is null || depth < 1 || depth > LocalCount ||
            count is < 1 or > 2 || count > depth)
            throw new InvalidOperationException("Invalid inline copy workspace.");
        var receipt = PrepareLocalSuffix(nextPc, 0, null);
        try
        {
            differentialStack.EnsureCapacity(checked(LocalCount + count));
            suffixCopyDepth = depth;
            suffixCopyCount = count;
            return receipt;
        }
        catch
        {
            DiscardWorkspace();
            throw;
        }
    }

    internal void ValidateLocalWorkspace(LocalWorkspaceReceipt receipt)
    {
        RequireExecutable();
        if (!reuseManagedScratch || (stackBacking is not null && differentialStack is null) || (!sealedLocalUnchanged && !sealedLocalSuffix && managedScratch is null) ||
            (sealedLocalSuffix && LocalCount != suffixCount) ||
            !ReferenceEquals(receipt.Owner, this) || receipt.Generation == 0 ||
            receipt.Generation != workspaceGeneration || receipt.Generation != sealedLocalGeneration ||
            receipt.StartPc != Pc)
            throw new InvalidOperationException("Stale, foreign or consumed local workspace.");
    }

    internal void CommitLocalWorkspace(LocalWorkspaceReceipt receipt)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.WorkspaceCommit);
        ValidateLocalWorkspace(receipt);
        CommitLocalWorkspaceCore(receipt);
    }

    // Only the closed adapter may use this after complete validation and
    // synchronous primary publication. Neither the coordinator nor region
    // metadata operations can change the private frame's backing or scratch.
    // Recheck the live activation, single-use generation, exact owner/PC
    // and suffix size; no unchecked commit is exposed to other callers.
    protected void CommitPrevalidatedLocalWorkspace(LocalWorkspaceReceipt receipt)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.WorkspaceCommit);
        RequireExecutable();
        if (!ReferenceEquals(receipt.Owner, this) || receipt.Generation == 0 ||
            receipt.Generation != workspaceGeneration || receipt.Generation != sealedLocalGeneration ||
            receipt.StartPc != Pc || (sealedLocalSuffix && LocalCount != suffixCount))
            throw new InvalidOperationException("Stale, foreign or consumed local workspace.");
        CommitLocalWorkspaceCore(receipt);
    }

    private void CommitLocalWorkspaceCore(LocalWorkspaceReceipt receipt)
    {
        workspaceGeneration = checked(workspaceGeneration + 1);
        sealedLocalGeneration = 0;
        bool unchanged = sealedLocalUnchanged;
        sealedLocalUnchanged = false;
        if (unchanged)
        {
            Pc = receipt.NextPc;
            return;
        }
        if (sealedLocalSuffix)
        {
            int remove = suffixRemove;
            var append = suffixValue;
            int depth = suffixRotateDepth, rotate = suffixRotateCount;
            int indexedRemove = suffixIndexedRemoveDepth;
            int copyDepth = suffixCopyDepth, copyCount = suffixCopyCount;
            bool hasScalar = suffixHasScalar;
            var scalar = suffixScalar;
            ClearLocalSuffix();
            if (differentialStack is { } inline)
            {
                if (copyCount != 0)
                {
                    int start = LocalCount - copyDepth;
                    for (int i = 0; i < copyCount; ++i) inline.CopyCellToTop(start + i);
                }
                if (indexedRemove != 0) inline.RemoveAt(LocalCount - indexedRemove);
                if (depth != 0) inline.RotateSuffix(depth, rotate);
                if (remove != 0) inline.RemoveSuffix(remove);
                if (hasScalar) inline.AppendPublicScalar(scalar);
                else if (append is not null) inline.Append(append);
                Pc = receipt.NextPc;
                return;
            }
            if (indexedRemove != 0) Stack.RemoveAt(Stack.Count - indexedRemove);
            if (depth > 6)
            {
                int start = Stack.Count - depth;
                var value = Stack[start];
                Stack.RemoveAt(start);
                Stack.Add(value);
            }
            else if (depth != 0)
            {
                int start = Stack.Count - depth;
                for (int i = 0; i < rotate; i++)
                {
                    var first = Stack[start];
                    for (int j = start; j < Stack.Count - 1; j++) Stack[j] = Stack[j + 1];
                    Stack[^1] = first;
                }
            }
            if (remove != 0) Stack.RemoveRange(Stack.Count - remove, remove);
            if (append is not null) Stack.Add(append);
            Pc = receipt.NextPc;
            return;
        }
        if (differentialStack is { } backing)
        {
            backing.Replace(managedScratch!);
            managedScratch!.Clear();
        }
        else if (swapLocalScratch)
        {
            // Only the closed local adapter opts in. Its static callback
            // never retains the raw list; older generic leases have already
            // been revoked by generation. Exchange ownership, then erase
            // the former live references before another turn can prepare.
            var previous = Stack;
            Stack = managedScratch!;
            managedScratch = previous;
            managedScratch.Clear();
        }
        else
        {
            Stack.Clear();
            Stack.AddRange(managedScratch!);
            managedScratch!.Clear();
        }
        Pc = receipt.NextPc;
    }

    internal void AttachStackBacking(IRuntimeStackBacking<TOperand> backing,
        IRuntimeStackBacking<TOperand>? scratch = null)
    {
        ArgumentNullException.ThrowIfNull(backing);
        if (stackBacking is not null || Stack.Count != 0 || backing.Count != 0 || ReferenceEquals(backing, transferBacking))
            throw new InvalidOperationException("Stack backing requires a fresh empty activation.");
        if (scratch is not null && (ReferenceEquals(backing, scratch) || ReferenceEquals(scratch, transferBacking) || scratch.Count != 0))
            throw new InvalidOperationException("Scratch must be empty and independent.");
        stackBacking = backing;
        stackScratch = scratch;
        differentialStack = backing as IRuntimeDifferentialStack<TOperand>;
    }

    // Only after the admitted proposal has been consumed and workers joined.
    // Preserve PC, activation, lexical ownership and suspended continuation.
    internal void MigrateStackBacking(IRuntimeStackBacking<TOperand> backing,
        IRuntimeStackBacking<TOperand> scratch)
    {
        if (stackBacking is not null || backing.Count != 0 || scratch.Count != 0 ||
            ReferenceEquals(backing, scratch) || ReferenceEquals(backing, transferBacking) ||
            ReferenceEquals(scratch, transferBacking))
            throw new InvalidOperationException("Migration requires independent empty storage.");
        ulong generation = checked(workspaceGeneration + 1);
        backing.Replace(Stack);
        ClearLocalSuffix();
        managedScratch?.Clear();
        managedScratch = null;
        Stack.Clear();
        stackBacking = backing;
        stackScratch = scratch;
        differentialStack = backing as IRuntimeDifferentialStack<TOperand>;
        workspaceGeneration = generation;
    }

    internal void ReserveStack(int count, int limit)
    {
        if (count < 0 || count > limit - (stackBacking?.Count ?? Stack.Count))
            throw new InvalidOperationException("Evaluation stack limit.");
    }

    internal void AppendStack(TOperand value)
    {
        if (stackBacking is null) Stack.Add(value);
        else stackBacking.Append(value);
    }
    internal int Pc;
    internal PortableActivationId? Activation;
    internal readonly RuntimeReturnContinuation<TOperand> ReturnContinuation = new();
    internal readonly RuntimeScopeStack ScopeStack = new();
    internal readonly Dictionary<int, PortableScopedBindingInstanceId> Owned = [];
    internal IReadOnlyList<TOperand>? Arguments { get; private set; }
    internal bool Returning { get; private set; }
    private TOperand? returned;
    private IRuntimeStackBacking<TOperand>? transferBacking;
    internal TOperand? Returned => transferBacking is null ? returned :
        Returning && transferBacking.Count != 0 ? transferBacking[0] : null;

    // The adapter owns this backing. Only pending arguments or a pending
    // return occupy it, never both; entry clears the argument payload.
    internal void AttachTransferBacking(IRuntimeStackBacking<TOperand> backing)
    {
        ArgumentNullException.ThrowIfNull(backing);
        if (Activation is not null || Arguments is null || transferBacking is not null ||
            backing.Count != 0 || ReferenceEquals(backing, stackBacking) || ReferenceEquals(backing, stackScratch) ||
            backing is not IReadOnlyList<TOperand> readOnly)
            throw new InvalidOperationException("Transfer backing requires a fresh pending activation.");
        if (Arguments is IRuntimeStackBacking<TOperand> native) backing.CopyFrom(native);
        else backing.Replace(Arguments);
        transferBacking = backing;
        EraseOwnedArguments();
        Arguments = readOnly;
    }

    internal void MigrateTransferBacking(IRuntimeStackBacking<TOperand> backing)
    {
        if (transferBacking is not null || backing.Count != 0 ||
            ReferenceEquals(backing, stackBacking) || ReferenceEquals(backing, stackScratch) ||
            backing is not IReadOnlyList<TOperand> readOnly)
            throw new InvalidOperationException("Migration requires independent empty transfer storage.");
        if (Arguments is { } args)
        {
            if (args is IRuntimeStackBacking<TOperand> native) backing.CopyFrom(native);
            else backing.Replace(args);
            EraseOwnedArguments();
            Arguments = readOnly;
        }
        else if (Returning && returned is { } result) backing.Append(result);
        returned = null;
        transferBacking = backing;
    }

    internal void CompleteEntry()
    {
        if (Activation is null || Arguments is null || ScopeStack.Count == 0)
            throw new InvalidOperationException("Activation root has not been admitted or entry already completed.");
        transferBacking?.Clear();
        EraseOwnedArguments();
        Arguments = null;
    }

    private void RequireExecutable()
    {
        if (Activation is null || Arguments is not null || Returning || ReturnContinuation.IsSuspended)
            throw new InvalidOperationException("Activation cannot execute in its current state.");
    }

    internal RuntimeInstructionWorkspace<TOperand> OpenWorkspace()
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.WorkspaceOpen);
        RequireExecutable();
        ulong generation = checked(++workspaceGeneration);
        ClearLocalSuffix();
        managedScratch?.Clear();
        if (reuseManagedScratch && stackBacking is null)
        {
            // The private list never becomes the committed stack. Every
            // exposed operation is mediated by this turn's revocable lease.
            managedScratch ??= new List<TOperand>();
            managedScratch.AddRange(Stack);
            return new(managedScratch, this, Pc, generation, leaseStack: true);
        }
        managedScratch = null;
        if (stackScratch is null)
        {
            managedScratch = stackBacking?.Snapshot() ?? new List<TOperand>(Stack);
            return new(managedScratch, this, Pc, generation);
        }
        stackScratch.Clear();
        stackScratch.CopyFrom(stackBacking!);
        return new(stackScratch, this, Pc, generation, leaseStack: differentialStack is not null);
    }

    // Revocation/repreparation happens after workers have joined. Invalidate
    // borrowed native workspaces before erasing them; live state is unchanged.
    internal void DiscardWorkspace()
    {
        workspaceGeneration = checked(workspaceGeneration + 1);
        ClearLocalSuffix();
        stackScratch?.Clear();
        managedScratch?.Clear();
        if (!reuseManagedScratch || (stackBacking is not null && differentialStack is null)) managedScratch = null;
    }

    // Session owner calls this only after the continuation's return value
    // was resolved and preparation workers joined. Native backing owners
    // still have to dispose their own allocations.
    internal void RetireManagedReferences()
    {
        workspaceGeneration = checked(workspaceGeneration + 1);
        ClearLocalSuffix();
        managedScratch?.Clear();
        managedScratch = null;
        Stack.Clear();
        differentialStack?.Clear();
        if (differentialStack is not null) stackScratch?.Clear();
        EraseOwnedArguments();
        Arguments = null;
        returned = null;
        ReturnContinuation.Cancel();
    }

    internal void CommitWorkspace(RuntimePreparedFrame<TOperand> prepared)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.WorkspaceCommit);
        RequireExecutable();
        var values = prepared.Take(this, Pc);
        if (stackBacking is null)
        {
            if (reuseManagedScratch)
            {
                if (!ReferenceEquals(values, managedScratch) || ReferenceEquals(values, Stack))
                    throw new InvalidOperationException("Prepared scratch does not belong to this frame.");
                // Revoke the lease before touching either list. Copy into the
                // stable live list; the old scratch never aliases live state.
                workspaceGeneration = checked(workspaceGeneration + 1);
                Stack.Clear();
                Stack.AddRange((List<TOperand>)values);
                values.Clear();
            }
            else
            {
                Stack.Clear();
                Stack = (List<TOperand>)values;
                managedScratch = null; // ownership transferred, not erased
                workspaceGeneration = checked(workspaceGeneration + 1);
            }
        }
        else if (ReferenceEquals(values, stackScratch))
        {
            stackBacking.CopyFrom(stackScratch!);
            stackScratch!.Clear();
            workspaceGeneration = checked(workspaceGeneration + 1);
        }
        else
        {
            stackBacking.Replace((IReadOnlyList<TOperand>)values);
            values.Clear();
            managedScratch = null;
            workspaceGeneration = checked(workspaceGeneration + 1);
        }
        Pc = prepared.NextPc;
    }

    internal void RequestReturn(TOperand? result)
    {
        if (Activation is null || Arguments is not null || Returning || ReturnContinuation.IsSuspended)
            throw new InvalidOperationException("Activation cannot return in its current state.");
        if (transferBacking is null) returned = result;
        else
        {
            if (transferBacking.Count != 0) throw new InvalidOperationException("Pending transfer was not erased.");
            if (result is not null) transferBacking.Append(result);
        }
        Returning = true;
    }
}

/// <summary>Execution-level lifecycle shared by adapters. The adapter owns
/// publication of the fault/termination boundary, not the state transition
/// rules. A fault is pending until it has actually been published.</summary>
internal enum RuntimeExecutionPhase { Pending, Running, FaultPending, Aborting, TerminationPending, Terminated }

internal enum RuntimeTurnKind
{
    Start, Enter, Scope, Execute, Return, Fault, Abort, Terminate,
    Call, ReturnPending, ScopeTransfer, Trap
}

internal readonly record struct RuntimeTurnDecision(RuntimeTurnKind Kind, RuntimeScopeStep Scope = default);
internal readonly record struct RuntimeFrameIntent(IReadOnlyList<int>? Target, bool ImplicitReturn = false, int? Reenter = null);

// One gate per trusted context. A value receipt cannot be revived by
// copying it, revisiting its PC, or opening another speculative turn.
internal sealed class RuntimeLocalTurnGate
{
    private ulong generation;
    private bool consumed;
    internal ulong Begin()
    {
        generation = checked(generation + 1);
        consumed = false;
        return generation;
    }
    internal void Consume(ulong receipt)
    {
        if (receipt == 0 || receipt != generation || consumed)
            throw new InvalidOperationException("Stale or consumed local turn.");
        consumed = true;
    }
}

/// <summary>One prepared semantic turn. Metadata belongs to the representation
/// and its ledger projection; stack, writes, invocation and return operands
/// belong to the execution kernel. Preparation never grants commit authority.</summary>
internal sealed class RuntimePreparedTurn<TPlan, TOperand, TBindings, TMetadata>(
    RuntimeTurnDecision decision, TMetadata metadata, int? pc = null,
    RuntimePreparedFrame<TOperand>? workspace = null, TBindings? bindings = null,
    TOperand? result = null, RuntimeCall<TPlan, TOperand>? invocation = null,
    Func<TOperand?>? readResult = null)
    where TOperand : class where TBindings : class
{
    internal RuntimeTurnDecision Decision { get; } = decision;
    internal TMetadata Metadata { get; } = metadata;
    internal RuntimePreparedFrame<TOperand>? Workspace { get; } = workspace;
    internal TBindings? Bindings { get; } = bindings;
    internal TOperand? Result => readResult is null ? result : readResult();
    internal RuntimeCall<TPlan, TOperand>? Invocation { get; } = invocation;
    private bool applied;

    // The coordinator authorizes the turn before the adapter invokes this.
    // Validate the overlay before transferring ownership of the operand stack.
    internal void ApplyState(RuntimeFrame<TPlan, TOperand> frame,
        Action<TBindings> validate, Action<TBindings> commit)
    {
        using var phaseProfile = PortableExecutionPhaseProfile.Enter(PortableExecutionPhaseProfile.Phase.ApplyState);
        if (applied) throw new InvalidOperationException("Prepared turn already applied.");
        if (Workspace is null && pc is int expected && frame.Pc != expected)
            throw new InvalidOperationException("Lifecycle turn changed the program counter.");
        if (Workspace is not null && pc is int target && Workspace.NextPc != target)
            throw new InvalidOperationException("Prepared turn and workspace disagree.");
        if (Bindings is { } update) validate(update);
        if (Workspace is { } state) frame.CommitWorkspace(state);
        if (Bindings is { } writes) commit(writes);
        applied = true;
    }
}

internal sealed class RuntimeExecutionContext<TFrame, TOperand> where TFrame : class where TOperand : class
{
    internal readonly RuntimeActivations<TFrame> Frames = new();
    internal RuntimeExecutionPhase Phase { get; private set; }
    internal TOperand? Result { get; private set; }

    // A trusted result collector consumes the completed result after ordered
    // termination. Never retain the boxed operand for the rest of the batch.
    internal TOperand? TakeCompletedResult()
    {
        if (Phase != RuntimeExecutionPhase.Terminated)
            throw new InvalidOperationException("Result requires a terminated context.");
        var result = Result;
        Result = null;
        return result;
    }

    // Read-only frontier selection. No identity, storage or continuation
    // mutation is permitted here, even for a serial preparation worker.
    internal RuntimeTurnDecision PlanTurn<TPlan>(Func<TFrame, RuntimeFrame<TPlan, TOperand>> view,
        Func<TFrame, RuntimeFrameIntent> intent)
    {
        switch (Phase)
        {
            case RuntimeExecutionPhase.Pending: return new(RuntimeTurnKind.Start);
            case RuntimeExecutionPhase.FaultPending: return new(RuntimeTurnKind.Fault);
            case RuntimeExecutionPhase.TerminationPending: return new(RuntimeTurnKind.Terminate);
            case RuntimeExecutionPhase.Terminated: throw new InvalidOperationException("Context already terminated.");
        }
        var active = Frames.Peek();
        var frame = view(active);
        if (frame.Activation is null) return new(RuntimeTurnKind.Enter);
        bool aborting = Phase == RuntimeExecutionPhase.Aborting;
        RuntimeFrameIntent next = aborting || frame.Returning || frame.Arguments is not null
            ? default : intent(active);
        bool closing = aborting || frame.Returning || next.ImplicitReturn;
        IReadOnlyList<int>? target = aborting ? [] : frame.Arguments is not null ? [-1] :
            closing ? [] : next.Target;
        if (target is not null)
        {
            var step = frame.ScopeStack.Next(target, closing ? null : next.Reenter);
            if (step.Change != RuntimeScopeChange.None) return new(RuntimeTurnKind.Scope, step);
        }
        if (aborting) return new(RuntimeTurnKind.Abort);
        if (frame.Returning || next.ImplicitReturn) return new(RuntimeTurnKind.Return);
        return new(RuntimeTurnKind.Execute);
    }

    // One commit dispatcher for all admitted representations. Adapter callbacks
    // supply storage policy, frame construction and ledger publication; the
    // kernel owns ordering, stack lifetime and continuation delivery.
    // Ordinary Execute has no lifecycle transition. Pass the adapter's
    // commit-local state by value instead of constructing a callback bundle.
    // The full dispatcher uses the same phase-checked execution primitive.
    internal void CommitExecuteTurn<TPlan, TBindings, TMetadata, TState>(
        RuntimePreparedTurn<TPlan, TOperand, TBindings, TMetadata> proposal,
        TState state, Action<TState, TFrame> apply)
        where TBindings : class =>
        CommitExecuteTurn(proposal.Decision, state, apply);

    internal void CommitExecuteTurn<TState>(RuntimeTurnDecision decision,
        TState state, Action<TState, TFrame> apply)
    {
        apply(state, RequireExecuteFrame(decision));
    }

    // Trusted ordered-commit adapter: share exactly the ordinary execution
    // phase and decision checks, without copying a callback state tuple.
    internal TFrame RequireExecuteFrame(RuntimeTurnDecision decision)
    {
        if (decision.Kind != RuntimeTurnKind.Execute)
            throw new InvalidOperationException("Expected an ordinary execute turn.");
        RequireRunningForInstruction();
        return Frames.Peek();
    }

    // Scope transitions occur in both running and aborting activations.
    // Share the phase guard with the generic boundary dispatcher.
    private void RequireLiveBoundary()
    {
        if (Phase is not (RuntimeExecutionPhase.Running or RuntimeExecutionPhase.Aborting))
            throw new InvalidOperationException("Context has no executable frontier.");
    }

    internal void CommitScopeTurn<TPlan, TBindings, TMetadata, TState>(
        RuntimePreparedTurn<TPlan, TOperand, TBindings, TMetadata> proposal,
        TState state, Action<TState, TFrame, RuntimeScopeStep> scope)
        where TBindings : class
    {
        if (proposal.Decision.Kind != RuntimeTurnKind.Scope)
            throw new InvalidOperationException("Expected a scope turn.");
        RequireLiveBoundary();
        scope(state, Frames.Peek(), proposal.Decision.Scope);
    }

    private void RequireRunningForInstruction()
    {
        if (Phase != RuntimeExecutionPhase.Running)
            throw new InvalidOperationException("Cannot execute during abort.");
    }

    internal void CommitTurn<TPlan, TBindings, TMetadata>(
        RuntimePreparedTurn<TPlan, TOperand, TBindings, TMetadata> proposal,
        Func<TFrame, RuntimeFrame<TPlan, TOperand>> view, int maxDepth,
        Func<TFrame> root, Action<TFrame> enter, Action<TFrame, RuntimeScopeStep> scope,
        Action<TFrame> apply, Func<RuntimeCall<TPlan, TOperand>, TFrame> create,
        Action<TFrame, TOperand?> resume, Action<TFrame, TOperand?> validate,
        Action<TFrame, bool> retire, Action fault, Action terminate,
        Func<TOperand?>? admittedResult = null)
        where TBindings : class
    {
        // An adapter that publishes result evidence may supply its already
        // resolved commit-local operand. Never read the retired backing again.
        TOperand? ResolveResult() => admittedResult is null ? proposal.Result : admittedResult();
        switch (proposal.Decision.Kind)
        {
            case RuntimeTurnKind.Start:
                if (Phase != RuntimeExecutionPhase.Pending)
                    throw new InvalidOperationException("Context already started.");
                Start(root(), maxDepth);
                return;
            case RuntimeTurnKind.Fault:
                if (Phase != RuntimeExecutionPhase.FaultPending)
                    throw new InvalidOperationException("No pending fault.");
                fault();
                CommitFault();
                return;
            case RuntimeTurnKind.Terminate:
                if (Phase != RuntimeExecutionPhase.TerminationPending || Frames.Count != 0)
                    throw new InvalidOperationException("Context termination requires retirement of every activation.");
                terminate();
                Terminate();
                return;
        }
        RequireLiveBoundary();
        var active = Frames.Peek();
        var frame = view(active);
        switch (proposal.Decision.Kind)
        {
            case RuntimeTurnKind.Enter:
                if (Phase != RuntimeExecutionPhase.Running || frame.Activation is not null)
                    throw new InvalidOperationException("Activation cannot enter in its current state.");
                enter(active);
                break;
            case RuntimeTurnKind.Scope:
                scope(active, proposal.Decision.Scope);
                break;
            case RuntimeTurnKind.Return:
            case RuntimeTurnKind.Abort:
                bool aborted = proposal.Decision.Kind == RuntimeTurnKind.Abort;
                if (aborted != (Phase == RuntimeExecutionPhase.Aborting))
                    throw new InvalidOperationException("Retirement conflicts with context phase.");
                // An implicit void return may carry a final private workspace.
                if (proposal.Workspace is not null || proposal.Bindings is not null)
                    apply(active);
                var result = aborted ? null : ResolveResult();
                Frames.CloseInvocation<TPlan, TOperand, bool>(active, aborted, result,
                    () => { retire(active, aborted); return true; }, view, () => Complete(result));
                break;
            case RuntimeTurnKind.Call:
                if (Phase != RuntimeExecutionPhase.Running)
                    throw new InvalidOperationException("Cannot invoke during abort.");
                var invocation = proposal.Invocation ?? throw new InvalidOperationException("Missing prepared invocation.");
                frame.ReturnContinuation.RequireAvailable();
                Frames.RequireSpace(maxDepth);
                apply(active);
                var callee = create(invocation);
                frame.ReturnContinuation.Suspend(value => resume(active, value), value => validate(active, value));
                Frames.Enter(callee, maxDepth);
                break;
            case RuntimeTurnKind.ReturnPending:
            case RuntimeTurnKind.ScopeTransfer:
            case RuntimeTurnKind.Trap:
            case RuntimeTurnKind.Execute:
                RequireRunningForInstruction();
                apply(active);
                if (proposal.Decision.Kind == RuntimeTurnKind.ReturnPending) frame.RequestReturn(ResolveResult());
                if (proposal.Decision.Kind == RuntimeTurnKind.Trap)
                {
                    RequestFault();
                    CommitFault();
                }
                break;
            default: throw new InvalidOperationException("Unknown prepared turn.");
        }
    }

    internal void Start(TFrame root, int maxDepth)
    {
        if (Phase != RuntimeExecutionPhase.Pending) throw new InvalidOperationException("Context already started.");
        Frames.Enter(root, maxDepth);
        Phase = RuntimeExecutionPhase.Running;
    }

    internal void RequestFault()
    {
        if (Phase is not (RuntimeExecutionPhase.Pending or RuntimeExecutionPhase.Running))
            throw new InvalidOperationException("Context cannot fault in its current state.");
        Phase = RuntimeExecutionPhase.FaultPending;
    }

    internal void CommitFault()
    {
        if (Phase != RuntimeExecutionPhase.FaultPending) throw new InvalidOperationException("No pending fault.");
        Phase = Frames.Count == 0 ? RuntimeExecutionPhase.TerminationPending : RuntimeExecutionPhase.Aborting;
    }

    internal void Complete(TOperand? result)
    {
        if (Frames.Count != 0 || Phase is not (RuntimeExecutionPhase.Running or RuntimeExecutionPhase.Aborting))
            throw new InvalidOperationException("Context cannot complete with live activations.");
        Result = Phase == RuntimeExecutionPhase.Aborting ? null : result;
        Phase = RuntimeExecutionPhase.TerminationPending;
    }

    internal void Terminate()
    {
        if (Phase != RuntimeExecutionPhase.TerminationPending || Frames.Count != 0)
            throw new InvalidOperationException("Context termination requires retirement of every activation.");
        Phase = RuntimeExecutionPhase.Terminated;
    }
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
        : this(target, arguments, false) { }

    private RuntimeCall(TTarget target, IReadOnlyList<TOperand> arguments, bool borrowed)
    {
        Target = target;
        Arguments = borrowed ? arguments : Array.AsReadOnly(arguments.ToArray());
    }

    // Adapter-owned, immutable-for-the-proposal storage. The adapter keeps
    // it alive through create(), then erases it; no guest owns this loan.
    internal static RuntimeCall<TTarget, TOperand> BorrowPreparedArguments(TTarget target,
        IReadOnlyList<TOperand> arguments) => new(target, arguments, true);

    internal static RuntimeCall<TTarget, TOperand> FromStack(TTarget target,
        IList<TOperand> stack, int arity)
    {
        if (arity < 0 || arity > stack.Count)
            throw new InvalidOperationException("Invalid invocation argument count.");
        int start = stack.Count - arity;
        var arguments = new TOperand[arity];
        for (int i = 0; i < arity; i++) arguments[i] = stack[start + i];
        var call = new RuntimeCall<TTarget, TOperand>(target, arguments);
        for (int i = 0; i < arity; i++) stack.RemoveAt(stack.Count - 1);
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
    internal IEnumerable<TFrame> LiveFrames => frames;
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

    internal TObservation CloseInvocation<TPlan, TOperand, TObservation>(
        TFrame frame, bool aborted, TOperand? result, Func<TObservation> observe,
        Func<TFrame, RuntimeFrame<TPlan, TOperand>> runtime, Action complete)
        where TOperand : class
    {
        if (Count == 0 || !ReferenceEquals(frame, Peek()))
            throw new InvalidOperationException("Activation is not the current frame.");
        var active = runtime(frame);
        if (active.ScopeStack.Count != 0 || active.Owned.Count != 0)
            throw new InvalidOperationException("Activation still owns live lexical state.");
        if (!aborted && Count > 1) runtime(Caller).ReturnContinuation.Validate(result);
        return CloseObserved(frame, aborted, observe,
            caller => runtime(caller).ReturnContinuation.Resume(result), complete,
            caller => runtime(caller).ReturnContinuation.Cancel());
    }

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
