using System.Collections;

namespace Ubytec.Language.Portable;

/// <summary>One ordered admission sequence. Secret inputs are encrypted when
/// queued, not only after admission. The coordinator advances a committed
/// prefix cursor only after applying the next input successfully. Scheduling
/// reads public rounds without opening the secret target/kind payload.
/// Trusted journal reads and independent snapshots decrypt on demand.</summary>
internal sealed class PortableAdmissionHistory : IDisposable
{
    private readonly PortableProtectedSequence<PortableJournalEntry> entries = new();
    private readonly List<ulong> rounds = new();
    private int admitted;
    private bool disposed;

    internal int Count
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return rounds.Count;
        }
    }
    internal int PendingCount => Count - admitted;
    internal ulong LastRound
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return rounds[^1];
        }
    }
    internal ulong? NextRound => PendingCount == 0 ? null : rounds[admitted];
    internal IReadOnlyList<PortableJournalEntry> Committed => new Prefix(this);

    internal static bool IsSecret(PortableJournalEntry entry) =>
        entry.Kind == PortableAdmissionKind.RevokeConfidential;

    internal void Append(PortableJournalEntry entry)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        // Reserve header capacity first; a failed encryption changes neither
        // the sequence nor the admission cursor.
        rounds.EnsureCapacity(checked(rounds.Count + 1));
        entries.Add(entry, IsSecret(entry));
        rounds.Add(entry.Round);
    }

    internal PortableJournalEntry ReadNext()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (PendingCount == 0) throw new InvalidOperationException("No pending admission.");
        var entry = entries[admitted];
        if (entry.Round != rounds[admitted] || entry.Ordinal != (ulong)admitted + 1)
            throw new InvalidDataException("Admission header mismatch.");
        return entry;
    }

    internal void CommitNext()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (PendingCount == 0) throw new InvalidOperationException("No pending admission.");
        admitted++;
    }

    internal PortableProtectedSequence<PortableJournalEntry> CopyCommitted() =>
        PortableProtectedSequence<PortableJournalEntry>.Copy(Committed, IsSecret);
    internal PortableProtectedSequence<PortableJournalEntry> CopyPending() =>
        PortableProtectedSequence<PortableJournalEntry>.Copy(entries.Skip(admitted), IsSecret);

    private sealed class Prefix(PortableAdmissionHistory owner) : IReadOnlyList<PortableJournalEntry>
    {
        public int Count
        {
            get
            {
                ObjectDisposedException.ThrowIf(owner.disposed, owner);
                return owner.admitted;
            }
        }
        public PortableJournalEntry this[int index]
        {
            get
            {
                ObjectDisposedException.ThrowIf(owner.disposed, owner);
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                return owner.entries[index];
            }
        }
        public IEnumerator<PortableJournalEntry> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        entries.Dispose();
        rounds.Clear();
        admitted = 0;
    }
}
