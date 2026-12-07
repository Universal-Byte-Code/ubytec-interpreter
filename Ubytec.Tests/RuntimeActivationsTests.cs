using Ubytec.Language.Operations;
using Xunit;

namespace Ubytec.Tests;

public sealed class RuntimeActivationsTests
{
    [Fact]
    public void ManagedInlineStackPreservesScalarValuesAndExactNonpublicReferences()
    {
        var stack = new ManagedInlineOperandStack();
        var type = Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64;
        var publicValue = RuntimeCellOperand.Typed(type, 41);
        var secret = RuntimeCellOperand.Typed(type, 19, Ubytec.Language.Portable.PortableEventVisibility.Secret);
        var designation = new EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>.Designation(default);
        stack.Add(designation);
        stack.Add(secret);
        stack.Add(publicValue);
        Assert.Same(designation, stack[0]);
        Assert.Same(secret, stack[1]);
        Assert.Equal(publicValue, stack[2]);
        Assert.NotSame(publicValue, stack[2]);
        Assert.Throws<InvalidOperationException>(() => stack.ReadScalar(0));
        Assert.True(RuntimeCellOperand.TryApplyScalar(stack, 0x25, type));
        Assert.Equal(42L, stack.ReadScalar(2).Bits);
        stack.CopyCellToTop(2);
        stack.MoveCellToTop(0);
        Assert.Same(designation, stack[3]);
        Assert.Equal(42L, stack.ReadScalar(2).Bits);
        Assert.Same(secret, stack[0]);
        var clone = new ManagedInlineOperandStack();
        clone.CopyFrom(stack);
        stack.Clear();
        Assert.Equal(4, clone.Count);
        Assert.Same(designation, clone[3]);
        Assert.Same(secret, clone[0]);
        Assert.Equal(42L, clone.ReadScalar(2).Bits);
        var snapshot = clone.Snapshot();
        clone.RemoveAt(0);
        Assert.Same(secret, snapshot[0]);
        clone.Replace(snapshot);
        Assert.Equal(snapshot, clone.Snapshot());
        clone.CopyFrom(clone);
        Assert.Equal(4, clone.Count);
    }

    [Fact]
    public void ManagedInlineStackScalarTrapsAndSecretLabelsMatchOrdinaryBacking()
    {
        var type = Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64;
        var secret = RuntimeCellOperand.Typed(type, 42, Ubytec.Language.Portable.PortableEventVisibility.Secret);
        var zero = RuntimeCellOperand.Typed(type, 0);
        var baseline = new List<EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, RuntimeCellValue>>
            { secret, zero };
        var stack = new ManagedInlineOperandStack();
        stack.Replace(baseline);
        Assert.False(RuntimeCellOperand.TryApplyScalar(baseline, 0x23, type));
        Assert.False(RuntimeCellOperand.TryApplyScalar(stack, 0x23, type));
        Assert.Equal(baseline, stack.Snapshot());
        Assert.True(RuntimeCellOperand.TryApplyScalar(baseline, 0x20, type));
        Assert.True(RuntimeCellOperand.TryApplyScalar(stack, 0x20, type));
        Assert.Equal(baseline, stack.Snapshot());
        Assert.Equal(Ubytec.Language.Portable.PortableEventVisibility.Secret, stack.ReadScalar(0).Visibility);
    }

