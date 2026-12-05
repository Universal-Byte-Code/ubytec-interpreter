using System.Security.Cryptography;
using System.Threading;
using System.Text.Json;
using Ubytec.Language.Operations;
using Ubytec.Language.HighLevel;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Opaque invocation-scoped grant. All policy material stays with the
/// trusted supervisor. Replaying or using a foreign issuer fails closed.</summary>
public sealed class ConfidentialPartitionInvocation
{
    internal ConfidentialPartitionInvocation(ConfidentialPartitionSupervisor issuer, Guid entry,
        ConfidentialProtectedCallGrant[] grants, bool protectedEntry)
    {
        Issuer = issuer; Entry = entry; Grants = Array.AsReadOnly(grants);
        ProtectedEntry = protectedEntry;
    }
    internal ConfidentialPartitionSupervisor Issuer { get; }
    internal Guid Entry { get; }
    internal IReadOnlyList<ConfidentialProtectedCallGrant> Grants { get; }
    internal bool ProtectedEntry { get; }
    private int spent;
    internal bool Consume() => Interlocked.Exchange(ref spent, 1) == 0;
}

/// <summary>Invocation-scoped selective admission. Opens the directory, then only
/// explicitly granted protected targets, before the temporal session starts.
/// This is not lazy activation-bound loading, a guest service, or a TEE.</summary>
public sealed class ConfidentialPartitionSupervisor
{
    private readonly ConfidentialPartitionSource package;
    private readonly byte[] pin;
    private readonly ExtensionOpcodeLink link;
    private readonly ConfidentialEntityOpenPolicy directory;
    private readonly Func<Guid, ConfidentialEntityOpenPolicy> entityPolicy;
    private readonly IConfidentialAuthorityStore? authorityStore;

    /// <summary>Bind a partition source to its expected artifact digest and trusted opening policies.</summary>
    [CLSCompliant(false)]
    public ConfidentialPartitionSupervisor(ConfidentialPartitionSource package,
        ReadOnlySpan<byte> expectedDigest, ExtensionOpcodeLink link,
        ConfidentialEntityOpenPolicy directory, Func<Guid, ConfidentialEntityOpenPolicy> entityPolicy,
        IConfidentialAuthorityStore? authorityStore = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(entityPolicy);
        if (expectedDigest.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(expectedDigest, package.ExportDigest()))
            throw new CryptographicException("Partitioned artifact pin mismatch.");
        this.package = package; pin = expectedDigest.ToArray(); this.link = link;
        this.directory = directory; this.entityPolicy = entityPolicy; this.authorityStore = authorityStore;
    }

    private ConfidentialAuthorityCheckpoint? ReadAuthority()
    {
        if (authorityStore is null) return null;
        var current = authorityStore.ReadCurrent()
            ?? throw new CryptographicException("Missing current authority checkpoint.");
        if (!CryptographicOperations.FixedTimeEquals(pin, current.ExportArtifactDigest()))
            throw new CryptographicException("Authority checkpoint artifact mismatch.");
        return current;
    }

