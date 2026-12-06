using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Identity of one loaded executable, not a capability to use it.</summary>
[CLSCompliant(false)]
public readonly record struct PortableLoadedInstanceId(Guid Session, ulong Ordinal);
/// <summary>Identity of one runtime execution context.</summary>
[CLSCompliant(false)]
public readonly record struct PortableRuntimeContextId(Guid Session, ulong Ordinal);
/// <summary>Identity of one invocation, including recursive invocations.</summary>
[CLSCompliant(false)]
public readonly record struct PortableActivationId(PortableRuntimeContextId Context, ulong Ordinal);
/// <summary>Identity of an owned binding in one invocation; not an address or access capability.</summary>
[CLSCompliant(false)]
public readonly record struct PortableBindingInstanceId(PortableActivationId Activation, uint BindingIndex);
/// <summary>Dynamic lexical scope identity, distinct from its source region.</summary>
[CLSCompliant(false)]
public readonly record struct PortableScopeInstanceId(PortableActivationId Activation, ulong Ordinal);
/// <summary>Identity of a binding in a dynamic lexical scope; not an address or access grant.</summary>
/// <param name="Scope">Owning dynamic scope instance.</param>
/// <param name="BindingIndex">Binding ordinal in the admitted function.</param>
[CLSCompliant(false)]
public readonly record struct PortableScopedBindingInstanceId(PortableScopeInstanceId Scope, uint BindingIndex)
{
    /// <summary>Invocation owning this dynamic scope.</summary>
    public PortableActivationId Activation => Scope.Activation;
}
/// <summary>Context-local event identity; replay may compare ordinals without the session GUID.</summary>
[CLSCompliant(false)]
public readonly record struct PortableRuntimeEventId(PortableRuntimeContextId Context, ulong Sequence);
/// <summary>Association between a dynamic event, activation, loaded instance and verified instruction.</summary>
[CLSCompliant(false)]
public readonly record struct PortableRuntimeEvent(
    PortableRuntimeEventId Id, PortableActivationId Activation,
    PortableLoadedInstanceId Instance, PortableInstructionOccurrence Occurrence);

/// <summary>Observed activation lifecycle transition. Leave denotes reaching the pre-RET marker,
/// not independent proof that RET completed; Abort is coordinator cleanup, not a normal return.</summary>
public enum PortableLifecycleKind
{
    /// <summary>Observed invocation entry.</summary>
    Enter,
    /// <summary>Observed normal exit marker, not independent proof of completed return.</summary>
    Leave,
    /// <summary>Explicit coordinator cleanup of an aborted invocation.</summary>
    Abort
}

/// <summary>Diagnostic observation of a committed lexical lifetime transition.</summary>
[CLSCompliant(false)]
public readonly record struct PortableObservedScopeEvent(PortableRuntimeEventId Id,
    PortableScopeInstanceId Scope, PortableLoadedInstanceId Instance, int Region, bool Enter)
{
    /// <summary>Invocation owning this dynamic scope.</summary>
    public PortableActivationId Activation => Scope.Activation;
}
/// <summary>Observed invocation lifecycle transition in the context-local event namespace.</summary>
/// <param name="Id">Identity of the lifecycle event.</param>
/// <param name="Activation">Dynamic invocation identity.</param>
/// <param name="Instance">Loaded executable instance.</param>
/// <param name="FunctionIndex">Function ordinal in the admitted executable.</param>
/// <param name="Kind">Observed lifecycle transition.</param>
[CLSCompliant(false)]
public readonly record struct PortableLifecycleEvent(PortableRuntimeEventId Id, PortableActivationId Activation,
    PortableLoadedInstanceId Instance, uint FunctionIndex, PortableLifecycleKind Kind);

/// <summary>Conservative classification of a Linux synchronous signal observation.</summary>
public enum PortableFaultCategory
{
    /// <summary>Observation without sufficient evidence for a more specific classification.</summary>
    Unclassified,
    /// <summary>Signal matching an attributed intentional trap marker.</summary>
    IntentionalTrap,
    /// <summary>Observed synchronous arithmetic signal.</summary>
    ArithmeticSignal,
    /// <summary>Observed synchronous memory-access signal.</summary>
    MemorySignal
}