    [Fact]
    public void ManagedInlineStackPreservesIncomingPublicReferencesButNotNewScalarWrappers()
    {
        var type = Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64;
        var source = RuntimeCellOperand.Typed(type, 41);
        var stack = new ManagedInlineOperandStack(preservePublicReference: true);
        stack.Add(source);
        stack.CopyCellToTop(0);
        Assert.Same(source, stack[0]);
        Assert.Same(source, stack[1]);
        Assert.True(stack.TryApplyScalar(0x25, type));
        Assert.Same(source, stack[0]);
        Assert.Equal(42L, stack.ReadScalar(1).Bits);
        Assert.NotSame(stack[1], stack[1]);
        stack.CopyCellToTop(1);
        Assert.Equal(stack.ReadScalar(1), stack.ReadScalar(2));
        stack.RemoveAt(1);
        Assert.Equal(42L, stack.ReadScalar(1).Bits);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    [InlineData(6, 2)]
    [InlineData(128, 1)]
    [InlineData(128, 2)]
    [InlineData(6, 3)]
    public void ManagedInlineRotationPreservesMixedCellsAndReferenceIdentity(int depth, int count)
    {
        var type = Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64;
        var prefix = RuntimeCellOperand.Typed(type, 999, Ubytec.Language.Portable.PortableEventVisibility.Secret);
        var secret = RuntimeCellOperand.Typed(type, 42, Ubytec.Language.Portable.PortableEventVisibility.Secret);
        var designation = new EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>.Designation(default);
        var stack = new ManagedInlineOperandStack();
        stack.Add(prefix);
        for (int i = 0; i < depth; ++i)
        {
            if (i == 0) stack.Add(designation);
            else if (i == 1) stack.Add(secret);
            else stack.Add(RuntimeCellOperand.Typed(type, (ulong)i));
        }
        var original = stack.Snapshot();
        var expected = original.Take(1).Concat(original.Skip(1 + count))
            .Concat(original.Skip(1).Take(count)).ToArray();
        using var enumerator = stack.GetEnumerator();
        Assert.True(enumerator.MoveNext());
        stack.RotateSuffix(depth, count);
        Assert.Throws<InvalidOperationException>(() => enumerator.MoveNext());
        Assert.Equal(expected, stack.Snapshot().ToArray());
        Assert.Same(prefix, stack[0]);
        Assert.Same(designation, stack[1 + depth - count]);
        Assert.Same(secret, stack[1 + ((1 + depth - count) % depth)]);
    }

    [Fact]
    public void ManagedInlineDirectKernelMatchesInterfaceArithmeticAndFaults()
    {
        var type = Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64;
        var secret = RuntimeCellOperand.Typed(type, 12, Ubytec.Language.Portable.PortableEventVisibility.Secret);
        var zero = RuntimeCellOperand.Typed(type, 0);
        var one = RuntimeCellOperand.Typed(type, 1);
        var baseline = new ManagedInlineOperandStack();
        var direct = new ManagedInlineOperandStack();
        baseline.Replace([secret, zero]);
        direct.Replace([secret, zero]);
        Assert.False(RuntimeCellOperand.TryApplyScalar(baseline, 0x23, type));
        Assert.False(direct.TryApplyScalar(0x23, type));
        Assert.Equal(baseline.Snapshot(), direct.Snapshot());
        Assert.Same(secret, direct[0]);
        Assert.True(RuntimeCellOperand.TryApplyScalar(baseline, 0x20, type));
        Assert.True(direct.TryApplyScalar(0x20, type));
        Assert.Equal(baseline.Snapshot(), direct.Snapshot());
        Assert.Equal(Ubytec.Language.Portable.PortableEventVisibility.Secret, direct.ReadScalar(0).Visibility);
        baseline.Add(one);
        direct.Add(one);
        Assert.True(RuntimeCellOperand.TryApplyScalar(baseline, 0x25, type));
        Assert.True(direct.TryApplyScalar(0x25, type));
        Assert.Equal(baseline.Snapshot(), direct.Snapshot());
        Assert.Throws<InvalidOperationException>(() => new ManagedInlineOperandStack().TryApplyScalar(0x25, type));
    }

    [Fact]
    public void CanonicalFunctionPlanSharesLexicalOwnershipAndInstructionSites()
    {
        var lexical = new RuntimeLexicalPlan([[-1], [-1, 1], [-1, 1], [-1]],
            [-1, 1], [1, 2, 3, 4], new int?[4]);
        var plan = new RuntimeFunctionPlan<string, string, string>(0,
            Enumerable.Range(0, 4).Select(_ =>
                new RuntimeInstructionSite<string>(new CoreInstruction(CoreInstructionKind.Nop), "payload")).ToArray(),
            ["argument", "local"], 1, "result", lexical);
        Assert.Equal(1, plan.ArgumentCount);
        Assert.Equal(new[] { -1, 1 }, plan.Lexical.Owner(1));
        Assert.False(plan.Lexical.IsVisible(1, 1));
        Assert.True(plan.Lexical.IsVisible(1, 2));
        Assert.False(plan.Lexical.IsVisible(1, 3));
        Assert.Equal(new RuntimeScopeStep(RuntimeScopeChange.Leave, 1),
            Assert.Single(plan.Lexical.Transfer(2, 3)));
    }

    [Fact]
    public void CommonOperandSeparatesWireCellsTypedValuesAndDesignations()
    {
        var raw = RuntimeCellOperand.Raw(ulong.MaxValue);
        var typed = RuntimeCellOperand.Typed(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64, ulong.MaxValue);
        Assert.NotEqual(raw, typed);
        Assert.Equal(ulong.MaxValue, RuntimeCellOperand.Bits(raw));
        Assert.Equal(ulong.MaxValue, RuntimeCellOperand.Bits(typed));
        var designation = new EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>.Designation(default);
        Assert.Throws<InvalidOperationException>(() => RuntimeCellOperand.Bits(designation));
        Assert.Throws<InvalidOperationException>(() => RuntimeCellOperand.TryConvert(designation,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte, false, out _));
        Assert.False(RuntimeCellOperand.TryConvert(raw,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte, true, out var unchanged));
        Assert.Same(raw, unchanged);
        Assert.True(RuntimeCellOperand.TryConvert(raw,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte, false, out var converted));
        Assert.Equal(255UL, RuntimeCellOperand.Bits(converted));
        var stack = new List<EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>> { designation };
        _ = new CoreInstruction(CoreInstructionKind.Stack, Opcode: 0x13).Apply(stack, 0);
        Assert.Same(designation, stack[1]);
    }

    [Fact]
    public void PrimitiveScalarTypingMatchesSemanticRulesAndCanonicalizationPreservesVisibility()
    {
        var types = new[]
        {
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Bool,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Byte,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int16,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64,
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64
        };
        foreach (var left in types)
            foreach (var right in types)
                for (int i = 0; i <= 255; i++)
                {
                    byte opcode = (byte)i;
                    var l = Ubytec.Language.Syntax.TypeSystem.EntityType.Of(left);
                    var r = Ubytec.Language.Syntax.TypeSystem.EntityType.Of(right);
                    if (RuntimeCellOperand.IsScalar(opcode) && left == right &&
                        (RuntimeCellOperand.IsInteger(left) || (left == types[0] && opcode is 0x40 or 0x41)))
                    {
                        var expected = opcode is >= 0x40 and <= 0x49 ? types[0] : left;
                        Assert.Equal(expected, RuntimeOperandTypes.ScalarResult(opcode, l, r));
                        Assert.Equal(expected, RuntimeOperandTypes.ScalarResult(opcode, left, right));
                    }
                    else
                    {
                        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.ScalarResult(opcode, l, r));
                        Assert.Throws<InvalidDataException>(() => RuntimeOperandTypes.ScalarResult(opcode, left, right));
                    }
                }
        foreach (var visibility in new[] { Ubytec.Language.Portable.PortableEventVisibility.Public,
            Ubytec.Language.Portable.PortableEventVisibility.Secret })
        {
            var value = RuntimeCellOperand.Typed(types[1], 42, visibility);
            Assert.Same(value, RuntimeCellOperand.CanonicalizeTyped(value));
            Assert.True(RuntimeCellOperand.TryConvert(value, types[1], true, out var same));
            Assert.Same(value, same);
            var noncanonical = RuntimeCellOperand.Typed(types[1], 256, visibility);
            var canonical = RuntimeCellOperand.CanonicalizeTyped(noncanonical);
            Assert.NotSame(noncanonical, canonical);
            Assert.Equal(0UL, RuntimeCellOperand.Bits(canonical));
            Assert.Equal(visibility, RuntimeCellOperand.Scalar(canonical).Visibility);
            Assert.False(RuntimeCellOperand.TryConvert(noncanonical, types[1], true, out var unchanged));
            Assert.Same(noncanonical, unchanged);
            Assert.True(RuntimeCellOperand.TryConvert(noncanonical, types[1], false, out var truncated));
            Assert.Equal(canonical, truncated);
        }
        var designation = new EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>.Designation(default);
        Assert.Same(designation, RuntimeCellOperand.CanonicalizeTyped(designation));
    }

    [Fact]
    public void ScalarKernelPreservesExplicitResultTypingAndFaultAtomicity()
    {
        const Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType signed =
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Int64;
        const Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType boolean =
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Bool;
        var left = RuntimeCellOperand.Typed(signed, ulong.MaxValue);
        var right = RuntimeCellOperand.Typed(signed, 2);
        Assert.True(RuntimeCellOperand.TryBinary(0x20, left, right, signed, out var sum));
        Assert.Equal(RuntimeCellOperand.Typed(signed, 1), sum);
        Assert.True(RuntimeCellOperand.TryBinary(0x42, left, right, boolean, out var comparison));
        Assert.Equal(RuntimeCellOperand.Typed(boolean, 1), comparison);
        Assert.Equal(RuntimeCellOperand.Typed(signed, 0),
            RuntimeCellOperand.Unary(0x25, left, signed));
        Assert.Equal(RuntimeCellOperand.Typed(signed, 8),
            RuntimeCellOperand.Power(right, RuntimeCellOperand.Typed(signed, 3), signed));

        var stack = new List<EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>> { left, RuntimeCellOperand.Raw(0) };
        var before = stack.ToArray();
        Assert.False(RuntimeCellOperand.TryApplyScalar(stack, 0x23, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Default));
        Assert.Equal(before, stack.ToArray());
        stack[1] = right;
        Assert.True(RuntimeCellOperand.TryApplyScalar(stack, 0x20, Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.Default));
        Assert.Equal(RuntimeCellOperand.Raw(1), Assert.Single(stack));

        var designation = new EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId,
            RuntimeCellValue>.Designation(default);
        Assert.Throws<InvalidOperationException>(() => RuntimeCellOperand.Unary(0x25, designation, signed));
        Assert.Throws<InvalidOperationException>(() =>
            RuntimeCellOperand.TryBinary(0x20, left, designation, signed, out _));
    }

    [Fact]
    public void TurnWorkspaceReusesPrivateStackAndSealsExactlyOnce()
    {
        var owner = new object();
        var live = new List<string> { "prefix", "value" };
        var writes = new List<string>();
        var workspace = new RuntimeInstructionWorkspace<string>(live, owner, 6);
        var privateStack = workspace.Stack;
        var store = new CoreInstruction(CoreInstructionKind.Store);
        Assert.Throws<InvalidOperationException>(() =>
            workspace.Execute(store, 7, write: _ => throw new InvalidOperationException()));
        Assert.Equal(live, workspace.Stack);
        Assert.Equal(7, workspace.Execute(store, 7, write: writes.Add).NextPc);
        Assert.Equal("value", Assert.Single(writes));
        Assert.Equal("prefix", Assert.Single(workspace.Stack));
        var push = new CoreInstruction(CoreInstructionKind.Push);
        workspace.Execute(push, 8, input: () => "value");
        var branch = new CoreInstruction(CoreInstructionKind.BranchFalse, 99);
        Assert.Throws<InvalidOperationException>(() =>
            workspace.Execute(branch, 9, truth: _ => throw new InvalidOperationException()));
        Assert.Equal(2, workspace.Stack.Count);
        Assert.Equal(99, workspace.Execute(branch, 9, truth: _ => false).NextPc);
        Assert.Same(privateStack, workspace.Stack);
        Assert.Equal(new[] { "prefix", "value" }, live);

        var prepared = workspace.Seal(99);
        Assert.Throws<InvalidOperationException>(() => workspace.Execute(push, 100, input: () => "late"));
        Assert.Throws<InvalidOperationException>(() => prepared.Take(new object(), 6));
        Assert.Throws<InvalidOperationException>(() => prepared.Take(owner, 7));
        Assert.Equal(99, prepared.NextPc);
        Assert.Same(privateStack, prepared.Take(owner, 6));
        Assert.Throws<InvalidOperationException>(() => prepared.Take(owner, 6));
    }

