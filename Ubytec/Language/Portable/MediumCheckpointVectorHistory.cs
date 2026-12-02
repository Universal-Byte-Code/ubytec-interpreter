using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

/// <summary>Independent dense oracle for the sparse vector archive.
/// Every event's vector must be the join of its exact immediate
/// predecessor vectors followed by one emitting-context tick. Earlier
/// vectors are read under the same authenticated pin and have already
/// been validated in ordinal order. Scratch is O(admitted contexts).</summary>
internal sealed class MediumCheckpointVectorHistory : IDisposable
{
    internal delegate void ReadVector(ulong ordinal, Span<ulong> destination);
    private readonly ConfidentialPlaintextBuffer merged, borrowed;
    private readonly int contexts;
    private readonly ReadVector read;
    private ulong last;

    internal MediumCheckpointVectorHistory(int contexts, ConfidentialPlaintextMemory memory, ReadVector read)
    {
        if (contexts is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(contexts));
        ArgumentNullException.ThrowIfNull(read);
        this.contexts = contexts; this.read = read;
        merged = new(contexts * sizeof(ulong), memory);
        try { borrowed = new(contexts * sizeof(ulong), memory); }
        catch { merged.Dispose(); throw; }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Checkpoint vector recurrence differs from authenticated causal history.");
    }

    // Decode an already authenticated canonical sparse lane sequence into
    // the public-size dense scratch; reject out-of-domain dimensions.
    internal static void Decode(ReadOnlySpan<ulong> sparse, int count, Span<ulong> dense)
    {
        Require(count > 0 && count <= dense.Length && sparse.Length >= count * 2);
        dense.Clear();
        ulong previous = 0;
        for (int i = 0; i < count; ++i)
        {
            ulong dimension = sparse[i * 2], counter = sparse[i * 2 + 1];
            Require(dimension > previous && dimension <= (ulong)dense.Length && counter != 0);
            dense[(int)dimension - 1] = counter;
            previous = dimension;
        }
        foreach (ulong padding in sparse[(count * 2)..]) Require(padding == 0);
    }

    // The caller must first bind the authenticated complete predecessor
    // manifest and its vector head. Older vectors are supplied exclusively
    // by the retained dependency reader; no historical scan is implied.
    internal void Seed(ulong ordinal)
    {
        Require(last == 0 && ordinal >= (ulong)contexts);
        last = ordinal;
    }

    internal void Apply(ReadOnlySpan<ulong> row)
    {
        Require(row.Length == PublicMediumJournalBridge.Width && last != ulong.MaxValue &&
            row[4] == last + 1 && row[1] >= 1 && row[1] <= (ulong)contexts && row[2] != 0);
        int emitter = (int)row[1] - 1;
        var expected = MemoryMarshal.Cast<byte, ulong>(merged.Span);
        var parent = MemoryMarshal.Cast<byte, ulong>(borrowed.Span);
        expected.Clear();
        foreach (int field in NativeMediumVectorProjector.EdgeFields)
        {
            ulong edge = row[field];
            Require(edge < row[4]);
            if (edge == 0)
            {
                if (field == 13) Require(row[2] == 1);
                continue;
            }
            parent.Clear();
            read(edge, parent);
            if (field == 13) Require(parent[emitter] == row[2] - 1);
            for (int i = 0; i < contexts; ++i)
                expected[i] = Math.Max(expected[i], parent[i]);
        }
        Require(expected[emitter] == row[2] - 1);
        expected[emitter] = row[2];
        parent.Clear();
        read(row[4], parent);
        Require(parent.SequenceEqual(expected));
        expected.Clear(); parent.Clear();
        last = row[4];
    }

    // A sparse evidence record is not an independent authority to
    // invent a vector. It must match the validated archive projection.
    internal void VerifyEvidence(ReadOnlySpan<ulong> record)
    {
        Require(record[0] != 0 && record[0] <= last);
        var expected = MemoryMarshal.Cast<byte, ulong>(merged.Span);
        var actual = MemoryMarshal.Cast<byte, ulong>(borrowed.Span);
        Decode(MediumCheckpointCausalEvidence.Vector(record), checked((int)record[5]), expected);
        actual.Clear();
        read(record[0], actual);
        Require(actual.SequenceEqual(expected));
        actual.Clear(); expected.Clear();
    }

    internal void RequireFrontier(ulong ordinal) => Require(last == ordinal);

    public void Dispose()
    {
        try { borrowed.Dispose(); }
        finally { merged.Dispose(); }
    }
}