    /// <summary>Only trusted host policy may call Issue. Grant targets and the
    /// explicitly protected root define the maximum set of bodies to open.
    /// Grants are validated against the authenticated graph before execution.</summary>
    [CLSCompliant(false)]
    public ConfidentialPartitionInvocation Issue(Guid entry, IEnumerable<ConfidentialProtectedCallGrant> grants,
        bool allowProtectedEntry = false)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var copy = grants.Take(1_000_001).ToArray();
        if (entry == Guid.Empty || copy.Length > 1_000_000 ||
            copy.Any(x => x.CallerId == Guid.Empty || x.TargetId == Guid.Empty) ||
            copy.Distinct().Count() != copy.Length)
            throw new CryptographicException("Invalid partition invocation grant.");
        return new(this, entry, copy, allowProtectedEntry);
    }

    /// <summary>Activation-lazy mode. Only a committed, authorized call opens a body.
    /// Repeated overlapping activations share residence; disjoint activations reopen.
    /// A grant for an unreached site is inert and does not require the body key.
    /// Scheduled logical-round revocation is optional; physical memory erasure is not guaranteed.</summary>
    [CLSCompliant(false)]
    public ConfidentialInvocationResult InvokeLazy(ConfidentialPartitionInvocation capability,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000,
        int maxStackCells = 4096, int maxDepth = 128,
        IEnumerable<ConfidentialRevocation>? revocations = null,
        Func<ulong, IReadOnlyList<ConfidentialRevocationRequest>>? externalRevocations = null) =>
        InvokeLazyCore(capability, quantum, maxEvents, maxInstructions, maxStackCells, maxDepth,
            SnapshotRules(revocations), externalRevocations, null, null, ReadAuthority());

    /// <summary>Return an opaque replay receipt to trusted host code only.
    /// The receipt contains admitted authority inputs and a normalized outcome
    /// commitment. It is not a permission to open an entity or execute it.</summary>
    [CLSCompliant(false)]
    public ConfidentialRecordedInvocation RecordLazy(ConfidentialPartitionInvocation capability,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000,
        int maxStackCells = 4096, int maxDepth = 128,
        IEnumerable<ConfidentialRevocation>? revocations = null,
        Func<ulong, IReadOnlyList<ConfidentialRevocationRequest>>? externalRevocations = null)
    {
        ArgumentNullException.ThrowIfNull(capability);
        var rules = SnapshotRules(revocations);
        var current = ReadAuthority();
        byte[] configuration = ReplayConfiguration(capability, quantum, maxEvents, maxInstructions,
            maxStackCells, maxDepth, rules, current);
        PortableTemporalSnapshot? snapshot = null;
        try
        {
            var result = InvokeLazyCore(capability, quantum, maxEvents, maxInstructions, maxStackCells,
                maxDepth, rules, externalRevocations, null, value => snapshot = value, current);
            return new(result, new ConfidentialReplayReceipt(configuration, snapshot, result));
        }
        finally { snapshot?.Dispose(); }
    }

    /// <summary>Replay a recorded invocation under freshly issued authority.
    /// Reopens protected bodies with the current trusted providers and policy;
    /// no receipt, cached result or journal entry bypasses authorization.</summary>
    [CLSCompliant(false)]
    public ConfidentialInvocationResult ReplayLazy(ConfidentialPartitionInvocation capability,
        ConfidentialReplayReceipt receipt, int quantum = 3, int maxEvents = 100_000,
        int maxInstructions = 1_000_000, int maxStackCells = 4096, int maxDepth = 128,
        IEnumerable<ConfidentialRevocation>? revocations = null)
    {
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(receipt);
        var rules = SnapshotRules(revocations);
        var current = ReadAuthority();
        byte[] configuration = ReplayConfiguration(capability, quantum, maxEvents, maxInstructions,
            maxStackCells, maxDepth, rules, current);
        if (!CryptographicOperations.FixedTimeEquals(configuration, receipt.Configuration))
            throw new CryptographicException("Replay invocation configuration mismatch.");
        PortableTemporalSnapshot? snapshot = null;
        try
        {
            var result = InvokeLazyCore(capability, quantum, maxEvents, maxInstructions, maxStackCells,
                maxDepth, rules, null, receipt.Journal, value => snapshot = value, current);
            if (!(snapshot?.Journal ?? Array.Empty<PortableJournalEntry>()).SequenceEqual(receipt.Journal) ||
                !CryptographicOperations.FixedTimeEquals(ConfidentialReplayReceipt.Digest(snapshot, result), receipt.OutcomeDigest))
                throw new CryptographicException("Replay journal or semantic outcome mismatch.");
            return result;
        }
        finally { snapshot?.Dispose(); }
    }

    private static ConfidentialRevocation[] SnapshotRules(IEnumerable<ConfidentialRevocation>? revocations)
    {
        var rules = revocations?.Take(4097).ToArray() ?? [];
        if (rules.Length > 4096) throw new CryptographicException("Excessive revocation schedule.");
        return rules;
    }

    private byte[] ReplayConfiguration(ConfidentialPartitionInvocation capability, int quantum,
        int maxEvents, int maxInstructions, int maxStackCells, int maxDepth, ConfidentialRevocation[] rules,
        ConfidentialAuthorityCheckpoint? current)
    {
        if (!ReferenceEquals(capability.Issuer, this))
            throw new CryptographicException("Unknown partition invocation issuer.");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Domain = "UBYTEC-CONFIDENTIAL-LAZY-REPLAY-V3",
            Authority = current?.ExportDigest(),
            Artifact = pin, Link = PortableCodeObject.ContextDigest(link),
            capability.Entry, capability.ProtectedEntry,
            Grants = capability.Grants.OrderBy(x => x.CallerId).ThenBy(x => x.InstructionOrdinal).ThenBy(x => x.TargetId).ToArray(),
            Revocations = rules.OrderBy(x => x.DeclarationId).ThenBy(x => x.EffectiveRound).ThenBy(x => x.Kind).ToArray(),
            quantum, maxEvents, maxInstructions, maxStackCells, maxDepth
        });
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private ConfidentialInvocationResult InvokeLazyCore(ConfidentialPartitionInvocation capability,
        int quantum, int maxEvents, int maxInstructions, int maxStackCells, int maxDepth,
        ConfidentialRevocation[] rules,
        Func<ulong, IReadOnlyList<ConfidentialRevocationRequest>>? externalRevocations,
        IReadOnlyList<PortableJournalEntry>? replayJournal, Action<PortableTemporalSnapshot?>? capture,
        ConfidentialAuthorityCheckpoint? current) =>
        InvokeBatchCore([capability], quantum, maxEvents, maxInstructions, maxStackCells, maxDepth,
            rules, externalRevocations, replayJournal, capture, current, false)[0];

    /// <summary>Run independently authorized roots in one authority domain and
    /// coordinator. Results follow admission order; each root has its own call
    /// grants. Workers prepare only, while the owner commits in frontier order.
    /// A rejected root rejects the entire multi-root admission. A failed trusted
    /// provider aborts the batch, not a fabricated successful result.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<ConfidentialInvocationResult> InvokeBatchLazy(
        IEnumerable<ConfidentialPartitionInvocation> capabilities, bool parallel = true,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000,
        int maxStackCells = 4096, int maxDepth = 128,
        IEnumerable<ConfidentialRevocation>? revocations = null,
        Func<ulong, IReadOnlyList<ConfidentialRevocationRequest>>? externalRevocations = null)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var copy = capabilities.Take(129).ToArray();
        return InvokeBatchCore(copy, quantum, maxEvents, maxInstructions, maxStackCells, maxDepth,
            SnapshotRules(revocations), externalRevocations, null, null, ReadAuthority(), parallel);
    }

    /// <summary>Record all admitted authority inputs and the complete normalized
    /// coordinator outcome for an ordered batch. No guest-visible transcript.</summary>
    [CLSCompliant(false)]
    public ConfidentialRecordedBatch RecordBatchLazy(
        IEnumerable<ConfidentialPartitionInvocation> capabilities, bool parallel = true,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000,
        int maxStackCells = 4096, int maxDepth = 128,
        IEnumerable<ConfidentialRevocation>? revocations = null,
        Func<ulong, IReadOnlyList<ConfidentialRevocationRequest>>? externalRevocations = null)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var copy = capabilities.Take(129).ToArray();
        RequireBatch(copy);
        var rules = SnapshotRules(revocations);
        var current = ReadAuthority();
        byte[] configuration = BatchReplayConfiguration(copy, quantum, maxEvents, maxInstructions,
            maxStackCells, maxDepth, rules, current);
        PortableTemporalSnapshot? snapshot = null;
        try
        {
            var results = InvokeBatchCore(copy, quantum, maxEvents, maxInstructions, maxStackCells,
                maxDepth, rules, externalRevocations, null, value => snapshot = value, current, parallel);
            return new(results, new ConfidentialBatchReplayReceipt(configuration, snapshot, results));
        }
        finally { snapshot?.Dispose(); }
    }

    /// <summary>Reexecute under fresh independent capabilities. Preparation
    /// mode is intentionally not part of the semantic configuration: serial
    /// and parallel preparation must reproduce the same ordered outcome.</summary>
    [CLSCompliant(false)]
    public IReadOnlyList<ConfidentialInvocationResult> ReplayBatchLazy(
        IEnumerable<ConfidentialPartitionInvocation> capabilities, ConfidentialBatchReplayReceipt receipt,
        bool parallel = true, int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000,
        int maxStackCells = 4096, int maxDepth = 128,
        IEnumerable<ConfidentialRevocation>? revocations = null)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(receipt);
        var copy = capabilities.Take(129).ToArray();
        RequireBatch(copy);
        var rules = SnapshotRules(revocations);
        var current = ReadAuthority();
        byte[] configuration = BatchReplayConfiguration(copy, quantum, maxEvents, maxInstructions,
            maxStackCells, maxDepth, rules, current);
        if (!CryptographicOperations.FixedTimeEquals(configuration, receipt.Configuration))
            throw new CryptographicException("Replay batch configuration mismatch.");
        PortableTemporalSnapshot? snapshot = null;
        try
        {
            var results = InvokeBatchCore(copy, quantum, maxEvents, maxInstructions, maxStackCells,
                maxDepth, rules, null, receipt.Journal, value => snapshot = value, current, parallel);
            if (!(snapshot?.Journal ?? Array.Empty<PortableJournalEntry>()).SequenceEqual(receipt.Journal) ||
                !CryptographicOperations.FixedTimeEquals(ConfidentialBatchReplayReceipt.Digest(snapshot, results), receipt.OutcomeDigest))
                throw new CryptographicException("Replay batch journal or semantic outcome mismatch.");
            return results;
        }
        finally { snapshot?.Dispose(); }
    }

    private byte[] BatchReplayConfiguration(IReadOnlyList<ConfidentialPartitionInvocation> capabilities,
        int quantum, int maxEvents, int maxInstructions, int maxStackCells, int maxDepth,
        ConfidentialRevocation[] rules, ConfidentialAuthorityCheckpoint? current)
    {
        // Ordered list: never sort roots or union their grants.
        // Reuse the complete single-root configuration for each position.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-CONFIDENTIAL-BATCH-REPLAY-V2\0"u8);
        Span<byte> count = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(count, (uint)capabilities.Count);
        hash.AppendData(count);
        foreach (var capability in capabilities)
            hash.AppendData(ReplayConfiguration(capability, quantum, maxEvents, maxInstructions,
                maxStackCells, maxDepth, rules, current));
        return hash.GetHashAndReset();
    }

    private void RequireBatch(IReadOnlyList<ConfidentialPartitionInvocation> capabilities)
    {
        if (capabilities.Count is < 1 or > 128 ||
            capabilities.Any(c => c is null || !ReferenceEquals(c.Issuer, this)) ||
            capabilities.Distinct().Count() != capabilities.Count ||
            capabilities.Sum(c => (long)c.Grants.Count) > 1_000_000)
            throw new CryptographicException("Invalid partition invocation batch.");
    }

    private IReadOnlyList<ConfidentialInvocationResult> InvokeBatchCore(
        IReadOnlyList<ConfidentialPartitionInvocation> capabilities,
        int quantum, int maxEvents, int maxInstructions, int maxStackCells, int maxDepth,
        ConfidentialRevocation[] rules,
        Func<ulong, IReadOnlyList<ConfidentialRevocationRequest>>? externalRevocations,
        IReadOnlyList<PortableJournalEntry>? replayJournal, Action<PortableTemporalSnapshot?>? capture,
        ConfidentialAuthorityCheckpoint? current, bool parallel)
    {
        RequireBatch(capabilities);
        // One-shot semantics: on partial consumption failure no context is
        // admitted; any tokens already consumed stay spent.
        foreach (var capability in capabilities)
            if (!capability.Consume())
                throw new CryptographicException("Unknown or consumed partition invocation.");
        if (quantum <= 0 || maxEvents <= 0 || maxInstructions <= 0 || maxStackCells <= 0 || maxDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantum));
        if (externalRevocations is not null && replayJournal is not null)
            throw new InvalidOperationException("Live authority input and replay are mutually exclusive.");
        var protectedSlots = package.ProtectedSlots.ToHashSet();
        return ConfidentialEntityPartitioner.WithSelectedImage(package, pin, link, directory,
            _ => Array.Empty<ConfidentialEntitySelection>(), (image, catalog, _, directoryVersion, directoryDigest) =>
        {
            var slots = catalog.Select((x, i) => (Id: x.Interface.DeclarationId, Slot: (uint)i))
                .ToDictionary(x => x.Id, x => x.Slot);
            var entries = new uint[capabilities.Count];
            var sites = new HashSet<ConfidentialCallSite>[capabilities.Count];
            for (int i = 0; i < capabilities.Count; i++)
            {
                var capability = capabilities[i];
                if (!slots.TryGetValue(capability.Entry, out uint entry) ||
                    (catalog[(int)entry].Modifiers & DeclarationModifiers.Visibility) != TypeModifiers.Public ||
                    catalog[(int)entry].Interface.Arguments.Count != 0 ||
                    protectedSlots.Contains(entry) && !capability.ProtectedEntry)
                    throw new CryptographicException("Partition entry not authorized.");
                entries[i] = entry;
                sites[i] = new();
                foreach (var grant in capability.Grants)
                {
                    if (!slots.TryGetValue(grant.CallerId, out uint caller) ||
                        !slots.TryGetValue(grant.TargetId, out uint target) || !protectedSlots.Contains(target))
                        throw new CryptographicException("Unknown partition grant identity.");
                    sites[i].Add(new(caller, grant.InstructionOrdinal, target));
                }
            }
            var schedule = new ConfidentialRevocationSchedule(rules.Concat(current?.AtRoot() ?? []), slots, protectedSlots);
            if (entries.Any(entry => schedule.BlocksActivation(entry, 0, false)))
            {
                if (entries.Length != 1)
                    throw new CryptographicException("Revoked partition root rejects batch admission.");
                return (IReadOnlyList<ConfidentialInvocationResult>)Array.AsReadOnly(
                    new[] { new ConfidentialInvocationResult(ConfidentialInvocationStatus.Revoked, null) });
            }
            int externalCount = 0, replayCursor = 0;
            IReadOnlyList<(uint Slot, ConfidentialRevocationKind Kind)> Poll(ulong round)
            {
                if (replayJournal is not null)
                {
                    var replayBatch = new List<(uint, ConfidentialRevocationKind)>();
                    while (replayCursor < replayJournal.Count)
                    {
                        var recorded = replayJournal[replayCursor];
                        if (recorded.Round > round) break;
                        if (recorded.Round != round || recorded.Ordinal != (ulong)replayCursor + 1 ||
                            recorded.Kind != PortableAdmissionKind.RevokeConfidential)
                            throw new CryptographicException("Invalid replay journal order or kind.");
                        var request = ConfidentialRevocationSchedule.Decode(recorded.Value);
                        if (!protectedSlots.Contains(request.Slot))
                            throw new CryptographicException("Replay target is not protected.");
                        replayBatch.Add(request); replayCursor++;
                    }
                    return replayBatch.AsReadOnly();
                }
                var requests = externalRevocations!(round)
                    ?? throw new CryptographicException("Missing revocation batch.");
                if (requests.Count > 4096 - externalCount)
                    throw new CryptographicException("Excessive external revocations.");
                var copy = requests.Take(4097 - externalCount).ToArray();
                if (copy.Length > 4096 - externalCount)
                    throw new CryptographicException("Excessive external revocations.");
                var batch = new List<(uint, ConfidentialRevocationKind)>(copy.Length);
                foreach (var request in copy)
                {
                    if (!slots.TryGetValue(request.DeclarationId, out uint slot) ||
                        !protectedSlots.Contains(slot) || !ConfidentialRevocationSchedule.ValidKind(request.Kind))
                        throw new CryptographicException("Invalid external revocation target or kind.");
                    batch.Add((slot, request.Kind));
                }
                externalCount += copy.Length;
                return batch.AsReadOnly();
            }
            using var result = PortableTemporalScalarReference.RunCore(image, entries, quantum, maxEvents,
                maxInstructions, parallel, maxStackCells, maxDepth, PortableExecutionProfile.DirectOnly,
                null, protectedSlots, slot =>
                {
                    var policy = entityPolicy(catalog[(int)slot].Interface.DeclarationId);
                    return (ConfidentialEntityPartitioner.OpenResidentImage(package, image,
                        slot, link, policy, directoryVersion, directoryDigest), policy.PlaintextMemory);
                }, schedule,
                externalRevocations is null && replayJournal is null ? null : Poll,
                (context, caller, ordinal, target) => !protectedSlots.Contains(target) ||
                    sites[context].Contains(new(caller, ordinal, target)));
            if (replayJournal is not null && replayCursor != replayJournal.Count)
                throw new CryptographicException("Replay has unused authority inputs.");
            // Context creation and result order are identical. Use actual
            // observed context identities rather than assuming an ordinal base.
            var contexts = result.Trace.Where(x => x.Kind == PortableScalarBoundaryKind.Enter)
                .Select(x => x.Event.Id.Context).Distinct().OrderBy(x => x.Ordinal).ToArray();
            if (contexts.Length != entries.Length) throw new InvalidDataException("Missing batch context.");
            var outcomes = new ConfidentialInvocationResult[contexts.Length];
            for (int i = 0; i < contexts.Length; i++)
            {
                var boundaries = result.Trace.Where(x => x.Event.Id.Context == contexts[i]);
                outcomes[i] = boundaries.Any(x => x.Kind == PortableScalarBoundaryKind.Revoked)
                    ? new(ConfidentialInvocationStatus.Revoked, null)
                    : boundaries.Any(x => x.Kind == PortableScalarBoundaryKind.Trap)
                        ? new(ConfidentialInvocationStatus.Trapped, null)
                        : new(ConfidentialInvocationStatus.Completed, result.Results[i]);
            }
            if (capture is not null) capture(result.TakeSemanticState());
            return Array.AsReadOnly(outcomes);
        });
    }

    /// <summary>Execute an invocation admitted by this supervisor within the configured resource bounds.</summary>
    [CLSCompliant(false)]
    public ConfidentialInvocationResult Invoke(ConfidentialPartitionInvocation capability,
        int quantum = 3, int maxEvents = 100_000, int maxInstructions = 1_000_000,
        int maxStackCells = 4096, int maxDepth = 128)
    {
        ArgumentNullException.ThrowIfNull(capability);
        if (!ReferenceEquals(capability.Issuer, this) || !capability.Consume())
            throw new CryptographicException("Unknown or consumed partition invocation.");
        if (quantum <= 0 || maxEvents <= 0 || maxInstructions <= 0 || maxStackCells <= 0 || maxDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantum));
        var current = ReadAuthority();
        var slots = new Dictionary<Guid, uint>();
        var protectedSlots = package.ProtectedSlots.ToHashSet();
        uint entry = 0;
        return ConfidentialEntityPartitioner.WithSelectedImage(package, pin, link, directory, catalog =>
        {
            for (int i = 0; i < catalog.Count; i++) slots.Add(catalog[i].Interface.DeclarationId, (uint)i);
            if (!slots.TryGetValue(capability.Entry, out entry) ||
                (catalog[(int)entry].Modifiers & DeclarationModifiers.Visibility) != TypeModifiers.Public ||
                catalog[(int)entry].Interface.Arguments.Count != 0 ||
                protectedSlots.Contains(entry) && !capability.ProtectedEntry)
                throw new CryptographicException("Partition entry not authorized.");
            var targets = new SortedSet<uint>();
            if (protectedSlots.Contains(entry)) targets.Add(entry);
            foreach (var grant in capability.Grants)
            {
                if (!slots.ContainsKey(grant.CallerId) || !slots.TryGetValue(grant.TargetId, out uint target) ||
                    !protectedSlots.Contains(target))
                    throw new CryptographicException("Unknown partition grant identity.");
                targets.Add(target);
            }
            foreach (var grant in capability.Grants)
            {
                uint caller = slots[grant.CallerId];
                if (protectedSlots.Contains(caller) && !targets.Contains(caller))
                    throw new CryptographicException("Grant caller is not selected.");
            }
            // Eager mode must not bypass persistent policy. Validate every
            // persisted declaration, then reject blocked selections before
            // requesting any body policy or opening any body.
            if (current is not null)
            {
                var schedule = new ConfidentialRevocationSchedule(current.AtRoot(), slots, protectedSlots);
                if (targets.Any(slot => schedule.BlocksActivation(slot, 0, false)))
                    throw new CryptographicException("Persistent authority prohibits eager admission.");
            }
            return targets.Select(slot =>
            {
                Guid id = catalog[(int)slot].Interface.DeclarationId;
                return new ConfidentialEntitySelection(slot, id, entityPolicy(id));
            }).ToArray();
        }, (image, catalog, selected, _, _) =>
        {
            var module = PortableBinaryCodec.Decode(image).Executable!;
            var sites = new HashSet<ConfidentialCallSite>();
            foreach (var grant in capability.Grants)
            {
                uint caller = slots[grant.CallerId], target = slots[grant.TargetId];
                var code = module.Functions[(int)caller].Instructions;
                if (grant.InstructionOrdinal >= (uint)code.Count ||
                    code[(int)grant.InstructionOrdinal] is not PortableCallInstruction
                        { TargetKind: PortableCallTargetKind.LocalFunction } call || call.TargetIndex != target ||
                    !selected.Contains(target))
                    throw new CryptographicException("Partition grant is not an actual selected call site.");
                sites.Add(new(caller, grant.InstructionOrdinal, target));
            }
            using var result = PortableTemporalScalarReference.RunCore(image, [entry], quantum, maxEvents,
                maxInstructions, false, maxStackCells, maxDepth, PortableExecutionProfile.DirectOnly,
                (caller, ordinal, target) => !protectedSlots.Contains(target) ||
                    selected.Contains(target) && sites.Contains(new(caller, ordinal, target)),
                isSecretFunction: protectedSlots.Contains);
            return result.Trace.Any(x => x.Kind == PortableScalarBoundaryKind.Trap)
                ? new ConfidentialInvocationResult(ConfidentialInvocationStatus.Trapped, null)
                : new ConfidentialInvocationResult(ConfidentialInvocationStatus.Completed, result.Results[0]);
        });
    }
}
