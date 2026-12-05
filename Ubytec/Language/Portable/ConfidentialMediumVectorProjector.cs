using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Trusted guarded projection. The public capacity must be
/// admitted from topology, not selected from secret sparsity. Parent
/// identities/provenance are supplied by an authenticated same-domain
/// provider; this algebra alone is not an authorization boundary.
/// All parent leases and the borrowed input row remain caller-owned.
/// </summary>
internal static unsafe class ConfidentialMediumVectorProjector
{
    private static ulong Address(void* ptr) => unchecked((ulong)(nuint)ptr);
    private static ReadOnlySpan<ulong> Borrow(ConfidentialVectorLanes? parent) =>
        parent is null ? ReadOnlySpan<ulong>.Empty : parent.Cells;

    // Control and index are supplied only by the admitted pending-session
    // bridge; absent control selects the historical row entry point.
    internal static ConfidentialVectorLanes Project(NativeMediumJournalSession.InvokeEntry invoke,
        Guid session, ReadOnlySpan<ulong> row, ReadOnlySpan<ConfidentialVectorLanes?> parents,
        int publicCapacity, ConfidentialPlaintextMemory memory, nint control = 0, ulong index = 0)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (session == Guid.Empty || row.Length != PublicMediumJournalBridge.Width ||
            parents.Length != 5 || row[4] == 0 ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidDataException("Invalid confidential projection binding.");
        _ = ConfidentialVectorBlock.BlockBytes(publicCapacity);
        for (int i = 0; i < parents.Length; i++)
        {
            ulong edge = row[NativeMediumVectorProjector.EdgeFields[i]];
            var parent = parents[i];
            if (edge >= row[4] || (edge == 0) != (parent is null) ||
                (parent is not null && (parent.Session != session || parent.Capacity != publicCapacity ||
                    parent.Memory != memory || parent.Count == 0)))
                throw new InvalidDataException("Invalid protected predecessor.");
        }

        // Every workspace has a fixed topology-derived extent.
        // No array of secret lanes and no public mmap staging.
        var output = new ConfidentialVectorLanes(session, publicCapacity, memory);
        try
        {
            using (var a = new ConfidentialPlaintextBuffer(checked(publicCapacity * 16), memory))
            using (var b = new ConfidentialPlaintextBuffer(checked(publicCapacity * 16), memory))
            using (var table = new ConfidentialPlaintextBuffer(20 * 8, memory))
            {
                var evidence = MemoryMarshal.Cast<byte, ulong>(table.Span);
                evidence.Clear();
                fixed (ulong* p0 = Borrow(parents[0]))
                fixed (ulong* p1 = Borrow(parents[1]))
                fixed (ulong* p2 = Borrow(parents[2]))
                fixed (ulong* p3 = Borrow(parents[3]))
                fixed (ulong* p4 = Borrow(parents[4]))
                fixed (ulong* input = row)
                fixed (ulong* entries = evidence)
                fixed (byte* workA = a.Span)
                fixed (byte* workB = b.Span)
                fixed (ulong* result = output.WritableCells)
                {
                    ulong extent = checked((ulong)publicCapacity * 2);
                    // The pointers, unlike the lane counts and edge
                    // ordinals, are not confidential vector contents.
                    Span<ulong> pointers = stackalloc ulong[5]
                        { Address(p0), Address(p1), Address(p2), Address(p3), Address(p4) };
                    for (int i = 0; i < parents.Length; i++)
                    {
                        if (parents[i] is not { } parent) continue;
                        evidence[i * 4] = row[NativeMediumVectorProjector.EdgeFields[i]];
                        evidence[i * 4 + 1] = pointers[i];
                        evidence[i * 4 + 2] = extent;
                        evidence[i * 4 + 3] = (ulong)parent.Count;
                    }
                    ulong written = control == 0
                        ? invoke("TemporalTypedMediumVectorProject",
                            [Address(input), 39, Address(entries), 20,
                             Address(workA), Address(workB), extent, Address(result), extent])
                        : invoke("TemporalTypedMediumPagedVector",
                            [unchecked((ulong)(nuint)control), 20, index, Address(entries), 20,
                             Address(workA), Address(workB), extent, Address(result), extent]);
                    if (written <= 1 || written - 1 > (ulong)publicCapacity)
                        throw new InvalidDataException("Protected native vector projection failed.");
                    // End all writable borrows before sealing output.
                    evidence[0] = written - 1;
                }
                int count = checked((int)evidence[0]);
                CryptographicOperations.ZeroMemory(table.Span);
                output.Seal(count);
            }
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }
}