    [Fact]
    public void WorkspaceReturnNormalizesBeforeRemovingOperandAndDistinguishesVoid()
    {
        var live = new List<string> { "prefix", "value" };
        var workspace = new RuntimeInstructionWorkspace<string>(live, new object(), 0);
        var ret = new CoreInstruction(CoreInstructionKind.Return);
        Assert.Throws<InvalidOperationException>(() =>
            workspace.Execute(ret, 1, normalizeReturn: _ => throw new InvalidOperationException()));
        Assert.Equal(live, workspace.Stack);
        var returned = workspace.Execute(ret, 1, normalizeReturn: value => value.ToUpperInvariant());
        Assert.True(returned.Returning);
        Assert.Equal("VALUE", returned.Result);
        Assert.Equal("prefix", Assert.Single(workspace.Stack));
        var voidReturn = workspace.Execute(ret, 2, returnsValue: false);
        Assert.True(voidReturn.Returning);
        Assert.Null(voidReturn.Result);
        Assert.Equal("prefix", Assert.Single(workspace.Stack));
        Assert.Equal(new[] { "prefix", "value" }, live);
    }

    [Fact]
    public void BindingSlotsDistinguishEmptyFromZeroAndCanBeCopied()
    {
        var live = new RuntimeBindingSlot<ulong>[1];
        Assert.False(live[0].TryRead(out _));
        live[0].Set(0);
        Assert.True(live[0].TryRead(out var zero));
        Assert.Equal(0UL, zero);
        var prepared = (RuntimeBindingSlot<ulong>[])live.Clone();
        prepared[0].Set(42);
        Assert.True(live[0].TryRead(out var unchanged));
        Assert.Equal(0UL, unchanged);
        Assert.True(prepared[0].TryRead(out var next));
        Assert.Equal(42UL, next);
    }

