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
