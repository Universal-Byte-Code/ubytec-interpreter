namespace Ubytec.Language.Portable;

/// <summary>Opt-in in-process custody domain over one exclusively owned
/// provider (including its cache). All clients must share this instance;
/// raw backing aliases, independent processes and external files are
/// outside this contract. Ordinary operations can overlap; sweep starts
/// only when none are in flight. Synchronous scopes must not cross threads.
/// Contention is a host maintenance retry condition, not a guest quota.
/// </summary>
internal sealed class CustodiedJournalBlockStore : IJournalBlockStore
{
    private readonly IJournalBlockStore backing;
    private readonly object gate = new();
    private int operations, sweepThread;
    private ulong sweepGeneration;
    internal ulong SweepGeneration { get { lock (gate) return sweepGeneration; } }
    private readonly HashSet<RootLease> roots = new();

    internal CustodiedJournalBlockStore(IJournalBlockStore backing)
    {
        ArgumentNullException.ThrowIfNull(backing);
        if (backing is CustodiedJournalBlockStore)
            throw new ArgumentException("Share the existing custody domain.", nameof(backing));
        this.backing = backing;
    }

    private sealed class Scope(CustodiedJournalBlockStore owner, bool sweep) : IDisposable
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            if (thread != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Journal custody scope must end on its acquiring thread.");
            lock (owner.gate)
            {
                if (sweep)
                {
                    if (owner.operations != 0 || owner.sweepThread != thread)
                        throw new InvalidOperationException("Journal sweep still has active operations.");
                    owner.sweepThread = 0;
                }
                else --owner.operations;
                disposed = true;
            }
        }
    }

    internal IDisposable EnterOperation(bool mutation = false)
    {
        lock (gate)
        {
            if (sweepThread != 0 &&
                (sweepThread != Environment.CurrentManagedThreadId || mutation))
                throw new InvalidOperationException("Journal provider is in exclusive read-and-retire maintenance.");
            var scope = new Scope(this, false);
            operations = checked(operations + 1);
            return scope;
        }
    }

    internal IDisposable EnterSweep()
    {
        lock (gate)
        {
            if (sweepThread != 0 || operations != 0)
                throw new InvalidOperationException("Journal provider has active custody; defer maintenance.");
            var scope = new Scope(this, true);
            sweepGeneration = checked(sweepGeneration + 1);
            sweepThread = Environment.CurrentManagedThreadId;
            return scope;
        }
    }

    internal void RequireSweep()
    {
        lock (gate)
            if (sweepThread != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Physical retirement requires exclusive provider custody.");
    }

    // Each lease is an independent retention obligation, even when two
    // consumers pin identical bytes. Registration/removal is forbidden
    // during sweep. Memory scales with live registrations, not events.
    private sealed class RootLease(CustodiedJournalBlockStore owner,
        Action<JournalLiveReferenceIndex> mark) : IDisposable
    {
        private bool disposed;
        internal void Mark(JournalLiveReferenceIndex live) => mark(live);

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (disposed) return;
                if (owner.sweepThread != 0)
                    throw new InvalidOperationException("Cannot release a live root during maintenance.");
                if (!owner.roots.Remove(this))
                    throw new InvalidOperationException("Unknown live root lease.");
                disposed = true;
            }
        }
    }

    private IDisposable RegisterRoot(Action<JournalLiveReferenceIndex> mark)
    {
        lock (gate)
        {
            if (sweepThread != 0)
                throw new InvalidOperationException("Cannot register a live root during maintenance.");
            var lease = new RootLease(this, mark);
            roots.Add(lease);
            return lease;
        }
    }

    private void RequireHead(FileJournalHeadStore heads)
    {
        ArgumentNullException.ThrowIfNull(heads);
        if (!ReferenceEquals(heads.Custody, this))
            throw new InvalidOperationException("Live root belongs to a different provider.");
    }

    // Complete source pin: all event payloads, confidential descriptors
    // and both referenced auxiliary objects. No decryption is required.
    // Use this for any independently retained full-history consumer.
    internal IDisposable RegisterMediumPin(FileJournalHeadStore heads, JournalHeadCheckpoint pin)
    {
        RequireHead(heads);
        ArgumentNullException.ThrowIfNull(pin);
        if (heads.RowWidth != PublicMediumJournalBridge.Width)
            throw new InvalidDataException("Expected a medium source journal.");
        return RegisterRoot(live => live.MarkMediumHead(heads, pin, 0));
    }

    // Vector sidecar and other self-contained leaf formats only. Do not
    // use this for a medium source or a multi-store semantic checkpoint.
    internal IDisposable RegisterSelfContainedPin(FileJournalHeadStore heads, JournalHeadCheckpoint pin)
    {
        RequireHead(heads);
        ArgumentNullException.ThrowIfNull(pin);
        if (heads.RowWidth == PublicMediumJournalBridge.Width)
            throw new InvalidDataException("Medium sources require format-aware registration.");
        return RegisterRoot(live => live.MarkSelfContainedHead(heads, pin));
    }

    // A lineage may be needed for anti-rollback traversal even when its
    // earlier payloads are no longer retained. Mark each authenticated
    // root from minimum through the exact admitted target, without
    // opening historical payloads or retaining an in-memory head list.
    internal IDisposable RegisterHeadLineage(FileJournalHeadStore heads,
        JournalHeadCheckpoint minimum, JournalHeadCheckpoint target)
    {
        RequireHead(heads);
        ArgumentNullException.ThrowIfNull(minimum);
        ArgumentNullException.ThrowIfNull(target);
        return RegisterRoot(live =>
        {
            var current = heads.OpenCheckpoint(minimum.Generation, minimum.Digest);
            if (!SamePin(current, minimum) || current.Generation > target.Generation)
                throw new InvalidDataException("Invalid retained lineage minimum.");
            while (true)
            {
                live.Mark(current.Root);
                if (current.Generation == target.Generation) break;
                current = heads.ReadNext(current)
                    ?? throw new InvalidDataException("Retained lineage is incomplete.");
            }
            if (!SamePin(current, target))
                throw new InvalidDataException("Retained lineage target differs.");
        });
    }

    private static bool SamePin(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    internal IDisposable RegisterCheckpoint(MediumCheckpointStore checkpoint, JournalHeadCheckpoint manifest)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(manifest);
        checkpoint.RequireCustody(this);
        return RegisterRoot(live => checkpoint.MarkRetirementAnchorLive(manifest, live));
    }

    // A UCP0 root pins the reachable slots, not every outgoing edge
    // of every co-resident record. Hold the publication operation scope
    // from first write until this lease or a durable root is established.
    internal IDisposable RegisterPublicCausalPagePin(Guid session, PortableCausalBoundary.PublicPagePin pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        if (session == Guid.Empty || pin.Page.Kind != JournalStorageKind.Public)
            throw new InvalidDataException("Invalid causal page root.");
        return RegisterRoot(live => PortableCausalBoundary.MarkClassifiedPublicPages(this, session, pin, live));
    }

    // Explicit auxiliary references outside an authenticated head tree.
    internal IDisposable RegisterBlock(JournalStorageReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return RegisterRoot(live => live.Mark(reference));
    }

    internal void MarkRegisteredRoots(JournalLiveReferenceIndex live)
    {
        ArgumentNullException.ThrowIfNull(live);
        RequireSweep();
        // Sweep excludes registration and release, including from the
        // owner thread. A broken or disposed root aborts before deletion.
        foreach (var root in roots) root.Mark(live);
    }

    public void Put(JournalStorageBlock block)
    {
        using var scope = EnterOperation(mutation: true);
        backing.Put(block);
    }

    public JournalStorageReference PutPublicParts(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        using var scope = EnterOperation(mutation: true);
        return backing.PutPublicParts(prefix, payload);
    }

    public JournalStorageBlock Read(JournalStorageReference expected)
    {
        using var scope = EnterOperation();
        return backing.Read(expected);
    }

    public T ReadPublic<T>(JournalStorageReference expected, JournalPublicBlockReader<T> read)
    {
        using var scope = EnterOperation();
        return backing.ReadPublic(expected, read);
    }

    public void SynchronizePublished(IJournalDirectoryBarrier barrier)
    {
        using var scope = EnterOperation();
        backing.SynchronizePublished(barrier);
    }

    public void RetireUnreferenced(JournalStorageReference expected, IJournalDirectoryBarrier barrier)
    {
        RequireSweep();
        using var scope = EnterOperation();
        backing.RetireUnreferenced(expected, barrier);
    }
}