    private sealed class OverlayTestBacking : IRuntimeBindingBacking<int, string, int>
    {
        internal readonly Dictionary<int, int> Values = new();
        internal readonly List<int> Erased = [];
        internal int? FailWrite;
        public void Validate(int identity, string content, int value) { }
        public void Write(int identity, string content, int value)
        {
            Values[identity] = value;
            if (FailWrite == identity) throw new InvalidDataException("Test scratch write failed.");
        }
        public int Read(int identity, string content) => Values[identity];
        public void Erase(int identity)
        {
            Values.Remove(identity);
            Erased.Add(identity);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindingOverlayPromotesSingleChangeWithoutLosingWritesOrErasure(bool backed)
    {
        var storage = new OverlayTestBacking();
        var scratch = new OverlayTestBacking();
        var bank = new RuntimeBindingBank<int, string, int>(backed ? storage : null);
        bank.TryDeclare(1, "i64");
        bank.TryDeclare(2, "i64");
        bank.Set(1, 10);
        bank.Set(2, 20);

        var single = bank.BeginUpdate(backed ? scratch : null);
        single.Set(1, 11);
        single.Set(1, 12);
        Assert.Equal(1, single.ChangedCount);
        Assert.True(single.Get(1).Slot.TryRead(out int local));
        Assert.Equal(12, local);
        Assert.True(bank.Get(1).Slot.TryRead(out int original));
        Assert.Equal(10, original);
        single.Commit(bank);
        Assert.Equal(0, single.ChangedCount);
        Assert.True(bank.Get(1).Slot.TryRead(out int committed));
        Assert.Equal(12, committed);
        Assert.Empty(scratch.Values);

        var many = bank.BeginUpdate(backed ? scratch : null);
        many.Set(2, 21);
        many.Set(1, 13);
        many.Set(2, 22);
        Assert.Equal(2, many.ChangedCount);
        Assert.True(many.Get(2).Slot.TryRead(out int promoted));
        Assert.Equal(22, promoted);
        many.Commit(bank);
        Assert.True(bank.Get(1).Slot.TryRead(out int a));
        Assert.True(bank.Get(2).Slot.TryRead(out int b));
        Assert.Equal(13, a);
        Assert.Equal(22, b);
        Assert.Empty(scratch.Values);
        if (backed) Assert.Equal(new[] { 1, 2, 1 }, scratch.Erased);

        var abandoned = bank.BeginUpdate(backed ? scratch : null);
        abandoned.Set(1, 99);
        abandoned.Discard();
        Assert.Throws<InvalidOperationException>(() => abandoned.Commit(bank));
        Assert.Empty(scratch.Values);
        if (backed)
        {
            var failed = bank.BeginUpdate(scratch);
            failed.Set(1, 101);
            scratch.FailWrite = 2;
            Assert.Throws<InvalidDataException>(() => failed.Set(2, 102));
            Assert.Equal(2, failed.ChangedCount);
            failed.Discard();
            Assert.Empty(scratch.Values);
        }
        Assert.True(bank.Get(1).Slot.TryRead(out int stillCommitted));
        Assert.Equal(13, stillCommitted);
    }

    [Fact]
    public void BindingFreeTurnsPreserveTypedTraceWithInterleavedBindingWrites()
    {
        const string source = """
            process A = Main
            module (name:"binding-free-turns",version:"0.1",author:"Ubytec")
            {
                func Main() -> t_uint64
                {
                    t_uint64 i 0;
                    t_uint64 x 123;
                    while @i < 32UL;
                        x = (@x * 33UL + @i) & 1048575UL;
                        ++i;
                    end;
                    return @x;
                }
            }
            """;
        var batch = Ubytec.Language.Portable.PortableTypedProcessSource.Compile(source);
        var plan = Ubytec.Language.Portable.PortableTypedBinary.DecodeModule(batch.Image);
        int entry = batch.Entries[0];
        var serial = Ubytec.Language.Portable.PortableTypedTemporal.Run(plan.Functions,
            [entry, entry], fuel: 2048);
        using var serialSnapshot = serial.Snapshot;
        var parallel = Ubytec.Language.Portable.PortableTypedTemporal.Run(plan.Functions,
            [entry, entry], fuel: 2048, parallel: true);
        using var parallelSnapshot = parallel.Snapshot;
        ulong expected = 123;
        for (ulong i = 0; i < 32; ++i) expected = (expected * 33 + i) & 1048575;
        foreach (var run in new[] { serial, parallel })
            Assert.All(run.Results, result =>
            {
                Assert.Null(result.Fault);
                Assert.Equal(expected, result.Value!.Value.UnsignedBits);
            });
        Assert.Equal(serial.Results.Select(r => r.RemainingFuel), parallel.Results.Select(r => r.RemainingFuel));
        Assert.Equal(serial.Events.Count, parallel.Events.Count);
        Assert.True(Ubytec.Language.Portable.PortableSnapshotTrace.ReplayEquals(
            serialSnapshot.Trace, parallelSnapshot.Trace));
    }

    [Fact]
    public void EmptyBindingOverlayPreservesVersionAndSingleUseWithoutPublishing()
    {
        var bank = new RuntimeBindingBank<int, string, int>();
        bank.TryDeclare(1, "i64");
        bank.Set(1, 42);
        var readOnly = bank.BeginUpdate();
        var independent = bank.BeginUpdate();
        Assert.Equal(0, readOnly.ChangedCount);
        Assert.True(readOnly.Get(1).Slot.TryRead(out int read));
        Assert.Equal(42, read);
        Assert.Throws<InvalidOperationException>(() => readOnly.Commit(new()));
        readOnly.Commit(bank);
        Assert.Throws<InvalidOperationException>(() => readOnly.Get(1));
        Assert.Throws<InvalidOperationException>(() => readOnly.Commit(bank));
        independent.Validate(bank);
        Assert.True(independent.Get(1).Slot.TryRead(out int unchanged));
        Assert.Equal(42, unchanged);

        var stale = bank.BeginUpdate();
        independent.Set(1, 99);
        independent.Commit(bank);
        Assert.Throws<InvalidOperationException>(() => stale.Get(1));
        Assert.Throws<InvalidOperationException>(() => stale.Commit(bank));
        stale.Discard();
        var discarded = bank.BeginUpdate();
        discarded.Set(1, 100);
        discarded.Discard();
        discarded.Discard();
        Assert.Equal(0, discarded.ChangedCount);
        Assert.Throws<InvalidOperationException>(() => discarded.Commit(bank));
        Assert.True(bank.Get(1).Slot.TryRead(out int committed));
        Assert.Equal(99, committed);
    }

    [Fact]
    public void BindingUpdatesAreSparseAndRejectStaleForeignAndRepeatedCommits()
    {
        var bank = new RuntimeBindingBank<int, string, int>();
        Assert.True(bank.TryDeclare(1, "i64", readOnly: true));
        Assert.True(bank.TryDeclare(2, "i64"));
        Assert.True(bank.TryDeclare(3, "i64"));
        bank.Set(1, 42);
        var update = bank.BeginUpdate();
        var stale = bank.BeginUpdate();
        Assert.Equal(0, update.ChangedCount);
        update.Set(1, 99);
        update.Set(1, 100);
        update.Set(2, 0);
        Assert.Equal(2, update.ChangedCount);
        Assert.True(update.Get(1).ReadOnly);
        Assert.Equal("i64", update.Get(1).Content);
        Assert.True(bank.Get(1).Slot.TryRead(out var original));
        Assert.Equal(42, original);
        Assert.True(update.Get(1).Slot.TryRead(out var changed));
        Assert.Equal(100, changed);
        Assert.False(bank.Get(2).Slot.Initialized);
        Assert.False(update.Get(3).Slot.Initialized);
        Assert.Throws<InvalidOperationException>(() => update.Set(4, 1));
        Assert.Throws<InvalidOperationException>(() => update.Commit(new()));
        update.Commit(bank);
        Assert.True(bank.Get(1).Slot.TryRead(out var committed));
        Assert.Equal(100, committed);
        Assert.True(bank.Get(2).Slot.TryRead(out var zero));
        Assert.Equal(0, zero);
        Assert.Throws<InvalidOperationException>(() => update.Commit(bank));
        Assert.Throws<InvalidOperationException>(() => stale.Commit(bank));
        var retired = bank.BeginUpdate();
        retired.Set(1, 7);
        Assert.True(bank.Remove(1));
        Assert.Throws<InvalidOperationException>(() => retired.Commit(bank));
        Assert.False(bank.TryGet(1, out _));
    }

    [Fact]
    public void InvocationSnapshotsArgumentsInDeclarationOrder()
    {
        var stack = new List<int> { 99, 10, 20 };
        Assert.Throws<InvalidOperationException>(() =>
            RuntimeCall<string, int>.FromStack("F", stack, 4));
        Assert.Equal(new[] { 99, 10, 20 }, stack.ToArray());
        var call = RuntimeCall<string, int>.FromStack("F", stack, 2);
        Assert.Equal("F", call.Target);
        Assert.Equal(new[] { 10, 20 }, call.Arguments.ToArray());
        Assert.Equal(99, Assert.Single(stack));
        var args = new[] { 1, 2 };
        var source = new RuntimeCall<string, int>("G", args);
        args[0] = 3;
        Assert.Equal(new[] { 1, 2 }, source.Arguments.ToArray());
        var zero = RuntimeCall<string, int>.FromStack("H", stack, 0);
        Assert.Empty(zero.Arguments);
        Assert.Equal(99, Assert.Single(stack));
    }

    private sealed class TestFrame(bool reuse = false, bool swap = false) : RuntimeFrame<string, string>("test", [], reuseManagedScratch: reuse, swapLocalScratch: swap)
    {
        internal LocalWorkspaceReceipt PrepareUnchanged(int nextPc) => PrepareUnchangedLocalWorkspace(nextPc);
        internal LocalWorkspaceReceipt PrepareIndexedEdit(int nextPc, int depth, bool move) =>
            PrepareLocalIndexedEdit(nextPc, depth, move);
        internal LocalWorkspaceReceipt PrepareRotation(int nextPc, int depth, int count) =>
            PrepareLocalRotation(nextPc, depth, count);
        internal LocalWorkspaceReceipt PrepareSuffix(int nextPc, int remove, string? append) =>
            PrepareLocalSuffix(nextPc, remove, append);
        internal LocalWorkspaceReceipt PrepareLocal(string value, int nextPc, bool fail = false) =>
            PrepareLocalWorkspace<(string Value, int NextPc, bool Fail), bool>(
                (value, nextPc, fail), static (state, stack) =>
                {
                    stack.Add(state.Value);
                    if (state.Fail) throw new InvalidDataException("Synthetic failure.");
                    return (state.NextPc, true);
                }).Receipt;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommonSessionAdmitsContextsInOrderAndRetiresEveryEntry(bool parallel)
    {
        var coordinator = new Ubytec.Language.Portable.PortableTemporalCoordinator();
        var loaded = coordinator.Identity.RegisterManagedSource([0u], [1]);
        var commits = new List<(ulong Context, int Value)>();
        var result = RuntimeExecutionSession.Run(coordinator, loaded, new[] { 7, 3, 7 },
            (context, entry) => (context, entry),
            state => state.entry * 2,
            (key, state, proposal) =>
            {
                Assert.Equal(state.context, key.Context);
                commits.Add((key.Context.Ordinal, proposal));
                coordinator.TerminateScalar(key);
            },
            state => state.entry, parallel);
        Assert.Equal(new[] { 7, 3, 7 }, result.Results);
        Assert.Equal(new[] { (1UL, 14), (2UL, 6), (3UL, 14) }, commits);
        Assert.Equal(0, coordinator.LiveCount);
        Assert.Equal(1UL, coordinator.Round);
        Assert.Equal(coordinator.Events.Count, result.Events.Count);
        Assert.Equal(coordinator.Capture().Trace, result.Snapshot.Trace);
        Assert.Throws<InvalidOperationException>(() => coordinator.Identity.Unload(loaded));
    }

    [Fact]
    public void LocalTurnGateRejectsCopiesAndSupersededReceipts()
    {
        var gate = new RuntimeLocalTurnGate();
        Assert.Throws<InvalidOperationException>(() => gate.Consume(0));
        ulong old = gate.Begin();
        ulong current = gate.Begin();
        Assert.Throws<InvalidOperationException>(() => gate.Consume(old));
        gate.Consume(current);
        Assert.Throws<InvalidOperationException>(() => gate.Consume(current));
        ulong next = gate.Begin();
        Assert.Throws<InvalidOperationException>(() => gate.Consume(current));
        gate.Consume(next);
    }

    [Fact]
    public void DirectExecuteDispatchRejectsLifecycleAndFaultedContexts()
    {
        var execution = new RuntimeExecutionContext<TestFrame, string>();
        var frame = new TestFrame();
        var proposal = new RuntimePreparedTurn<string, string, object, string>(
            new(RuntimeTurnKind.Execute), "execute");
        var enter = new RuntimePreparedTurn<string, string, object, string>(
            new(RuntimeTurnKind.Enter), "enter");
        int calls = 0;
        Action<int, TestFrame> apply = (state, active) =>
        {
            Assert.Same(frame, active);
            calls += state;
        };
        Assert.Throws<InvalidOperationException>(() => execution.CommitExecuteTurn(proposal, 1, apply));
        execution.Start(frame, 1);
        Assert.Throws<InvalidOperationException>(() => execution.CommitExecuteTurn(enter, 1, apply));
        execution.CommitExecuteTurn(proposal, 3, apply);
        Assert.Equal(3, calls);
        Assert.Equal(RuntimeExecutionPhase.Running, execution.Phase);
        Assert.Same(frame, execution.Frames.Peek());
        Assert.Throws<InvalidDataException>(() =>
            execution.CommitExecuteTurn(proposal, 1, static (_, _) => throw new InvalidDataException()));
        Assert.Equal(RuntimeExecutionPhase.Running, execution.Phase);
        execution.RequestFault();
        Assert.Throws<InvalidOperationException>(() => execution.CommitExecuteTurn(proposal, 1, apply));
        execution.CommitFault();
        Assert.Throws<InvalidOperationException>(() => execution.CommitExecuteTurn(proposal, 1, apply));
        Assert.Equal(3, calls);
    }

    [Fact]
    public void DirectScopeDispatchPreservesPhaseAndRejectsOtherKinds()
    {
        var execution = new RuntimeExecutionContext<TestFrame, string>();
        var frame = new TestFrame();
        var step = new RuntimeScopeStep(RuntimeScopeChange.Enter, -1);
        var scope = new RuntimePreparedTurn<string, string, object, string>(
            new(RuntimeTurnKind.Scope, step), "scope");
        var execute = new RuntimePreparedTurn<string, string, object, string>(
            new(RuntimeTurnKind.Execute), "execute");
        int calls = 0;
        Action<int, TestFrame, RuntimeScopeStep> apply = (state, active, observed) =>
        {
            Assert.Same(frame, active);
            Assert.Equal(step, observed);
            calls += state;
        };
        Assert.Throws<InvalidOperationException>(() => execution.CommitScopeTurn(scope, 1, apply));
        execution.Start(frame, 1);
        Assert.Throws<InvalidOperationException>(() => execution.CommitScopeTurn(execute, 1, apply));
        execution.CommitScopeTurn(scope, 2, apply);
        Assert.Equal(RuntimeExecutionPhase.Running, execution.Phase);
        execution.RequestFault();
        Assert.Throws<InvalidOperationException>(() => execution.CommitScopeTurn(scope, 1, apply));
        execution.CommitFault();
        execution.CommitScopeTurn(scope, 3, apply);
        Assert.Equal(RuntimeExecutionPhase.Aborting, execution.Phase);
        Assert.Equal(5, calls);
    }

    [Fact]
    public void CommonCommitDispatcherOrdersCallReturnFaultAndTermination()
    {
        var execution = new RuntimeExecutionContext<TestFrame, string>();
        var root = new TestFrame();
        var callee = new TestFrame();
        var events = new List<string>();
        void Commit(RuntimeTurnKind kind, string? result = null, RuntimeCall<string, string>? call = null)
        {
            var proposal = new RuntimePreparedTurn<string, string, object, string>(new(kind), "test",
                result: result, invocation: call);
            execution.CommitTurn(proposal, f => f, 2,
                () => root, _ => events.Add("enter"), (_, _) => events.Add("scope"),
                _ => events.Add("apply"), _ => callee,
                (_, value) => events.Add("resume:" + value),
                (_, value) => events.Add("validate:" + value),
                (_, aborted) => events.Add(aborted ? "abort" : "retire"),
                () => events.Add("fault"), () => events.Add("terminate"));
        }
        Commit(RuntimeTurnKind.Start);
        Commit(RuntimeTurnKind.Call, call: new("callee", []));
        Assert.Same(callee, execution.Frames.Peek());
        Assert.True(root.ReturnContinuation.IsSuspended);
        Commit(RuntimeTurnKind.Return, "42");
        Assert.Equal(new[] { "apply", "validate:42", "retire", "resume:42" }, events);
        Assert.Same(root, execution.Frames.Peek());
        Assert.False(root.ReturnContinuation.IsSuspended);
        Commit(RuntimeTurnKind.Trap);
        Assert.Equal(RuntimeExecutionPhase.Aborting, execution.Phase);
        Commit(RuntimeTurnKind.Abort);
        Assert.Equal(RuntimeExecutionPhase.TerminationPending, execution.Phase);
        Commit(RuntimeTurnKind.Terminate);
        Assert.Equal(RuntimeExecutionPhase.Terminated, execution.Phase);
        Assert.Equal(new[] { "apply", "validate:42", "retire", "resume:42", "apply", "abort", "terminate" }, events);
        Assert.Throws<InvalidOperationException>(() => Commit(RuntimeTurnKind.Terminate));
    }

    [Fact]
    public void WorkspaceSealReusesReceiptWithoutAllowingUnsealedOrRepeatedTransfer()
    {
        var owner = new object();
        var workspace = new RuntimeInstructionWorkspace<string>(new List<string> { "original" }, owner, 4);
        RuntimePreparedFrame<string> receipt = workspace;
        Assert.Throws<InvalidOperationException>(() => receipt.Take(owner, 4));
        Assert.Throws<InvalidOperationException>(() => { _ = receipt.NextPc; });
        workspace.Stack.Add("prepared");
        Assert.Same(workspace, workspace.Seal(5));
        Assert.Equal(5, receipt.NextPc);
        Assert.Throws<InvalidOperationException>(() => workspace.Seal(6));
        Assert.Throws<InvalidOperationException>(() => workspace.Stack.Clear());
        Assert.Throws<InvalidOperationException>(() => receipt.Take(new object(), 4));
        Assert.Throws<InvalidOperationException>(() => receipt.Take(owner, 5));
        Assert.Equal(new[] { "original", "prepared" }, receipt.Take(owner, 4));
        Assert.Equal(5, receipt.NextPc);
        Assert.Throws<InvalidOperationException>(() => receipt.Take(owner, 4));

        var standalone = new RuntimePreparedFrame<string>(owner, 4, 5, new List<string> { "direct" });
        Assert.Equal(5, standalone.NextPc);
        Assert.Equal("direct", Assert.Single(standalone.Take(owner, 4)));
        Assert.Throws<InvalidOperationException>(() => standalone.Take(owner, 4));
    }

    [Fact]
    public void ReusableManagedScratchRevokesCapturedListsAcrossCommitAndDiscard()
    {
        var frame = new TestFrame(reuse: true);
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        frame.Stack.Add("live");
        var first = frame.OpenWorkspace();
        var old = first.Stack;
        old.Add("first");
        using var iterator = old.GetEnumerator();
        Assert.True(iterator.MoveNext());
        var prepared = first.Seal(0);
        Assert.Throws<InvalidOperationException>(() => old.Add("late"));
        Assert.Throws<InvalidOperationException>(() => iterator.MoveNext());
        Assert.Equal("live", Assert.Single(frame.Stack));
        frame.CommitWorkspace(prepared);
        Assert.Equal(new[] { "live", "first" }, frame.Stack);
        var second = frame.OpenWorkspace();
        var current = second.Stack;
        Assert.Throws<InvalidOperationException>(() => old.Clear());
        Assert.Throws<InvalidOperationException>(() => { _ = old[0]; });
        current[0] = "speculative";
        frame.DiscardWorkspace();
        Assert.Throws<InvalidOperationException>(() => current.Add("late"));
        Assert.Equal(new[] { "live", "first" }, frame.Stack);

        var abandoned = frame.OpenWorkspace();
        var abandonedList = abandoned.Stack;
        abandonedList.Clear();
        var stale = abandoned.Seal(0);
        var latest = frame.OpenWorkspace();
        Assert.Throws<InvalidOperationException>(() => frame.CommitWorkspace(stale));
        Assert.Equal(new[] { "live", "first" }, latest.Stack);
        latest.Stack.RemoveAt(1);
        frame.CommitWorkspace(latest.Seal(0));
        Assert.Equal("live", Assert.Single(frame.Stack));
        var last = frame.OpenWorkspace().Stack;
        frame.RetireManagedReferences();
        Assert.Throws<InvalidOperationException>(() => last.Clear());
        Assert.Empty(frame.Stack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalWorkspacePreservesIsolationAndRevokesAllReceiptCopies(bool swap)
    {
        TestFrame CreateFrame(bool reuse = true)
        {
            var frame = new TestFrame(reuse, swap);
            var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
            var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
            frame.Activation = activation;
            frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
            frame.CompleteEntry();
            frame.Stack.Add("live");
            return frame;
        }
        var owner = CreateFrame();
        var foreign = CreateFrame();
        Assert.Throws<InvalidOperationException>(() => CreateFrame(false).PrepareLocal("x", 0));
        var generic = owner.OpenWorkspace();
        var oldLease = generic.Stack;
        oldLease.Add("old");
        var oldReceipt = generic.Seal(0);
        var first = owner.PrepareLocal("first", 0);
        Assert.Throws<InvalidOperationException>(() => oldLease.Add("late"));
        Assert.Throws<InvalidOperationException>(() => owner.CommitWorkspace(oldReceipt));
        Assert.Throws<InvalidOperationException>(() => foreign.CommitLocalWorkspace(first));
        Assert.Equal("live", Assert.Single(owner.Stack));
        var second = owner.PrepareLocal("second", 0);
        Assert.Throws<InvalidOperationException>(() => owner.CommitLocalWorkspace(first));
        var formerLive = owner.Stack;
        owner.CommitLocalWorkspace(second);
        Assert.Equal(new[] { "live", "second" }, owner.Stack);
        if (swap)
        {
            Assert.NotSame(formerLive, owner.Stack);
            Assert.Empty(formerLive);
        }
        else Assert.Same(formerLive, owner.Stack);
        Assert.Throws<InvalidOperationException>(() => oldLease.Clear());
        Assert.Throws<InvalidOperationException>(() => owner.CommitLocalWorkspace(second));
        var discarded = owner.PrepareLocal("discard", 0);
        owner.DiscardWorkspace();
        Assert.Throws<InvalidOperationException>(() => owner.CommitLocalWorkspace(discarded));
        var superseded = owner.PrepareLocal("superseded", 0);
        Assert.Throws<InvalidDataException>(() => owner.PrepareLocal("trap", 0, true));
        Assert.Throws<InvalidOperationException>(() => owner.CommitLocalWorkspace(superseded));
        Assert.Equal(new[] { "live", "second" }, owner.Stack);
        var current = owner.PrepareLocal("current", 1);
        owner.CommitLocalWorkspace(current);
        Assert.Equal(1, owner.Pc);
        Assert.Equal(new[] { "live", "second", "current" }, owner.Stack);
        var retired = owner.PrepareLocal("retired", 1);
        owner.RetireManagedReferences();
        Assert.Throws<InvalidOperationException>(() => owner.CommitLocalWorkspace(retired));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnchangedLocalWorkspaceRevokesPriorLeasesAndPreservesStack(bool swap)
    {
        var frame = new TestFrame(reuse: true, swap: swap);
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        frame.Stack.Add("live");
        var live = frame.Stack;
        var initial = frame.PrepareUnchanged(1);
        frame.CommitLocalWorkspace(initial);
        Assert.Same(live, frame.Stack);
        Assert.Equal("live", Assert.Single(frame.Stack));
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(initial));
        var leased = frame.OpenWorkspace();
        var captured = leased.Stack;
        captured.Add("speculative");
        var obsolete = leased.Seal(2);
        var unchanged = frame.PrepareUnchanged(2);
        Assert.Throws<InvalidOperationException>(() => captured.Clear());
        Assert.Throws<InvalidOperationException>(() => frame.CommitWorkspace(obsolete));
        frame.CommitLocalWorkspace(unchanged);
        Assert.Equal(2, frame.Pc);
        Assert.Same(live, frame.Stack);
        Assert.Equal("live", Assert.Single(frame.Stack));
        var discarded = frame.PrepareUnchanged(3);
        frame.DiscardWorkspace();
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(discarded));
        var previous = frame.PrepareUnchanged(3);
        var changed = frame.PrepareLocal("new", 3);
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(previous));
        frame.CommitLocalWorkspace(changed);
        Assert.Equal(new[] { "live", "new" }, frame.Stack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalSuffixWorkspaceCommitsOnlyExactCurrentEdit(bool swap)
    {
        var frame = new TestFrame(reuse: true, swap: swap);
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        frame.Stack.AddRange(["prefix", "a", "b"]);
        var live = frame.Stack;
        var lease = frame.OpenWorkspace().Stack;
        lease.Add("speculative");
        var replace = frame.PrepareSuffix(1, 2, "result");
        Assert.Throws<InvalidOperationException>(() => lease.Clear());
        Assert.Equal(new[] { "prefix", "a", "b" }, frame.Stack);
        frame.CommitLocalWorkspace(replace);
        Assert.Same(live, frame.Stack);
        Assert.Equal(new[] { "prefix", "result" }, frame.Stack);
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(replace));
        var discarded = frame.PrepareSuffix(2, 1, null);
        frame.DiscardWorkspace();
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(discarded));
        var superseded = frame.PrepareSuffix(2, 0, "stale");
        var unchanged = frame.PrepareUnchanged(2);
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(superseded));
        frame.CommitLocalWorkspace(unchanged);
        var append = frame.PrepareSuffix(3, 0, "next");
        frame.CommitLocalWorkspace(append);
        Assert.Equal(new[] { "prefix", "result", "next" }, frame.Stack);
        var retired = frame.PrepareSuffix(4, 1, null);
        frame.RetireManagedReferences();
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(retired));
        Assert.Empty(frame.Stack);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(6, 2)]
    [InlineData(6, 1)]
    public void LocalRotationPreservesPrefixAndInvalidatesSpeculation(int depth, int count)
    {
        var frame = new TestFrame(reuse: true, swap: true);
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        var input = new[] { "prefix", "a", "b", "c", "d", "e", "f" };
        frame.Stack.AddRange(input);
        var live = frame.Stack;
        var stale = frame.PrepareRotation(1, depth, count);
        frame.DiscardWorkspace();
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(stale));
        Assert.Equal(input, frame.Stack.ToArray());
        var receipt = frame.PrepareRotation(1, depth, count);
        Assert.Equal(input, frame.Stack.ToArray());
        frame.CommitLocalWorkspace(receipt);
        Assert.Same(live, frame.Stack);
        var expected = input.Take(input.Length - depth)
            .Concat(input.Skip(input.Length - depth + count))
            .Concat(input.Skip(input.Length - depth).Take(count)).ToArray();
        Assert.Equal(expected, frame.Stack.ToArray());
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(receipt));
        Assert.Equal(1, frame.Pc);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(7, true)]
    [InlineData(128, true)]
    [InlineData(1, false)]
    [InlineData(7, false)]
    [InlineData(128, false)]
    public void LocalIndexedEditPreservesExactOrderAndRejectsStaleReceipt(int depth, bool move)
    {
        var frame = new TestFrame(reuse: true, swap: true);
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        var input = Enumerable.Range(0, 129).Select(i => i.ToString()).ToArray();
        frame.Stack.AddRange(input);
        var live = frame.Stack;
        var stale = frame.PrepareIndexedEdit(1, depth, move);
        frame.DiscardWorkspace();
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(stale));
        Assert.Equal(input, frame.Stack.ToArray());
        var receipt = frame.PrepareIndexedEdit(1, depth, move);
        Assert.Equal(input, frame.Stack.ToArray());
        frame.CommitLocalWorkspace(receipt);
        Assert.Same(live, frame.Stack);
        var expected = input.ToList();
        var value = expected[expected.Count - depth];
        expected.RemoveAt(expected.Count - depth);
        if (move) expected.Add(value);
        Assert.Equal(expected, frame.Stack);
        Assert.Throws<InvalidOperationException>(() => frame.CommitLocalWorkspace(receipt));
        Assert.Equal(1, frame.Pc);
    }

    [Fact]
    public void WorkspaceGenerationRejectsSupersededAndForeignTurnsAtSamePc()
    {
        TestFrame CreateFrame()
        {
            var frame = new TestFrame();
            var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
            var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
            frame.Activation = activation;
            frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
            frame.CompleteEntry();
            return frame;
        }
        var owner = CreateFrame();
        var foreign = CreateFrame();
        owner.Stack.Add("live");
        var first = owner.OpenWorkspace();
        first.Stack.Add("discarded");
        var obsolete = first.Seal(0);
        var second = owner.OpenWorkspace();
        Assert.Equal("live", Assert.Single(second.Stack));
        Assert.Throws<InvalidOperationException>(() => owner.CommitWorkspace(obsolete));
        second.Stack.Add("current");
        var prepared = second.Seal(0);
        Assert.Throws<InvalidOperationException>(() => foreign.CommitWorkspace(prepared));
        Assert.Equal("live", Assert.Single(owner.Stack));
        owner.CommitWorkspace(prepared);
        Assert.Equal(new[] { "live", "current" }, owner.Stack);
        Assert.Throws<InvalidOperationException>(() => owner.CommitWorkspace(prepared));

        var invalidated = owner.OpenWorkspace();
        owner.DiscardWorkspace();
        Assert.Throws<InvalidOperationException>(() => { _ = invalidated.Stack; });
        var retired = owner.OpenWorkspace().Seal(0);
        owner.RetireManagedReferences();
        Assert.Throws<InvalidOperationException>(() => owner.CommitWorkspace(retired));
        Assert.Empty(owner.Stack);
    }

    [Fact]
    public void PreparedTurnValidatesWritesBeforePublishingWorkspaceAndIsSingleUse()
    {
        var frame = new TestFrame();
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        frame.Activation = activation;
        frame.ScopeStack.Commit(new(RuntimeScopeChange.Enter, -1), _ => new(activation, 1), (_, _) => { });
        frame.CompleteEntry();
        var workspace = frame.OpenWorkspace();
        workspace.Stack.Add("prepared");
        var bank = new RuntimeBindingBank<int, string, string>();
        bank.TryDeclare(1, "text");
        var update = bank.BeginUpdate();
        update.Set(1, "value");
        var turn = new RuntimePreparedTurn<string, string, RuntimeBindingBank<int, string, string>.Update, string>(
            new(RuntimeTurnKind.Execute), "metadata", 1, workspace.Seal(1), update);
        Assert.Throws<InvalidOperationException>(() =>
            turn.ApplyState(frame, _ => throw new InvalidOperationException(), _ => { }));
        Assert.Empty(frame.Stack);
        Assert.Equal(0, frame.Pc);
        Assert.False(bank.Get(1).Slot.Initialized);
        turn.ApplyState(frame, u => u.Validate(bank), u => u.Commit(bank));
        Assert.Equal("prepared", Assert.Single(frame.Stack));
        Assert.Equal(1, frame.Pc);
        Assert.True(bank.Get(1).Slot.TryRead(out var value));
        Assert.Equal("value", value);
        Assert.Throws<InvalidOperationException>(() =>
            turn.ApplyState(frame, u => u.Validate(bank), u => u.Commit(bank)));
    }

    [Fact]
    public void CommonTurnPlanningAdmitsRootBeforeExecutionAndRetiresBeforeReturn()
    {
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        var execution = new RuntimeExecutionContext<TestFrame, string>();
        var frame = new TestFrame();
        RuntimeTurnDecision Plan() => execution.PlanTurn<string>(f => f, _ => new([-1, 7]));
        Assert.Equal(RuntimeTurnKind.Start, Plan().Kind);
        execution.Start(frame, 1);
        Assert.Equal(RuntimeTurnKind.Enter, Plan().Kind);
        frame.Activation = activation;
        ulong ordinal = 0;
        void Commit(RuntimeTurnDecision decision) =>
            frame.ScopeStack.Commit(decision.Scope, _ => new(activation, ++ordinal), (_, _) => { });
        var root = Plan();
        Assert.Equal(new RuntimeScopeStep(RuntimeScopeChange.Enter, -1), root.Scope);
        Assert.Equal(0UL, ordinal);
        Commit(root);
        frame.CompleteEntry();
        Commit(Plan());
        Assert.Equal(RuntimeTurnKind.Execute, Plan().Kind);
        frame.RequestReturn(null);
        var leave = Plan();
        Assert.Equal(new RuntimeScopeStep(RuntimeScopeChange.Leave, 7), leave.Scope);
        Commit(leave);
        Commit(Plan());
        Assert.Equal(RuntimeTurnKind.Return, Plan().Kind);
        Assert.Equal(2UL, ordinal);
    }

    [Fact]
    public void ContextLifecycleRejectsPrematureTerminationAndPreservesFaultUnwind()
    {
        var execution = new RuntimeExecutionContext<object, string>();
        var root = new object();
        Assert.Equal(RuntimeExecutionPhase.Pending, execution.Phase);
        Assert.Throws<InvalidOperationException>(execution.Terminate);
        execution.Start(root, 2);
        Assert.Equal(RuntimeExecutionPhase.Running, execution.Phase);
        Assert.Throws<InvalidOperationException>(() => execution.Complete("early"));
        execution.RequestFault();
        Assert.Equal(RuntimeExecutionPhase.FaultPending, execution.Phase);
        execution.CommitFault();
        Assert.Equal(RuntimeExecutionPhase.Aborting, execution.Phase);
        execution.Frames.Close(root, true, null, () => execution.Complete("not delivered"));
        Assert.Null(execution.Result);
        Assert.Equal(RuntimeExecutionPhase.TerminationPending, execution.Phase);
        execution.Terminate();
        Assert.Equal(RuntimeExecutionPhase.Terminated, execution.Phase);
        Assert.Throws<InvalidOperationException>(() => execution.Start(root, 2));

        var normal = new RuntimeExecutionContext<object, string>();
        normal.Start(root, 1);
        normal.Frames.Close(root, false, null, () => normal.Complete("42"));
        Assert.Equal("42", normal.Result);
        normal.Terminate();
    }

    [Fact]
    public void LiveScopePlanningMatchesArrayPathsWithoutAllocatingPerStep()
    {
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        var scopes = new RuntimeScopeStack();
        ulong ordinal = 0;
        Ubytec.Language.Portable.PortableScopeInstanceId Admit(int _) => new(activation, ++ordinal);
        void Retire(int _, Ubytec.Language.Portable.PortableScopeInstanceId scope) { }

        int[][] paths = [[], [-1], [-1, 10], [-1, 10, 20], [-1, 10, 30], [-1, 40]];
        foreach (var current in paths)
        {
            foreach (var step in scopes.Plan(current)) scopes.Commit(step, Admit, Retire);
            foreach (var target in paths)
                foreach (int? reentry in new int?[] { null, -1, 10, 20, 30, 40, 99 })
                {
                    Assert.Equal(RuntimeScopePath.Next(current, target, reentry), scopes.Next(target, reentry));
                    Assert.Equal(RuntimeScopePath.Plan(current, target, reentry), scopes.Plan(target, reentry));
                    Assert.Equal(current.Length, scopes.Count);
                }
        }
        foreach (var step in scopes.Plan(paths[3])) scopes.Commit(step, Admit, Retire);
        var stable = paths[3];
        for (int i = 0; i < 4096; i++) _ = scopes.Next(stable);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var last = default(RuntimeScopeStep);
        for (int i = 0; i < 4096; i++) last = scopes.Next(stable);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(RuntimeScopeChange.None, last.Change);
        Assert.Equal(0L, allocated);
        Assert.Throws<InvalidOperationException>(() =>
            scopes.Commit(new(RuntimeScopeChange.Enter, 10), Admit, Retire));
    }

    [Fact]
    public void LiveScopeFrontierSeparatesPlanningFromCommitAndReentry()
    {
        var context = new Ubytec.Language.Portable.PortableRuntimeContextId(Guid.NewGuid(), 1);
        var activation = new Ubytec.Language.Portable.PortableActivationId(context, 1);
        var scopes = new RuntimeScopeStack();
        ulong ordinal = 0;
        var retired = new List<ulong>();
        Ubytec.Language.Portable.PortableScopeInstanceId Admit(int _) => new(activation, ++ordinal);
        void Retire(int _, Ubytec.Language.Portable.PortableScopeInstanceId scope) => retired.Add(scope.Ordinal);

        int[] path = [-1, 10, 20];
        var steps = scopes.Plan(path);
        Assert.Equal(0, scopes.Count);
        Assert.Equal(0UL, ordinal);
        foreach (var step in steps) scopes.Commit(step, Admit, Retire);
        Assert.Equal(3, scopes.Count);
        Assert.Equal(3UL, ordinal);
        var reentry = scopes.Plan(path, 10);
        Assert.Equal(new[] { 20, 10, 10, 20 }, reentry.Select(step => step.Region));
        Assert.Throws<InvalidOperationException>(() =>
            scopes.Commit(new(RuntimeScopeChange.Leave, 10), Admit, Retire));
        Assert.Throws<InvalidOperationException>(() =>
            scopes.Commit(reentry[0], Admit, (_, _) => throw new InvalidOperationException()));
        Assert.Equal(3, scopes.Count);
        Assert.Empty(retired);
        foreach (var step in reentry) scopes.Commit(step, Admit, Retire);
        Assert.Equal(new ulong[] { 3, 2 }, retired);
        Assert.Equal(5UL, ordinal);
        Assert.Equal(RuntimeScopeChange.None, scopes.Next(path).Change);
        foreach (var step in scopes.Plan([])) scopes.Commit(step, Admit, Retire);
        Assert.Equal(new ulong[] { 3, 2, 5, 4, 1 }, retired);
        Assert.Equal(0, scopes.Count);
    }

    [Fact]
    public void RetirementObservationPrecedesRemovalAndContinuation()
    {
        var frames = new RuntimeActivations<object>();
        var outer = new object();
        var inner = new object();
        frames.Enter(outer, 2);
        frames.Enter(inner, 2);
        int observations = 0, resumes = 0;
        int Observe() { observations++; Assert.Same(inner, frames.Peek()); return 42; }
        Assert.Throws<InvalidOperationException>(() =>
            frames.CloseObserved(outer, false, Observe, _ => resumes++, () => { }));
        Assert.Equal(0, observations);
        Assert.Throws<InvalidOperationException>(() =>
            frames.CloseObserved<int>(inner, false, () => throw new InvalidOperationException(),
                _ => resumes++, () => { }));
        Assert.Same(inner, frames.Peek());
        Assert.Equal(0, resumes);
        Assert.Equal(42, frames.CloseObserved(inner, false, Observe,
            caller => { Assert.Same(outer, caller); Assert.Equal(1, observations); resumes++; }, () => { }));
        Assert.Equal(1, resumes);
        Assert.Equal(1, frames.Count);
    }

    [Fact]
    public void ReturnContinuationIsSingleUseAndDistinguishesVoid()
    {
        var continuation = new RuntimeReturnContinuation<string>();
        var delivered = new List<string?>();
        Assert.Throws<InvalidOperationException>(() => continuation.Resume("orphan"));
        continuation.Suspend(delivered.Add, result =>
        {
            if (result is null) throw new InvalidOperationException("Value required.");
        });
        Assert.Throws<InvalidOperationException>(() => continuation.Suspend(delivered.Add));
        Assert.Throws<InvalidOperationException>(() => continuation.Validate(null));
        Assert.True(continuation.IsSuspended);
        Assert.Empty(delivered);
        continuation.Validate("value");
        continuation.Resume("value");
        Assert.False(continuation.IsSuspended);
        Assert.Throws<InvalidOperationException>(() => continuation.Resume("duplicate"));
        continuation.Suspend(delivered.Add);
        continuation.Validate(null);
        continuation.Resume(null);
        Assert.Equal(new string?[] { "value", null }, delivered.ToArray());
        continuation.Suspend(delivered.Add);
        continuation.Cancel();
        Assert.False(continuation.IsSuspended);
        Assert.Throws<InvalidOperationException>(() => continuation.Resume("aborted"));
        Assert.Equal(2, delivered.Count);
    }

    [Fact]
    public void ObservedAbortCancelsSuspendedCallerWithoutDeliveringValue()
    {
        var frames = new RuntimeActivations<RuntimeReturnContinuation<string>>();
        var caller = new RuntimeReturnContinuation<string>();
        var callee = new RuntimeReturnContinuation<string>();
        int delivered = 0;
        caller.Suspend(_ => delivered++);
        frames.Enter(caller, 2);
        frames.Enter(callee, 2);
        frames.CloseObserved(callee, true,
            () => { Assert.True(caller.IsSuspended); return true; },
            _ => throw new InvalidOperationException("Abort cannot resume."),
            () => throw new InvalidOperationException("Caller is still live."),
            suspended => suspended.Cancel());
        Assert.Same(caller, frames.Peek());
        Assert.False(caller.IsSuspended);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public void CallReturnAndAbortUseOneLifoContract()
    {
        var frames = new RuntimeActivations<object>();
        var outer = new object();
        var inner = new object();
        frames.Enter(outer, 2);
        frames.Enter(inner, 2);
        Assert.Same(outer, frames.Caller);
        Assert.Throws<InvalidOperationException>(() => frames.Enter(new object(), 2));
        Assert.Throws<InvalidOperationException>(() => frames.Close(outer, false, null, () => { }));
        object? resumed = null;
        bool completed = false;
        frames.Close(inner, false, value => resumed = value, () => completed = true);
        Assert.Same(outer, resumed);
        Assert.False(completed);
        frames.Enter(inner, 2);
        resumed = null;
        frames.Close(inner, true, value => resumed = value, () => completed = true);
        Assert.Null(resumed);
        Assert.Same(outer, frames.Peek());
        frames.Close(outer, true, null, () => completed = true);
        Assert.True(completed);
        Assert.Equal(0, frames.Count);
    }
}
