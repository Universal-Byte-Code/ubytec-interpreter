using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Single-owner mixed-visibility bridge for the native medium
/// scheduler. A trusted host selects the route from admitted runtime
/// authority, never from a guest-supplied visibility bit. The initial
/// root batch is explicitly admitted public; subsequent secret windows
/// contain one row. Retain the native continuation until publication and
/// acknowledgement finish. No process-crash state reconstruction here.</summary>
internal sealed class MixedMediumJournalBridge : IDisposable
{
    private const int Width = PublicMediumJournalBridge.Width;
    private readonly MixedJournalWriter writer;
    private ConfidentialPlaintextBuffer? pending;
    private ConfidentialJournalRoute? pendingRoute;
    private ulong pendingLast;
    private JournalHeadCheckpoint? published;
    private bool disposed;

    internal MixedMediumJournalBridge(MixedJournalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (writer.LastAccepted != writer.Published.LastOrdinal)
            throw new InvalidOperationException("Bridge requires an exclusively owned clean journal frontier.");
        this.writer = writer;
    }

    internal Guid JournalId => writer.JournalId;
    internal ulong PublishedOrdinal => writer.Published.LastOrdinal;
    internal JournalHeadCheckpoint CleanCheckpoint => pending is null && writer.LastAccepted == PublishedOrdinal
        ? writer.Published : throw new InvalidOperationException("Publication bridge has pending rows.");

    // Public causal evidence is sufficient for the native resolver, which
    // consumes only ordinal and clock. Do not fetch secret ciphertext or
    // expose unrelated row fields in dependency scratch.
    internal bool TryReadDependency(ulong ordinal, Span<ulong> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (destination.Length != Width)
            throw new ArgumentException("Wrong medium dependency width.", nameof(destination));
        if (ordinal == 0 || ordinal > PublishedOrdinal) return false;
        Span<ulong> projection = stackalloc ulong[Width];
        if (!writer.TryReadPublic(ordinal, projection) || projection[4] != ordinal ||
            projection[3] == 0 || projection[3] == ulong.MaxValue)
            throw new InvalidDataException("Invalid published medium dependency.");
        destination.Clear();
        destination[3] = projection[3];
        destination[4] = ordinal;
        return true;
    }

    // Only the structural order, context identity, sequence, and explicit
    // causal references are public here. Event kind, activation/function,
    // PC, fuel, results, operands and other effect evidence stay private.
    // The host must also admit this structural topology as public.
    private static void Project(ReadOnlySpan<ulong> row, Span<ulong> destination)
    {
        destination.Clear();
        destination[0] = row[0];
        destination[1] = row[1];
        destination[2] = row[2];
        destination[3] = row[3];
        destination[4] = row[4];
        destination[12] = row[12];
        destination[13] = row[13];
        destination[14] = row[14];
        destination[21] = row[21];
        destination[22] = row[22];
    }

    internal JournalHeadCheckpoint PublishPublic(ReadOnlySpan<ulong> rows, ulong expectedLast) =>
        Publish(rows, expectedLast, null);

    internal JournalHeadCheckpoint PublishSecret(ReadOnlySpan<ulong> row, ulong expectedLast,
        ConfidentialJournalRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return Publish(row, expectedLast, route);
    }

    private JournalHeadCheckpoint Publish(ReadOnlySpan<ulong> rows, ulong expectedLast,
        ConfidentialJournalRoute? route)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (rows.IsEmpty || rows.Length % Width != 0 || rows.Length / Width > 128 ||
            (route is not null && rows.Length != Width))
            throw new InvalidDataException("Invalid mixed medium publication window.");
        int count = rows.Length / Width;
        ulong first = rows[4];
        if (first == 0 || (ulong)(count - 1) > ulong.MaxValue - first ||
            first + (ulong)(count - 1) != expectedLast)
            throw new InvalidDataException("Invalid mixed medium publication range.");
        for (int i = 0; i < count; i++)
        {
            var row = rows.Slice(i * Width, Width);
            if (row[4] != first + (ulong)i || row[3] == 0)
                throw new InvalidDataException("Invalid mixed medium row.");
        }

