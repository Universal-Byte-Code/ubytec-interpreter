using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Tests;

public class ConfidentialStackStorageTests
{
    private sealed class Frame(IReadOnlyList<Operand>? args = null, bool borrow = false) : RuntimeFrame<int, Operand>(0, args ?? Array.Empty<Operand>(), borrow);

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    public void SpeculativeControlLabelSurvivesBothBranchOutcomesAndSelection(long condition)
    {
        var secret = new RuntimeCellValue(PrimitiveType.Int64, condition, PortableEventVisibility.Secret);
        var clear = new RuntimeCellValue(PrimitiveType.Int64, 7);
        var stack = new List<RuntimeCellValue> { secret };
        var control = new RuntimeControlVisibility(PortableEventVisibility.Public);
        var committed = control.Floor;
        int pc = new CoreInstruction(CoreInstructionKind.BranchFalse, 9).Apply(stack, 3, truth: control.Truth);
        Assert.Equal(condition == 0 ? 9 : 3, pc);
        Assert.Empty(stack);
        Assert.Equal(PortableEventVisibility.Public, committed);
        Assert.Equal(PortableEventVisibility.Secret, control.Floor);
        Assert.Equal(PortableEventVisibility.Secret, control.Classify(clear).Visibility);
        Assert.Equal(PortableEventVisibility.Public, clear.Visibility);

        var selection = new RuntimeControlVisibility(PortableEventVisibility.Public);
        stack.Add(secret);
        var table = new RuntimeSelection(9, [(1UL, 3)]);
        Assert.Equal(pc, new CoreInstruction(CoreInstructionKind.Select).Apply(stack, 0,
            select: value => table.Resolve(selection.Selector(value))));
        Assert.Equal(PortableEventVisibility.Secret, selection.Floor);
        selection.Observe(clear);
        Assert.Equal(PortableEventVisibility.Secret, selection.Floor);
    }

    [Fact]
    public void OwnedArgumentsAreClearedWithoutMutatingBorrowedInput()
    {
        var value = RuntimeCellOperand.Typed(PrimitiveType.Int64, 42, PortableEventVisibility.Secret);
        var caller = new[] { value };
        var frame = new Frame(caller);
        var owned = frame.Arguments!;
        Assert.Equal(value, owned[0]);
        frame.RetireManagedReferences();
        Assert.Null(owned[0]);
        Assert.Equal(value, caller[0]);

        var borrowed = new Frame(caller, borrow: true);
        borrowed.RetireManagedReferences();
        Assert.Equal(value, caller[0]);
        Assert.Null(borrowed.Arguments);
    }

    [Fact]
    public void ManagedPreparationRetirementErasesOwnedReferencesWithoutChangingLiveState()
    {
        var frame = new Frame();
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1),
            _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        var secret = RuntimeCellOperand.Typed(PrimitiveType.Int64, 42, PortableEventVisibility.Secret);
        frame.AppendStack(secret);
        var first = frame.OpenWorkspace();
        var abandoned = first.Stack;
        abandoned.Add(secret);
        var old = first.Seal(1);
        var current = frame.OpenWorkspace();
        Assert.Empty(abandoned);
        Assert.Equal(secret, Assert.Single(frame.Stack));
        Assert.Throws<InvalidOperationException>(() => frame.CommitWorkspace(old));
        var scratch = current.Stack;
        frame.DiscardWorkspace();
        Assert.Empty(scratch);
        Assert.Throws<InvalidOperationException>(() => { _ = current.Stack; });
        Assert.Equal(secret, Assert.Single(frame.Stack));

