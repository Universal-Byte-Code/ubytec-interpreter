namespace Ubytec.Language.Portable;

/// <summary>Trusted public projection of one authenticated native medium
/// event row. Dependencies must already have been resolved under the
/// exact source-bound vector archive; ordinals alone are not authority.
/// The same UBC algebra is used for pending and persisted event rows.
/// </summary>
internal static unsafe class NativeMediumVectorProjector
{
    internal static ReadOnlySpan<int> EdgeFields => [13, 12, 14, 21, 22];
    private static ulong Address(void* ptr) => unchecked((ulong)(nuint)ptr);

    internal static PortableVectorClock Project(NativeMediumJournalSession.InvokeEntry invoke,
        Guid session, ReadOnlySpan<ulong> row, ReadOnlySpan<PortableVectorClock?> parents)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (session == Guid.Empty || row.Length != PublicMediumJournalBridge.Width ||
            parents.Length != 5 || row[4] == 0)
            throw new InvalidDataException("Invalid admitted vector projection.");
        // The union cannot exceed the sum of input lane counts plus the
        // emitting lane. No allocation proportional to event ordinals
        // or the numerical span of dimension identities.
        int lanes = 0;
        for (int i = 0; i < parents.Length; i++)
        {
            ulong edge = row[EdgeFields[i]];
            var parent = parents[i];
            if (edge >= row[4] || (edge == 0) != (parent is null) ||
                (parent is not null && (parent.Session != session || parent.Components.IsEmpty)))
                throw new InvalidDataException("Invalid admitted vector dependency.");
            if (parent is not null) lanes = checked(lanes + parent.Components.Length);
        }
        int capacity = checked((lanes + 1) * 2);
        // Single pinned read-only backing for the five evidence vectors.
        // Each pointer/extent identifies its own slice of this array.
        var evidenceCells = new ulong[Math.Max(1, checked(lanes * 2))];
        var workA = new ulong[capacity];
        var workB = new ulong[capacity];
        var output = new ulong[capacity];
        Span<ulong> evidence = stackalloc ulong[20];
        evidence.Clear();
        fixed (ulong* source = evidenceCells)
        fixed (ulong* input = row)
        fixed (ulong* table = evidence)
        fixed (ulong* a = workA)
        fixed (ulong* b = workB)
        fixed (ulong* result = output)
        {
            int offset = 0;
            for (int i = 0; i < parents.Length; i++)
            {
                var parent = parents[i];
                if (parent is null) continue;
                int count = parent.Components.Length;
                evidence[i * 4] = row[EdgeFields[i]];
                evidence[i * 4 + 1] = Address(source + offset);
                evidence[i * 4 + 2] = checked((ulong)count * 2);
                evidence[i * 4 + 3] = (ulong)count;
                foreach (var lane in parent.Components)
                {
                    evidenceCells[offset++] = lane.Dimension;
                    evidenceCells[offset++] = lane.Counter;
                }
            }
            ulong written = invoke("TemporalTypedMediumVectorProject",
                [Address(input), (ulong)row.Length, Address(table), 20,
                 Address(a), Address(b), (ulong)capacity, Address(result), (ulong)capacity]);
            if (written <= 1 || written - 1 > (ulong)capacity / 2)
                throw new InvalidDataException("Native medium vector projection failed.");
            var clock = PortableVectorClock.FromNativePublicCells(session,
                output.AsSpan(0, checked((int)(written - 1) * 2)));
            if (clock.Counter(row[1]) != row[2])
                throw new InvalidDataException("Native projection sequence mismatch.");
            return clock;
        }
    }
}