/// <summary>Observed fault, with optional static attribution. Signal is a host observation,
/// not a portable trap reason; an exact UD2 address alone does not prove the signal cause.</summary>
[CLSCompliant(false)]
public readonly record struct PortableRuntimeFault(
    PortableRuntimeEventId Id, PortableActivationId Activation, PortableLoadedInstanceId Instance,
    string ArtifactDigest, ulong? ImageOffset, int Signal, PortableElfAttribution? Attribution,
    int? SignalCode = null)
{
    /// <summary>Linux x64 only. Marker metadata is not an independent proof of the signal cause.</summary>
    public PortableFaultCategory Category => (Signal, SignalCode) switch
    {
        (4, 2) when Attribution is { ExactUd2: true, TrapKind: not PortableTrapKind.Unknown } =>
            PortableFaultCategory.IntentionalTrap,
        (8, > 0) => PortableFaultCategory.ArithmeticSignal,
        (7 or 11, > 0) => PortableFaultCategory.MemorySignal,
        _ => PortableFaultCategory.Unclassified
    };
}

/// <summary>
/// Serial coordinator reference for event identity. Not thread-safe; callers must serialize all
/// lifecycle and event operations in admitted logical order. No native instrumentation or
/// execution authority is provided. Reload, recursion and restart never reuse an identity
/// within the same session. A fresh coordinator creates a fresh session.
/// </summary>
[CLSCompliant(false)]
public sealed class PortableRuntimeIdentity
{
    /// <summary>Fresh runtime namespace; intentionally not part of deterministic replay-local order.</summary>
    public Guid Session { get; } = Guid.NewGuid();
    private ulong _nextInstance;
    private ulong _nextContext;
    private ulong _coordinatorEvent;
    private readonly Dictionary<PortableLoadedInstanceId, Loaded> _instances = new();
    private readonly Dictionary<PortableRuntimeContextId, Context> _contexts = new();

    private sealed record Loaded(IReadOnlyList<uint> BindingCounts,
        IReadOnlyDictionary<(uint Function, uint Offset), PortableInstructionOccurrence>? Sites,
        PortableElfProvenance? Native = null, int[]? SourceStatementCounts = null,
        ConfidentialIdentityStorage? Guarded = null, string? TypedDigest = null,
        string[][]? TypedOpcodes = null)
    {
        internal bool ManagedSource => SourceStatementCounts is not null;
        // A resident-specific cache survives activation changes but never
        // confers activation authority. Exact plan and function guards
        // prevent hits from merely similar opcode shapes.
        internal RegionalIdentityCertificate[]? RegionalCertificates;

        internal bool TryFind(uint function, uint offset, out PortableInstructionOccurrence occurrence) =>
            Guarded is not null ? Guarded.TryFind(function, offset, out occurrence) :
                Sites!.TryGetValue((function, offset), out occurrence);
    }
    private const int RegionalIdentitySlots = 32;
    private readonly record struct RegionalIdentityCertificate(PortableTypedRegionPlan Plan,
        uint Function, int Pc, bool Scalar, int Length, bool Cycle = false, bool Pair = false);
    internal long RegionalCertificateHits { get; private set; }
    internal long RegionalCertificateMisses { get; private set; }

    private sealed record Activation(PortableActivationId Id, PortableLoadedInstanceId Instance, uint Function)
    {
        // Private, activation-local cache. Neither static opcode metadata nor
        // cached event descriptions grant authority to enter another activation.
        internal PortableTypedActivationSite? TypedSite;
        internal PortableTypedEventData?[]? TypedEvents;
        internal HotRegionMetadata? HotMetadata;
    }
    // An optimization of immutable occurrence metadata only. The activation
    // and admitted artifact are still checked on every access. One bounded
    // region per activation prevents unbounded retention of cold metadata.
    private sealed class HotRegionMetadata(int start, int end)
    {
        internal readonly int Start = start;
        internal readonly int End = end;
        internal readonly PortableTypedEventData?[] Sites = new PortableTypedEventData?[end - start];
        internal bool Contains(int pc) => pc >= Start && pc < End;
    }

    private sealed class Context
    {
        internal ulong LastActivation;
        internal ulong LastScope;
        internal ulong LastEvent;
        internal readonly Stack<PortableScopeInstanceId> Scopes = new();
        internal readonly Stack<Activation> Stack = new();
    }

