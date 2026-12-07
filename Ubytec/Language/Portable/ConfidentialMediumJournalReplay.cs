using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Trusted host's replay authority for one admitted protection
/// domain. The ordinal gate is evaluated on every secret read, in addition
/// to the two envelope recipient gates. This is not a guest capability.</summary>
internal sealed record ConfidentialMediumReplayAuthority(
    Guid Domain, ConfidentialProtectionContext Policy,
    IConfidentialKemDecapsulator Device, IConfidentialKemDecapsulator Authority,
    Func<ulong, bool> AuthorizeOrdinal,
    Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> AuthorizeOpen,
    ConfidentialPlaintextMemory Memory);

/// <summary>Read-only mixed replay under a pinned historical head. Initial
/// public root batches and singleton secret turns are admitted. Exact rows
/// are borrowed synchronously by a trusted native comparator; no public
/// hash or managed export of a private row is produced. No reentrancy.</summary>
internal sealed class ConfidentialMediumJournalReplay
{
    private const int Width = PublicMediumJournalBridge.Width;
    private readonly FileJournalHeadStore heads;
    private readonly JournalHeadCheckpoint checkpoint;
    private readonly ConfidentialMediumReplayAuthority access;
    private bool diverged, completed;

    internal ConfidentialMediumJournalReplay(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialMediumReplayAuthority access)
    {
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(pin);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Policy);
        ArgumentNullException.ThrowIfNull(access.Device);
        ArgumentNullException.ThrowIfNull(access.Authority);
        ArgumentNullException.ThrowIfNull(access.AuthorizeOrdinal);
        ArgumentNullException.ThrowIfNull(access.AuthorizeOpen);
        if (heads.RowWidth != Width || access.Domain == Guid.Empty ||
            access.Memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidDataException("Confidential replay requires an admitted domain and protected memory.");
        this.heads = heads;
        this.access = access;
        checkpoint = heads.OpenCheckpoint(pin.Generation, pin.Digest);
    }

    internal Guid JournalId => heads.JournalId;

    // Only the trusted native restoration path may seed a cursor. Its
    // dependency reader remains bounded by the matched suffix.
    internal MediumJournalReplayDriver.ReadDependency BeginCheckpointSuffix(
        MediumCheckpointStore store, JournalHeadCheckpoint manifest, out JournalHeadCheckpoint basis)
    {
        RequireActive();
        if (Matched != 0)
            throw new InvalidOperationException("Checkpoint replay cursor already advanced.");
        var reader = store.BindReplayClockReader(manifest, heads, checkpoint,
            access, TryReadDependency, out basis);
        Matched = basis.LastOrdinal;
        return reader;
    }

    internal ulong Matched { get; private set; }
    internal ulong ExpectedLast => checkpoint.LastOrdinal;
    internal JournalHeadCheckpoint Checkpoint => checkpoint;
    internal bool Diverged => diverged;

    private void RequireActive()
    {
        if (diverged || completed)
            throw new InvalidOperationException("Replay cursor is no longer active.");
    }

    private JournalRangeReference Range(ulong ordinal) =>
        heads.FindRange(checkpoint, ordinal) ?? throw new InvalidDataException("Missing pinned replay range.");

    private static void ReadPublic(JournalStorageBlock block, JournalRangeReference range,
        ulong ordinal, Span<ulong> destination)
    {
        if (!new PublicJournalSegment.Reader(block, Width, range.First, range.Last - range.First + 1)
            .TryRead(ordinal, destination) || destination[4] != ordinal || destination[3] == 0)
            throw new InvalidDataException("Invalid pinned public replay row.");
    }

