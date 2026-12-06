using Ubytec.Language.AST;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableRuntimeIdentityTests
{
    private static byte[] Image()
    {
        var source = SourceCompiler.Compile("""
            module (name:"event-identity", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    push 1;
                    return;
                }
            }
            """, emitProcessEntryPoint: false);
        return PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
    }

    private static byte[] BindingImage()
    {
        var source = SourceCompiler.Compile("""
            module (name:"binding-identity", version:"0.1", author:"Ubytec")
            {
                func Main() -> t_int64
                {
                    t_int64 a 42;
                    t_int64 b 42;
                    return @a;
                }
            }
            """, emitProcessEntryPoint: false);
        return PortableModuleFormat.Encode(source.Module, contractManifest: null,
            includeIndexedExecutable: true, portableContracts: source.PortableContracts,
            executionProfile: PortableExecutionProfile.DirectOnly);
    }

    [Fact]
    public void PublishedObservationStoragePreservesRecordAndBinaryContracts()
    {
        var session = Guid.NewGuid();
        var context = new PortableRuntimeContextId(session, 1);
        var id = new PortableRuntimeEventId(context, 1);
        var active = new PortableActivationId(context, 1);
        var instance = new PortableLoadedInstanceId(session, 1);
        var occurrence = new PortableInstructionOccurrence(new string('A', 64), 0, 4);
        var lifecycle = new PortableLifecycleEvent(id, active, instance, 0, PortableLifecycleKind.Enter);
        var instruction = new PortableRuntimeEvent(id, active, instance, occurrence);
        var fault = new PortableRuntimeFault(id, active, instance, occurrence.ExecutableDigest, 4, 11, null);
        var scope = new PortableObservedScopeEvent(id, new(active, 1), instance, 0, true);

        var empty = new PortablePublishedEvent(1, 1, id, null, null, null, null);
        var cases = new[]
        {
            empty,
            empty with { Lifecycle = lifecycle },
            empty with { Instruction = instruction },
            empty with { Fault = fault },
            empty with { Scope = scope }
        };
        foreach (var value in cases)
        {
            var copy = new PortablePublishedEvent(value.CommitSequence, value.LogicalTime, value.Id,
                value.Lifecycle, value.Instruction, value.Fault, value.Dependency, Scope: value.Scope);
            Assert.Equal(value, copy);
            Assert.Equal(value.GetHashCode(), copy.GetHashCode());
            Assert.Equal(value, PortableEventBinaryCodec.Decode(PortableEventBinaryCodec.Encode(value)));
            var (_, _, _, l, i, f, _, _, _, _, s) = value;
            Assert.Equal(value.Lifecycle, l);
            Assert.Equal(value.Instruction, i);
            Assert.Equal(value.Fault, f);
            Assert.Equal(value.Scope, s);
            Assert.Equal(empty, value with { Lifecycle = null, Instruction = null, Fault = null, Scope = null });
            Assert.Same(value, value.ProjectPublic().PublicEvent);
            Assert.Null((value with { Visibility = PortableEventVisibility.Secret }).ProjectPublic().PublicEvent);
        }
        Assert.NotEqual(cases[1], cases[2]);
        Assert.Equal(lifecycle, cases[1].Lifecycle!.Value);
        Assert.Equal(instruction, cases[2].Instruction!.Value);
        Assert.Equal(fault, cases[3].Fault!.Value);
        Assert.Equal(scope, cases[4].Scope!.Value);
        Assert.Null(empty.Lifecycle);
        Assert.Null(empty.Instruction);
        Assert.Null(empty.Fault);
        Assert.Null(empty.Scope);
    }

    [Fact]
    public void GuardedIdentityEvidenceMatchesVerifiedSitesAndRejectsInteriorOffsets()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var verified = PortableBinaryVerifier.Admit(BindingImage(), 1000, PortableExecutionProfile.DirectOnly);
        using var storage = new ConfidentialIdentityStorage(verified, ConfidentialPlaintextMemory.Guarded);
        Assert.Equal(verified.BindingCounts.ToArray(), storage.BindingCounts.ToArray());
        foreach (var site in verified.Sites)
        {
            Assert.True(storage.TryFind(site.FunctionIndex, site.InstructionOffset, out var found));
            Assert.Equal(site, found);
        }
        Assert.False(storage.TryFind(0, 1, out _));
        Assert.False(storage.TryFind(uint.MaxValue, 0, out _));

        var runtime = new PortableRuntimeIdentity();
        var loaded = runtime.RegisterVerified(verified, ConfidentialPlaintextMemory.Guarded);
        var context = runtime.CreateContext();
        var active = runtime.Enter(context, loaded, 0);
        Assert.Throws<InvalidOperationException>(() => runtime.Unload(loaded));
        Assert.Throws<InvalidDataException>(() => runtime.Record(active, 1));
        var first = runtime.Record(active, verified.Sites[0].InstructionOffset);
        Assert.Equal(1UL, first.Id.Sequence);
        Assert.Equal(verified.Sites[0], first.Occurrence);
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.ResolveBindingIdentity(active, 2));
        runtime.Leave(active);
        runtime.Unload(loaded);
        Assert.Throws<InvalidOperationException>(() => runtime.Enter(context, loaded, 0));
        var abandoned = runtime.RegisterVerified(verified, ConfidentialPlaintextMemory.Guarded);
        runtime.DiscardGuardedEvidence();
        Assert.Throws<InvalidOperationException>(() => runtime.Enter(context, abandoned, 0));
        runtime.RetireContext(context);
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => storage.TryFind(0, 0, out _));
        Assert.Throws<ObjectDisposedException>(() => { _ = storage.BindingCounts[0]; });
    }

    [Fact]
    public void AdmissionEvidenceRegistersFreshInstancesWithoutRetainingExecutableBytes()
    {
        byte[] image = BindingImage();
        var verified = PortableBinaryVerifier.Admit(image, 1000, PortableExecutionProfile.DirectOnly);
        Assert.Equal(new uint[] { 2 }, verified.BindingCounts.ToArray());
        Assert.Equal(PortableBinaryVerifier.IdentifyInstructions(image, 1000,
            PortableExecutionProfile.DirectOnly).ToArray(), verified.Sites.ToArray());
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Admit(image, 1,
            PortableExecutionProfile.DirectOnly));
        Array.Clear(image);
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Admit(image, 1000,
            PortableExecutionProfile.DirectOnly));

        var runtime = new PortableRuntimeIdentity();
        var first = runtime.RegisterVerified(verified);
        var second = runtime.RegisterVerified(verified);
        Assert.NotEqual(first, second);
        var context = runtime.CreateContext();
        var activation = runtime.Enter(context, first, 0);
        var root = runtime.EnterScope(activation);
        Assert.Equal(1u, runtime.ResolveScopedBindingIdentity(root, 1).BindingIndex);
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.ResolveScopedBindingIdentity(root, 2));
        var site = verified.Sites[0];
        Assert.Equal(site, runtime.Record(activation, site.InstructionOffset).Occurrence);
        runtime.LeaveScope(root);
        runtime.Leave(activation);
        runtime.RetireContext(context);
        runtime.Unload(first);
        runtime.Unload(second);
    }

    [Fact]
    public void SourceScopesShareIdentityDomainButCannotMasqueradeAsVerifiedInstructions()
    {
        var runtime = new PortableRuntimeIdentity();
        var module = runtime.RegisterManagedSource([2], [5]);
        var context = runtime.CreateContext();
        var outer = runtime.Enter(context, module, 0);
        var root = runtime.EnterScope(outer);
        var first = runtime.EnterScope(outer);
        Assert.Throws<InvalidOperationException>(() => runtime.LeaveScope(root));
        Assert.Throws<InvalidOperationException>(() => runtime.Leave(outer));
        Assert.Throws<InvalidOperationException>(() => runtime.ResolveBindingIdentity(outer, 0));
        Assert.Throws<InvalidDataException>(() => runtime.Record(outer, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.RequireCurrentSource(outer, 5));
        runtime.RequireCurrentSource(outer, 4);
        var inner = runtime.Enter(context, module, 0);
        Assert.Throws<InvalidOperationException>(() => runtime.RequireCurrentSource(outer, 0));
        Assert.Throws<InvalidOperationException>(() => runtime.LeaveScope(first));
        var nested = runtime.EnterScope(inner);
        Assert.True(runtime.IsScopeLive(first));
        runtime.LeaveScope(nested);
        runtime.Leave(inner);
        Assert.False(runtime.IsScopeLive(nested));
        runtime.LeaveScope(first);
        Assert.False(runtime.IsScopeLive(first));
        var second = runtime.EnterScope(outer);
        Assert.NotEqual(first, second);
        Assert.NotEqual(new PortableScopedBindingInstanceId(first, 0),
            new PortableScopedBindingInstanceId(second, 0));
        runtime.LeaveScope(second);
        runtime.LeaveScope(root);
        runtime.Leave(outer);
        runtime.RetireContext(context);
        runtime.Unload(module);
    }

    [Fact]
    public void VerifiedWireScopesUseTheSameTemporalIdentityAndLedgerAsSource()
    {
        var coordinator = new PortableTemporalCoordinator();
        var runtime = coordinator.Identity;
        var module = runtime.Load(BindingImage(), PortableExecutionProfile.DirectOnly);
        var context = coordinator.CreateContext();
        PortableActivationId activation = default;
        PortableScopeInstanceId root = default, first = default, second = default;
        void Commit(Action<PortableTurnKey> action) =>
            coordinator.RunScalarRound(key => key, (key, _) => action(key), false);

        Commit(key =>
        {
            var entry = runtime.EnterObserved(key.Context, module, 0);
            activation = entry.Activation;
            coordinator.Publication.PublishScalar(entry,
                new(key.Round, PortableScalarBoundaryKind.Enter, 0, null, null));
        });
        Commit(key => root = coordinator.EnterScope(key, activation));
        Commit(key => first = coordinator.EnterScope(key, activation));
        var old = runtime.ResolveScopedBindingIdentity(first, 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.ResolveScopedBindingIdentity(first, 2));
        Assert.Throws<InvalidOperationException>(() => runtime.CloseObserved(activation));
        Assert.Throws<InvalidOperationException>(() => runtime.LeaveScope(root));
        Commit(key => coordinator.LeaveScope(key, first));
        Assert.Throws<InvalidOperationException>(() => runtime.ResolveScopedBindingIdentity(first, 0));
        Commit(key => second = coordinator.EnterScope(key, activation));
        Assert.NotEqual(old, runtime.ResolveScopedBindingIdentity(second, 0));
        Assert.True(runtime.IsScopeLive(root));
        Commit(key => coordinator.LeaveScope(key, second));
        Commit(key => coordinator.LeaveScope(key, root));
        Commit(key => coordinator.Publication.PublishScalar(runtime.CloseObserved(activation),
            new(key.Round, PortableScalarBoundaryKind.Return, 0, null, 42)));
        Commit(key => coordinator.TerminateScalar(key));
        runtime.Unload(module);
        var scopes = coordinator.Events.Where(e =>
            e.Effect?.Kind is PortableTemporalEffectKind.ScopeEnter or PortableTemporalEffectKind.ScopeLeave).ToArray();
        Assert.Equal(new ulong[] { 1, 2, 2, 3, 3, 1 }, scopes.Select(e => e.Effect!.Value));
        Assert.All(scopes, e =>
        {
            Assert.Equal(context, e.Id.Context);
            Assert.Equal(activation.Ordinal, e.Effect!.Auxiliary);
            Assert.Equal(PortableEventDomain.Semantic, e.Domain);
        });
        Assert.Equal(0, coordinator.LiveCount);
    }

    [Fact]
    public void BindingIdentityIsActivationScopedAndIndependentOfEqualValues()
    {
        var runtime = new PortableRuntimeIdentity();
        var module = runtime.Load(BindingImage(), PortableExecutionProfile.DirectOnly);
        var context = runtime.CreateContext();
        var outer = runtime.Enter(context, module, 0);
        var a = runtime.ResolveBindingIdentity(outer, 0);
        Assert.Equal(a, runtime.ResolveBindingIdentity(outer, 0));
        Assert.NotEqual(a, runtime.ResolveBindingIdentity(outer, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.ResolveBindingIdentity(outer, 2));
        var inner = runtime.Enter(context, module, 0);
        var nestedA = runtime.ResolveBindingIdentity(inner, 0);
        Assert.NotEqual(a, nestedA);
        Assert.Equal(a, runtime.ResolveBindingIdentity(outer, 0));
        runtime.Leave(inner);
        Assert.Throws<InvalidOperationException>(() => runtime.ResolveBindingIdentity(inner, 0));
        runtime.Leave(outer);
        var later = runtime.Enter(context, module, 0);
        Assert.NotEqual(a, runtime.ResolveBindingIdentity(later, 0));
        Assert.Throws<InvalidOperationException>(() => runtime.ResolveBindingIdentity(outer, 0));
        Assert.Equal(1UL, runtime.Record(later, 0).Id.Sequence);
    }

    [Fact]
    public void BindingIdentitiesDistinguishContextsAndSessionsAndAbortInvalidatesResolution()
    {
        byte[] image = BindingImage();
        var runtime = new PortableRuntimeIdentity();
        var module = runtime.Load(image, PortableExecutionProfile.DirectOnly);
        var c1 = runtime.CreateContext();
        var c2 = runtime.CreateContext();
        var a1 = runtime.Enter(c1, module, 0);
        var a2 = runtime.Enter(c2, module, 0);
        var first = runtime.ResolveBindingIdentity(a1, 0);
        Assert.NotEqual(first, runtime.ResolveBindingIdentity(a2, 0));
        var fresh = new PortableRuntimeIdentity();
        var freshModule = fresh.Load(image, PortableExecutionProfile.DirectOnly);
        var freshActivation = fresh.Enter(fresh.CreateContext(), freshModule, 0);
        Assert.NotEqual(first, fresh.ResolveBindingIdentity(freshActivation, 0));
        Assert.Throws<InvalidOperationException>(() => fresh.ResolveBindingIdentity(a1, 0));
        runtime.CloseObserved(a1, aborted: true);
        Assert.Throws<InvalidOperationException>(() => runtime.ResolveBindingIdentity(a1, 0));
        Assert.Equal(a2, runtime.ResolveBindingIdentity(a2, 0).Activation);
    }

    [Fact]
    public void ActivationLookupPreservesSuspendedAncestorsAndExactDirectCaller()
    {
        var runtime = new PortableRuntimeIdentity();
        var module = runtime.RegisterManagedSource([2u], [1]);
        var context = runtime.CreateContext();
        var outer = runtime.Enter(context, module, 0);
        var scope = runtime.EnterScope(outer);
        var child = runtime.Enter(context, module, 0);
        var leaf = runtime.Enter(context, module, 0);
        var otherContext = runtime.CreateContext();
        var foreign = runtime.Enter(otherContext, module, 0);

        Assert.True(runtime.IsActivationLive(outer));
        Assert.True(runtime.IsActivationLive(child));
        Assert.True(runtime.IsActivationLive(leaf));
        Assert.True(runtime.IsActivationLive(foreign));
        Assert.Equal(outer, runtime.ResolveScopedBindingIdentity(scope, 0).Activation);
        Assert.True(runtime.IsDirectCaller(child, leaf));
        Assert.False(runtime.IsDirectCaller(outer, leaf));
        Assert.False(runtime.IsDirectCaller(outer, child));
        Assert.False(runtime.IsDirectCaller(foreign, leaf));
        Assert.False(runtime.IsDirectCaller(leaf, leaf));

        runtime.Leave(leaf);
        Assert.False(runtime.IsActivationLive(leaf));
        Assert.False(runtime.IsDirectCaller(child, leaf));
        Assert.True(runtime.IsDirectCaller(outer, child));
        runtime.Leave(child);
        runtime.LeaveScope(scope);
        runtime.Leave(outer);
        runtime.RetireContext(context);
        Assert.False(runtime.IsActivationLive(outer));
        Assert.False(runtime.IsDirectCaller(outer, child));

        runtime.Leave(foreign);
        runtime.RetireContext(otherContext);
        runtime.Unload(module);
    }

    [Fact]
    public void RepeatedOccurrencesAndRecursionHaveDistinctEvents()
    {
        var runtime = new PortableRuntimeIdentity();
        var module = runtime.Load(Image(), PortableExecutionProfile.DirectOnly);
        var context = runtime.CreateContext();
        var outer = runtime.Enter(context, module, 0);
        var a = runtime.Record(outer, 0);
        var b = runtime.Record(outer, 0);
        var inner = runtime.Enter(context, module, 0);
        var c = runtime.Record(inner, 0);
        Assert.Equal(a.Occurrence, c.Occurrence);
        Assert.Equal(a.Activation, b.Activation);
        Assert.NotEqual(a.Activation, c.Activation);
        Assert.Equal(new ulong[] { 1, 2, 3 }, new[] { a.Id.Sequence, b.Id.Sequence, c.Id.Sequence });
        Assert.Throws<InvalidOperationException>(() => runtime.Record(outer, 0));
        Assert.Throws<InvalidOperationException>(() => runtime.Leave(outer));
        Assert.Throws<InvalidOperationException>(() => runtime.Unload(module));
        runtime.Leave(inner);
        Assert.Equal(4UL, runtime.Record(outer, 0).Id.Sequence);
        runtime.Leave(outer);
        runtime.RetireContext(context);
        runtime.Unload(module);
    }

    [Fact]
    public void IdenticalImagesAndFreshSessionsDoNotCollapse()
    {
        byte[] bytes = Image();
        var runtime = new PortableRuntimeIdentity();
        var left = runtime.Load(bytes, PortableExecutionProfile.DirectOnly);
        var right = runtime.Load(bytes, PortableExecutionProfile.DirectOnly);
        var c = runtime.CreateContext();
        var a = runtime.Enter(c, left, 0);
        var e = runtime.Record(a, 0);
        runtime.Leave(a);
        var b = runtime.Enter(c, right, 0);
        var f = runtime.Record(b, 0);
        Assert.Equal(e.Occurrence, f.Occurrence);
        Assert.NotEqual(e.Instance, f.Instance);
        Assert.NotEqual(e.Id, f.Id);
        var fresh = new PortableRuntimeIdentity();
        Assert.NotEqual(runtime.Session, fresh.Session);
        Assert.Throws<InvalidOperationException>(() => fresh.Enter(c, left, 0));
    }

    [Fact]
    public void InvalidSitesAndStaleHandlesDoNotConsumeOrReuseEventIdentity()
    {
        byte[] bytes = Image();
        var runtime = new PortableRuntimeIdentity();
        var loaded = runtime.Load(bytes, PortableExecutionProfile.DirectOnly);
        Array.Clear(bytes);
        var c = runtime.CreateContext();
        var a = runtime.Enter(c, loaded, 0);
        Assert.Throws<InvalidDataException>(() => runtime.Record(a, 1));
        Assert.Equal(1UL, runtime.Record(a, 0).Id.Sequence);
        runtime.Leave(a);
        Assert.Throws<InvalidOperationException>(() => runtime.Record(a, 0));
        runtime.Unload(loaded);
        Assert.Throws<InvalidOperationException>(() => runtime.Enter(c, loaded, 0));
        var newInstance = runtime.Load(Image(), PortableExecutionProfile.DirectOnly);
        Assert.True(newInstance.Ordinal > loaded.Ordinal);
        runtime.RetireContext(c);
        Assert.Throws<InvalidOperationException>(() => runtime.Enter(c, newInstance, 0));
        Assert.True(runtime.CreateContext().Ordinal > c.Ordinal);
    }

    [Fact]
    public void TypedOccurrenceCachePreservesCurrentActivationAndFullInstructionOrdinal()
    {
        var runtime = new PortableRuntimeIdentity();
        var type = new PortableEntityTypeEntry(
            Ubytec.Language.Syntax.TypeSystem.Types.PrimitiveType.UInt64,
            Ubytec.Language.Syntax.TypeSystem.Types.TypeModifiers.None, 0);
        var code = Enumerable.Repeat(new PortableTypedInstruction(PortableTypedOperation.Nop), 130).ToArray();
        PortableTypedFunction[] functions = [new([], 0, type, code)];
        var instance = runtime.RegisterManagedTyped(functions, new string('A', 64));
        var context = runtime.CreateContext();
        var first = runtime.Enter(context, instance, 0);
        var zero = runtime.CurrentTypedInstructionEvent(first, 0);
        Assert.Same(zero, runtime.CurrentTypedInstructionEvent(first, 0));
        Assert.Same(zero.Activation, runtime.CurrentTypedActivation(first));
        var collided = runtime.CurrentTypedInstructionEvent(first, 64);
        Assert.Equal(64, collided.Instruction!.InstructionOrdinal);
        Assert.Equal(zero, runtime.CurrentTypedInstructionEvent(first, 0));
        Assert.Throws<InvalidDataException>(() => runtime.CurrentTypedInstructionEvent(first, 130));
        Assert.Throws<InvalidDataException>(() => runtime.CurrentTypedInstructionEvent(first, -1));
        var nested = runtime.Enter(context, instance, 0);
        Assert.Throws<InvalidOperationException>(() => runtime.CurrentTypedInstructionEvent(first, 0));
        Assert.NotEqual(zero.Activation, runtime.CurrentTypedInstructionEvent(nested, 0).Activation);
        runtime.Leave(nested);
        Assert.Equal(zero, runtime.CurrentTypedInstructionEvent(first, 0));
        runtime.Leave(first);
        Assert.Throws<InvalidOperationException>(() => runtime.CurrentTypedInstructionEvent(first, 0));
        runtime.Unload(instance);
        runtime.RetireContext(context);
    }
}