    /// <summary>Register an independently verified snapshot under an explicit admission profile.</summary>
    public PortableLoadedInstanceId Load(ReadOnlySpan<byte> bytes, PortableExecutionProfile profile,
        int maxInstructions = 1_000_000)
    {
        byte[] snapshot = bytes.ToArray();
        try
        {
            return RegisterVerified(PortableBinaryVerifier.Admit(snapshot, maxInstructions, profile));
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    // Internal registration consumes only evidence produced by the independent
    // verifier. Repeated residency still creates a new dynamic loaded identity.
    internal PortableLoadedInstanceId RegisterVerified(PortableBinaryVerifier.VerifiedExecutable verified,
        ConfidentialPlaintextMemory memory = ConfidentialPlaintextMemory.Managed)
    {
        ArgumentNullException.ThrowIfNull(verified);
        ConfidentialIdentityStorage? guarded = null;
        try
        {
            Loaded loaded;
            if (memory == ConfidentialPlaintextMemory.Managed)
                loaded = new Loaded(verified.BindingCounts.ToArray(),
                    verified.Sites.ToDictionary(site => (site.FunctionIndex, site.InstructionOffset)));
            else
            {
                guarded = new ConfidentialIdentityStorage(verified, memory);
                loaded = new Loaded(guarded.BindingCounts, null, Guarded: guarded);
            }
            var id = new PortableLoadedInstanceId(Session, Next(ref _nextInstance));
            _instances.Add(id, loaded);
            return id;
        }
        catch { guarded?.Dispose(); throw; }
    }

    // A failed trusted session is abandoned, never resumed. Erase its
    // protected evidence even if orderly activation retirement was impossible.
    internal void DiscardGuardedEvidence()
    {
        var retirement = new ConfidentialRetirement();
        foreach (var id in _instances.Where(entry => entry.Value.Guarded is not null).Select(entry => entry.Key).ToArray())
        {
            var loaded = _instances[id];
            _instances.Remove(id);
            retirement.Dispose(loaded.Guarded);
        }
        retirement.ThrowIfFailed();
    }

    // Internal registration of an already admitted managed source plan.
    // This is not binary verification, and exposes no instruction sites.
    internal PortableLoadedInstanceId RegisterManagedSource(uint[] bindingCounts, int[] statementCounts)
    {
        if (bindingCounts.Length == 0 || bindingCounts.Length != statementCounts.Length ||
            statementCounts.Any(count => count < 0))
            throw new ArgumentException("Invalid source plan metadata.");
        var id = new PortableLoadedInstanceId(Session, Next(ref _nextInstance));
        _instances.Add(id, new Loaded((uint[])bindingCounts.Clone(),
            new Dictionary<(uint, uint), PortableInstructionOccurrence>(),
            SourceStatementCounts: (int[])statementCounts.Clone()));
        return id;
    }

    // Trusted typed admission supplies the original decoded function bodies.
    // Retain only occurrence metadata, not authority or mutable guest code.
    internal PortableLoadedInstanceId RegisterManagedTyped(IReadOnlyList<PortableTypedFunction> functions,
        string digest)
    {
        if (functions.Count == 0 || digest.Length != 64 ||
            digest.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid typed occurrence artifact.");
        var opcodes = functions.Select(f => f.Code.Select(ins =>
            Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(ins.Operation, ins.Opcode).Encode())).ToArray()).ToArray();
        var id = RegisterManagedSource(functions.Select(f => (uint)f.Bindings.Count).ToArray(),
            opcodes.Select(f => f.Length).ToArray());
        _instances[id] = _instances[id] with { TypedDigest = digest, TypedOpcodes = opcodes };
        return id;
    }

    internal void RequireManagedTyped(PortableLoadedInstanceId id, string? digest = null)
    {
        var resident = Instance(id);
        if (resident.TypedOpcodes is null || digest is not null && resident.TypedDigest != digest)
            throw new InvalidOperationException("Loaded instance is not the admitted typed artifact.");
    }

    private Activation RequireCurrentTyped(PortableActivationId id)
    {
        var context = GetContext(id.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id)
            throw new InvalidOperationException("Typed activation is not current.");
        return active;
    }

    private PortableTypedActivationSite TypedSite(Activation active, Loaded loaded)
    {
        if (loaded.TypedDigest is not { } digest || loaded.TypedOpcodes is null)
            throw new InvalidOperationException("Activation has no admitted typed occurrences.");
        return active.TypedSite ??= new(active.Instance.Ordinal, active.Id.Ordinal, active.Function, digest);
    }

    internal PortableTypedActivationSite CurrentTypedActivation(PortableActivationId id)
    {
        var active = RequireCurrentTyped(id);
        return TypedSite(active, Instance(active.Instance));
    }

    internal PortableTypedEventData CurrentTypedInstructionEvent(PortableActivationId id, int pc,
        PortableTypedRegionPlan.Region? hotRegion = null)
    {
        var active = RequireCurrentTyped(id);
        var loaded = Instance(active.Instance);
        var site = TypedSite(active, loaded);
        var opcodes = loaded.TypedOpcodes![active.Function];
        if ((uint)pc >= (uint)opcodes.Length)
            throw new InvalidDataException("Typed instruction ordinal is outside the admitted function.");
        // The region hint is not authority. Invalid, oversized or cold
        // hints never change attribution or the admitted opcode lookup.
        // A hot region wider than the direct-mapped cache can retain exact
        // occurrence references for the journal's pattern comparisons.
        if (hotRegion is { } region && region.Start >= 0 && region.End <= opcodes.Length &&
            region.End > region.Start && region.End - region.Start is > 64 and <= 256 &&
            pc >= region.Start && pc < region.End &&
            (active.HotMetadata is not { } prior || prior.Start != region.Start || prior.End != region.End))
        {
            var promoted = new HotRegionMetadata(region.Start, region.End);
            if (active.TypedEvents is { } existing)
                foreach (var value in existing)
                    if (value?.Instruction is { } instruction && promoted.Contains(instruction.InstructionOrdinal))
                        promoted.Sites[instruction.InstructionOrdinal - promoted.Start] = value;
            if (active.HotMetadata is { } old)
                foreach (var value in old.Sites)
                    if (value?.Instruction is { } instruction && promoted.Contains(instruction.InstructionOrdinal))
                        promoted.Sites[instruction.InstructionOrdinal - promoted.Start] = value;
            active.HotMetadata = promoted;
        }
        if (active.HotMetadata is { } hot && hot.Contains(pc))
        {
            int offset = pc - hot.Start;
            return hot.Sites[offset] ??= new(site, new PortableTypedInstructionSite(site, pc, opcodes[pc]));
        }
        // Small functions get exact indexing. Other occurrences retain the
        // bounded direct-mapped cache and exact full-PC guard.
        var cache = active.TypedEvents ??= new PortableTypedEventData?[Math.Min(opcodes.Length, 64)];
        int index = pc % cache.Length;
        var cached = cache[index];
        if (cached?.Instruction?.InstructionOrdinal == pc) return cached;
        return cache[index] = new(site, new PortableTypedInstructionSite(site, pc, opcodes[pc]));
    }

    // Read-only identity reservation for a certified local NOP chain.
    // Recheck the resident canonical opcode, not just the caller's region.
    private static readonly string CanonicalNopOpcode = Convert.ToHexString(
        PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Nop, 0).Encode());

    internal PortableTypedActivationSite PreviewTypedNopInterval(PortableActivationId activation,
        int pc, int count, out PortableRuntimeEventId first)
    {
        var active = RequireCurrentTyped(activation);
        var loaded = Instance(active.Instance);
        var site = TypedSite(active, loaded);
        var opcodes = loaded.TypedOpcodes![active.Function];
        if (count is < 2 or > 256 || pc < 0 || count > opcodes.Length - pc)
            throw new InvalidDataException("Invalid typed NOP interval.");
        for (int i = 0; i < count; ++i)
            if (opcodes[pc + i] != CanonicalNopOpcode)
                throw new InvalidDataException("Non-NOP instruction in regional identity reservation.");
        ulong previous = GetContext(activation.Context).LastEvent;
        _ = checked(previous + (ulong)count);
        first = new(activation.Context, checked(previous + 1));
        return site;
    }

    // The table is built once by RegisterManagedTyped from the verified
    // resident functions and is never mutated. Share a read-only slice
    // with the historical segment, not a copied per-occurrence site array.
    internal PortableTypedActivationSite PreviewTypedScalarInterval(PortableActivationId activation,
        PortableTypedRegionPlan plan, int pc, int count, out PortableRuntimeEventId first,
        out ReadOnlyMemory<string> regionOpcodes)
    {
        var active = RequireCurrentTyped(activation);
        var loaded = Instance(active.Instance);
        var site = TypedSite(active, loaded);
        var opcodes = loaded.TypedOpcodes![active.Function];
        if (count is < 2 or > 256 || pc < 0 || count > opcodes.Length - pc ||
            plan.GetPublicScalarPrefix(pc, count) != count)
            throw new InvalidDataException("Invalid typed scalar interval.");
        for (int i = 0; i < count; ++i)
            if (!plan.MatchesPublicScalarOpcode(pc + i, opcodes[pc + i]))
                throw new InvalidDataException("Regional opcode differs from resident identity.");
        ulong previous = GetContext(activation.Context).LastEvent;
        _ = checked(previous + (ulong)count);
        first = new(activation.Context, checked(previous + 1));
        regionOpcodes = opcodes.AsMemory(pc, count);
        return site;
    }

    // Certify a bounded static extent once per exact resident function,
    // plan object and starting PC. Shorter fuel/observation cuts reuse the
    // proof, but always reserve fresh local identities and recheck activation.
    internal PortableTypedActivationSite PreviewTypedCertifiedInterval(PortableActivationId activation,
        PortableTypedRegionPlan plan, int pc, int count, bool scalar,
        out PortableRuntimeEventId first, out ReadOnlyMemory<string> regionOpcodes)
    {
        var active = RequireCurrentTyped(activation);
        var loaded = Instance(active.Instance);
        var site = TypedSite(active, loaded);
        var opcodes = loaded.TypedOpcodes![active.Function];
        if (count is < 2 or > 256 || pc < 0 || count > opcodes.Length - pc)
            throw new InvalidDataException("Invalid certified instruction interval.");
        var entries = loaded.RegionalCertificates ??= new RegionalIdentityCertificate[RegionalIdentitySlots];
        uint hash = unchecked((uint)pc * 2654435761U ^ active.Function * 2246822519U ^ (scalar ? 1U : 0U));
        ref var entry = ref entries[(int)(hash % RegionalIdentitySlots)];
        if (ReferenceEquals(entry.Plan, plan) && entry.Function == active.Function &&
            entry.Pc == pc && entry.Scalar == scalar && !entry.Cycle && entry.Length >= count)
        {
            RegionalCertificateHits++;
        }
        else
        {
            var extents = plan.GetCertifiedPrefixes(pc, 256);
            int length = scalar ? extents.Scalar : extents.Nop;
            if (length < count || length > opcodes.Length - pc)
                throw new InvalidDataException("Invalid certified region extent.");
            for (int i = 0; i < length; ++i)
                if (scalar ? !plan.MatchesPublicScalarOpcode(pc + i, opcodes[pc + i]) :
                    opcodes[pc + i] != CanonicalNopOpcode)
                    throw new InvalidDataException("Certified regional opcode differs from resident identity.");
            entry = new(plan, active.Function, pc, scalar, length);
            RegionalCertificateMisses++;
        }
        ulong previous = GetContext(activation.Context).LastEvent;
        _ = checked(previous + (ulong)count);
        first = new(activation.Context, checked(previous + 1));
        regionOpcodes = scalar ? opcodes.AsMemory(pc, count) : default;
        return site;
    }

    internal PortableTypedActivationSite PreviewTypedAffineCycle(PortableActivationId activation,
        PortableTypedRegionPlan plan, int pc, int period, int count, out PortableRuntimeEventId first,
        out ReadOnlyMemory<string> regionOpcodes, bool pair = false)
    {
        var active = RequireCurrentTyped(activation);
        var loaded = Instance(active.Instance);
        var site = TypedSite(active, loaded);
        var opcodes = loaded.TypedOpcodes![active.Function];
        if (period is < 3 or > 256 || count < period || count > PortableTemporalCoordinator.AffineCycleQuantum ||
            count % period != 0 || pc < 0 || period > opcodes.Length - pc ||
            (pair ? plan.GetAffinePairCyclePeriod(pc) : plan.GetAffineCyclePeriod(pc)) != period)
            throw new InvalidDataException("Invalid affine cycle reservation.");
        var entries = loaded.RegionalCertificates ??= new RegionalIdentityCertificate[RegionalIdentitySlots];
        uint hash = unchecked((uint)pc * 2654435761U ^ active.Function * 2246822519U ^ (pair ? 3U : 2U));
        ref var entry = ref entries[(int)(hash % RegionalIdentitySlots)];
        if (!ReferenceEquals(entry.Plan, plan) || entry.Function != active.Function ||
            entry.Pc != pc || !entry.Cycle || entry.Pair != pair || entry.Length != period)
        {
            for (int i = 0; i < period; ++i)
                if (pair ? !plan.MatchesAffinePairCycleOpcode(pc, i, opcodes[pc + i]) :
                    !plan.MatchesAffineCycleOpcode(pc, i, opcodes[pc + i]))
                    throw new InvalidDataException("Affine cycle opcode differs from resident identity.");
            entry = new(plan, active.Function, pc, true, period, Cycle: true, Pair: pair);
        }
        ulong previous = GetContext(activation.Context).LastEvent;
        _ = checked(previous + (ulong)count);
        first = new(activation.Context, checked(previous + 1));
        regionOpcodes = opcodes.AsMemory(pc, period);
        return site;
    }

    // Only the synchronous coordinator uses this after ledger admission.
    // No guest callback or competing owner can intervene between the two.
    internal void CompleteTypedNopInterval(PortableActivationId activation,
        PortableRuntimeEventId first, int count)
    {
        _ = RequireCurrentTyped(activation);
        var context = GetContext(activation.Context);
        if (count < 2 || count > PortableTemporalCoordinator.AffineCycleQuantum || first.Context != activation.Context ||
            first.Sequence != checked(context.LastEvent + 1))
            throw new InvalidOperationException("Stale regional identity reservation.");
        context.LastEvent = checked(context.LastEvent + (ulong)count);
    }

    internal PortableTypedInstructionSite CurrentTypedInstruction(PortableActivationId id, int pc) =>
        CurrentTypedInstructionEvent(id, pc).Instruction!;

    internal void RequireManagedSource(PortableLoadedInstanceId id)
    {
        if (!Instance(id).ManagedSource)
            throw new InvalidOperationException("Loaded instance is not an admitted source plan.");
    }

    internal void RequireCurrentSource(PortableActivationId id, int? statement = null)
    {
        var context = GetContext(id.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id)
            throw new InvalidOperationException("Activation is not current.");
        var counts = Instance(active.Instance).SourceStatementCounts
            ?? throw new InvalidOperationException("Activation is not a managed source invocation.");
        if (statement is int pc && (pc < 0 || pc >= counts[active.Function]))
            throw new ArgumentOutOfRangeException(nameof(statement));
    }

    // Scope identity is independent of the representation of the executable.
    // The admitted interpreter supplies the lexical owner and transition plan.
    internal PortableScopeInstanceId EnterScope(PortableActivationId id)
    {
        var context = GetContext(id.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id)
            throw new InvalidOperationException("Activation is not current.");
        var scope = new PortableScopeInstanceId(id, Next(ref context.LastScope));
        context.Scopes.Push(scope);
        return scope;
    }

    internal void LeaveScope(PortableScopeInstanceId id)
    {
        var context = GetContext(id.Activation.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id.Activation ||
            !context.Scopes.TryPeek(out var scope) || scope != id)
            throw new InvalidOperationException("Scope is not the current dynamic scope.");
        context.Scopes.Pop();
    }

    internal PortableObservedScopeEvent EnterObservedScope(PortableActivationId activation, int region)
    {
        var context = GetContext(activation.Context);
        EnsureAvailable(context.LastEvent);
        var scope = EnterScope(activation);
        return new(new(activation.Context, Next(ref context.LastEvent)), scope,
            context.Stack.Peek().Instance, region, true);
    }

    internal PortableObservedScopeEvent LeaveObservedScope(PortableScopeInstanceId scope, int region)
    {
        var context = GetContext(scope.Activation.Context);
        EnsureAvailable(context.LastEvent);
        LeaveScope(scope);
        return new(new(scope.Activation.Context, Next(ref context.LastEvent)), scope,
            context.Stack.Peek().Instance, region, false);
    }

    // Enumerate the concrete stack: its struct enumerator avoids the
    // capturing predicate and boxed LINQ enumerator on every authority check.
    // Suspended ancestors remain live; only the exact dynamic ID matches.
    private static Activation? FindActivation(Context context, PortableActivationId id)
    {
        foreach (var active in context.Stack)
            if (active.Id == id) return active;
        return null;
    }

    internal bool IsActivationLive(PortableActivationId id) =>
        _contexts.TryGetValue(id.Context, out var context) &&
        FindActivation(context, id) is not null;

    // Call admission must use the actual immediately suspended invocation,
    // not an arbitrary live ancestor or a different execution context.
    internal bool IsDirectCaller(PortableActivationId caller, PortableActivationId callee)
    {
        if (caller.Context != callee.Context ||
            !_contexts.TryGetValue(callee.Context, out var context) ||
            context.Stack.Count < 2 || context.Stack.Peek().Id != callee)
            return false;
        int depth = 0;
        foreach (var active in context.Stack)
            if (depth++ == 1) return active.Id == caller;
        return false;
    }

    internal bool IsScopeLive(PortableScopeInstanceId id) =>
        _contexts.TryGetValue(id.Activation.Context, out var context) && context.Scopes.Contains(id);

    // Internal trusted adapter operation. This verifies dynamic liveness and
    // admitted binding bounds, not lexical ownership or access authority.
    // The execution plan must select the correct owner before resolving.
    internal PortableScopedBindingInstanceId ResolveScopedBindingIdentity(
        PortableScopeInstanceId scope, uint bindingIndex)
    {
        var context = GetContext(scope.Activation.Context);
        if (!context.Scopes.Contains(scope))
            throw new InvalidOperationException("Scope is not live.");
        var active = FindActivation(context, scope.Activation)
            ?? throw new InvalidOperationException("Activation is not live.");
        if (bindingIndex >= Instance(active.Instance).BindingCounts[checked((int)active.Function)])
            throw new ArgumentOutOfRangeException(nameof(bindingIndex));
        return new(scope, bindingIndex);
    }

    /// <summary>Associate a trusted loader's verified ELF bytes with an inactive loaded instance.
    /// Does not inspect process mappings or grant execution authority.</summary>
    public void BindNative(PortableLoadedInstanceId id, PortableElfProvenance map, ReadOnlySpan<byte> elf)
    {
        ArgumentNullException.ThrowIfNull(map);
        Loaded loaded = Instance(id);
        if (loaded.ManagedSource) throw new InvalidOperationException("Managed source has no native provenance.");
        if (loaded.Guarded is not null)
            throw new InvalidOperationException("Guarded scalar residence does not support native provenance binding.");
        if (loaded.Native is not null)
            throw new InvalidOperationException("Native artifact already bound.");
        if (_contexts.Values.Any(context => context.Stack.Any(activation => activation.Instance == id)))
            throw new InvalidOperationException("Cannot bind native code during an active invocation.");
        if (Convert.ToHexString(SHA256.HashData(elf)) != map.ArtifactDigest ||
            map.Sites.Count != loaded.Sites!.Count ||
            !loaded.Sites.Values.ToHashSet().SetEquals(map.Sites.Select(site => site.Occurrence)))
            throw new InvalidDataException("Native map does not match loaded instance or artifact.");
        _instances[id] = loaded with { Native = map };
    }

    /// <summary>Unload only an inactive instance; its ordinal is never reused.</summary>
    public void Unload(PortableLoadedInstanceId id)
    {
        var loaded = Instance(id);
        if (_contexts.Values.Any(context => context.Stack.Any(activation => activation.Instance == id)))
            throw new InvalidOperationException("Cannot unload an instance with active invocations.");
        _instances.Remove(id);
        loaded.Guarded?.Dispose();
    }

    /// <summary>Allocate an admitted context effect in the same sequence as lifecycle and instruction events.
    /// The reserved coordinator ordinal zero has its own sequence. No execution authority is granted.</summary>
    internal PortableRuntimeEventId AllocateEffect(PortableRuntimeContextId id)
    {
        if (id.Session != Session) throw new InvalidOperationException("Foreign session.");
        if (id.Ordinal == 0) return new PortableRuntimeEventId(id, Next(ref _coordinatorEvent));
        Context context = GetContext(id);
        return new PortableRuntimeEventId(id, Next(ref context.LastEvent));
    }

    /// <summary>Allocate a context in the order admitted by the coordinator.</summary>
    public PortableRuntimeContextId CreateContext()
    {
        var id = new PortableRuntimeContextId(Session, Next(ref _nextContext));
        _contexts.Add(id, new Context());
        return id;
    }

    /// <summary>Retire an inactive context; its ordinal and local event namespace are not reused.</summary>
    public void RetireContext(PortableRuntimeContextId id)
    {
        RequireInactive(id);
        _contexts.Remove(id);
    }

    internal void RequireInactive(PortableRuntimeContextId id)
    {
        if (GetContext(id).Stack.Count != 0)
            throw new InvalidOperationException("Cannot retire a context with active invocations.");
    }

    /// <summary>Record invocation entry. This does not validate call authority or call edges.</summary>
    public PortableActivationId Enter(PortableRuntimeContextId id, PortableLoadedInstanceId instance, uint function)
    {
        Context context = GetContext(id);
        Loaded loaded = Instance(instance);
        if (function >= (uint)loaded.BindingCounts.Count)
            throw new ArgumentOutOfRangeException(nameof(function));
        var activation = new PortableActivationId(id, Next(ref context.LastActivation));
        context.Stack.Push(new Activation(activation, instance, function));
        return activation;
    }

    /// <summary>Allocate an activation and publish its entry in the context-local event namespace.</summary>
    public PortableLifecycleEvent EnterObserved(PortableRuntimeContextId id, PortableLoadedInstanceId instance, uint function)
    {
        Context context = GetContext(id);
        EnsureAvailable(context.LastEvent);
        var activation = Enter(id, instance, function);
        return new PortableLifecycleEvent(new PortableRuntimeEventId(id, Next(ref context.LastEvent)),
            activation, instance, function, PortableLifecycleKind.Enter);
    }

    /// <summary>Close the current activation with an observed leave or explicit abort event.</summary>
    public PortableLifecycleEvent CloseObserved(PortableActivationId id, bool aborted = false)
    {
        Context context = GetContext(id.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id)
            throw new InvalidOperationException("Activation is not the current invocation.");
        if (context.Scopes.TryPeek(out var scope) && scope.Activation == id)
            throw new InvalidOperationException("Activation still owns live scopes.");
        EnsureAvailable(context.LastEvent);
        context.Stack.Pop();
        return new PortableLifecycleEvent(new PortableRuntimeEventId(id.Context, Next(ref context.LastEvent)),
            id, active.Instance, active.Function, aborted ? PortableLifecycleKind.Abort : PortableLifecycleKind.Leave);
    }

    /// <summary>
    /// Resolve an owned binding identity against an admitted, still-live activation
    /// and its verified function metadata. Ancestor activations may be observed
    /// while a nested invocation is active. This grants no authority to access
    /// their memory and records no execution event.
    /// </summary>
    public PortableBindingInstanceId ResolveBindingIdentity(PortableActivationId id, uint bindingIndex)
    {
        Context context = GetContext(id.Context);
        var active = FindActivation(context, id)
            ?? throw new InvalidOperationException("Activation is not live.");
        if (Instance(active.Instance).ManagedSource)
            throw new InvalidOperationException("Managed source binding requires a dynamic scope identity.");
        if (bindingIndex >= Instance(active.Instance).BindingCounts[checked((int)active.Function)])
            throw new ArgumentOutOfRangeException(nameof(bindingIndex));
        return new PortableBindingInstanceId(id, bindingIndex);
    }

    /// <summary>Record invocation exit in strict LIFO order.</summary>
    public void Leave(PortableActivationId id)
    {
        Context context = GetContext(id.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id)
            throw new InvalidOperationException("Activation is not the current invocation.");
        if (context.Scopes.TryPeek(out var scope) && scope.Activation == id)
            throw new InvalidOperationException("Activation still owns live scopes.");
        context.Stack.Pop();
    }

    /// <summary>
    /// Attribute one admitted event to a verified instruction in the current invocation.
    /// Uses the bounded verified index created at load time. No event is allocated for a rejected site.
    /// </summary>
    public PortableRuntimeEvent Record(PortableActivationId id, uint offset)
    {
        Context context = GetContext(id.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id)
            throw new InvalidOperationException("Activation is not the current invocation.");
        Loaded loaded = Instance(active.Instance);
        if (!loaded.TryFind(active.Function, offset, out var occurrence))
            throw new InvalidDataException("Requested occurrence is not a verified instruction boundary.");
        var eventId = new PortableRuntimeEventId(id.Context, Next(ref context.LastEvent));
        return new PortableRuntimeEvent(eventId, id, active.Instance, occurrence);
    }

    /// <summary>Allocate a fault event from a trusted observer's signal and image-relative PC.
    /// An unmapped PC remains unattributed. A conflicting activation is rejected.
    /// Does not terminate or unwind the context; lifecycle is coordinator-owned.</summary>
    public PortableRuntimeFault RecordNativeFault(PortableActivationId id, ulong? imageOffset, int signal, int? signalCode = null)
    {
        if (signal <= 0) throw new ArgumentOutOfRangeException(nameof(signal));
        Context context = GetContext(id.Context);
        if (!context.Stack.TryPeek(out var active) || active.Id != id)
            throw new InvalidOperationException("Activation is not the current invocation.");
        Loaded loaded = Instance(active.Instance);
        var map = loaded.Native ?? throw new InvalidOperationException("No native artifact bound.");
        var attribution = imageOffset.HasValue ? map.Attribute(map.ArtifactDigest, imageOffset.Value) : null;
        if (attribution is { } site && site.Occurrence.FunctionIndex != active.Function)
            throw new InvalidDataException("Native PC conflicts with the current activation.");
        var eventId = new PortableRuntimeEventId(id.Context, Next(ref context.LastEvent));
        return new PortableRuntimeFault(eventId, id, active.Instance, map.ArtifactDigest,
            imageOffset, signal, attribution, signalCode);
    }

    private Loaded Instance(PortableLoadedInstanceId id) =>
        _instances.TryGetValue(id, out var loaded) ? loaded : throw new InvalidOperationException("Unknown loaded instance.");
    private Context GetContext(PortableRuntimeContextId id) =>
        _contexts.TryGetValue(id, out var context) ? context : throw new InvalidOperationException("Unknown runtime context.");

    private static void EnsureAvailable(ulong last)
    {
        if (last == ulong.MaxValue)
            throw new InvalidOperationException("Identity namespace exhausted; cannot wrap.");
    }

    private static ulong Next(ref ulong last)
    {
        EnsureAvailable(last);
        return ++last;
    }
}