        // Freeze both exact bytes and route identity before the first
        // mutation. A secret retry never compares against a redacted
        // projection and never needs to request decapsulation authority.
        if (pending is null)
        {
            if (writer.LastAccepted != writer.Published.LastOrdinal ||
                first - 1 != writer.LastAccepted)
                throw new InvalidDataException("Mixed medium publication frontier mismatch.");
            var owner = new ConfidentialPlaintextBuffer(rows.Length * sizeof(ulong),
                route?.Memory ?? ConfidentialPlaintextMemory.Managed);
            try
            {
                MemoryMarshal.AsBytes(rows).CopyTo(owner.Span);
                if (route is not null && route.Memory != ConfidentialPlaintextMemory.Managed)
                    owner.SealReadOnly();
            }
            catch { owner.Dispose(); throw; }
            pending = owner;
            pendingRoute = route;
            pendingLast = expectedLast;
        }
        else if (pendingLast != expectedLast || !ReferenceEquals(pendingRoute, route) ||
            !CryptographicOperations.FixedTimeEquals(pending.ReadOnlySpan, MemoryMarshal.AsBytes(rows)))
            throw new CryptographicException("Retried mixed medium window or route differs from the original.");

        if (published is not null) return published;

        ulong accepted = writer.LastAccepted;
        if (accepted < first - 1 || accepted > expectedLast)
            throw new InvalidDataException("Mixed medium journal advanced outside the pending window.");
        var frozen = MemoryMarshal.Cast<byte, ulong>(pending.ReadOnlySpan);
        Span<ulong> projection = stackalloc ulong[Width];
        for (int i = 0; i < count; i++)
        {
            ulong ordinal = first + (ulong)i;
            if (ordinal <= accepted) continue;
            var row = frozen.Slice(i * Width, Width);
            if (route is null) writer.AppendPublic(row);
            else
            {
                Project(row, projection);
                writer.AppendSecret(projection, row, route);
            }
        }
        var checkpoint = writer.Flush();
        if (checkpoint.LastOrdinal != expectedLast)
            throw new InvalidDataException("Mixed medium checkpoint frontier mismatch.");
        published = checkpoint;
        return checkpoint;
    }

    // Trusted synchronous native callback; the borrowed row must never
    // be retained, logged or copied into public storage. No reentrancy.
    internal delegate bool SecretAcknowledgement(ReadOnlySpan<ulong> exactPublishedRow, ulong ordinal);

    internal bool AcknowledgeSecret(ulong ordinal, SecretAcknowledgement acknowledge)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(acknowledge);
        if (pending is null || pendingRoute is null || published is null ||
            pendingLast != ordinal || published.LastOrdinal != ordinal ||
            writer.Published.Digest != published.Digest)
            throw new InvalidOperationException("No matching published secret window to acknowledge.");
        // Borrow the protected exact snapshot directly; a plaintext hash
        // or public receipt would create an unnecessary disclosure oracle.
        if (!acknowledge(MemoryMarshal.Cast<byte, ulong>(pending.ReadOnlySpan), ordinal))
            return false;
        ConfirmAcknowledged(ordinal);
        return true;
    }

    // Call only AFTER the native acknowledgement succeeds. Until then a
    // retry of the same window is permitted, but a new effect is not.
    internal void ConfirmAcknowledged(ulong ordinal)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (pending is null || published is null || published.LastOrdinal != ordinal ||
            pendingLast != ordinal || writer.Published.Digest != published.Digest)
            throw new InvalidOperationException("Cannot release an unacknowledged mixed medium window.");
        RetirePending();
    }

    private void RetirePending()
    {
        var owner = pending;
        pending = null; pendingRoute = null; pendingLast = 0; published = null;
        try { owner?.Dispose(); }
        catch { disposed = true; throw; }
    }

    // Explicit bridge abandonment retires the retry copy only. It does
    // not discard/flush the writer's pending rows or resume the native run.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        RetirePending();
    }
}