        var accepted = frame.OpenWorkspace();
        accepted.Stack.Add(secret);
        frame.CommitWorkspace(accepted.Seal(2));
        Assert.Equal(2, frame.Stack.Count);
        var live = frame.Stack;
        frame.RequestReturn(secret);
        frame.RetireManagedReferences();
        Assert.Empty(live);
        Assert.Null(frame.Arguments);
        Assert.Null(frame.Returned);
    }

    [Fact]
    public void LiveFrameMigrationPreservesStackReturnAndRejectsOldWorkspace()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var frame = new Frame();
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new RuntimeScopeStep(RuntimeScopeChange.Enter, -1),
            _ => new PortableScopeInstanceId(activation, 1), (_, _) => { }, (_, _) => { });
        frame.CompleteEntry();
        var secret = RuntimeCellOperand.Typed(PrimitiveType.Int64, 42, PortableEventVisibility.Secret);
        frame.AppendStack(secret);
        var old = frame.OpenWorkspace().Seal(1);
        using var live = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        using var scratch = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        using var transfer = new ConfidentialStackStorage(1, ConfidentialPlaintextMemory.Guarded);
        frame.MigrateStackBacking(live, scratch);
        frame.MigrateTransferBacking(transfer);
        Assert.Empty(frame.Stack);
        Assert.Equal(secret, live[0]);
        Assert.Throws<InvalidOperationException>(() => frame.CommitWorkspace(old));
        var workspace = frame.OpenWorkspace();
        Assert.Equal(secret, workspace.Stack[0]);
        frame.CommitWorkspace(workspace.Seal(1));
        frame.RequestReturn(secret);
        Assert.Equal(secret, frame.Returned);
        Assert.Equal(secret, transfer[0]);
        Assert.Equal(activation, frame.Activation);
    }

    [Fact]
    public void ScalarLabelsSurviveNativeCopiesArithmeticAndConversions()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var clear = new RuntimeCellValue(PrimitiveType.Int64, 1);
        var secret = new RuntimeCellValue(PrimitiveType.Int64, 42, PortableEventVisibility.Secret);
        using var stack = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        using var copy = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        stack.AppendScalar(secret);
        stack.AppendScalar(clear);
        copy.CopyFrom(stack);
        Assert.Equal(secret, copy.ReadScalar(0));
        Assert.True(RuntimeCellOperand.TryApplyScalar(copy, 0x20, PrimitiveType.Int64));
        var result = copy.ReadScalar(0);
        Assert.Equal(43L, result.Bits);
        Assert.Equal(PortableEventVisibility.Secret, result.Visibility);
        Assert.True(RuntimeCellOperand.TryConvertValue(result, PrimitiveType.Int16, true, out var converted));
        Assert.Equal(PortableEventVisibility.Secret, converted.Visibility);
        Assert.Equal(PortableEventVisibility.Secret, RuntimeCellOperand.UnaryValue(0x25, converted, PrimitiveType.Int16).Visibility);
        Assert.Equal(PortableEventVisibility.Secret, RuntimeCellOperand.PowerValue(clear, secret, PrimitiveType.Int64).Visibility);
        copy.CopyCellToTop(0);
        Assert.All(copy.Snapshot(), x => Assert.Equal(PortableEventVisibility.Secret, RuntimeCellOperand.Scalar(x).Visibility));
        Assert.Equal(PortableEventVisibility.Public, stack.ReadScalar(1).Visibility);
    }

    [Fact]
    public void CommittedStackPreservesTypesAndSnapshotIndependence()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var storage = new ConfidentialStackStorage(3, ConfidentialPlaintextMemory.Guarded);
        var raw = RuntimeCellOperand.Raw(ulong.MaxValue);
        var typed = RuntimeCellOperand.Typed(PrimitiveType.Int16, 42);
        storage.Append(raw);
        storage.Append(typed);
        var snapshot = storage.Snapshot();
        Assert.Equal(new[] { raw, typed }, snapshot.ToArray());
        snapshot.RemoveAt(0);
        Assert.Equal(2, storage.Count);
        storage.Replace(snapshot);
        Assert.Equal(new[] { typed }, storage.Snapshot().ToArray());
        snapshot.Clear();
        Assert.Equal(1, storage.Count);
        storage.Append(raw);
        storage.Append(typed);
        Assert.Throws<InvalidOperationException>(() => storage.Append(raw));
        Assert.Throws<InvalidOperationException>(() => storage.Replace(new[] { raw, raw, raw, raw }));
        Assert.Equal(new[] { typed, raw, typed }, storage.Snapshot().ToArray());
        storage.Replace(Array.Empty<Operand>());
        Assert.Empty(storage.Snapshot());
        storage.Dispose();
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => storage.Snapshot());
    }

    [Fact]
    public void FrameReturnDeliveryUsesAttachedBackingWithoutManagedLiveStack()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var storage = new ConfidentialStackStorage(2, ConfidentialPlaintextMemory.Guarded);
        var frame = new Frame();
        frame.AttachStackBacking(storage);
        frame.ReserveStack(1, 2);
        frame.AppendStack(RuntimeCellOperand.Raw(42));
        Assert.Empty(frame.Stack);
        Assert.Equal(42UL, RuntimeCellOperand.Bits(Assert.Single(storage.Snapshot())));
        frame.ReserveStack(1, 2);
        frame.AppendStack(RuntimeCellOperand.Raw(7));
        Assert.Throws<InvalidOperationException>(() => frame.ReserveStack(1, 2));
        Assert.Throws<InvalidOperationException>(() => frame.AttachStackBacking(storage));
    }

    [Fact]
    public void NativeScratchUsesSameCoreAndRejectsSupersededProposal()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var live = new ConfidentialStackStorage(8, ConfidentialPlaintextMemory.Guarded);
        using var scratch = new ConfidentialStackStorage(8, ConfidentialPlaintextMemory.Guarded);
        var owner = new object();
        ulong generation = 1;
        live.Append(RuntimeCellOperand.Raw(1));
        live.Append(RuntimeCellOperand.Raw(2));
        live.Append(RuntimeCellOperand.Raw(3));
        scratch.CopyFrom(live);
        var old = new RuntimeInstructionWorkspace<Operand>(scratch, owner, 0, () => generation == 1);
        old.Execute(new CoreInstruction(CoreInstructionKind.Stack, Opcode: 0x15), 1);
        var stale = old.Seal(1);
        Assert.Equal(new ulong[] { 2, 3, 1 }, scratch.Select(RuntimeCellOperand.Bits).ToArray());
        Assert.Equal(new ulong[] { 1, 2, 3 }, live.Select(RuntimeCellOperand.Bits).ToArray());
        generation++;
        scratch.Clear();
        scratch.CopyFrom(live);
        var fresh = new RuntimeInstructionWorkspace<Operand>(scratch, owner, 0, () => generation == 2);
        fresh.Execute(new CoreInstruction(CoreInstructionKind.Stack, Opcode: 0x13), 1);
        Assert.Throws<InvalidOperationException>(() => stale.Take(owner, 0));
        Assert.Equal(new ulong[] { 1, 2, 3, 3 }, fresh.Stack.Select(RuntimeCellOperand.Bits).ToArray());
        Assert.Same(scratch, fresh.Seal(1).Take(owner, 0));
        live.CopyFrom(scratch);
        scratch.Clear();
        Assert.Empty(scratch);
        Assert.Equal(new ulong[] { 1, 2, 3, 3 }, live.Select(RuntimeCellOperand.Bits).ToArray());
    }

    [Fact]
    public void PendingTransferSeparatesArgumentsFromReturnAndRejectsAliasing()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var input = new[] { RuntimeCellOperand.Raw(17), RuntimeCellOperand.Typed(PrimitiveType.Int16, 42) };
        using var transfer = new ConfidentialStackStorage(2, ConfidentialPlaintextMemory.Guarded);
        var frame = new Frame(input);
        frame.AttachTransferBacking(transfer);
        Assert.Same(transfer, frame.Arguments);
        input[0] = RuntimeCellOperand.Raw(99);
        Assert.Equal(17UL, RuntimeCellOperand.Bits(frame.Arguments![0]));
        Assert.Null(frame.Returned);
        Assert.Throws<InvalidOperationException>(() => frame.AttachStackBacking(transfer));
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        Assert.Null(frame.Arguments);
        Assert.Empty(transfer);
        Assert.Null(frame.Returned);
        frame.RequestReturn(RuntimeCellOperand.Typed(PrimitiveType.Int64, 59));
        Assert.True(frame.Returning);
        Assert.Equal(59UL, RuntimeCellOperand.Bits(frame.Returned!));
        Assert.Equal(59UL, RuntimeCellOperand.Bits(Assert.Single(transfer)));
        Assert.Throws<InvalidOperationException>(() => frame.RequestReturn(null));
    }

    [Fact]
    public void GuardedVoidReturnLeavesTransferEmpty()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var transfer = new ConfidentialStackStorage(1, ConfidentialPlaintextMemory.Guarded);
        var frame = new Frame();
        frame.AttachTransferBacking(transfer);
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        frame.RequestReturn(null);
        Assert.True(frame.Returning);
        Assert.Null(frame.Returned);
        Assert.Empty(transfer);
    }

    [Fact]
    public void PreparedNativeArgumentsCopyOnlyTheSuffixAndRetireTheLoan()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var scratch = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        using var proposal = new ConfidentialStackStorage(2, ConfidentialPlaintextMemory.Guarded);
        using var admitted = new ConfidentialStackStorage(2, ConfidentialPlaintextMemory.Guarded);
        scratch.Append(RuntimeCellOperand.Raw(99));
        scratch.Append(RuntimeCellOperand.Typed(PrimitiveType.Int16, 17));
        scratch.Append(RuntimeCellOperand.Raw(42));
        proposal.CopyRangeFrom(scratch, 1, 2);
        scratch.RemoveAt(2);
        scratch.RemoveAt(1);
        Assert.Equal(99UL, RuntimeCellOperand.Bits(Assert.Single(scratch)));
        Assert.Throws<InvalidOperationException>(() => proposal.CopyRangeFrom(proposal, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => proposal.CopyRangeFrom(scratch, 0, 2));
        var call = RuntimeCall<int, Operand>.BorrowPreparedArguments(1, proposal);
        var callee = new Frame(call.Arguments, borrow: true);
        callee.AttachTransferBacking(admitted);
        proposal.Dispose();
        Assert.Throws<ObjectDisposedException>(() => call.Arguments[0]);
        Assert.Equal(new[] { RuntimeCellOperand.Typed(PrimitiveType.Int16, 17), RuntimeCellOperand.Raw(42) },
            callee.Arguments!.ToArray());
        Assert.Same(admitted, callee.Arguments);
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        callee.Activation = activation;
        callee.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        callee.CompleteEntry();
        Assert.Empty(admitted);
    }

    [Fact]
    public void DeferredPreparedResultFailsAfterStorageRetirement()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var buffer = new ConfidentialStackStorage(1, ConfidentialPlaintextMemory.Guarded);
        buffer.Append(RuntimeCellOperand.Raw(42));
        var proposal = new RuntimePreparedTurn<int, Operand, object, string>(
            new(RuntimeTurnKind.ReturnPending), "test", readResult: () => buffer[0]);
        Assert.Equal(42UL, RuntimeCellOperand.Bits(proposal.Result!));
        buffer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => proposal.Result);
    }

    [Fact]
    public void ScalarValueKernelMatchesManagedStackAcrossOpcodesAndTraps()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var native = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        byte[] ops = [0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A,
            0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x40, 0x41, 0x42, 0x43, 0x44, 0x45,
            0x46, 0x47, 0x48, 0x49];
        ulong[] bits = [0, 1, 2, 63, 64, 0x8000000000000000UL, ulong.MaxValue];
        foreach (byte op in ops)
        foreach (ulong left in bits)
        foreach (ulong right in bits)
        {
            var managed = new List<Operand> {
                RuntimeCellOperand.Typed(PrimitiveType.Int64, left),
                RuntimeCellOperand.Typed(PrimitiveType.UInt64, right)
            };
            native.Replace(managed);
            bool expected = RuntimeCellOperand.TryApplyScalar(managed, op, PrimitiveType.Default);
            Assert.Equal(expected, RuntimeCellOperand.TryApplyScalar(native, op, PrimitiveType.Default));
            Assert.Equal(managed.ToArray(), native.Snapshot().ToArray());
        }

        native.Clear();
        native.Append(RuntimeCellOperand.Raw(42));
        Assert.Equal(new RuntimeCellValue(PrimitiveType.Default, 42), native.ReadScalar(0));
        native.WriteScalar(0, new(PrimitiveType.Int64, -1));
        Assert.Equal(ulong.MaxValue, native.ReadScalar(0).UnsignedBits);
        Assert.Throws<ArgumentOutOfRangeException>(() => native.WriteScalar(1, new(PrimitiveType.Int64, 0)));
        Assert.True(typeof(RuntimeCellValue).IsValueType);
    }

    [Fact]
    public void StackMovementKernelMatchesManagedStorageIncludingRejectedOperations()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var native = new ConfidentialStackStorage(8, ConfidentialPlaintextMemory.Guarded);
        byte[] ops = [0x0D, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18,
            0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E];
        foreach (byte op in ops)
        for (int depth = 0; depth <= 8; depth++)
        for (int index = -1; index <= 8; index++)
        {
            var managed = Enumerable.Range(0, depth).Select(i => RuntimeCellOperand.Typed(
                i % 2 == 0 ? PrimitiveType.Int64 : PrimitiveType.UInt16, (ulong)(i + 1))).ToList();
            native.Replace(managed);
            var operation = new CoreInstruction(CoreInstructionKind.Stack, index, op);
            var expected = Record.Exception(() => { operation.Apply(managed, 0, 8); });
            var actual = Record.Exception(() => { operation.Apply(native, 0, 8); });
            Assert.Equal(expected?.GetType(), actual?.GetType());
            Assert.Equal(expected?.Message, actual?.Message);
            Assert.Equal(managed.ToArray(), native.Snapshot().ToArray());
        }
        native.Clear();
        var discard = new CoreInstruction(CoreInstructionKind.Discard);
        Assert.Throws<InvalidOperationException>(() => discard.Apply(native, 0));
        native.Append(RuntimeCellOperand.Raw(42));
        discard.Apply(native, 0);
        Assert.Empty(native);
    }

    [Fact]
    public void ScalarViewUsesCommonCoreWithoutOperandWrappers()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var native = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        var stack = native.ScalarView;
        var value = new RuntimeCellValue(PrimitiveType.Int64, 42);
        var push = new CoreInstruction(CoreInstructionKind.Push);
        push.Apply(stack, 1, 4, input: () => value);
        var store = new CoreInstruction(CoreInstructionKind.Store);
        RuntimeCellValue stored = default;
        store.Apply(stack, 2, 4, write: v => stored = v);
        Assert.Equal(value, stored);
        Assert.Empty(stack);
        new CoreInstruction(CoreInstructionKind.Load).Apply(stack, 3, 4, read: () => stored);
        Assert.Equal(value, native.ReadScalar(0));
        new CoreInstruction(CoreInstructionKind.Stack, Opcode: 0x13).Apply(stack, 4, 4);
        Assert.Equal(new[] { value, value }, stack.ToArray());
        Assert.Equal(7, new CoreInstruction(CoreInstructionKind.Select).Apply(stack, 5, 4, select: v => v == value ? 7 : 9));
        Assert.Equal(6, new CoreInstruction(CoreInstructionKind.BranchFalse, 10).Apply(stack, 6, 4, truth: v => v.Bits != 0));
        Assert.Empty(native);
    }

    [Fact]
    public void ReturnExtractionSharesNormalizationAndFailureAtomicity()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var native = new ConfidentialStackStorage(3, ConfidentialPlaintextMemory.Guarded);
        var stack = native.ScalarView;
        var raw = new RuntimeCellValue(PrimitiveType.Default, 65535);
        stack.Add(raw);
        Assert.Throws<InvalidOperationException>(() => CoreInstruction.TakeReturn(stack,
            normalize: _ => throw new InvalidOperationException("rejected")));
        Assert.Equal(raw, Assert.Single(stack));
        RuntimeCellValue Normalize(RuntimeCellValue value) => new(PrimitiveType.Int16,
            unchecked((long)RuntimeCellOperand.Canonical(PrimitiveType.Int16, value.UnsignedBits)));
        var managed = new List<RuntimeCellValue> { raw };
        var result = CoreInstruction.TakeReturn(stack, normalize: Normalize);
        Assert.Equal(CoreInstruction.TakeReturn(managed, normalize: Normalize), result);
        Assert.Equal(new RuntimeCellValue(PrimitiveType.Int16, -1), result);
        Assert.Empty(stack);
        Assert.Throws<InvalidOperationException>(() => CoreInstruction.TakeReturn(stack));
        Assert.Equal(result, CoreInstruction.TakeReturn(stack, input: () => raw, normalize: Normalize));
        Assert.Empty(stack);
    }

    [Fact]
    public void RevocationDiscardInvalidatesBorrowedWorkspaceAndPreservesCommittedState()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var live = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        using var scratch = new ConfidentialStackStorage(4, ConfidentialPlaintextMemory.Guarded);
        var frame = new Frame();
        var activation = new PortableActivationId(new PortableRuntimeContextId(Guid.NewGuid(), 1), 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        frame.AttachStackBacking(live, scratch);
        frame.AppendStack(RuntimeCellOperand.Raw(17));
        var workspace = frame.OpenWorkspace();
        workspace.Stack.Add(RuntimeCellOperand.Raw(42));
        var prepared = workspace.Seal(1);
        frame.DiscardWorkspace();
        Assert.Empty(scratch);
        Assert.Throws<InvalidOperationException>(() => frame.CommitWorkspace(prepared));
        Assert.Equal(0, frame.Pc);
        Assert.Equal(17UL, live.ReadScalar(0).UnsignedBits);
        var fresh = frame.OpenWorkspace();
        Assert.Equal(17UL, RuntimeCellOperand.Bits(Assert.Single(fresh.Stack)));
        frame.CommitWorkspace(fresh.Seal(1));
        Assert.Equal(1, frame.Pc);
        Assert.Empty(scratch);
    }
}