    // Only the already matched prefix can supply causal clocks. Never
    // fetch a ciphertext or invoke authorization/decapsulation here.
    internal bool TryReadDependency(ulong ordinal, Span<ulong> destination)
    {
        RequireActive();
        if (destination.Length != Width) throw new ArgumentException("Wrong replay dependency width.");
        if (ordinal == 0 || ordinal > Matched) return false;
        var range = Range(ordinal);
        var block = heads.ReadBlock(range.Block);
        if (ConfidentialJournalRange.IsDescriptor(block))
        {
            var descriptor = ConfidentialJournalRange.Decode(block, heads.JournalId, Width,
                range.First, range.Last - range.First + 1);
            block = heads.ReadBlock(descriptor.Projection);
        }
        Span<ulong> projection = stackalloc ulong[Width];
        ReadPublic(block, range, ordinal, projection);
        if (projection[3] == ulong.MaxValue)
            throw new InvalidDataException("Exhausted dependency clock.");
        destination.Clear();
        destination[3] = projection[3]; destination[4] = ordinal;
        return true;
    }

    internal bool Match(int count, bool secret, PublicMediumJournalReplay.CompareWindow compare)
    {
        RequireActive();
        ArgumentNullException.ThrowIfNull(compare);
        if (count < 1 || count > 128 || (ulong)count > ExpectedLast - Matched ||
            (secret && count != 1) || (!secret && Matched != 0))
        {
            diverged = true;
            return false;
        }

        // Even the root window uses the admitted memory policy. No
        // fallback to managed plaintext if protected allocation fails.
        ulong last = Matched + (ulong)count;
        bool compared = false, equal = false;
        try
        {
            using var owner = new ConfidentialPlaintextBuffer(count * Width * sizeof(ulong), access.Memory);
            var expected = MemoryMarshal.Cast<byte, ulong>(owner.Span);
            for (int i = 0; i < count; i++)
            {
                ulong ordinal = Matched + (ulong)i + 1;
                var range = Range(ordinal);
                var block = heads.ReadBlock(range.Block);
                bool storedSecret = ConfidentialJournalRange.IsDescriptor(block);
                if (storedSecret != secret)
                {
                    diverged = true;
                    return false;
                }
                var row = expected.Slice(i * Width, Width);
                if (!secret) ReadPublic(block, range, ordinal, row);
                else
                {
                    var descriptor = ConfidentialJournalRange.Decode(block, heads.JournalId, Width,
                        range.First, range.Last - range.First + 1);
                    if (descriptor.Domain != access.Domain || descriptor.PolicyDigest != access.Policy.Digest ||
                        !access.AuthorizeOrdinal(ordinal))
                        throw new UnauthorizedAccessException("Secret replay row is not authorized.");
                    var projection = heads.ReadBlock(descriptor.Projection);
                    JournalSegmentCodec.Validate(projection.Bytes, Width, range.First, range.Last - range.First + 1);
                    if (!ConfidentialJournalSegment.TryRead(heads.ReadBlock(descriptor.Ciphertext),
                        descriptor.Ciphertext, heads.JournalId, descriptor.Domain, Width,
                        range.First, range.Last - range.First + 1, descriptor.BlockBytes,
                        Convert.FromHexString(descriptor.Projection.Digest), access.Policy,
                        access.Device, access.Authority, access.AuthorizeOpen, access.Memory, ordinal, row) ||
                        row[4] != ordinal || row[3] == 0)
                        throw new InvalidDataException("Invalid pinned secret replay row.");
                }
            }
            owner.SealReadOnly();
            compared = true;
            equal = compare(MemoryMarshal.Cast<byte, ulong>(owner.ReadOnlySpan), last);
        }
        catch
        {
            // A callback or retirement failure after comparison makes
            // native state uncertain; require terminal discard.
            if (compared) diverged = true;
            throw;
        }
        if (!equal) { diverged = true; return false; }
        Matched = last;
        return true;
    }

    internal bool Complete(ulong nativeLast)
    {
        RequireActive();
        if (nativeLast != Matched || Matched != ExpectedLast)
        {
            diverged = true;
            return false;
        }
        completed = true;
        return true;
    }
}
